using System.Globalization;
using DuckDB.NET.Data;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Profile stacks stored as frame ids with the names apart (#280), embedded store: segments written before (stacks of
/// names, <see cref="SegmentInfo.FrameIdsFormat"/> - 1) read alongside newer ones and hot rows, compaction rewrites them
/// with ids and one frames file, a hot table from before is upgraded on open, and frames files live and die with their
/// segments (retention, compaction, archiving, a seal that never committed). Query results across every backend are in
/// the conformance suite (StorageConformanceTests.Profiles.cs), whose Shredded and Compacted variants mix both formats.
/// </summary>
public sealed class ProfileFrameIdsTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T12:00:00Z", CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset Old = Now.AddDays(-2);
    private static readonly ProfileFilter All = new() { Type = "cpu", Unit = "nanoseconds", From = Now.AddDays(-30), To = Now.AddDays(1) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-frames-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Segments_from_before_frame_ids_read_alike_and_compaction_rewrites_them_with_ids()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        await SealAsync(store, Sample(Old, 5, "main;parse"), Sample(Old, 3, "main;render"));
        await SealAsync(store, Sample(Old.AddMinutes(30), 2, "main;parse"), Sample(Old.AddMinutes(30), 1, "main;gc"));
        store.WriteFormat = SegmentInfo.CurrentFormat;
        await SealAsync(store, Sample(Old.AddMinutes(40), 1, "main;parse"), Sample(Old.AddMinutes(40), 4, "main;é\U0001F600"));
        await store.AppendAsync([Sample(Now.AddMinutes(-5), 10, "main;render")], Ct);
        string[] expected = ["main;render 13", "main;parse 8", "main;é\U0001F600 4", "main;gc 1"];

        var segments = (await store.ListProfileSegmentsAsync(Ct)).OrderBy(s => s.MinTimestamp).ToList();
        Assert.Equal([2, 2, 3], segments.Select(s => s.Format));
        Assert.Equal([false, false, true], segments.Select(s => s.Frames is not null));
        Assert.Equal(["main", "parse", "é\U0001F600"], await FramesAsync(segments[2]));
        Assert.Equal(expected, await StacksAsync(store));

        // One finished day: the three merge into one segment of frame ids, whose frames file holds each name once.
        var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);

        Assert.Equal(3, result.SegmentsMerged);
        var merged = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
        Assert.Equal((SegmentInfo.CurrentFormat, 6L), (merged.Format, merged.Rows));
        Assert.Equal(["gc", "main", "parse", "render", "é\U0001F600"], await FramesAsync(merged));
        Assert.Equal(expected, await StacksAsync(store));
        Assert.All(segments, s => Assert.False(File.Exists(Local(s.Path))));
        Assert.False(File.Exists(Local(segments[2].Frames!)));

        // Retention drops the segment and its frames file; the hot rows' names stay.
        await store.ApplyRetentionAsync(new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(1) }, Now, Ct);

        Assert.Empty(await store.ListProfileSegmentsAsync(Ct));
        Assert.False(File.Exists(Local(merged.Frames!)));
        Assert.Equal(["main;render 10"], await StacksAsync(store));
    }

    // The frames file holds only the names of the rows a rewrite keeps.
    [Fact]
    public async Task A_rewrite_keeps_only_the_names_of_the_rows_it_keeps()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        // Both segments end on the same finished day; the old row has expired.
        await SealAsync(store, Sample(Now.AddDays(-10), 5, "main;old"), Sample(Now.AddDays(-1).AddHours(-2), 2, "main;kept"));
        await SealAsync(store, Sample(Now.AddDays(-1).AddHours(-1), 1, "main;other"));

        var result = await store.CompactAsync(new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(3) }, Now, 1_000_000, Ct);

        Assert.Equal((2, 1L), (result.SegmentsMerged, result.RowsDropped));
        Assert.Equal(["kept", "main", "other"], await FramesAsync(Assert.Single(await store.ListProfileSegmentsAsync(Ct))));
    }

    // A hot table written before frame ids (stacks of names) is converted on open: its rows read, seal and stay unchanged.
    [Fact]
    public async Task A_hot_table_from_before_frame_ids_is_upgraded_on_open()
    {
        using (var duck = new DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}"))
        {
            duck.Open();
            using var command = duck.CreateCommand();
            command.CommandText =
                """
                CREATE TABLE profile_samples (
                    timestamp TIMESTAMPTZ NOT NULL, end_time TIMESTAMPTZ NOT NULL, service VARCHAR, environment VARCHAR,
                    profile_type VARCHAR NOT NULL, unit VARCHAR NOT NULL, stack_id UBIGINT NOT NULL, stack VARCHAR[] NOT NULL,
                    stack_size UINTEGER NOT NULL, value BIGINT NOT NULL, trace_id VARCHAR, span_id VARCHAR, labels VARCHAR NOT NULL,
                    resource MAP(VARCHAR, VARCHAR) NOT NULL, profile_id VARCHAR NOT NULL, ingested_at TIMESTAMPTZ NOT NULL, api_key_id UINTEGER
                );
                INSERT INTO profile_samples VALUES
                    ($t, $t, 'checkout', 'prod', 'cpu', 'nanoseconds', $parse_id, ['main', 'parse'], 73, 5, NULL, NULL, '{}', MAP {'host.name': 'h'}, 'p', $t, NULL),
                    ($t, $t, 'checkout', 'prod', 'cpu', 'nanoseconds', $emoji_id, ['main', 'é😀'], 74, 7, NULL, NULL, '{}', MAP {}, 'p', $t, NULL);
                """;
            command.Parameters.Add(new DuckDBParameter("t", Now.AddMinutes(-5)));
            command.Parameters.Add(new DuckDBParameter("parse_id", ProfileSample.HashStack(["main", "parse"])));
            command.Parameters.Add(new DuckDBParameter("emoji_id", ProfileSample.HashStack(["main", "é\U0001F600"])));
            command.ExecuteNonQuery();
        }

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            Assert.Equal((2L, 147L), (store.ProfileHotRowCount, store.ProfileHotStackBytes));
            Assert.Equal(["main;é\U0001F600 7", "main;parse 5"], await StacksAsync(store));
            await store.AppendAsync([Sample(Now.AddMinutes(-4), 1, "main;parse")], Ct);
            Assert.Equal(["main;é\U0001F600 7", "main;parse 6"], await StacksAsync(store));
        }

        // Reopened (the upgrade is done once), then sealed: the names go with the rows.
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var segment = (await store.SealProfilesAsync(Ct))!;
            Assert.Equal(["main", "parse", "é\U0001F600"], await FramesAsync(segment));
            Assert.Equal(["main;é\U0001F600 7", "main;parse 6"], await StacksAsync(store));
        }
    }

    // A frames file a seal wrote but never cataloged (a crash before the commit) is deleted on open, like its segment
    // file; an archived segment's frames file stays local and is kept.
    [Fact]
    public async Task Frames_files_go_with_their_segments_archived_or_not()
    {
        var archive = new FakeSegmentArchive();
        string orphan;
        SegmentInfo archived;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.UseArchive(archive, "p/", ArchiveOptions.DefaultCacheBytes);
            archived = (await SealAsync(store, Sample(Now.AddDays(-20), 3, "main;archived")))!;
            Assert.Equal(1, (await store.ArchiveAsync(Now.AddDays(-10), RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
            orphan = Path.ChangeExtension(Local(archived.Path), null) + "-orphan" + DuckDbEventStore.FramesExtension;
            File.WriteAllText(orphan, "left by a seal that never committed");
        }

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.UseArchive(archive, "p/", ArchiveOptions.DefaultCacheBytes);
            Assert.False(File.Exists(orphan));
            Assert.False(File.Exists(Local(archived.Path)));
            Assert.True(File.Exists(Local(archived.Frames!)));
            Assert.Equal(["main;archived 3"], await StacksAsync(store));
        }
    }

    // The probe for #280: 2,048 distinct stacks of 1,024 frames of 92-character names (one DuckDB vector). Stored as names,
    // reading their stacks makes DuckDB hold every name of the vector at once (a 256 MiB block): under a 128 MB limit the read
    // fails. As frame ids it reads a list of 8-byte ids per row, then only the picked stacks' names.
    [Fact]
    public async Task A_read_of_deep_stacks_of_long_names_fits_in_a_small_memory_limit()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var names = Enumerable.Range(0, 1023).Select(i => $"{i:D4}{new string('n', 88)}").ToArray();
        for (var batch = 0; batch < 4; batch++)
        {
            await store.AppendAsync(
                [.. Enumerable.Range(batch * 512, 512).Select(i => Sample(Now.AddMinutes(-5), 10_000 - i, string.Join(';', [$"{i:D8}{new string('r', 84)}", .. names])))],
                Ct);
        }

        Assert.Equal(126_976u, ProfileSample.SizeOf([.. names, names[0]]));
        await store.SealProfilesAsync(Ct);

        using (Limit(128))
        {
            var stacks = await store.ReadStacksAsync(All, FlameGraph.MaxStacks, 4 * 1024 * 1024, Ct);

            Assert.Equal((33, 2048L), (stacks.Stacks.Count, stacks.StackCount));
            Assert.Equal(names, stacks.Stacks[32].Stack.Skip(1));
        }

        // The same rows rewritten as names (merged with one more segment, so compaction rewrites them): the read can't fit.
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        await SealAsync(store, Sample(Now.AddMinutes(-4), 1, "x"));
        await store.CompactAsync(RetentionPolicy.KeepForever, Now.AddDays(2), 1_000_000, Ct);
        Assert.Equal(SegmentInfo.FrameIdsFormat - 1, Assert.Single(await store.ListProfileSegmentsAsync(Ct)).Format);
        using (Limit(128))
        {
            var error = await Assert.ThrowsAsync<DuckDBException>(() => store.ReadStacksAsync(All, FlameGraph.MaxStacks, 4 * 1024 * 1024, Ct));
            Assert.Contains("Out of Memory", error.Message, StringComparison.Ordinal);
        }
    }

    // The event migration sends ClickHouse stacks of names: a segment of frame ids is written with them put back.
    [Fact]
    public async Task The_migration_reads_a_segment_of_frame_ids_back_as_names()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var current = (await SealAsync(store, Sample(Now, 1, "main;é\U0001F600;leaf"), Sample(Now, 2, "main")))!;
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var older = (await SealAsync(store, Sample(Now, 3, "main;old")))!;
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        var output = Path.Combine(_dataPath, "named.parquet");

        Assert.True(await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(current.Path), output, Ct));
        Assert.False(await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(older.Path), Path.Combine(_dataPath, "unused.parquet"), Ct));

        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT array_to_string(stack, ';'), value, stack_size, typeof(stack) FROM read_parquet('{output}') ORDER BY value";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add($"{reader.GetString(0)} {reader.GetInt64(1)} {reader.GetValue(2)} {reader.GetString(3)}");
        }

        Assert.Equal(["main;é\U0001F600;leaf 1 110 VARCHAR[]", "main 2 36 VARCHAR[]"], rows);
        Assert.False(File.Exists(Path.Combine(_dataPath, "unused.parquet")));
    }

    [Fact]
    public void A_frame_id_is_the_same_in_dotnet_and_sql()
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        duck.Open();
        using var command = duck.CreateCommand();
        string[] names = ["main", "é\U0001F600", "", new string('x', 5000), "bad \uD800 surrogate"];
        command.CommandText = $"SELECT {DuckDbEventStore.FrameIdSql("n")} FROM (SELECT unnest($names) AS n, generate_subscripts($names, 1) AS i) ORDER BY i";
        command.Parameters.Add(new DuckDBParameter("names", names.ToList()));
        using var reader = command.ExecuteReader();
        var ids = new List<ulong>();
        while (reader.Read())
        {
            ids.Add(reader.GetFieldValue<ulong>(0));
        }

        Assert.Equal(names.Select(ProfileSample.FrameId), ids);
    }

    private static async Task<SegmentInfo?> SealAsync(DuckDbEventStore store, params ProfileSample[] samples)
    {
        await store.AppendAsync(samples, Ct);
        return await store.SealProfilesAsync(Ct);
    }

    private static async Task<string[]> StacksAsync(DuckDbEventStore store) =>
        [.. (await store.ReadStacksAsync(All, 100, FlameGraph.MaxStackSize, Ct)).Stacks.Select(s => $"{string.Join(";", s.Stack)} {s.Value}")];

    /// <summary>The names in <paramref name="segment"/>'s frames file, in order, each checked against its id.</summary>
    private async Task<string[]> FramesAsync(SegmentInfo segment)
    {
        Assert.NotNull(segment.Frames);
        Assert.Equal(Path.ChangeExtension(segment.Path, DuckDbEventStore.FramesExtension), segment.Frames);
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT frame_id, name FROM read_parquet('{Local(segment.Frames)}') ORDER BY name";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            Assert.Equal(ProfileSample.FrameId(reader.GetString(1)), reader.GetFieldValue<ulong>(0));
            names.Add(reader.GetString(1));
        }

        return [.. names];
    }

    /// <summary>Limits the store's DuckDB (shared per file in this process) to <paramref name="megabytes"/> and one thread until disposed.</summary>
    private Limited Limit(int megabytes)
    {
        var duck = new DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}");
        duck.Open();
        using var command = duck.CreateCommand();
        command.CommandText = "SELECT current_setting('memory_limit'), current_setting('threads')::VARCHAR";
        string before;
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            before = $"SET GLOBAL memory_limit = '{reader.GetString(0)}'; SET GLOBAL threads = {reader.GetString(1)}";
        }

        command.CommandText = $"SET GLOBAL memory_limit = '{megabytes}MB'; SET GLOBAL threads = 1";
        command.ExecuteNonQuery();
        return new Limited(duck, before);
    }

    private sealed class Limited(DuckDBConnection duck, string restore) : IDisposable
    {
        public void Dispose()
        {
            using (var command = duck.CreateCommand())
            {
                command.CommandText = restore;
                command.ExecuteNonQuery();
            }

            duck.Dispose();
        }
    }

    private string Local(string relativePath) => Path.Combine(_dataPath, relativePath);

    private static ProfileSample Sample(DateTimeOffset at, long value, string stack) => new()
    {
        Timestamp = at,
        EndTime = at,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = stack.Split(';'),
        Value = value,
        ProfileId = "p",
        IngestedAt = at,
    };
}
