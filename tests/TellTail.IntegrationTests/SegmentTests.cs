using System.Net.Http.Json;
using DuckDB.NET.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Sealing hot events into Parquet segments, querying across both, and crash recovery.</summary>
public sealed class SegmentTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-segments-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task A_second_store_on_the_same_folder_is_refused_until_the_first_is_disposed()
    {
        var store = DuckDbEventStore.Open(_dataPath);
        await store.AppendAsync([Event(T0, "a")], Ct);

        // DuckDB alone would share its database with a second store in this process.
        var refused = Assert.Throws<DataFolderInUseException>(() => DuckDbEventStore.Open(_dataPath));
        Assert.Contains(_dataPath, refused.Message);
        Assert.Equal(1, store.HotRowCount);

        // Caught by the in-process guard, not just the lock file (which some file systems don't enforce).
        var trailing = Assert.Throws<DataFolderInUseException>(() => DuckDbEventStore.Open(_dataPath + Path.DirectorySeparatorChar));
        Assert.Contains("this process already has a store open", trailing.Message);

        store.Dispose();
        using var reopened = DuckDbEventStore.Open(_dataPath);
        Assert.Equal(1, reopened.HotRowCount);
        Assert.True(File.Exists(Path.Combine(_dataPath, DuckDbEventStore.LockFileName)));
    }

    [Fact]
    public void A_folder_whose_lock_file_is_held_elsewhere_is_refused()
    {
        // Stands in for another process holding the lock.
        using (new FileStream(Path.Combine(_dataPath, DuckDbEventStore.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<DataFolderInUseException>(() => DuckDbEventStore.Open(_dataPath));
        }

        using var store = DuckDbEventStore.Open(_dataPath);
    }

    [Fact]
    public void A_store_that_fails_to_open_lets_the_folder_go()
    {
        // The database can't be opened (a folder where its file goes): the lock, and the held folder's one store, are let
        // go, so the folder opens once it's put right.
        var database = Path.Combine(_dataPath, DuckDbEventStore.FileName);
        Directory.CreateDirectory(database);
        Assert.ThrowsAny<Exception>(() => DuckDbEventStore.Open(_dataPath));
        using (var folder = DuckDbEventStore.LockFolder(_dataPath))
        {
            Assert.ThrowsAny<Exception>(() => DuckDbEventStore.Open(folder));
            Directory.Delete(database);
            DuckDbEventStore.Open(folder).Dispose();
            DuckDbEventStore.Open(folder).Dispose();
        }

        using var store = DuckDbEventStore.Open(_dataPath);
    }

    [Fact]
    public async Task Seal_moves_hot_events_into_a_sorted_zstd_segment_without_changing_results()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await store.AppendAsync(
        [
            Event(T0.AddSeconds(3), "b", LogLevels.Error),
            Event(T0.AddSeconds(1), "a"),
            Event(T0.AddSeconds(2), "b"),
            Event(T0, null, LogLevels.Warning),
        ], Ct);
        var before = await SearchAll(store);

        var segment = await store.SealAsync(Ct);

        Assert.NotNull(segment);
        Assert.Equal(0, store.HotRowCount);
        Assert.Equal(4, segment.Rows);
        Assert.Equal(T0, segment.MinTimestamp);
        Assert.Equal(T0.AddSeconds(3), segment.MaxTimestamp);
        Assert.Equal(["a", "b"], segment.Services);
        Assert.Equal([LogLevels.Error, LogLevels.Information, LogLevels.Warning], segment.Levels);
        Assert.Matches(@"^segments/events/\d{4}/\d{2}/\d{2}/seg-[0-9a-f-]{36}\.parquet$", segment.Path);
        Assert.Equal(7, Guid.Parse(segment.Path[^44..^8]).Version);

        var file = Path.Combine(_dataPath, segment.Path);
        Assert.Equal(new FileInfo(file).Length, segment.Bytes);
        Assert.Equal(before, await SearchAll(store), EventComparer.Instance);
        Assert.Equal([segment], await store.ListSegmentsAsync(Ct), SegmentComparer.Instance);

        // Parquet carries the logical event schema (plus shredded columns: ShreddingTests), zstd, sorted by service then timestamp.
        await using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        Assert.Equal(
            ["timestamp", "ingested_at", "id", "level", "message_template", "message", "template_hash", "exception",
             "service", "environment", "trace_id", "span_id", "attributes", "resource", "api_key_id", "error_group", "pattern"],
            await Strings(duck, $"SELECT column_name FROM (DESCRIBE SELECT * FROM read_parquet('{file}')) WHERE NOT starts_with(column_name, '__shred')"));

        // DuckDB can also mark nullable columns REQUIRED when their values are all present in this segment.
        var required = await Strings(duck, $"SELECT name FROM parquet_schema('{file}') WHERE repetition_type = 'REQUIRED'");
        string[] notNull = ["timestamp", "ingested_at", "id", "level", "message_template", "message", "template_hash", "attributes", "resource"];
        Assert.All(notNull, column => Assert.Contains(column, required));
        Assert.DoesNotContain("service", required);

        Assert.Equal(["ZSTD"], await Strings(duck, $"SELECT DISTINCT compression FROM parquet_metadata('{file}')"));
        Assert.Equal(
            ["a|10:00:01", "b|10:00:02", "b|10:00:03", "-|10:00:00"],
            await Strings(duck, $"SELECT coalesce(service, '-') || '|' || strftime(timezone('UTC', timestamp), '%H:%M:%S') FROM read_parquet('{file}')"));
    }

    [Fact]
    public async Task Sealing_an_empty_hot_table_does_nothing()
    {
        using var store = DuckDbEventStore.Open(_dataPath);

        Assert.Null(await store.SealAsync(Ct));
        Assert.Empty(await store.ListSegmentsAsync(Ct));
        Assert.False(Directory.Exists(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder)));
    }

    [Fact]
    public async Task Search_spans_segments_and_hot_newest_first()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var events = Enumerable.Range(0, 9).Select(i => Event(T0.AddMinutes(i))).ToList();

        await store.AppendAsync(events[0..3], Ct);
        await store.SealAsync(Ct);
        await store.AppendAsync(events[6..9], Ct); // late arrival order: newest batch before middle one
        await store.SealAsync(Ct);
        await store.AppendAsync(events[3..6], Ct);

        Assert.Equal(2, (await store.ListSegmentsAsync(Ct)).Count);
        Assert.Equal(events.Select(e => e.Id).Reverse(), (await SearchAll(store)).Select(e => e.Id));
        Assert.Equal(
            [events[8].Id, events[7].Id, events[6].Id, events[5].Id],
            (await store.SearchAsync(new EventSearch { Limit = 4 }, Ct)).Select(e => e.Id));
    }

    [Fact]
    public async Task Time_range_prunes_segments_through_the_catalog()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var early = Enumerable.Range(0, 3).Select(i => Event(T0.AddMinutes(i))).ToList();
        var late = Enumerable.Range(0, 3).Select(i => Event(T0.AddHours(1).AddMinutes(i))).ToList();
        var hot = Event(T0.AddHours(2));

        await store.AppendAsync(early, Ct);
        var earlySegment = (await store.SealAsync(Ct))!;
        await store.AppendAsync(late, Ct);
        var lateSegment = (await store.SealAsync(Ct))!;
        await store.AppendAsync([hot], Ct);

        // Reading a segment whose file is gone fails, so a successful query proves it was pruned.
        File.Delete(Path.Combine(_dataPath, lateSegment.Path));
        var fromEarly = await store.SearchAsync(new EventSearch { From = T0.AddMinutes(1), To = T0.AddMinutes(30) }, Ct);
        Assert.Equal([early[2].Id, early[1].Id], fromEarly.Select(e => e.Id));

        File.Delete(Path.Combine(_dataPath, earlySegment.Path));
        var fromHot = await store.SearchAsync(new EventSearch { From = T0.AddHours(1).AddMinutes(30) }, Ct);
        Assert.Equal([hot.Id], fromHot.Select(e => e.Id));
    }

    [Fact]
    public async Task Sealed_and_hot_events_survive_a_restart()
    {
        var events = Enumerable.Range(0, 4).Select(i => Event(T0.AddSeconds(i))).ToList();
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(events[0..2], Ct);
            await store.SealAsync(Ct);
            await store.AppendAsync(events[2..4], Ct);
        }

        using var reopened = DuckDbEventStore.Open(_dataPath);

        Assert.Equal(2, reopened.HotRowCount);
        Assert.Single(await reopened.ListSegmentsAsync(Ct));
        Assert.Equal(events.AsEnumerable().Reverse(), await SearchAll(reopened), EventComparer.Instance);
    }

    [Fact]
    public async Task A_process_killed_before_its_first_checkpoint_reopens_from_the_wal()
    {
        var events = Enumerable.Range(0, 3).Select(i => Event(T0.AddSeconds(i))).ToList();
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(events, Ct);

            // Same connection string, same DuckDB instance: closing now leaves the schema and events only in the WAL,
            // which is what a SIGKILL (`docker rm -f`) leaves behind.
            var path = Path.Combine(_dataPath, DuckDbEventStore.FileName);
            await using var duck = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = path }.ConnectionString);
            await duck.OpenAsync(Ct);
            await using var pragma = duck.CreateCommand();
            pragma.CommandText = "PRAGMA disable_checkpoint_on_shutdown";
            await pragma.ExecuteNonQueryAsync(Ct);
        }
        Assert.True(new FileInfo(Path.Combine(_dataPath, DuckDbEventStore.FileName + ".wal")).Length > 0);

        using var reopened = DuckDbEventStore.Open(_dataPath);

        Assert.Equal(3, reopened.HotRowCount);
        Assert.Equal(events.AsEnumerable().Reverse(), await SearchAll(reopened), EventComparer.Instance);
    }

    [Fact]
    public async Task Files_from_a_seal_killed_before_commit_are_discarded_on_open_without_losing_or_duplicating_events()
    {
        var events = Enumerable.Range(0, 5).Select(i => Event(T0.AddSeconds(i), $"svc-{i % 2}")).ToList();

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(events, Ct);
        }

        // While closed, add what a seal killed before its catalog commit leaves behind: a renamed
        // segment holding exactly the events still in hot, its bloom sidecar, and a temp file from a killed COPY.
        var elsewhere = Directory.CreateTempSubdirectory("telltail-segments-src-").FullName;
        try
        {
            using var source = DuckDbEventStore.Open(elsewhere);
            await source.AppendAsync(events, Ct);
            var sealedSegment = (await source.SealAsync(Ct))!;
            var segment = sealedSegment.Path;
            var orphan = Path.Combine(_dataPath, segment);
            Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
            File.Copy(Path.Combine(elsewhere, segment), orphan);
            File.Copy(Path.Combine(elsewhere, sealedSegment.Bloom!), Path.Combine(_dataPath, sealedSegment.Bloom!));
            File.Copy(orphan, Path.Combine(Path.GetDirectoryName(orphan)!, $"seg-{Guid.CreateVersion7()}.parquet.tmp"));
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }

        using var reopened = DuckDbEventStore.Open(_dataPath);

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder), "*", SearchOption.AllDirectories));
        Assert.Equal(events.AsEnumerable().Reverse(), await SearchAll(reopened), EventComparer.Instance);

        await reopened.SealAsync(Ct);
        Assert.Equal(events.AsEnumerable().Reverse(), await SearchAll(reopened), EventComparer.Instance);
    }

    [Fact]
    public async Task Seal_racing_concurrent_appends_neither_loses_nor_duplicates_events()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        using var done = new CancellationTokenSource();

        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            var ids = new List<Guid>();
            for (var i = 0; i < 40; i++)
            {
                var batch = Enumerable.Range(0, 25).Select(j => Event(T0.AddMilliseconds((w * 1000) + (i * 25) + j))).ToList();
                await store.AppendAsync(batch, Ct);
                ids.AddRange(batch.Select(e => e.Id));
            }

            return ids;
        }, Ct)).ToList();

        var sealer = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                await store.SealAsync(Ct);
            }
        }, Ct);

        var written = (await Task.WhenAll(writers)).SelectMany(ids => ids).ToHashSet();
        await done.CancelAsync();
        await sealer;
        await store.SealAsync(Ct);

        var segments = await store.ListSegmentsAsync(Ct);
        Assert.True(segments.Count > 1, $"expected several seals, got {segments.Count}");
        Assert.Equal(written.Count, segments.Sum(s => s.Rows));
        Assert.Equal(0, store.HotRowCount);

        var stored = new List<Guid>();
        for (DateTimeOffset from = T0; from < T0.AddSeconds(5); from = from.AddSeconds(0.5))
        {
            var page = await store.SearchAsync(new EventSearch { From = from, To = from.AddSeconds(0.5), Limit = EventSearch.MaxLimit }, Ct);
            stored.AddRange(page.Select(e => e.Id));
        }

        Assert.Equal(written.Count, stored.Count);
        Assert.True(written.SetEquals(stored));
    }

    private static async Task<IReadOnlyList<LogEvent>> SearchAll(DuckDbEventStore store) =>
        await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct);

    private static async Task<List<string>> Strings(DuckDBConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    private static LogEvent Event(DateTimeOffset timestamp, string? service = "svc", string level = LogLevels.Information) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = T0,
        Level = level,
        MessageTemplate = "Hello {Name}",
        Message = $"Hello {timestamp:O}",
        TemplateHash = 42,
        Service = service,
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        Attributes = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["Name"] = System.Text.Json.JsonSerializer.SerializeToElement(new { nested = 1 }),
        },
        Resource = new Dictionary<string, string> { ["host.name"] = "web-1" },
        ApiKeyId = 7,
    };

    private sealed class EventComparer : IEqualityComparer<LogEvent>
    {
        public static readonly EventComparer Instance = new();

        public bool Equals(LogEvent? x, LogEvent? y) =>
            x is not null && y is not null && Key(x) == Key(y);

        public int GetHashCode(LogEvent obj) => Key(obj).GetHashCode(StringComparison.Ordinal);

        private static string Key(LogEvent e) => string.Join('|',
            e.Id, e.Timestamp.UtcTicks, e.IngestedAt.UtcTicks, e.Level, e.MessageTemplate, e.Message, e.TemplateHash,
            e.Exception, e.Service, e.Environment, e.TraceId, e.SpanId,
            System.Text.Json.JsonSerializer.Serialize(e.Attributes),
            string.Join(',', e.Resource.Select(kv => $"{kv.Key}={kv.Value}")), e.ApiKeyId);
    }

    private sealed class SegmentComparer : IEqualityComparer<SegmentInfo>
    {
        public static readonly SegmentComparer Instance = new();

        public bool Equals(SegmentInfo? x, SegmentInfo? y) =>
            x is not null && y is not null && x with { Services = [], Levels = [], Shredded = [] } == y with { Services = [], Levels = [], Shredded = [] }
            && x.Services.SequenceEqual(y.Services) && x.Levels.SequenceEqual(y.Levels) && x.Shredded.SequenceEqual(y.Shredded);

        public int GetHashCode(SegmentInfo obj) => obj.Id.GetHashCode();
    }
}

