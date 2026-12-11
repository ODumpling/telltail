using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Migration.Events;
using TellTail.Server;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>migrate events --to clickhouse</c>: interruption and resume, idempotency, dual-write, verification and cutover.
/// That queries return the same after a migration is <see cref="MigratedConformanceTests"/>.
/// </summary>
public sealed class EventMigrationTests(ClickHouseBackend clickHouse) : IClassFixture<ClickHouseBackend>, IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-30T10:00:00Z", CultureInfo.InvariantCulture);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-migrate-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Resumes_after_interruptions_without_duplicates_then_cuts_over()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        var password = new ClickHouseClientSettings(connection).Password;
        using var ch = clickHouse.Client(database);

        IReadOnlyList<LogEvent> embedded;
        IReadOnlyList<Span> trace;
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            var spans = server.Services.GetRequiredService<ISpanStore>();

            // Three event segments over two days (one with attributes ClickHouse's JSON functions can't parse as
            // sent), two span segments (one span stored twice by a client retry, one sent twice in one request), then
            // rows left hot.
            for (var i = 0; i < 3; i++)
            {
                var at = T0.AddDays(i / 2).AddMinutes(i);
                await PostAsync(server, $$"""[{ "timestamp": "{{at:O}}", "message": "batch {{i}}" }, { "timestamp": "{{at:O}}", "message": "big {{i}}", "big": 123456789012345678901234567890 }]""");
                await store.SealAsync(Ct);
            }

            await spans.AppendAsync([Span("s1", T0), Span("s2", T0.AddSeconds(1))], Ct);
            await store.SealSpansAsync(Ct);
            await spans.AppendAsync([Span("s2", T0.AddSeconds(1), retry: true), Span("s3", T0.AddDays(1)), Span("s4", T0), Span("s4", T0)], Ct);
            await store.SealSpansAsync(Ct);
            await PostAsync(server, """[{ "message": "hot before the migration" }]""");

            // Interrupted after the first segment.
            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
            {
                using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
                Assert.Equal(5, migration.State.Snapshot.Count);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migration.BackfillAsync(new CancelOnReport(cancel), cancel.Token));
            }

            var status = EventMigrationStatus.Read(_dataPath)!;
            Assert.Equal((EventMigrationPhase.Backfilling, 5, 1), (status.Phase, status.SnapshotSegments, status.SegmentsCopied));

            // A crash mid-segment: some of the next segment's rows already in ClickHouse.
            var second = (await store.ListSegmentsAsync(Ct)).OrderBy(s => s.MinTimestamp).ElementAt(1);
            var secondRows = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(
                new EventSearch { From = second.MinTimestamp, To = second.MaxTimestamp.AddTicks(10), Limit = 10 }, Ct);
            using (var target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connection }, Ct))
            {
                await target.AppendAsync([secondRows[0]], Ct);
            }

            await ch.ExecuteNonQueryAsync("CREATE TABLE migration_events_leftover AS events", null, null, Ct); // not ours

            // While the migration is in progress the server writes to both stores.
            await PostAsync(server, """[{ "message": "dual-written" }]""");
            Assert.Equal(1L, await Count(ch, "SELECT count() FROM events WHERE message = 'dual-written'"));

            // Resumed while the server runs: the connection string comes from the migration's state, never printed.
            var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse");
            Assert.True(code == 0, output);
            Assert.Contains("[4/4]", output);
            Assert.Contains("--cutover", output);
            Assert.DoesNotContain(password, output);

            embedded = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Limit = 100 }, Ct);
            trace = await server.Services.GetRequiredService<ITraceQuery>().GetTraceAsync(TraceId, cancellationToken: Ct);
        }

        // Server stopped: the cutover seals and copies the rest, verifies, switches.
        var (cutCode, cutOutput) = await RunAsync("migrate", "events", "--to", "clickhouse", "--connection", connection, "--cutover");
        Assert.True(cutCode == 0, cutOutput);
        Assert.Contains("Verified and switched", cutOutput);
        Assert.DoesNotContain(password, cutOutput);
        Assert.DoesNotContain("MISSING", cutOutput);
        Assert.Equal(EventMigrationPhase.CutOver, EventMigrationState.Read(_dataPath)!.Phase);

        Assert.Equal(new long[] { embedded.Count, embedded.Count }, await Counts(ch, "SELECT count(), uniqExact(id) FROM events"));
        Assert.Equal(new long[] { 6, 5 }, await Counts(ch, "SELECT count(), uniqExact(trace_id, span_id, ingested_at) FROM spans"));
        // Staging tables are gone; a table that only looks like one isn't touched.
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name LIKE 'migration%' AND name != 'migration_events_leftover'"));
        Assert.Equal(1L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name = 'migration_events_leftover'"));

        // Done: a rerun refuses; the embedded files are still there.
        var (again, againOutput) = await RunAsync("migrate", "events", "--to", "clickhouse");
        Assert.Equal(1, again);
        Assert.Contains("already migrated", againOutput);
        Assert.True(File.Exists(Path.Combine(_dataPath, DuckDbEventStore.FileName)));
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder), "*.parquet", SearchOption.AllDirectories));

        // With no provider configured the server starts on the migrated database (not another configured one) and
        // returns what the embedded store did.
        var elsewhere = new Dictionary<string, string> { ["Storage:ClickHouse:ConnectionString"] = clickHouse.ConnectionString("elsewhere") };
        await using (var server = TellTailFactory.WithDataPath(_dataPath, elsewhere))
        {
            Assert.IsType<ClickHouseEventStore>(server.Services.GetRequiredService<IEventStore>());
            var migrated = await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Limit = 100 }, Ct);
            Assert.Equal(embedded.Select(Describe), migrated.Select(Describe));
            var big = TellTail.Query.TqlParser.Parse("big > 1");
            Assert.Equal(3, (await server.Services.GetRequiredService<IEventQuery>().SearchAsync(new EventSearch { Filter = big }, Ct)).Count);
            var migratedTrace = await server.Services.GetRequiredService<ITraceQuery>().GetTraceAsync(TraceId, cancellationToken: Ct);
            Assert.Equal(trace.Select(s => s.SpanId), migratedTrace.Select(s => s.SpanId));
        }
    }

    [Fact]
    public async Task Cutover_refuses_when_counts_differ()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0:O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);
        await migration.BackfillAsync(cancellationToken: Ct);
        await ch.ExecuteNonQueryAsync("ALTER TABLE events DELETE WHERE message = 'a' SETTINGS mutations_sync = 1", null, null, Ct);

        using var store = DuckDbEventStore.Open(_dataPath);
        var failed = await Assert.ThrowsAsync<VerificationFailedException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
        var day = Assert.Single(failed.Days);
        Assert.Equal(("events", 2L, 1L), (day.Signal, day.Embedded, day.ClickHouse));
        Assert.Equal(EventMigrationPhase.Backfilling, EventMigrationState.Read(_dataPath)!.Phase);
    }

    [Fact]
    public async Task Compaction_and_rule_rewrites_pause_while_segments_are_copied_so_the_cutover_verifies()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            var client = server.CreateAuthenticatedClient();
            for (var i = 0; i < 3; i++)
            {
                var at = T0.AddMinutes(i);
                await PostAsync(server, $$"""[{ "timestamp": "{{at:O}}", "message": "info {{i}}" }, { "timestamp": "{{at:O}}", "level": "Debug", "message": "debug {{i}}" }]""");
                await store.SealAsync(Ct);
            }

            var segments = (await store.ListSegmentsAsync(Ct)).Select(s => s.Id).Order().ToList();
            (await client.PutAsJsonAsync("/api/retention", new { eventRules = new[] { new { filter = "@Level = 'Debug'", days = 1 } } }, Ct)).EnsureSuccessStatusCode();

            using var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct);

            // Copying: neither compaction nor the Debug rule may replace a snapshotted segment.
            Assert.True((await server.Services.GetRequiredService<SegmentCompactor>().RunAsync(Ct)).Paused);
            var run = (await (await client.PostAsync("/api/retention/run", null, Ct)).Content.ReadFromJsonAsync<RetentionRun>(Ct))!;
            Assert.Equal((0, 0), (run.SegmentsDeleted, run.SegmentsRewritten));
            Assert.Equal(segments, (await store.ListSegmentsAsync(Ct)).Select(s => s.Id).Order());

            await migration.BackfillAsync(cancellationToken: Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var days = await migration.CutOverAsync(store, cancellationToken: Ct);
            Assert.All(days, d => Assert.Equal(d.Embedded, d.ClickHouse));
        }

        // Cut over: the embedded data is no longer migrated, so rewrites may run again.
        using var after = EventStorage.OpenEmbedded(_dataPath);
        Assert.True(after.RewritesAllowed());
    }

    [Fact]
    public async Task A_rewrite_committing_just_after_the_command_lists_the_segments_still_cuts_over_and_the_server_blocks_cutover()
    {
        // No lock spans the server and the command: a compaction that checked before the command wrote its state can
        // commit after the command listed (snapshotted) the segments. The copy skips what it replaced; the cutover
        // copies the merged segment.
        var connection = clickHouse.ConnectionString("m" + Guid.NewGuid().ToString("N"));
        using var ch = clickHouse.Client(new ClickHouseClientSettings(connection).Database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            for (var i = 0; i < 3; i++)
            {
                var at = T0.AddMinutes(i);
                await PostAsync(server, $$"""[{ "timestamp": "{{at:O}}", "message": "a {{i}}" }, { "timestamp": "{{at:O}}", "message": "b {{i}}" }]""");
                await store.SealAsync(Ct);
            }

            var rewritesAllowed = store.RewritesAllowed;
            store.RewritesAllowed = () => true; // as checked before the state file existed
            using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
            {
                Assert.Equal(3, migration.State.Snapshot.Count);
                var compaction = await server.Services.GetRequiredService<SegmentCompactor>().RunAsync(Ct);
                Assert.Equal((3, 1), (compaction.SegmentsMerged, compaction.SegmentsWritten));
                store.RewritesAllowed = rewritesAllowed;

                Assert.Equal(0, await migration.BackfillAsync(cancellationToken: Ct));
                Assert.DoesNotContain(Assert.Single(await store.ListSegmentsAsync(Ct)).Path, migration.State.Snapshot);
            }

            // A server holds the data folder: the command's cutover is refused, not run alongside it.
            var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--cutover");
            Assert.Equal(1, code);
            Assert.Contains("stop the server before --cutover", output);
        }

        var (cutCode, cutOutput) = await RunAsync("migrate", "events", "--to", "clickhouse", "--cutover");
        Assert.True(cutCode == 0, cutOutput);
        Assert.DoesNotContain("MISSING", cutOutput);
        Assert.Equal(new long[] { 6, 6 }, await Counts(ch, "SELECT count(), uniqExact(id) FROM events"));
    }

    [Fact]
    public async Task A_copy_cut_off_mid_segment_is_stopped_in_ClickHouse_before_the_segment_is_redone()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0:O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        // The first attempt's inserts (tagged by their log comment) take 3 s per block before writing it.
        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connection }, Ct);
        await ch.ExecuteNonQueryAsync(
            "ALTER TABLE events ADD COLUMN slow UInt8 DEFAULT if(getSetting('log_comment') = 'first attempt', sleepEachRow(1.5), 0)", null, null, Ct);

        // Shutdown (or a client timeout) cuts the copy off while it moves the staged rows; ClickHouse goes on with it.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        using (var first = await ClickHouseMigration.OpenAsync(_dataPath, connection + ";set_log_comment=first attempt", Ct))
        {
            var copy = first.BackfillAsync(cancellationToken: cancel.Token);
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE startsWith(query, 'INSERT INTO events') AND Settings['log_comment'] = 'first attempt'", 1);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
        }

        // Resumed at once (the restart): the redo stops that insert first, else both would store the rows.
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(1, await migration.BackfillAsync(cancellationToken: Ct));
            await WaitUntilAsync(ch, "SELECT count() FROM system.processes WHERE Settings['log_comment'] = 'first attempt'", 0);
            Assert.Equal((2L, 2L), await Counts(ch, "SELECT count(), uniqExact(id) FROM events") is [var rows, var ids] ? (rows, ids) : default);

            using var store = DuckDbEventStore.Open(_dataPath);
            var day = Assert.Single(await migration.CutOverAsync(store, cancellationToken: Ct));
            Assert.Equal((2L, 2L, 0L), (day.Embedded, day.ClickHouse, day.Duplicates));
        }
    }

    [Fact]
    public async Task Checkpoints_from_before_per_day_counts_get_them_before_the_cutover_holds_ingest()
    {
        var connection = clickHouse.ConnectionString("m" + Guid.NewGuid().ToString("N"));
        await using (var server = TellTailFactory.WithDataPath(_dataPath))
        {
            await PostAsync(server, $$"""[{ "timestamp": "{{T0:O}}", "message": "a" }, { "timestamp": "{{T0.AddDays(1):O}}", "message": "b" }]""");
            await server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(Ct);
        }

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            await migration.BackfillAsync(cancellationToken: Ct);
        }

        var old = EventMigrationState.Read(_dataPath)!;
        (old with { Copied = old.Copied.ToDictionary(c => c.Key, c => c.Value with { Days = null }) }).Write(_dataPath);

        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var baseline = await migration.PrepareCutOverAsync([.. old.Copied.Keys], cancellationToken: Ct);
            var days = Assert.Single(EventMigrationState.Read(_dataPath)!.Copied.Values).Days!;
            Assert.Equal([(DateOnly.FromDateTime(T0.UtcDateTime), 1L), (DateOnly.FromDateTime(T0.UtcDateTime).AddDays(1), 1L)], days.Select(d => (d.Day, d.Rows)));
            Assert.All(await migration.CutOverAsync(store, cancellationToken: Ct, baseline: baseline), d => Assert.Equal((1L, 1L), (d.Embedded, d.ClickHouse)));
        }
    }

    // #280: profile segments of both formats (stacks of names, and frame ids with a frames file beside them) reach ClickHouse
    // as names, a stack that repeats a frame and an empty one included. A frames file is deleted only after its segment file
    // (SegmentFileReaper), so one gone beside its segment file is lost (r3): its names are looked up in the other frames
    // files (ids are hashes of names), and a segment they all name copies whole. One with a name found nowhere fails a
    // backfill and a cutover, naming the file and the way out, rather than skip the segment and never finish; the command
    // line's --unknown-frames placeholder copies it with that frame as <unknown frame …>. A segment whose segment file is
    // gone too counts as deleted by retention.
    [Fact]
    public async Task Profile_segments_of_both_formats_migrate_as_names()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        SegmentInfo resolved, retired, deleted;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
            await store.AppendAsync([Profile(1, ["main", "f", "f", "leaf"]), Profile(2, [])], Ct);
            await store.SealProfilesAsync(Ct);
            store.WriteFormat = SegmentInfo.CurrentFormat;
            await store.AppendAsync([Profile(4, ["main", "é\U0001F600", "é\U0001F600"]), Profile(8, [])], Ct);
            await store.SealProfilesAsync(Ct);
            await store.AppendAsync([Profile(32, ["main", "é\U0001F600"])], Ct);
            resolved = (await store.SealProfilesAsync(Ct))!;
            await store.AppendAsync([Profile(16, ["main", "retired"])], Ct);
            retired = (await store.SealProfilesAsync(Ct))!;
            await store.AppendAsync([Profile(64, ["main", "gone"])], Ct);
            deleted = (await store.SealProfilesAsync(Ct))!;
        }

        File.Delete(Path.Combine(_dataPath, resolved.Frames!));
        var frames = Path.Combine(_dataPath, retired.Frames!);
        File.Delete(frames);
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection, Ct))
        {
            Assert.Equal(5, migration.State.Snapshot.Count);
            // Retention deleted this one since the migration started: skipped as deleted.
            File.Delete(Path.Combine(_dataPath, deleted.Path));
            File.Delete(Path.Combine(_dataPath, deleted.Frames!));

            var error = await Assert.ThrowsAsync<LostFrameNamesException>(() => migration.BackfillAsync(cancellationToken: Ct));
            Assert.Equal(frames, error.FramesFile);
            Assert.Contains($"has 1 frame id with no name (one: {ProfileSample.FrameId("retired"):x16}): its frames file {frames} is missing", error.Message);
            Assert.Contains("This run didn't search the hot table", error.Message);
            Assert.Contains($"Restore {frames} from a backup of the data folder", error.Message);
            Assert.Contains("--unknown-frames placeholder", error.Message);
            Assert.False(migration.State.Copied.ContainsKey(retired.Path));

            using (var store = DuckDbEventStore.Open(_dataPath))
            {
                error = await Assert.ThrowsAsync<LostFrameNamesException>(() => migration.CutOverAsync(store, cancellationToken: Ct));
                Assert.Equal(frames, error.FramesFile);
            }
        }

        // The command line: the same error without the option; with it, the segment is copied with a placeholder.
        var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse");
        Assert.Equal(1, code);
        Assert.Contains("--unknown-frames placeholder", output);
        (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--unknown-frames", "placeholder");
        Assert.True(code == 0, output);
        Assert.Contains($"{retired.Path}: 1 rows (0 already there), 1 lost frame names copied as <unknown frame …>", output);
        var copied = EventMigrationState.Read(_dataPath)!.Copied;
        Assert.Equal(4, copied.Count);
        Assert.False(copied.ContainsKey(deleted.Path));

        using var reader = await ch.ExecuteReaderAsync("SELECT arrayStringConcat(stack, ';'), value FROM profile_samples ORDER BY value", null, null, Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add($"{reader.GetString(0)} {Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)}");
        }

        Assert.Equal(
            ["main;f;f;leaf 1", " 2", "main;é\U0001F600;é\U0001F600 4", " 8", $"main;<unknown frame {ProfileSample.FrameId("retired"):x16}> 16", "main;é\U0001F600 32"],
            rows);
    }

    /// <summary>
    /// Attributes the copy rewrites as ingest writes them (<see cref="ClickHouseMigration.AttributesToFix"/>, #327): two
    /// versions of a span sent in one batch (one key) keep their own values; a segment of integers beyond 64 bits whose
    /// rewrites come to megabytes, more than a request field takes, is copied whole; and one of 64-bit ids of 19 and 20
    /// digits (negative Int64, UInt64) and the largest double as ingest writes it is copied as it is, none of it
    /// rewritten. With parts and inserts made small, the segments to rewrite move in several parts of their keys (the two
    /// versions of a span in one), each of several inserts.
    /// </summary>
    [Fact]
    public async Task Attributes_to_rewrite_keep_their_own_values_however_many_there_are()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        using var ch = clickHouse.Client(database);
        const int events = 3000;
        const int spans = 300;
        const ulong id = 12_345_678_901_234_567_890;
        const long negative = -1_000_000_000_000_000_000;
        var twoTo64 = System.Numerics.BigInteger.Pow(2, 64);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            // Two versions of each span in one batch (one key), 2^64 + i and 2^65 + i, with text of their own.
            await store.AppendAsync(
            [
                .. Enumerable.Range(0, spans).SelectMany(i => new[] { twoTo64 + i, (2 * twoTo64) + i }.Select(big => Span($"s{i}", T0) with
                {
                    Attributes = new Dictionary<string, JsonElement>
                    {
                        ["big"] = JsonDocument.Parse(big.ToString(CultureInfo.InvariantCulture)).RootElement,
                        ["text"] = JsonSerializer.SerializeToElement(new string('y', 1000)),
                    },
                })),
            ], Ct);
            await store.SealSpansAsync(Ct);

            // Integers beyond 64 bits, each event with text of its own.
            await store.AppendAsync(Events(0, i => new()
            {
                ["big"] = JsonDocument.Parse((System.Numerics.BigInteger.Pow(2, 64) + i).ToString(CultureInfo.InvariantCulture)).RootElement,
                ["text"] = JsonSerializer.SerializeToElement(new string('x', 400) + i.ToString(CultureInfo.InvariantCulture)),
            }), Ct);
            await store.SealAsync(Ct);

            // 64-bit ids of 19 and 20 digits, and the largest double as ingest writes it: as they are.
            await store.AppendAsync(Events(1, i => new()
            {
                ["neg"] = JsonDocument.Parse((negative - i).ToString(CultureInfo.InvariantCulture)).RootElement,
                ["id"] = JsonDocument.Parse((id + (ulong)i).ToString(CultureInfo.InvariantCulture)).RootElement,
                ["max"] = JsonDocument.Parse(i % 2 == 0 ? "1.7976931348623157E+308" : "-1.7976931348623157E+308").RootElement,
            }), Ct);
            await store.SealAsync(Ct);
        }

        // About 600 KB of span attributes to fix, and 1.3 MB of events: parts of 256 KB, inserts of 64K characters. In a
        // session (a connection string may ask for one), which runs one query at a time: the fixes are read and inserted
        // outside it.
        using (var migration = await ClickHouseMigration.OpenAsync(_dataPath, connection + ";UseSession=true", Ct))
        {
            migration.FixBytesPerPart = 256 * 1024;
            migration.FixCharsPerInsert = 64 * 1024;
            await migration.BackfillAsync(cancellationToken: Ct);
        }

        using (var reader = await ch.ExecuteReaderAsync("SELECT JSONExtractFloat(attributes, 'big') FROM spans WHERE span_id = 's0' ORDER BY 1", null, null, Ct))
        {
            var bigs = new List<double>();
            while (await reader.ReadAsync(Ct))
            {
                bigs.Add(reader.GetDouble(0));
            }

            Assert.Equal([18446744073709551616.0, 36893488147419103232.0], bigs);
        }

        // Each span's two versions: one of 2^64 + i, one of 2^65 + i (as doubles, which tell them apart).
        Assert.Equal(
            new long[] { 2 * spans, spans, 2 * spans, spans },
            await Counts(ch, """
                SELECT count(), uniqExact(span_id), countIf(JSONType(attributes, 'big') = 'Double'),
                       countIf(JSONExtractFloat(attributes, 'big') < 3e19)
                FROM spans
                """));
        Assert.Equal(0L, await Count(ch, "SELECT count() FROM (SELECT span_id FROM spans GROUP BY span_id HAVING min(JSONExtractFloat(attributes, 'big')) > 3e19 OR max(JSONExtractFloat(attributes, 'big')) < 3e19)"));

        Assert.Equal(
            new long[] { events, events },
            await Counts(ch, "SELECT countIf(JSONType(attributes, 'big') = 'Double'), uniqExact(JSONExtractString(attributes, 'text')) FROM events WHERE has(JSONExtractKeys(attributes), 'big')"));
        Assert.True(await Count(ch, "SELECT sum(length(attributes)) FROM events WHERE has(JSONExtractKeys(attributes), 'big')") > 1024 * 1024);
        Assert.Equal(
            new long[] { events, events, negative - events + 1, negative, (long)(id % 1_000_000), (long)(id % 1_000_000) + events - 1, events },
            await Counts(ch, """
                SELECT countIf(JSONType(attributes, 'neg') = 'Int64'), countIf(JSONType(attributes, 'id') = 'UInt64'),
                       min(JSONExtractInt(attributes, 'neg')), max(JSONExtractInt(attributes, 'neg')),
                       min(JSONExtractUInt(attributes, 'id') % 1000000), max(JSONExtractUInt(attributes, 'id') % 1000000),
                       countIf(isFinite(JSONExtractFloat(attributes, 'max')) AND abs(JSONExtractFloat(attributes, 'max')) > 1.79e308)
                FROM events WHERE has(JSONExtractKeys(attributes), 'neg')
                """));

        // Rewritten: the spans and the integers beyond 64 bits, not the ids, in several parts (moves) of each segment to
        // rewrite and several inserts to each part's fixes. (The log may lag the inserts a little.)
        const string FixInserts = """
            SELECT sum(written_rows), count() FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert'
              AND arrayExists(t -> match(t, '_fixes[0-9]+$'), tables) AND NOT query ILIKE '%SELECT%'
            """;
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); ; await Task.Delay(200, Ct))
        {
            await ch.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
            if ((await Counts(ch, FixInserts))[0] >= (2 * spans) + events || waited.Elapsed > TimeSpan.FromSeconds(10))
            {
                break;
            }
        }

        const string PartMoves = """
            SELECT uniqExactIf(query_id, match(query_id, ':migration_spans_[0-9a-f]+:move[0-9]+$')),
                   uniqExactIf(query_id, match(query_id, ':migration_events_[0-9a-f]+:move[0-9]+$')),
                   uniqExactIf(query_id, match(query_id, ':move$'))
            FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert'
            """;
        var inserts = await Counts(ch, FixInserts);
        Assert.Equal((2L * spans) + events, inserts[0]);
        var moves = await Counts(ch, PartMoves);
        Assert.True(moves[0] >= 2 && moves[1] >= 2, $"Parts moved: {moves[0]} of spans, {moves[1]} of events.");
        Assert.Equal(1L, moves[2]); // the ids' segment: one move, nothing to fix

        // Every part of the segments to rewrite (each row has a number to fix) wrote its fixes, to a table of its own (the
        // staging table's name, _fixes and the part), in more than one insert.
        const string FixTables = """
            SELECT arrayJoin(arrayFilter(t -> match(t, '\\.migration_(spans|events)_[0-9a-f]+_fixes[0-9]+$'), tables)) AS part, count() AS inserts,
                   groupArray(query_id) AS ids
            FROM system.query_log
            WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert' AND NOT query ILIKE '%SELECT%'
            GROUP BY part
            """;
        var perPart = await Counts(ch, $"SELECT count(), min(inserts), max(inserts), sum(inserts) FROM ({FixTables})");
        if (perPart[0] != moves[0] + moves[1] || perPart[1] < 2 || perPart[3] != inserts[1])
        {
            var ids = await ch.ExecuteScalarAsync(
                "SELECT toString(groupArray(20)((query_id, tables))) FROM system.query_log WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND query_kind = 'Insert'",
                null, null, Ct);
            Assert.Fail($"{moves[0] + moves[1]} parts moved, {perPart[0]} fixes tables, {perPart[1]} to {perPart[2]} inserts each, {perPart[3]} of {inserts[1]} inserts of fixes. Inserts: {ids}");
        }

        Assert.Equal(0L, await Count(ch, "SELECT count() FROM system.tables WHERE database = currentDatabase() AND name LIKE 'migration%'"));
    }

    // count events of attributes(i), a millisecond apart from the start of day (and minute) n.
    private static LogEvent[] Events(int n, Func<int, Dictionary<string, JsonElement>> attributes) =>
    [
        .. Enumerable.Range(0, 3000).Select(i => new LogEvent
        {
            Id = Guid.NewGuid(),
            Timestamp = T0.AddDays(n).AddMilliseconds(i),
            IngestedAt = T0,
            Level = LogLevels.Information,
            Message = "n" + n.ToString(CultureInfo.InvariantCulture),
            MessageTemplate = "n",
            TemplateHash = 1,
            Attributes = attributes(i),
            Resource = new Dictionary<string, string>(),
        }),
    ];

    [Fact]
    public async Task Refuses_a_target_with_data_and_bad_arguments()
    {
        var database = "m" + Guid.NewGuid().ToString("N");
        var connection = clickHouse.ConnectionString(database);
        await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connection }, Ct);
        using (var ch = clickHouse.Client(database))
        {
            await ch.ExecuteNonQueryAsync("INSERT INTO spans (trace_id, span_id, name, kind, start, duration_ns, status, attributes, events, links, ingested_at) VALUES ('t', 's', 'n', 'Server', now(), 1, 'Ok', '{}', '[]', '[]', now())", null, null, Ct);
        }

        var (code, output) = await RunAsync("migrate", "events", "--to", "clickhouse", "--connection", connection);
        Assert.Equal(1, code);
        Assert.Contains("empty", output);
        Assert.Null(EventMigrationState.Read(_dataPath));

        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "postgres")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse", "--overwrite")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse", "--unknown-frames", "maybe")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "events", "--to", "clickhouse", "--unknown-frames")).Code);
        Assert.Equal(2, (await RunAsync("migrate", "metadata", "--to", "postgres", "--unknown-frames", "placeholder")).Code);
    }

    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static Span Span(string spanId, DateTimeOffset start, bool retry = false) => new()
    {
        TraceId = TraceId,
        SpanId = spanId,
        Name = $"op {spanId}",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_000,
        Status = SpanStatuses.Ok,
        IngestedAt = start.AddSeconds(retry ? 2 : 0),
        Service = "checkout",
        Attributes = new Dictionary<string, JsonElement> { ["big"] = JsonSerializer.SerializeToElement(1e300) },
    };

    private static ProfileSample Profile(long value, string[] stack) => new()
    {
        Timestamp = T0,
        EndTime = T0,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = stack,
        Value = value,
        // One profile each: two empty stacks of one profile would share ClickHouse's dedup key (the value isn't in it).
        ProfileId = "p" + value.ToString(CultureInfo.InvariantCulture),
        IngestedAt = T0,
    };

    private static string Describe(LogEvent e) =>
        $"{e.Id} {e.Timestamp:O} {e.Message} {e.Level} {JsonSerializer.Serialize(e.Attributes.Keys.Order())}";

    private static async Task PostAsync(TellTailFactory server, string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        (await server.CreateClient().PostAsync("/api/ingest/json", content, Ct)).EnsureSuccessStatusCode();
    }

    private async Task<(int Code, string Output)> RunAsync(params string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:DataPath"] = _dataPath })
            .Build();
        using var output = new StringWriter();
        var code = await MigrateCommand.RunAsync(args, configuration, _dataPath, output, output, Ct);
        return (code, output.ToString());
    }

    private static async Task<long> Count(ClickHouseClient client, string sql) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, null, null, Ct), CultureInfo.InvariantCulture);

    private static async Task<long[]> Counts(ClickHouseClient client, string sql)
    {
        using var reader = await client.ExecuteReaderAsync(sql, null, null, Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return [.. Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToInt64(reader.GetValue(i), CultureInfo.InvariantCulture))];
    }

    private static async Task WaitUntilAsync(ClickHouseClient client, string count, long expected)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(30); await Count(client, count) != expected; await Task.Delay(50, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Still not {expected}: {count}");
        }
    }

    private sealed class CancelOnReport(CancellationTokenSource cancel) : IProgress<EventMigrationProgress>
    {
        public void Report(EventMigrationProgress value) => cancel.Cancel();
    }
}
