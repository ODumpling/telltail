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
    private static readonly string[] Names = [.. Enumerable.Range(0, 20_000).Select(i => $"f{i}")];

    // No limit on the stack bytes of a segment an upgrade rewrites.
    private const long NoLimit = long.MaxValue;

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
            command.CommandText = OldHotTable +
                """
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
            Assert.Equal(2L, store.UpgradedHotProfileRows);
            Assert.Equal((2L, 147L), (store.ProfileHotRowCount, store.ProfileHotStackBytes));
            Assert.Equal(["main;é\U0001F600 7", "main;parse 5"], await StacksAsync(store));
            await store.AppendAsync([Sample(Now.AddMinutes(-4), 1, "main;parse")], Ct);
            Assert.Equal(["main;é\U0001F600 7", "main;parse 6"], await StacksAsync(store));
        }

        // Reopened (the upgrade is done once), then sealed: the names go with the rows.
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            Assert.Null(store.UpgradedHotProfileRows);
            var segment = (await store.SealProfilesAsync(Ct))!;
            Assert.Equal(["main", "parse", "é\U0001F600"], await FramesAsync(segment));
            Assert.Equal(["main;é\U0001F600 7", "main;parse 6"], await StacksAsync(store));
        }
    }

    // An empty hot table from before frame ids is converted too (no names to move).
    [Fact]
    public async Task An_empty_hot_table_from_before_frame_ids_is_upgraded_on_open()
    {
        using (var duck = new DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}"))
        {
            duck.Open();
            using var command = duck.CreateCommand();
            command.CommandText = OldHotTable;
            command.ExecuteNonQuery();
        }

        using var store = DuckDbEventStore.Open(_dataPath);
        Assert.Equal(0L, store.UpgradedHotProfileRows);
        await store.AppendAsync([Sample(Now.AddMinutes(-4), 1, "main;parse")], Ct);
        Assert.Equal(["main;parse 1"], await StacksAsync(store));
        Assert.Equal(["main", "parse"], await FramesAsync((await store.SealProfilesAsync(Ct))!));
    }

    // #280 r1: a segment file is published only once its frames file is, so nothing that lists segment files (a migration's
    // snapshot) or a crash finds one without its names. A crash between the two leaves the frames file and the segment's
    // temp file, both deleted on open.
    [Fact]
    public async Task A_segment_file_is_published_after_its_frames_file()
    {
        var folder = Path.Combine(_dataPath, DuckDbEventStore.ProfileSegmentsFolder);
        var kept = Directory.CreateTempSubdirectory("telltail-frames-crash-").FullName;
        try
        {
            using (var store = DuckDbEventStore.Open(_dataPath))
            {
                await store.AppendAsync([Sample(Now.AddMinutes(-5), 3, "main;crash")], Ct);
                string[] left = [];
                store.SegmentWriteStep = step =>
                {
                    Assert.Equal("frames", step);
                    left = [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)];
                    foreach (var file in left)
                    {
                        File.Copy(file, Path.Combine(kept, Path.GetFileName(file)));
                    }

                    throw new IOException("crash");
                };

                await Assert.ThrowsAsync<IOException>(() => store.SealProfilesAsync(Ct));
                Assert.Equal([".frames", ".parquet.tmp"], left.Select(f => f.EndsWith(".parquet.tmp", StringComparison.Ordinal) ? ".parquet.tmp" : Path.GetExtension(f)).Order());
                Assert.Empty(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories));
                Assert.Empty(await store.ListProfileSegmentsAsync(Ct));
                Assert.Equal(1L, store.ProfileHotRowCount);

                // As a crash would have left them.
                foreach (var file in left)
                {
                    File.Copy(Path.Combine(kept, Path.GetFileName(file)), file);
                }

                store.SegmentWriteStep = null;
            }

            using (var store = DuckDbEventStore.Open(_dataPath))
            {
                Assert.Empty(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories));
                var segment = (await store.SealProfilesAsync(Ct))!;
                Assert.Equal(["crash", "main"], await FramesAsync(segment));
                Assert.Equal(["main;crash 3"], await StacksAsync(store));
            }
        }
        finally
        {
            Directory.Delete(kept, recursive: true);
        }
    }

    // A seal takes the hot rows and their names from one snapshot: appends of new frames racing it land whole in the segment
    // or stay hot with their names, never a stack whose names went elsewhere.
    [Fact]
    public async Task Seals_racing_appends_of_new_frames_keep_every_name()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        const int Appends = 40;
        var appends = Task.Run(async () =>
        {
            for (var i = 0; i < Appends; i++)
            {
                await store.AppendAsync([Sample(Now.AddMinutes(-5), i + 1, $"main;new{i};leaf{i % 3}"), Sample(Now.AddMinutes(-5), 1000, "main;shared")], Ct);
            }
        }, Ct);
        while (!appends.IsCompleted)
        {
            await store.SealProfilesAsync(Ct);
        }

        await appends;
        await store.SealProfilesAsync(Ct);

        // Each segment's frames file names exactly the frames its stacks hold.
        var segments = await store.ListProfileSegmentsAsync(Ct);
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        foreach (var segment in segments)
        {
            await using var command = duck.CreateCommand();
            command.CommandText =
                $"""
                SELECT count(*) FROM (SELECT DISTINCT unnest(stack) AS frame_id FROM read_parquet('{Local(segment.Path)}'))
                FULL JOIN read_parquet('{Local(segment.Frames!)}') USING (frame_id) WHERE name IS NULL OR frame_id IS NULL
                """;
            Assert.Equal(0L, Convert.ToInt64(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture));
            await FramesAsync(segment);
        }

        var stacks = await StacksAsync(store);
        Assert.Equal(Appends + 1, stacks.Length);
        Assert.Equal($"main;shared {Appends * 1000}", stacks[0]);
        Assert.Equal(Enumerable.Range(0, Appends).Select(i => $"main;new{i};leaf{i % 3} {i + 1}").Order(), stacks.Skip(1).Order());
    }

    // Empty stacks and stacks that repeat a frame keep their shape hot, sealed in either format, compacted and migrated.
    [Fact]
    public async Task Empty_and_recursive_stacks_survive_every_path()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        ProfileSample[] Samples(DateTimeOffset at) =>
            [Sample(at, 1, "main;f;f;leaf"), Sample(at, 2, []), Sample(at, 4, "f;f;f")];
        string[] Expected(int times) => [$"f;f;f {4 * times}", $" {2 * times}", $"main;f;f;leaf {times}"];

        await store.AppendAsync(Samples(Old), Ct);
        Assert.Equal(Expected(1), await StacksAsync(store));
        Assert.Equal(["f", "leaf", "main"], await FramesAsync((await store.SealProfilesAsync(Ct))!));
        Assert.Equal(Expected(1), await StacksAsync(store));

        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        await SealAsync(store, Samples(Old.AddMinutes(1)));
        store.WriteFormat = SegmentInfo.CurrentFormat;
        await store.AppendAsync(Samples(Old.AddMinutes(2)), Ct);
        Assert.Equal(Expected(3), await StacksAsync(store));

        await store.SealProfilesAsync(Ct);
        await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);
        var merged = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
        Assert.Equal(["f", "leaf", "main"], await FramesAsync(merged));
        Assert.Equal(Expected(3), await StacksAsync(store));

        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        var output = Path.Combine(_dataPath, "named.parquet");
        Assert.Equal(0, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(merged.Path), output, cancellationToken: Ct));
        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT array_to_string(stack, ';') || ' ' || sum(value) FROM read_parquet('{output}') GROUP BY stack ORDER BY sum(value) DESC";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        Assert.Equal(Expected(3), rows);
    }

    // A frames file missing a name (damaged by hand): a read shows the frame as unknown and reports it once; the migration
    // refuses the segment rather than send a stack with the frame left out. A frames file gone entirely is reported as such.
    [Fact]
    public async Task A_frame_with_no_name_is_reported_not_dropped()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var segment = (await SealAsync(store, Sample(Now.AddMinutes(-5), 3, "main;lost;leaf")))!;
        var reports = new List<(int Count, ulong Example)>();
        store.UnknownFrames = (count, example) => reports.Add((count, example));
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        var frames = Local(segment.Frames!);
        await using (var command = duck.CreateCommand())
        {
            command.CommandText =
                $"""
                COPY (SELECT * FROM read_parquet('{frames}') WHERE name != 'lost') TO '{frames}.damaged' (FORMAT parquet);
                """;
            await command.ExecuteNonQueryAsync(Ct);
        }

        File.Move(frames + ".damaged", frames, overwrite: true);
        var lost = ProfileSample.FrameId("lost");

        Assert.Equal([$"main;<unknown frame {lost:x16}>;leaf 3"], await StacksAsync(store));
        Assert.Equal([(1, lost)], reports);

        var output = Path.Combine(_dataPath, "named.parquet");
        var lostFrames = new LostFrameNames(Path.Combine(_dataPath, DuckDbEventStore.ProfileSegmentsFolder), null, Placeholders: false);
        var error = await Assert.ThrowsAsync<MissingFrameNamesException>(
            () => DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(segment.Path), output, lostFrames, Ct));
        Assert.Equal((frames, FramesFileState.Incomplete, 1), (error.FramesFile, error.State, error.Count));
        Assert.Equal(
            $"The profile segment {Local(segment.Path)} has 1 frame id with no name (one: {lost:x16}): its frames file {frames} lacks names "
            + "its segment uses, and no other frames file or the hot table has it.",
            error.Message);
        Assert.False(File.Exists(output));

        File.Delete(frames);
        error = await Assert.ThrowsAsync<MissingFrameNamesException>(
            () => DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(segment.Path), output, cancellationToken: Ct));
        Assert.Equal((frames, FramesFileState.Missing, 3), (error.FramesFile, error.State, error.Count));
        Assert.Contains($"has 3 frame ids with no name (one: ", error.Message, StringComparison.Ordinal);
        Assert.Contains($"its frames file {frames} is missing, and no other frames file or the hot table has them.", error.Message, StringComparison.Ordinal);
    }

    // #280 r4: a segment's own frames file that is there but can't be read (cut short, or not Parquet at all) is lost like
    // a missing one: its names are looked up elsewhere, the error says why it couldn't be used, and placeholders work.
    [Theory]
    [InlineData("cut short")]
    [InlineData("garbage")]
    public async Task An_unreadable_frames_file_is_completed_elsewhere_or_named_in_the_error(string damage)
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await SealAsync(store, Sample(Now.AddMinutes(-9), 1, "main;a"));
        var segment = (await SealAsync(store, Sample(Now.AddMinutes(-8), 2, "main;a;only")))!;
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        var folder = Path.Combine(_dataPath, DuckDbEventStore.ProfileSegmentsFolder);
        var output = Path.Combine(_dataPath, "named.parquet");
        var frames = Local(segment.Frames!);
        var bytes = await File.ReadAllBytesAsync(frames, Ct);
        await File.WriteAllBytesAsync(frames, damage == "cut short" ? bytes[..(bytes.Length / 2)] : "not a frames file"u8.ToArray(), Ct);

        var error = await Assert.ThrowsAsync<MissingFrameNamesException>(
            () => DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(segment.Path), output, new LostFrameNames(folder, null, false), Ct));
        Assert.Equal((frames, FramesFileState.Unreadable, 1), (error.FramesFile, error.State, error.Count));
        Assert.Contains($"(one: {ProfileSample.FrameId("only"):x16}): its frames file {frames} can't be read (", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output));

        Assert.Equal(1, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(segment.Path), output, new LostFrameNames(folder, null, true), Ct));
        Assert.Equal([$"main;a;<unknown frame {ProfileSample.FrameId("only"):x16}> 2"], await NamedStacksAsync(duck, output));

        // Every name found elsewhere ("only" now in a later segment's frames file): copied whole.
        await SealAsync(store, Sample(Now.AddMinutes(-7), 4, "only"));
        File.Delete(output);
        Assert.Equal(0, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(segment.Path), output, new LostFrameNames(folder, null, false), Ct));
        Assert.Equal(["main;a;only 2"], await NamedStacksAsync(duck, output));
    }

    // #280 r3: a frame id is a hash of its name, so the names a lost frames file held (missing, or damaged without some) are
    // looked up in the other segments' frames files and the hot table, each checked against its id (a frames file naming
    // an id wrongly is ignored), and the segment converts whole. Ids named nowhere fail the conversion unless placeholders
    // are asked for: then they read <unknown frame …>, as reads show them.
    [Fact]
    public async Task A_lost_frames_file_is_completed_from_other_frames_files_and_the_hot_table()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var first = (await SealAsync(store, Sample(Now.AddMinutes(-9), 1, "main;a;b")))!;
        var second = (await SealAsync(store, Sample(Now.AddMinutes(-8), 2, "main;a;hot")))!;
        await SealAsync(store, Sample(Now.AddMinutes(-7), 8, "a;c"));
        await store.AppendAsync([Sample(Now.AddMinutes(-1), 4, "x;hot")], Ct);
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        var folder = Path.Combine(_dataPath, DuckDbEventStore.ProfileSegmentsFolder);
        var output = Path.Combine(_dataPath, "named.parquet");

        // The first segment's frames file lacks "a": the others have it.
        var frames = Local(first.Frames!);
        await using (var command = duck.CreateCommand())
        {
            command.CommandText = $"COPY (SELECT * FROM read_parquet('{frames}') WHERE name != 'a') TO '{frames}.damaged' (FORMAT parquet)";
            await command.ExecuteNonQueryAsync(Ct);
        }

        File.Move(frames + ".damaged", frames, overwrite: true);
        Assert.Equal(0, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(first.Path), output, new LostFrameNames(folder, null, false), Ct));
        Assert.Equal(["main;a;b 1"], await NamedStacksAsync(duck, output));

        // The second's is gone: "main" is in the first's (damaged as it is), "a" in the third's, "hot" only in the hot table.
        // A frames file naming "hot"'s id wrongly is no help.
        File.Delete(Local(second.Frames!));
        await using (var command = duck.CreateCommand())
        {
            command.CommandText =
                $"COPY (SELECT {ProfileSample.FrameId("hot")}::UBIGINT AS frame_id, 'not hot' AS name) TO '{Path.Combine(folder, "forged" + DuckDbEventStore.FramesExtension)}' (FORMAT parquet)";
            await command.ExecuteNonQueryAsync(Ct);
        }

        File.Delete(output);
        Assert.Equal(0, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(
            duck, Local(second.Path), output, new LostFrameNames(folder, store.ReadHotFrameNamesAsync, false), Ct));
        Assert.Equal(["main;a;hot 2"], await NamedStacksAsync(duck, output));

        File.Delete(output);
        var error = await Assert.ThrowsAsync<MissingFrameNamesException>(
            () => DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(second.Path), output, new LostFrameNames(folder, null, false), Ct));
        Assert.Equal((Local(second.Frames!), FramesFileState.Missing, 1), (error.FramesFile, error.State, error.Count));
        Assert.Contains($"(one: {ProfileSample.FrameId("hot"):x16})", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output));

        Assert.Equal(1, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(second.Path), output, new LostFrameNames(folder, null, true), Ct));
        Assert.Equal([$"main;a;<unknown frame {ProfileSample.FrameId("hot"):x16}> 2"], await NamedStacksAsync(duck, output));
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
            File.WriteAllText(Path.ChangeExtension(orphan, ".parquet.tmp"), "its segment file, never published");
        }

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.UseArchive(archive, "p/", ArchiveOptions.DefaultCacheBytes);
            Assert.False(File.Exists(orphan));
            Assert.False(File.Exists(Path.ChangeExtension(orphan, ".parquet.tmp")));
            Assert.False(File.Exists(Local(archived.Path)));
            Assert.True(File.Exists(Local(archived.Frames!)));
            Assert.Equal(["main;archived 3"], await StacksAsync(store));

            // Retention deletes the archived segment, and its frames file here.
            await store.ApplyRetentionAsync(new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(15) }, Now, Ct);
            Assert.Empty(await store.ListProfileSegmentsAsync(Ct));
            Assert.False(File.Exists(Local(archived.Frames!)));
        }
    }

    // The probe for #280 and #303: 8,192 distinct stacks of 1,024 frames of 92-character names. Stored as names, reading their
    // stacks makes DuckDB hold every name of a 2,048-row vector at once (a 256 MiB block): under a 64 MB limit the read fails,
    // even of 2,048 of them. As frame ids it reads a list of ids per row, then only the picked stacks' names. #303: written
    // plain, those ids were one 64 MiB page, read into a 128 MiB buffer; a dictionary of the 9,215 distinct ids (14-bit indices)
    // makes them two row groups of pages of about 10 MB.
    [Fact]
    public async Task A_read_of_deep_stacks_of_long_names_fits_in_a_small_memory_limit()
    {
        var names = Enumerable.Range(0, 1023).Select(i => $"{i:D4}{new string('n', 88)}").ToArray();
        async Task AppendAsync(DuckDbEventStore store, int rows)
        {
            for (var batch = 0; batch < rows / 512; batch++)
            {
                await store.AppendAsync(
                    [.. Enumerable.Range(batch * 512, 512).Select(i => Sample(Now.AddMinutes(-5), 10_000 - i, string.Join(';', [$"{i:D8}{new string('r', 84)}", .. names])))],
                    Ct);
            }
        }

        Assert.Equal(126_976u, ProfileSample.SizeOf([.. names, names[0]]));
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await AppendAsync(store, 8192);
            Assert.Equal(8192, (await store.SealProfilesAsync(Ct))!.Rows);

            using (Limit(_dataPath, 64))
            {
                var stacks = await store.ReadStacksAsync(All, FlameGraph.MaxStacks, 4 * 1024 * 1024, Ct);

                Assert.Equal((33, 8192L), (stacks.Stacks.Count, stacks.StackCount));
                Assert.Equal(names, stacks.Stacks[32].Stack.Skip(1));
            }
        }

        // The first 2,048 of those rows written as names, in a store of their own (writing all of them so takes a minute): the
        // read can't fit.
        var older = Path.Combine(_dataPath, "older");
        using (var store = DuckDbEventStore.Open(older))
        {
            store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
            await AppendAsync(store, 2048);
            Assert.Equal(SegmentInfo.FrameIdsFormat - 1, (await store.SealProfilesAsync(Ct))!.Format);
            using (Limit(older, 64))
            {
                var error = await Record.ExceptionAsync(() => store.ReadStacksAsync(All, FlameGraph.MaxStacks, 4 * 1024 * 1024, Ct));
                Assert.True(
                    error is DuckDBException && error.Message.Contains("Out of Memory", StringComparison.Ordinal),
                    "The same rows stored as names should not fit this limit: that is what makes the frame-id read above passing under it " +
                    $"mean something. If DuckDB now reads them in less, lower the limit or deepen the stacks. Got: {error?.Message ?? "no error"}");
            }
        }
    }

    // #303: profile segments written before frame ids that compaction leaves alone are rewritten with them, a few per call, newest
    // first, with what retention expired dropped; archived ones stay as they are, a failed rewrite doesn't stop the others, and
    // nothing is rewritten while rewrites aren't allowed (an event migration).
    [Fact]
    public async Task Profile_segments_from_before_frame_ids_are_rewritten_with_them_a_few_at_a_time()
    {
        var archive = new FakeSegmentArchive();
        using var store = DuckDbEventStore.Open(_dataPath);
        store.UseArchive(archive, "p/", ArchiveOptions.DefaultCacheBytes);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var archived = (await SealAsync(store, Sample(Now.AddDays(-20), 1, "main;archived")))!;
        Assert.Equal(1, (await store.ArchiveAsync(Now.AddDays(-10), RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
        var oldest = (await SealAsync(store, Sample(Now.AddDays(-5), 2, "main;oldest"), Sample(Now.AddDays(-4), 3, "main;expiring")))!;
        var next = (await SealAsync(store, Sample(Now.AddDays(-3), 4, "main;next")))!;
        var broken = (await SealAsync(store, Sample(Now.AddDays(-2), 5, "main;broken")))!;
        store.WriteFormat = SegmentInfo.CurrentFormat;
        var current = (await SealAsync(store, Sample(Now.AddDays(-1), 6, "main;current")))!;
        var before = await StacksAsync(store);
        var saved = Local(broken.Path) + ".saved";
        File.Move(Local(broken.Path), saved);

        store.RewritesAllowed = () => false;
        var paused = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 10, NoLimit, Ct);
        Assert.Equal((0, 3, true), (paused.Upgraded, paused.Remaining, paused.Paused));
        store.RewritesAllowed = () => true;

        // The newest first, one this time: the broken one is reported, and doesn't count.
        var first = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 1, NoLimit, Ct);
        Assert.Equal((1, 2, false), (first.Upgraded, first.Remaining, first.Paused));
        Assert.Equal(broken.Path, Assert.Single(first.Unreadable).Path);
        Assert.DoesNotContain(next.Id, (await store.ListProfileSegmentsAsync(Ct)).Select(s => s.Id));
        Assert.True(first.BytesAfter > 0);

        // Then the rest, with the rows the policy has expired dropped (the segment's oldest), once its file is back.
        File.Move(saved, Local(broken.Path));
        var rest = await store.UpgradeProfileSegmentsAsync(new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(4.5) }, Now, 10, NoLimit, Ct);
        Assert.Equal((2, 0, 1L), (rest.Upgraded, rest.Remaining, rest.RowsDropped));
        Assert.Empty(rest.Unreadable);

        var segments = await store.ListProfileSegmentsAsync(Ct);
        Assert.Equal(5, segments.Count);
        Assert.Equal(archived.Id, Assert.Single(segments, s => s.Format < SegmentInfo.FrameIdsFormat).Id);
        Assert.Contains(current.Id, segments.Select(s => s.Id));
        Assert.All(segments.Where(s => s.ArchiveKey is null), s => Assert.True(File.Exists(Local(s.Frames!))));
        Assert.DoesNotContain(oldest.Id, segments.Select(s => s.Id));
        Assert.Equal(before.Where(s => s != "main;oldest 2"), await StacksAsync(store));
        Assert.Equal(0, (await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 10, NoLimit, Ct)).Remaining);
    }

    // #303: a profile segment's row groups are cut so that none holds more than about MaxRowGroupIdBytes of frame ids, and only
    // when the segment needs it. With more distinct frames than a dictionary takes, ids are 8 bytes; with fewer, a few bits
    // each, so the same rows fit one group. #312: the shallow stacks are one group, the deep ones (one service's, sorted
    // together) as many as they fill.
    [Fact]
    public async Task A_profile_segment_s_row_groups_each_hold_a_bounded_page_of_frame_ids()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        async Task<(int RowGroups, long LargestPage, string[] Encodings, long[] GroupRows)> WriteAsync(int vocabulary)
        {
            var names = Enumerable.Range(0, vocabulary).Select(i => $"fn{i:D5}").ToArray();
            for (var batch = 0; batch < 6; batch++)
            {
                await store.AppendAsync(
                    [.. Enumerable.Range(batch * 5000, 5000).Select(r => r < 20_000
                        ? Sample(Now, r + 1, $"main;shallow{r % 50};{names[r % vocabulary]};{names[(r * 3) % vocabulary]}") with { Service = "a-shallow" }
                        : Sample(Now, r + 1, [.. Enumerable.Range(0, 256).Select(k => names[((r * 7919) + (k * 31)) % vocabulary])]) with { Service = "b-deep" })],
                    Ct);
            }

            var segment = (await store.SealProfilesAsync(Ct))!;
            Assert.Equal(30_000, segment.Rows);
            await AssertSortedOnceAsync(Local(segment.Path), 30_000, series: 2);
            var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
            return (rowGroups, largest, encodings, await RowGroupRowsAsync(Local(segment.Path)));
        }

        // 20,000 distinct frames: written plain, 2.6 million ids (21 MB) in rows of 256 hold 1,939,393 frames per group. The
        // shallow rows up to the run of 2,048 rows where the deep ones start are one group; the next holds that run's 1,568
        // shallow rows and 7,551 deep ones, the last the other 2,449. (Sized by the densest run of 2,048 rows, they were 5
        // groups of 6,144 rows.)
        var (rowGroups, largest, encodings, groupRows) = await WriteAsync(20_000);
        Assert.Equal([18_432, 9_119, 2_449], groupRows);
        Assert.Equal(3, rowGroups);
        Assert.Contains("PLAIN", encodings);
        Assert.InRange(largest, 8_000_000, DuckDbEventStore.MaxRowGroupIdBytes);

        // 2,000 distinct frames: an index takes 11 bits, so the same ids (3.6 MB) stay one group.
        (rowGroups, largest, encodings, groupRows) = await WriteAsync(2_000);
        Assert.Equal((1, "PLAIN_DICTIONARY"), (rowGroups, Assert.Single(encodings)));
        Assert.Equal([30_000], groupRows);
        Assert.InRange(largest, 1, DuckDbEventStore.MaxRowGroupIdBytes);
    }

    // #303 council: DuckDB writes a dictionary index in as many bits as the count of distinct frames takes (15 for 16,384, one
    // more than for 16,383; 2 for 2), the dictionary's page in the column chunk too, and up to about a bit more per frame for
    // the levels placing it in its list, most where stacks are short. Sized from the bits of the count less one alone, each
    // of these was written as one row group over its budget (scaled down here, RowGroupIdBytes, to keep the data small). None
    // of the files has 2,049 to 4,095 rows: DuckDB writes a file of more rows than the size asked for but fewer than 2,048 more
    // as one row group, which the size chosen avoids, or at 2,048, the least, the way the file is written (#315, below).
    [Theory]
    [InlineData(16_384, 256, 8_594, 4_000_000)] // at the dictionary's limit: 4.4 MB in one group
    [InlineData(2, 1_024, 4_200, 1_000_000)] // two frames, 2-bit indices: 1.2 MB
    [InlineData(16_000, 100, 11_000, 2_000_000)] // shorter stacks, more levels per frame: 2.2 MB
    public async Task A_profile_segment_s_row_groups_fit_their_budget_at_every_dictionary_width(int distinct, int depth, int rows, long budget)
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.RowGroupIdBytes = budget;
        await AppendAsync(store, Deep(0, rows, depth, distinct, Now));
        var segment = (await store.SealProfilesAsync(Ct))!;

        Assert.Equal(distinct, (await FramesAsync(segment)).Length);
        var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
        Assert.Equal("PLAIN_DICTIONARY", Assert.Single(encodings));
        Assert.True(rowGroups > 1, $"{rows:N0} stacks of {depth} frames should be cut into row groups of {budget:N0} bytes.");
        Assert.InRange(largest, 1, budget);
    }

    // #303 council r2: DuckDB (1.5.6, sorting on several threads) writes a file of more rows than the row group size asked for
    // but fewer than 2,048 more as one row group: 8,100 rows asked for in groups of 6,144 came out as one, over its budget.
    // Such a file is asked for one vector fewer (4,096), which splits it. Here on 4 threads (on one, DuckDB splits it anyway).
    [Fact]
    public async Task A_profile_segment_just_over_a_row_group_is_still_cut()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        using var threads = Threads(_dataPath, 4);
        store.RowGroupIdBytes = 980_000; // 399,495 frames at 17 bits, the dictionary's page aside: 3 runs of 2,048 stacks of 64
        await AppendAsync(store, Deep(0, 8_100, 64, DuckDbEventStore.ProfileDictionaryLimit, Now));
        var segment = (await store.SealProfilesAsync(Ct))!;

        Assert.Equal(DuckDbEventStore.ProfileDictionaryLimit, (await FramesAsync(segment)).Length);
        var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
        Assert.Equal(("PLAIN_DICTIONARY", 2), (Assert.Single(encodings), rowGroups));
        Assert.InRange(largest, 1, 980_000);
    }

    // #315: at 2,048 rows per group, the least, DuckDB (1.5.6, sorting on several threads) wrote a segment of 2,049 to 4,095
    // rows as one row group: 3,000 stacks of 900 frames, more distinct than a dictionary takes, were one group of 21.6 MB of
    // plain ids. #312: a segment cut at all is written a row group at a time, each as many rows as fit, still in order, each
    // row once, whatever the threads (here 4, whatever the machine has). In a budget of 1,843,636 frames, 2,048 stacks of 900
    // fit, not 2,049; in one of 1,939,393 (MaxRowGroupIdBytes), 2,154.
    [Theory]
    [InlineData(2_049, 15_210_000, 2_048)]
    [InlineData(2_200, DuckDbEventStore.MaxRowGroupIdBytes, 2_154)]
    [InlineData(3_000, DuckDbEventStore.MaxRowGroupIdBytes, 2_154)]
    [InlineData(4_095, DuckDbEventStore.MaxRowGroupIdBytes, 2_154)]
    [InlineData(4_096, 15_210_000, 2_048)]
    public async Task A_profile_segment_of_up_to_two_smallest_row_groups_of_deep_stacks_is_cut_in_two(int rows, long budget, int first)
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        using var threads = Threads(_dataPath, 4);
        store.RowGroupIdBytes = budget;
        var steps = new List<string>();
        store.SegmentWriteStep = steps.Add;
        await AppendAsync(store, Deep(0, rows, 900, Names.Length, Now));
        var segment = (await store.SealProfilesAsync(Ct))!;

        Assert.Equal(rows, segment.Rows);
        Assert.Contains("row groups", steps);
        var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
        Assert.Equal(2, rowGroups);
        Assert.Contains("PLAIN", encodings); // and a dictionary for a group of few rows
        Assert.InRange(largest, 1, budget);
        var groupRows = await RowGroupRowsAsync(Local(segment.Path));
        Assert.Equal([first, rows - first], groupRows);
        await AssertSortedOnceAsync(Local(segment.Path), rows);
    }

    // #315: a segment of 4,097 to 6,143 rows sized at 4,096 was asked for 2,048 (#303 council r2), as DuckDB wrote one of more
    // rows than the size asked for but fewer than 2,048 more as one group. #312: its groups hold as many rows as fit, not
    // whole runs of 2,048: 4,545 stacks of 24 frames (109,080), then the rest.
    [Fact]
    public async Task A_profile_segment_asked_for_the_smallest_row_groups_from_larger_ones_is_cut_in_all_of_them()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        using var threads = Threads(_dataPath, 4);
        store.RowGroupIdBytes = 900_000; // 109,090 frames of plain ids: 4,545 stacks of 24, not 5,000 (120,000)
        var steps = new List<string>();
        store.SegmentWriteStep = steps.Add;
        await AppendAsync(store, Deep(0, 5_000, 24, 20_000, Now));
        var segment = (await store.SealProfilesAsync(Ct))!;

        var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
        Assert.Equal(2, rowGroups);
        Assert.Contains("PLAIN", encodings); // the last group holds few enough distinct frames for a dictionary
        Assert.InRange(largest, 1, 900_000);
        var groupRows = await RowGroupRowsAsync(Local(segment.Path));
        Assert.Equal([4_545, 455], groupRows);
        Assert.Contains("row groups", steps);
        await AssertSortedOnceAsync(Local(segment.Path), 5_000);
    }

    // #315: a merge's output is cut so too, counting only the rows it keeps (3,200 of 3,300; 100 expired), in a smaller budget.
    [Fact]
    public async Task A_merge_of_under_two_smallest_row_groups_of_deep_stacks_is_still_cut()
    {
        var policy = new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(10) };
        var day = Now.AddDays(-2);
        using var store = DuckDbEventStore.Open(_dataPath);
        using var threads = Threads(_dataPath, 4);
        store.RowGroupIdBytes = 500_000; // 60,606 frames of plain ids: 2,525 stacks of 24, not 3,200 (76,800)
        var steps = new List<string>();
        store.SegmentWriteStep = steps.Add;
        await AppendAsync(store, [.. Deep(5_000, 100, 24, 20_000, Now.AddDays(-20)), .. Deep(0, 1_600, 24, 20_000, day)]);
        await store.SealProfilesAsync(Ct);
        await AppendAsync(store, Deep(1_600, 1_600, 24, 20_000, day));
        await store.SealProfilesAsync(Ct);

        var merged = await store.CompactAsync(policy, Now, 1_000_000, Ct);

        Assert.Equal((2, 1, 100L), (merged.SegmentsMerged, merged.SegmentsWritten, merged.RowsDropped));
        var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
        var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
        Assert.Equal(2, rowGroups);
        Assert.Contains("PLAIN", encodings); // the first group's; the second holds few enough distinct frames for a dictionary
        Assert.InRange(largest, 1, 500_000);
        var groupRows = await RowGroupRowsAsync(Local(segment.Path));
        Assert.Equal([2_525, 675], groupRows);
        Assert.Contains("row groups", steps);
        await AssertSortedOnceAsync(Local(segment.Path), 3_200);
    }

    // #312: DuckDB's COPY takes one ROW_GROUP_SIZE for a whole file, so a segment's densest run of 2,048 rows set it for every
    // row: one service's deep stacks among two others' shallow ones cut all three's rows into groups of 2,048. Written a group
    // at a time, the shallow rows are a group each side, as large as if the deep ones weren't there, and the deep ones (with
    // the shallow rows of the runs of 2,048 where they start and end) are groups of their own, each within its budget, every
    // row once and in order, here on 4 threads. Plain ids (20,000 distinct): 727,272 frames per group. The file is well under
    // what the same rows make in groups of 2,048.
    [Fact]
    public async Task A_mixed_profile_segment_gets_large_row_groups_for_shallow_runs_and_small_ones_for_deep_runs()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        using var threads = Threads(_dataPath, 4);
        store.RowGroupIdBytes = 6_000_000;
        var steps = new List<string>();
        store.SegmentWriteStep = steps.Add;
        await AppendAsync(store, [
            .. Deep(0, 20_000, 4, 20_000, Now).Select(s => s with { Service = "a-shallow" }),
            .. Deep(20_000, 3_000, 256, 20_000, Now).Select(s => s with { Service = "b-deep" }),
            .. Deep(23_000, 20_000, 4, 20_000, Now).Select(s => s with { Service = "c-shallow" })]);
        var segment = (await store.SealProfilesAsync(Ct))!;

        Assert.Contains("row groups", steps);
        var file = Local(segment.Path);
        await AssertSortedOnceAsync(file, 43_000, series: 3);
        var groupRows = await RowGroupRowsAsync(file);
        Assert.Equal([18_432, 4_384, 1_760, 18_424], groupRows);
        var (_, largest, _) = await StackChunksAsync(file);
        Assert.InRange(largest, 1, 6_000_000);

        // The rows as one COPY wrote them, sized by their densest run of 2,048 (524,288 frames: 2,048 rows per group).
        var uniform = Path.Combine(_dataPath, "uniform.parquet");
        using (var duck = new DuckDBConnection("DataSource=:memory:"))
        {
            await duck.OpenAsync(Ct);
            await using var command = duck.CreateCommand();
            command.CommandText =
                $"COPY (SELECT * FROM read_parquet('{file}') ORDER BY service, profile_type, unit, timestamp, stack_id) TO '{uniform}' " +
                $"(FORMAT parquet, COMPRESSION zstd, ROW_GROUP_SIZE 2048, DICTIONARY_SIZE_LIMIT {DuckDbEventStore.ProfileDictionaryLimit})";
            await command.ExecuteNonQueryAsync(Ct);
        }

        var (bytes, uniformBytes) = (new FileInfo(file).Length, new FileInfo(uniform).Length);
        Assert.True(bytes * 4 < uniformBytes * 3, $"{bytes:N0} B written a group at a time should be well under {uniformBytes:N0} B in groups of 2,048.");
    }

    // #312: rows tied on the whole sort key (one stack at one time, 3,000 times over) are numbered once, so a group boundary
    // among them still writes each once.
    [Fact]
    public async Task Rows_tied_on_the_sort_key_are_each_written_once_across_row_groups()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        using var threads = Threads(_dataPath, 4);
        store.RowGroupIdBytes = 1_000_000; // 661,866 frames in a dictionary of 900: 735 stacks of 900
        var stack = Deep(0, 1, 900, Names.Length, Now)[0].Stack;
        await AppendAsync(store, [.. Enumerable.Range(0, 3_000).Select(r => Sample(Now, r + 1, [.. stack]))]);
        var segment = (await store.SealProfilesAsync(Ct))!;

        var groupRows = await RowGroupRowsAsync(Local(segment.Path));
        Assert.Equal([735, 735, 735, 735, 60], groupRows);
        await AssertSortedOnceAsync(Local(segment.Path), 3_000);
    }

    // #303 council, at full size: 8,704 stacks of 1,024 frames, 16,384 distinct, were written as one row group of 17.2 MB, which
    // a read couldn't fit in a 64 MB memory limit.
    [Fact]
    public async Task Deep_stacks_of_as_many_frames_as_a_dictionary_takes_read_in_a_small_memory_limit()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await AppendAsync(store, Deep(0, 8_704, 1_024, DuckDbEventStore.ProfileDictionaryLimit, Now));
        var segment = (await store.SealProfilesAsync(Ct))!;

        var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
        Assert.Equal("PLAIN_DICTIONARY", Assert.Single(encodings));
        Assert.True(rowGroups > 1);
        Assert.InRange(largest, 1, DuckDbEventStore.MaxRowGroupIdBytes);
        using (Limit(_dataPath, 64))
        {
            Assert.Equal(8_704, (await store.ReadStacksAsync(All, FlameGraph.MaxStacks, 4 * 1024 * 1024, Ct)).StackCount);
        }
    }

    // #303 council: a merge and an upgrade size their output's row groups as a seal does, counting only the rows they keep (100
    // expired here are left out; at the end, rows expired are what would have cut a merge's output). 20,000 distinct frames:
    // plain ids.
    [Fact]
    public async Task Rewrites_cut_their_output_into_row_groups_within_the_budget_too()
    {
        var policy = new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(10) };
        var day = Now.AddDays(-2);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            await AppendAsync(store, [.. Deep(0, 100, 256, 20_000, Now.AddDays(-20)), .. Deep(100, 5_000, 256, 20_000, day)]);
            await store.SealProfilesAsync(Ct);
            await AppendAsync(store, Deep(5_100, 5_000, 256, 20_000, day));
            await store.SealProfilesAsync(Ct);

            var merged = await store.CompactAsync(policy, Now, 1_000_000, Ct);

            Assert.Equal((2, 1, 100L), (merged.SegmentsMerged, merged.SegmentsWritten, merged.RowsDropped));
            var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
            Assert.Equal(10_000, segment.Rows);
            var (rowGroups, largest, encodings) = await StackChunksAsync(Local(segment.Path));
            Assert.Equal("PLAIN", Assert.Single(encodings));
            Assert.True(rowGroups > 1);
            Assert.InRange(largest, 1, DuckDbEventStore.MaxRowGroupIdBytes);
        }

        // Written as names (slowly), so shallower, in a smaller budget.
        var older = Path.Combine(_dataPath, "older");
        using (var store = DuckDbEventStore.Open(older))
        {
            store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
            await AppendAsync(store, [.. Deep(0, 100, 32, 20_000, Now.AddDays(-20)), .. Deep(100, 5_000, 32, 20_000, day)]);
            await store.SealProfilesAsync(Ct);
            store.WriteFormat = SegmentInfo.CurrentFormat;
            store.RowGroupIdBytes = 1_000_000;

            var upgrade = await store.UpgradeProfileSegmentsAsync(policy, Now, 1, NoLimit, Ct);

            Assert.Equal((1, 0, 100L), (upgrade.Upgraded, upgrade.Remaining, upgrade.RowsDropped));
            var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
            Assert.Equal(5_000, segment.Rows);
            var (rowGroups, largest, encodings) = await StackChunksAsync(Path.Combine(older, segment.Path));
            Assert.Contains("PLAIN", encodings); // and dictionaries, where a group holds few enough distinct frames
            Assert.True(rowGroups > 1);
            Assert.InRange(largest, 1, 1_000_000);
        }

        // The rows a merge keeps (105,600 frames) fit one group of plain ids in the budget; with those it drops they would be
        // cut in groups of 2,048.
        var expiring = Path.Combine(_dataPath, "expiring");
        using (var store = DuckDbEventStore.Open(expiring))
        {
            store.RowGroupIdBytes = 1_000_000; // 121,212 frames of plain ids
            await AppendAsync(store, [.. Deep(0, 1_000, 24, 20_000, Now.AddDays(-20)), .. Deep(1_000, 2_200, 24, 20_000, day)]);
            await store.SealProfilesAsync(Ct);
            await AppendAsync(store, Deep(3_200, 2_200, 24, 20_000, day));
            await store.SealProfilesAsync(Ct);

            var merged = await store.CompactAsync(policy, Now, 1_000_000, Ct);

            Assert.Equal((2, 1_000L), (merged.SegmentsMerged, merged.RowsDropped));
            var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
            var (rowGroups, largest, encodings) = await StackChunksAsync(Path.Combine(expiring, segment.Path));
            Assert.Equal((1, "PLAIN"), (rowGroups, Assert.Single(encodings)));
            Assert.InRange(largest, 1, 1_000_000);
        }
    }

    // #303 council: a rewrite counts the distinct frames of its inputs, rather than adding up each one's: segments sharing names
    // merge into one row group of dictionary indices (four frames files of up to 5,000 names each had added up to more than a
    // dictionary takes, so ids were taken to be plain and the output cut small), and a segment from before frame ids is counted
    // from its stacks (it had been taken to hold plain ids).
    [Fact]
    public async Task A_rewrite_counts_the_distinct_frames_its_inputs_share()
    {
        var day = Now.AddDays(-2);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            store.RowGroupIdBytes = 1_000_000;
            var names = 0;
            for (var s = 0; s < 4; s++)
            {
                await AppendAsync(store, Deep(s * 1_200, 1_200, 64, 5_000, day));
                names += (await FramesAsync((await store.SealProfilesAsync(Ct))!)).Length;
            }

            Assert.True(names > DuckDbEventStore.ProfileDictionaryLimit, $"The frames files should add up to more names than a dictionary takes: {names}.");
            Assert.Equal(4, (await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct)).SegmentsMerged);
            var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
            var (rowGroups, _, encodings) = await StackChunksAsync(Local(segment.Path));
            Assert.Equal((1, "PLAIN_DICTIONARY"), (rowGroups, Assert.Single(encodings)));
        }

        var older = Path.Combine(_dataPath, "older");
        using (var store = DuckDbEventStore.Open(older))
        {
            store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
            await AppendAsync(store, Deep(0, 4_800, 64, 5_000, day));
            await store.SealProfilesAsync(Ct);
            store.WriteFormat = SegmentInfo.CurrentFormat;
            store.RowGroupIdBytes = 1_000_000;

            Assert.Equal(1, (await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 1, NoLimit, Ct)).Upgraded);
            var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
            var (rowGroups, _, encodings) = await StackChunksAsync(Path.Combine(older, segment.Path));
            Assert.Equal((1, "PLAIN_DICTIONARY"), (rowGroups, Assert.Single(encodings)));
        }

        // A merge of a segment from before frame ids with newer ones, all of the same 9,000 frames: each frame counts once
        // (counted apart, 18,000 would be more than a dictionary takes).
        var mixed = Path.Combine(_dataPath, "mixed");
        using (var store = DuckDbEventStore.Open(mixed))
        {
            store.RowGroupIdBytes = 1_000_000;
            store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
            for (var s = 0; s < 4; s++)
            {
                await AppendAsync(store, Deep(s * 1_200, 1_200, 64, 9_000, day));
                await store.SealProfilesAsync(Ct);
                store.WriteFormat = SegmentInfo.CurrentFormat;
            }

            Assert.Equal(4, (await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct)).SegmentsMerged);
            var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
            Assert.Equal(9_000, (await NamesAsync(Path.Combine(mixed, segment.Frames!))).Length);
            var (rowGroups, _, encodings) = await StackChunksAsync(Path.Combine(mixed, segment.Path));
            Assert.Equal((1, "PLAIN_DICTIONARY"), (rowGroups, Assert.Single(encodings)));
        }
    }

    // #303 council: an upgrade leaves alone a segment whose stacks are over the limit on stack bytes (a rewrite sorts its rows,
    // as a merge does), its size read from the file when the catalog lacks it, and does nothing at 0.
    [Fact]
    public async Task An_upgrade_leaves_segments_over_the_stack_bytes_limit_as_they_are()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var small = (await SealAsync(store, Sample(Old, 1, "main;small")))!;
        var large = (await SealAsync(store, Sample(Old.AddHours(1), 2, string.Join(';', Enumerable.Range(0, 200).Select(i => $"frame{i}")))))!;
        store.WriteFormat = SegmentInfo.CurrentFormat;
        Assert.True(small.StackBytes < 1_000 && large.StackBytes > 1_000, $"{small.StackBytes} and {large.StackBytes}");
        await ExecuteAsync(_dataPath, "UPDATE profile_segments SET stack_bytes = NULL");

        Assert.Equal(ProfileUpgradeResult.None, await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, 0, Ct));
        var result = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, 1_000, Ct);

        Assert.Equal((1, 0, 1), (result.Upgraded, result.Remaining, result.TooLarge));
        var segments = await store.ListProfileSegmentsAsync(Ct);
        var left = Assert.Single(segments, s => s.Id == large.Id);
        Assert.Equal((SegmentInfo.FrameIdsFormat - 1, large.StackBytes), (left.Format, left.StackBytes));
        Assert.Equal(SegmentInfo.CurrentFormat, Assert.Single(segments, s => s.Id != large.Id).Format);
    }

    // #303 council: rewrites that fail don't count against how many a call makes, but it tries no more than twice that many, so
    // a failure every one meets (a full disk, say) doesn't have each pass write and delete a copy of every old segment.
    [Fact]
    public async Task An_upgrade_tries_at_most_twice_as_many_rewrites_as_it_makes()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var segments = new List<SegmentInfo>();
        for (var i = 0; i < 6; i++)
        {
            segments.Add((await SealAsync(store, Sample(Old.AddHours(i), i + 1, $"main;s{i}")))!);
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;
        foreach (var segment in segments)
        {
            File.Move(Local(segment.Path), Local(segment.Path) + ".gone");
        }

        var result = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 2, NoLimit, Ct);

        Assert.Equal((0, 6, 4), (result.Upgraded, result.Remaining, result.Unreadable.Count));
    }

    // #303 council: a cancelled upgrade stops, rather than reporting the segment it was rewriting as one that couldn't be.
    [Fact]
    public async Task A_cancelled_upgrade_throws_and_leaves_the_segment_as_it_is()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var older = (await SealAsync(store, Sample(Old, 1, "main;older")))!;
        store.WriteFormat = SegmentInfo.CurrentFormat;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        store.RewritesAllowed = () =>
        {
            cancel.Cancel();
            return true;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, cancel.Token));

        store.RewritesAllowed = () => true;
        var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
        Assert.Equal((older.Id, older.Format), (segment.Id, segment.Format));
        Assert.Equal(1, (await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct)).Upgraded);
    }

    // #303 council: an older segment whose rows have all expired is removed by its upgrade, leaving no frames file behind.
    [Fact]
    public async Task An_older_segment_whose_rows_have_all_expired_is_removed_by_its_upgrade()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        await SealAsync(store, Sample(Now.AddDays(-20), 1, "main;a"), Sample(Now.AddDays(-19), 2, "main;b"));
        store.WriteFormat = SegmentInfo.CurrentFormat;

        var result = await store.UpgradeProfileSegmentsAsync(new RetentionPolicy(null, null) { Profiles = TimeSpan.FromDays(10) }, Now, 4, NoLimit, Ct);

        Assert.Equal((1, 0, 2L, 0L), (result.Upgraded, result.Remaining, result.RowsDropped, result.BytesAfter));
        Assert.Empty(await store.ListProfileSegmentsAsync(Ct));
        Assert.Empty(Directory.GetFiles(_dataPath, "*" + DuckDbEventStore.FramesExtension, SearchOption.AllDirectories));
    }

    // #303 council: rewrites stop being allowed (an event migration starts) partway through an upgrade: before a rewrite's
    // commit, nothing changes; after one, the rest wait. Either way it says how many are still to do as the catalog stands.
    [Fact]
    public async Task An_upgrade_stops_where_rewrites_stop_being_allowed()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        for (var i = 0; i < 3; i++)
        {
            await SealAsync(store, Sample(Old.AddHours(i), i + 1, $"main;s{i}"));
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;

        // Allowed for the upgrade's checks (on starting and before the first segment) and the start of that rewrite
        // (RewriteAsync), not its commit.
        var allowed = 3;
        store.RewritesAllowed = () => allowed-- > 0;
        var stopped = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);
        Assert.Equal((0, 3, true), (stopped.Upgraded, stopped.Remaining, stopped.Paused));
        Assert.All(await store.ListProfileSegmentsAsync(Ct), s => Assert.Equal(SegmentInfo.FrameIdsFormat - 1, s.Format));
        Assert.Empty(Directory.GetFiles(_dataPath, "*" + DuckDbEventStore.FramesExtension, SearchOption.AllDirectories));

        // Allowed through the first rewrite's commit, not the next one's check.
        allowed = 4;
        var partway = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);
        Assert.Equal((1, 2, true), (partway.Upgraded, partway.Remaining, partway.Paused));
        Assert.Equal(2, (await store.ListProfileSegmentsAsync(Ct)).Count(s => s.Format < SegmentInfo.FrameIdsFormat));
    }

    // #303 council r2: while rewrites aren't allowed an upgrade does nothing at all, not even read stacks' sizes from files
    // (and record them), and says it paused even when every segment would have been left as it is.
    [Fact]
    public async Task A_paused_upgrade_reads_no_files()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        await SealAsync(store, Sample(Old, 1, "main;a"));
        await SealAsync(store, Sample(Old.AddHours(1), 2, "main;b"));
        store.WriteFormat = SegmentInfo.CurrentFormat;
        await ExecuteAsync(_dataPath, "UPDATE profile_segments SET stack_bytes = NULL");
        store.RewritesAllowed = () => false;

        var result = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, 1, Ct);

        Assert.Equal((0, true), (result.Upgraded, result.Paused));
        Assert.All(await store.ListProfileSegmentsAsync(Ct), s => Assert.Null(s.StackBytes));
    }

    // #303 council r2: a stack size the catalog lacks is read only for a segment the call gets to, and counts as a try, so a
    // store of many such segments isn't read whole by one call.
    [Fact]
    public async Task An_upgrade_reads_only_the_sizes_of_the_segments_it_gets_to()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        for (var i = 0; i < 6; i++)
        {
            await SealAsync(store, Sample(Old.AddHours(i), i + 1, $"main;s{i}"));
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;
        await ExecuteAsync(_dataPath, "UPDATE profile_segments SET stack_bytes = NULL");

        // Two tries: the newest one's size, then its rewrite.
        var result = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 1, NoLimit, Ct);

        Assert.Equal((1, 5), (result.Upgraded, result.Remaining));
        var segments = await store.ListProfileSegmentsAsync(Ct);
        Assert.Equal(5, segments.Count(s => s.Format < SegmentInfo.FrameIdsFormat && s.StackBytes is null));
    }

    // #303 council r2: segments whose rewrite failed are tried after the others next time, so as many failing as a call tries
    // (8 here, the newest) don't keep the others from being rewritten.
    [Fact]
    public async Task Segments_that_failed_to_upgrade_are_tried_after_the_others()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var good = (await SealAsync(store, Sample(Old, 1, "main;good")))!;
        for (var i = 1; i <= 8; i++)
        {
            var broken = (await SealAsync(store, Sample(Old.AddHours(i), i + 1, $"main;broken{i}")))!;
            File.Move(Local(broken.Path), Local(broken.Path) + ".gone");
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;

        var first = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);
        Assert.Equal((0, 8, 9), (first.Upgraded, first.Failed, first.Remaining));

        var second = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);
        Assert.Equal((1, 8), (second.Upgraded, second.Remaining));
        Assert.DoesNotContain(good.Id, (await store.ListProfileSegmentsAsync(Ct)).Select(s => s.Id));
        Assert.Single(await store.ListProfileSegmentsAsync(Ct), s => s.Format == SegmentInfo.CurrentFormat);
    }

    // #303 council r3: once every segment has failed, those that failed longest ago go first, so one that failed only once
    // (its file away for a moment) gets its turn again rather than the 8 that always fail (the newest) taking every try.
    [Fact]
    public async Task Segments_that_failed_take_turns_by_when_they_last_did()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var good = (await SealAsync(store, Sample(Old, 1, "main;good")))!;
        for (var i = 1; i <= 8; i++)
        {
            var broken = (await SealAsync(store, Sample(Old.AddHours(i), i + 1, $"main;broken{i}")))!;
            File.Move(Local(broken.Path), Local(broken.Path) + ".gone");
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;

        // The 8 broken ones, newest first: 8 tries.
        var first = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);
        Assert.Equal((0, 8), (first.Upgraded, first.Failed));

        // The good one first, as it never failed, but its file is away: then 7 of the broken ones.
        File.Move(Local(good.Path), Local(good.Path) + ".away");
        var second = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);
        Assert.Equal((0, 8), (second.Upgraded, second.Failed));
        Assert.Contains(good.Path, second.Unreadable.Select(u => u.Path));
        File.Move(Local(good.Path) + ".away", Local(good.Path));

        // The broken one the second call didn't get to, then the good one.
        var third = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);
        Assert.Equal((1, 8), (third.Upgraded, third.Remaining));
        Assert.DoesNotContain(good.Id, (await store.ListProfileSegmentsAsync(Ct)).Select(s => s.Id));
    }

    // #303 council r3: rewrites that stop being allowed after a commit stop the upgrade before the next segment, its size
    // not read (nor recorded) either.
    [Fact]
    public async Task An_upgrade_paused_after_a_rewrite_reads_no_more_sizes()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        for (var i = 0; i < 3; i++)
        {
            await SealAsync(store, Sample(Old.AddHours(i), i + 1, $"main;s{i}"));
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;
        await ExecuteAsync(_dataPath, "UPDATE profile_segments SET stack_bytes = NULL");

        // Allowed on starting, before the first segment, after its size read, and for its rewrite's start and commit.
        var allowed = 5;
        store.RewritesAllowed = () => allowed-- > 0;
        var result = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, NoLimit, Ct);

        Assert.Equal((1, 2, true), (result.Upgraded, result.Remaining, result.Paused));
        var left = (await store.ListProfileSegmentsAsync(Ct)).Where(s => s.Format < SegmentInfo.FrameIdsFormat).ToList();
        Assert.Equal(2, left.Count);
        Assert.All(left, s => Assert.Null(s.StackBytes));
    }

    // #303 council r3: each size read counts as a try, even when the segment is then left as it is (over the limit), so a
    // store of many such segments isn't read whole by one call: 8 tries at 4 rewrites a call, here 8 of 10 sizes read.
    [Fact]
    public async Task Size_reads_count_as_tries_when_no_rewrite_follows()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        for (var i = 0; i < 10; i++)
        {
            await SealAsync(store, Sample(Old.AddHours(i), i + 1, $"main;s{i}"));
        }

        store.WriteFormat = SegmentInfo.CurrentFormat;
        await ExecuteAsync(_dataPath, "UPDATE profile_segments SET stack_bytes = NULL");

        var result = await store.UpgradeProfileSegmentsAsync(RetentionPolicy.KeepForever, Now, 4, 1, Ct);

        Assert.Equal((0, 2, 8), (result.Upgraded, result.Remaining, result.TooLarge));
        Assert.Equal(2, (await store.ListProfileSegmentsAsync(Ct)).Count(s => s.StackBytes is null));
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

        Assert.Equal(0, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(current.Path), output, cancellationToken: Ct));
        Assert.Null(await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(older.Path), Path.Combine(_dataPath, "unused.parquet"), cancellationToken: Ct));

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

    // #280 r1: the migration puts the names back row by row, from one lookup built from the frames file, so its memory doesn't
    // grow with the segment's rows. Before, it joined every row's ids to the names and gathered them back per row, which held
    // the whole segment's names at once: out of memory under this limit (200,000 rows needed 3.4 GB).
    [Fact]
    public async Task The_migration_reads_a_segment_of_many_rows_back_as_names_in_little_memory()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var names = Enumerable.Range(0, 3000).Select(i => $"pkg/module{i % 97}.(*Type{i % 31}).Function{i}{new string('x', 20 + (i % 40))}").ToArray();
        const int Rows = 20_000;
        for (var batch = 0; batch < Rows / 5000; batch++)
        {
            await store.AppendAsync(
                [.. Enumerable.Range(batch * 5000, 5000).Select(r => Sample(Now, r + 1, string.Join(';', Enumerable.Range(0, 20 + (r % 40)).Select(k => names[((r * 131) + (k * 7)) % 3000]))))],
                Ct);
        }

        var segment = (await store.SealProfilesAsync(Ct))!;
        Assert.Equal(Rows, segment.Rows);
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using (var limit = duck.CreateCommand())
        {
            limit.CommandText = "SET memory_limit = '64MB'; SET threads = 1";
            await limit.ExecuteNonQueryAsync(Ct);
        }

        var output = Path.Combine(_dataPath, "named.parquet");
        Assert.Equal(0, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, Local(segment.Path), output, cancellationToken: Ct));

        // Every row's names, in order: their hash is the row's stack id.
        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT stack_id, stack FROM read_parquet('{output}')";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var (rows, frames) = (0, 0L);
        while (await reader.ReadAsync(Ct))
        {
            var stack = reader.GetFieldValue<List<string>>(1);
            Assert.Equal(reader.GetFieldValue<ulong>(0), ProfileSample.HashStack(stack));
            (rows, frames) = (rows + 1, frames + stack.Count);
        }

        Assert.Equal((Rows, Enumerable.Range(0, Rows).Sum(r => 20L + (r % 40))), (rows, frames));
    }

    // #280 r2: the names are looked up per frame in a dictionary built once from the frames file, so the time grows with names
    // plus frames. Before, DuckDB rebuilt its lookup of every name for each 2,048 frames: this segment (100,000 names, 1 million
    // frames) took about a minute; 200,000 names and 2 million frames took 232 s, now 1 s. Every row comes back in order: empty
    // stacks, frames repeated in a stack, and ids with the high bit set (about half of them) included.
    [Fact]
    public async Task The_migration_reads_a_segment_of_many_distinct_names_in_time_linear_in_names_and_frames()
    {
        const int Names = 100_000;
        const int Rows = 5_000;
        const int Depth = 200;
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        var segment = Path.Combine(_dataPath, "seg.parquet");
        static string Name(string i) => $"('pkg/module' || ({i}) % 97 || '.Function' || ({i}) || repeat('x', (20 + ({i}) % 40)::INT))";
        await using (var command = duck.CreateCommand())
        {
            // Row r: empty when r % 7 = 0, else Depth frames, each named twice in a row.
            command.CommandText =
                $"""
                COPY (SELECT {DuckDbEventStore.FrameIdSql("n")} AS frame_id, n AS name FROM (SELECT {Name("i")} AS n FROM range({Names}) AS t(i)) ORDER BY frame_id)
                    TO '{Path.ChangeExtension(segment, DuckDbEventStore.FramesExtension)}' (FORMAT parquet);
                COPY (SELECT r, CASE WHEN r % 7 = 0 THEN []::UBIGINT[]
                                ELSE list_transform(range({Depth}), x -> {DuckDbEventStore.FrameIdSql(Name($"(r * 131 + (x // 2) * 7) % {Names}"))}) END AS stack
                      FROM range({Rows}) AS t(r)) TO '{segment}' (FORMAT parquet);
                """;
            await command.ExecuteNonQueryAsync(Ct);
        }

        var output = Path.Combine(_dataPath, "named.parquet");
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(0, await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(duck, segment, output, cancellationToken: Ct));
        var elapsed = started.Elapsed;

        await using (var command = duck.CreateCommand())
        {
            command.CommandText =
                $"""
                SELECT count(*), count(*) FILTER (WHERE list_transform(o.stack, n -> {DuckDbEventStore.FrameIdSql("n")}) = s.stack),
                       count(*) FILTER (WHERE len(o.stack) = 0), count(*) FILTER (WHERE o.stack[1] = o.stack[2]),
                       (SELECT count(*) FILTER (WHERE frame_id >= 9223372036854775808) FROM read_parquet('{Path.ChangeExtension(segment, DuckDbEventStore.FramesExtension)}'))
                FROM read_parquet('{output}') AS o JOIN read_parquet('{segment}') AS s USING (r)
                """;
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal((Rows, Rows, (Rows + 6) / 7, Rows - ((Rows + 6) / 7)), (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
            Assert.InRange(reader.GetInt64(4), Names / 3, Names * 2 / 3);
        }

        // A generous bound (about 0.5 s here), far under the minute this took before.
        Assert.True(elapsed < TimeSpan.FromSeconds(20), $"Took {elapsed}: the lookup should be linear in names plus frames.");
    }

    // #280 r2: a frames file gone (deleted by hand) never fails a read or a compaction. The read shows its frames as unknown and
    // reports them; compaction leaves the segment as it is and reports it, so restoring the file makes it whole, and then it
    // merges. A frames file left by a seal that never committed waits, on open, for its segment file to be deleted first.
    [Fact]
    public async Task A_missing_frames_file_fails_neither_reads_nor_compaction()
    {
        string orphan;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var lost = (await SealAsync(store, Sample(Old, 3, "main;lost")))!;
            await SealAsync(store, Sample(Old.AddMinutes(1), 2, "main;kept"));
            var reports = new List<(int Count, ulong Example)>();
            store.UnknownFrames = (count, example) => reports.Add((count, example));
            var frames = Local(lost.Frames!);
            var saved = frames + ".saved";
            File.Move(frames, saved);

            // "main" is named in the other segment's frames file too.
            Assert.Equal([$"main;<unknown frame {ProfileSample.FrameId("lost"):x16}> 3", "main;kept 2"], await StacksAsync(store));
            Assert.Equal([(1, ProfileSample.FrameId("lost"))], reports);

            var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);
            Assert.Equal(0, result.SegmentsMerged);
            var unreadable = Assert.Single(result.Unreadable);
            Assert.Equal((lost.Path, $"its frames file {lost.Frames} is missing"), (unreadable.Path, unreadable.Error));

            File.Move(saved, frames);
            result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, 1_000_000, Ct);
            Assert.Equal((2, 0), (result.SegmentsMerged, result.Unreadable.Count));
            Assert.Equal(["main;lost 3", "main;kept 2"], await StacksAsync(store));

            // Left by a seal that never committed, with a segment file that couldn't be deleted yet (a directory stands in).
            orphan = Path.ChangeExtension(Local(lost.Path), null) + "-orphan";
            Directory.CreateDirectory(orphan + ".parquet");
            File.WriteAllText(orphan + DuckDbEventStore.FramesExtension, "names");
        }

        using (DuckDbEventStore.Open(_dataPath))
        {
            Assert.True(File.Exists(orphan + DuckDbEventStore.FramesExtension));
        }

        Directory.Delete(orphan + ".parquet");
        using (DuckDbEventStore.Open(_dataPath))
        {
            Assert.False(File.Exists(orphan + DuckDbEventStore.FramesExtension));
        }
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

    private static async Task AppendAsync(DuckDbEventStore store, ProfileSample[] samples)
    {
        foreach (var batch in samples.Chunk(1_000))
        {
            await store.AppendAsync(batch, Ct);
        }
    }

    /// <summary>
    /// <paramref name="count"/> rows from row <paramref name="first"/> of stacks <paramref name="depth"/> frames deep, drawn
    /// from the first <paramref name="distinct"/> of <see cref="Names"/> (all of them, given frames enough); no two rows'
    /// stacks alike while there are more distinct frames than rows.
    /// </summary>
    private static ProfileSample[] Deep(int first, int count, int depth, int distinct, DateTimeOffset at) =>
        [.. Enumerable.Range(first, count).Select(r => Sample(at, r + 1, [.. Enumerable.Range(0, depth).Select(k => Names[(int)(((r * 7919L) + (k * 31L)) % distinct)])]))];

    /// <summary>The stacks column of a profile segment file: its row groups, its largest column chunk (uncompressed bytes), and its encodings.</summary>
    private static async Task<(int RowGroups, long Largest, string[] Encodings)> StackChunksAsync(string file)
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText =
            $"SELECT count(DISTINCT row_group_id), max(total_uncompressed_size), string_agg(DISTINCT encodings, ',') FROM parquet_metadata('{file}') " +
            "WHERE path_in_schema = 'stack, list, element'";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        return ((int)reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2).Split(','));
    }

    /// <summary>The rows of each row group of a Parquet file (a full path), in order.</summary>
    private static async Task<long[]> RowGroupRowsAsync(string file)
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT DISTINCT row_group_id, row_group_num_rows FROM parquet_metadata('{file}') ORDER BY row_group_id";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<long>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetInt64(1));
        }

        return [.. rows];
    }

    /// <summary>
    /// Asserts that a profile segment file (a full path) of <see cref="Deep"/> rows at one time, in <paramref name="series"/>
    /// series (services, say), valued 1 to <paramref name="rows"/>, holds each once, in the sort key's order.
    /// </summary>
    private static async Task AssertSortedOnceAsync(string file, int rows, long series = 1)
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText =
            $"""
            SELECT count(*), count(DISTINCT value), min(value), max(value),
                   list((service, stack_id) ORDER BY file_row_number) = list((service, stack_id) ORDER BY service, profile_type, unit, timestamp, stack_id),
                   count(DISTINCT (service, profile_type, unit, timestamp))
            FROM read_parquet('{file}', file_row_number = true)
            """;
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal((rows, rows, 1L, rows, true, series), (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetBoolean(4), reader.GetInt64(5)));
    }

    /// <summary>The names in a frames file (a full path).</summary>
    private static async Task<string[]> NamesAsync(string file)
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT name FROM read_parquet('{file}')";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var names = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            names.Add(reader.GetString(0));
        }

        return [.. names];
    }

    /// <summary>Runs <paramref name="sql"/> on the database of the store in <paramref name="dataPath"/>.</summary>
    private static async Task ExecuteAsync(string dataPath, string sql)
    {
        using var duck = new DuckDBConnection($"DataSource={Path.Combine(dataPath, DuckDbEventStore.FileName)}");
        await duck.OpenAsync(Ct);
        await using var command = duck.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>The rows of a file <see cref="DuckDbEventStore.WriteProfileSegmentWithNamesAsync"/> wrote: stack and value, by value.</summary>
    private static async Task<string[]> NamedStacksAsync(DuckDBConnection duck, string output)
    {
        await using var command = duck.CreateCommand();
        command.CommandText = $"SELECT array_to_string(stack, ';') || ' ' || value FROM read_parquet('{output}') ORDER BY value";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return [.. rows];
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

    /// <summary>
    /// Limits the DuckDB of the store in <paramref name="dataPath"/> (shared per file in this process) to
    /// <paramref name="megabytes"/> and one thread until disposed.
    /// </summary>
    private static Limited Limit(string dataPath, int megabytes)
    {
        var duck = new DuckDBConnection($"DataSource={Path.Combine(dataPath, DuckDbEventStore.FileName)}");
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

    /// <summary>
    /// Runs the DuckDB of the store in <paramref name="dataPath"/> (shared per file in this process) on
    /// <paramref name="count"/> threads until disposed.
    /// </summary>
    private static Limited Threads(string dataPath, int count)
    {
        var duck = new DuckDBConnection($"DataSource={Path.Combine(dataPath, DuckDbEventStore.FileName)}");
        duck.Open();
        using var command = duck.CreateCommand();
        command.CommandText = "SELECT current_setting('threads')::VARCHAR";
        var before = $"SET GLOBAL threads = {command.ExecuteScalar()}";
        command.CommandText = $"SET GLOBAL threads = {count}";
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

    private const string OldHotTable =
        """
        CREATE TABLE profile_samples (
            timestamp TIMESTAMPTZ NOT NULL, end_time TIMESTAMPTZ NOT NULL, service VARCHAR, environment VARCHAR,
            profile_type VARCHAR NOT NULL, unit VARCHAR NOT NULL, stack_id UBIGINT NOT NULL, stack VARCHAR[] NOT NULL,
            stack_size UINTEGER NOT NULL, value BIGINT NOT NULL, trace_id VARCHAR, span_id VARCHAR, labels VARCHAR NOT NULL,
            resource MAP(VARCHAR, VARCHAR) NOT NULL, profile_id VARCHAR NOT NULL, ingested_at TIMESTAMPTZ NOT NULL, api_key_id UINTEGER
        );

        """;

    private static ProfileSample Sample(DateTimeOffset at, long value, string stack) => Sample(at, value, stack.Split(';'));

    private static ProfileSample Sample(DateTimeOffset at, long value, string[] stack) => new()
    {
        Timestamp = at,
        EndTime = at,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = stack,
        Value = value,
        ProfileId = "p",
        IngestedAt = at,
    };
}