/// <summary>The background sealer, end to end through the HTTP API.</summary>
public sealed class SegmentSealerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-sealer-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Row_count_trigger_seals_and_events_stay_queryable_across_a_restart()
    {
        var settings = new Dictionary<string, string> { ["Storage:Seal:MaxRows"] = "5" };
        var batch = Enumerable.Range(0, 5).Select(i => new { message = $"row {i}", timestamp = $"2026-12-03T10:00:0{i}Z" }).ToArray();

        await using (var server = TellTailFactory.WithDataPath(_dataPath, settings))
        {
            var client = server.CreateAuthenticatedClient();
            (await client.PostAsJsonAsync("/api/ingest/json", batch, Ct)).EnsureSuccessStatusCode();

            await WaitForSegment(server);
            Assert.Equal(["row 4", "row 3", "row 2", "row 1", "row 0"], await Messages(client));
        }

        await using var restarted = TellTailFactory.WithDataPath(_dataPath, settings);
        Assert.Equal(5, Assert.Single(await Store(restarted).ListSegmentsAsync(Ct)).Rows);
        Assert.Equal(["row 4", "row 3", "row 2", "row 1", "row 0"], await Messages(restarted.CreateAuthenticatedClient()));
        Assert.Equal(["row 1"], await Messages(restarted.CreateAuthenticatedClient(), "&from=2026-12-03T10:00:01Z&to=2026-12-03T10:00:02Z"));
    }

    [Fact]
    public async Task Time_trigger_seals_hot_events()
    {
        var settings = new Dictionary<string, string> { ["Storage:Seal:Interval"] = "00:00:00.200" };
        await using var server = TellTailFactory.WithDataPath(_dataPath, settings);
        var client = server.CreateAuthenticatedClient();

        (await client.PostAsJsonAsync("/api/ingest/json", new[] { new { message = "aged out" } }, Ct)).EnsureSuccessStatusCode();

        await WaitForSegment(server);
        Assert.Equal(["aged out"], await Messages(client));
    }

    [Fact]
    public async Task Time_trigger_counts_from_ingest_so_events_overdue_before_a_restart_are_sealed_right_away()
    {
        var ingestedAt = DateTimeOffset.UtcNow.AddHours(-1);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(
            [
                new LogEvent
                {
                    Id = Guid.CreateVersion7(ingestedAt),
                    Timestamp = ingestedAt,
                    IngestedAt = ingestedAt,
                    Level = LogLevels.Information,
                    MessageTemplate = "overdue",
                    Message = "overdue",
                    TemplateHash = 1,
                },
            ], Ct);
        }

        var settings = new Dictionary<string, string> { ["Storage:Seal:Interval"] = "00:10:00" };
        await using var server = TellTailFactory.WithDataPath(_dataPath, settings);

        await WaitForSegment(server);
        Assert.Equal(["overdue"], await Messages(server.CreateAuthenticatedClient()));
    }

    // A seal sorts the whole hot table: a 27 KB gzip pprof can store 512 rows of 128 KiB stacks, so a seal of 16,384 of
    // them (under 1 MB sent) took 6.7 GB, far below the row trigger. Profiles also seal once their stacks' sizes sum to
    // Storage:Seal:MaxProfileStackBytes; the sum survives a restart.
    [Fact]
    public async Task Profiles_seal_once_their_stacks_sizes_pass_the_limit()
    {
        var now = DateTimeOffset.UtcNow;
        var samples = new[] { "main;parse", "main;render;html", "main;gc" }.Select(stack => new Core.Profiles.ProfileSample
        {
            Timestamp = now,
            EndTime = now,
            Service = "checkout",
            Type = "cpu",
            Unit = "nanoseconds",
            Stack = stack.Split(';'),
            Value = 1,
            ProfileId = "p",
            IngestedAt = now,
        }).ToArray();
        var size = samples.Sum(s => (long)s.StackSize);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await store.AppendAsync(samples, Ct);
            Assert.Equal(size, store.ProfileHotStackBytes);
        }

        var settings = new Dictionary<string, string> { ["Storage:Seal:Interval"] = "00:10:00", ["Storage:Seal:MaxProfileStackBytes"] = $"{size}" };
        await using var server = TellTailFactory.WithDataPath(_dataPath, settings);
        var sealedStore = Store(server);

        for (var i = 0; i < 100 && (await sealedStore.ListProfileSegmentsAsync(Ct)).Count == 0; i++)
        {
            await Task.Delay(100, Ct);
        }

        Assert.Equal(3, Assert.Single(await sealedStore.ListProfileSegmentsAsync(Ct)).Rows);
        Assert.Equal((0L, 0L), (sealedStore.ProfileHotRowCount, sealedStore.ProfileHotStackBytes));
    }

    // #356: the sealer seals old rollup days a Storage:Seal:Interval after start, at once again while a pass leaves more
    // (more days than a pass takes), and merges them; it stops cleanly.
    [Fact]
    public async Task Old_rollup_days_are_sealed_a_pass_after_another_until_none_are_left()
    {
        await using var server = TellTailFactory.WithDataPath(_dataPath, new Dictionary<string, string> { ["Storage:Seal:Interval"] = "00:00:01" });
        var store = Store(server);
        var shape = TellTail.Query.Rollups.RollupShape.Parse("select count(*) group by @Service", TimeSpan.FromHours(1));
        var key = Guid.NewGuid();
        var start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var days = DuckDbEventStore.RollupFilesPerPass + 6;
        await store.StartRollupAsync(key, shape.Signature, start, cancellationToken: Ct);
        var states = string.Join(", ", Enumerable.Repeat("1.0", shape.States.Count));
        await store.RunSqlForBenchmarksAsync(
            $"INSERT INTO rollup_rows SELECT '{key:D}'::UUID, '2025-01-01 00:00:00+00'::TIMESTAMPTZ + to_hours(h), ['api'], []::DOUBLE[], [{states}] FROM range({days * 24}) t(h)", Ct);
        await store.RunSqlForBenchmarksAsync($"UPDATE rollup_state SET watermark = '2025-06-01 00:00:00+00'::TIMESTAMPTZ WHERE key = '{key:D}'::UUID", Ct);

        // January, February and the days of March: a file each once merged.
        IReadOnlyList<RollupSegment> files = [];
        for (var i = 0; i < 300 && !(files.Count == 3 && files.Sum(f => f.Rows) == days * 24L); i++)
        {
            await Task.Delay(100, Ct);
            files = await store.ListRollupSegmentsAsync(key, Ct);
        }

        Assert.Equal(days * 24L, files.Sum(f => f.Rows));
        Assert.Equal([1, 2, 3], files.Select(f => f.From.UtcDateTime.Month));
    }

    // #312: a seal whose profile segment is written in row groups cut below the default for deep stacks says so, with the
    // rows, the row group size and the bytes; others log as before.
    [Fact]
    public async Task A_profile_seal_cut_into_smaller_row_groups_is_logged_as_such()
    {
        var logs = new ListLoggerProvider();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string> { ["Storage:Seal:Interval"] = "00:10:00", ["Storage:Seal:MaxRows"] = "5000" },
            services => services.AddSingleton<ILoggerProvider>(logs));
        var store = Store(server);

        // 5,000 rows of the same two-frame stack: the background sealer seals them (Storage:Seal:MaxRows); the newest segment.
        async Task<SegmentInfo> SealAsync(string frame, int segments)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var batch in Enumerable.Range(0, 5_000).Chunk(1_000))
            {
                await store.AppendAsync([.. batch.Select(_ => new Core.Profiles.ProfileSample
                {
                    Timestamp = now,
                    EndTime = now,
                    Service = "checkout",
                    Type = "cpu",
                    Unit = "nanoseconds",
                    Stack = ["main", frame],
                    Value = 1,
                    ProfileId = frame,
                    IngestedAt = now,
                })], Ct);
            }

            for (var i = 0; i < 100 && (await store.ListProfileSegmentsAsync(Ct)).Count < segments; i++)
            {
                await Task.Delay(100, Ct);
            }

            var sealedSegments = await store.ListProfileSegmentsAsync(Ct);
            Assert.Equal(segments, sealedSegments.Count);
            return sealedSegments[0];
        }

        // The sealer logs after the catalog commits: wait for the line too.
        async Task<(LogLevel Level, string Text)[]> SealedAsync(int lines)
        {
            for (var i = 0; i < 100 && Sealed().Length < lines; i++)
            {
                await Task.Delay(100, Ct);
            }

            return Sealed();
        }

        (LogLevel Level, string Text)[] Sealed() =>
            [.. logs.Messages.Where(m => m.Text.StartsWith("Sealed ", StringComparison.Ordinal) && m.Text.Contains(" profiles ", StringComparison.Ordinal))];

        store.RowGroupIdBytes = 1_000; // 1,968 frames of 2-bit indices: groups of 2,048 two-frame stacks
        var cut = await SealAsync("deep", 1);
        Assert.Equal(2_048, cut.RowGroupRows);
        var lines = await SealedAsync(1);
        Assert.Equal([(LogLevel.Information, $"Sealed 5000 profiles into {cut.Path} ({cut.Bytes} bytes) in row groups of 2048 rows, cut below the default for deep stacks")], lines);

        store.RowGroupIdBytes = DuckDbEventStore.MaxRowGroupIdBytes;
        var whole = await SealAsync("shallow", 2);
        Assert.Null(whole.RowGroupRows);
        Assert.Equal((LogLevel.Information, $"Sealed 5000 profiles into {whole.Path} ({whole.Bytes} bytes)"), (await SealedAsync(2))[^1]);
    }

    private static DuckDbEventStore Store(TellTailFactory server) => server.Services.GetRequiredService<DuckDbEventStore>();

    private static async Task WaitForSegment(TellTailFactory server)
    {
        var store = Store(server);
        for (var i = 0; i < 100; i++)
        {
            if ((await store.ListSegmentsAsync(Ct)).Count > 0 && store.HotRowCount == 0)
            {
                return;
            }

            await Task.Delay(100, Ct);
        }

        Assert.Fail("no segment was sealed within 10s");
    }

    private static async Task<List<string>> Messages(HttpClient client, string query = "") =>
        (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100{query}", Ct))!.Events.Select(e => e.Message).ToList();
}
