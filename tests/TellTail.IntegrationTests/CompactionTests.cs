using System.Globalization;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Segment compaction and per-filter retention in the embedded store: what merges when, the atomic catalog swap under
/// concurrent queries, disk usage, and rewrites refused while a migration copies segments.
/// </summary>
public sealed class CompactionTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);
    private const long MaxRows = 1_000_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-compaction-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Merges_finished_hours_then_the_finished_day_keeping_every_event()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var today = Now.UtcDateTime.Date;
        for (var i = 0; i < 4; i++)
        {
            await Seal(store, Now.AddHours(-3).AddMinutes(i * 10), 5); // 09:xx
        }

        for (var i = 0; i < 3; i++)
        {
            await Seal(store, Now.AddHours(-2).AddMinutes(i * 10), 5); // 10:xx
        }

        await Seal(store, Now.AddHours(-1), 5); // 11:xx, alone
        await Seal(store, Now.AddMinutes(1), 5); // 12:xx, still running
        await Seal(store, Now.AddMinutes(2), 5);
        for (var i = 0; i < 3; i++)
        {
            await Seal(store, Now.AddDays(-1).AddHours(i * 5), 5); // yesterday
        }

        var all = await Ids(store);
        Assert.Equal(13, (await store.ListSegmentsAsync(Ct)).Count);

        var first = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct);

        // Yesterday's three → one, 09:xx four → one, 10:xx three → one; 11:xx alone and 12:xx (running) untouched.
        Assert.Equal((10, 3, 0L, false), (first.SegmentsMerged, first.SegmentsWritten, first.RowsDropped, first.Paused));
        var segments = await store.ListSegmentsAsync(Ct);
        Assert.Equal(6, segments.Count);
        Assert.Equal(all, await Ids(store));
        Assert.Equal(20, segments.Single(s => s.MaxTimestamp.UtcDateTime.Hour == 9 && s.MaxTimestamp.UtcDateTime.Date == today).Rows);
        Assert.Equal(15, segments.Single(s => s.MaxTimestamp.UtcDateTime.Date < today).Rows);
        AssertFilesMatchCatalog(segments);

        // Nothing left to merge until the clock moves on.
        Assert.Equal(0, (await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct)).SegmentsMerged);

        // Next day: today's segments become one.
        var second = await store.CompactAsync(RetentionPolicy.KeepForever, Day(1).AddMinutes(5), MaxRows, Ct);
        Assert.Equal((5, 1), (second.SegmentsMerged, second.SegmentsWritten));
        segments = await store.ListSegmentsAsync(Ct);
        Assert.Equal(2, segments.Count);
        Assert.Equal(all, await Ids(store));
        Assert.Equal(["Error", "Information"], segments[0].Levels);
        Assert.Equal(["svc"], segments[0].Services);
        AssertFilesMatchCatalog(segments);
    }

    [Fact]
    public async Task Disk_usage_drops_when_small_segments_merge()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 60; i++)
        {
            await Seal(store, Day(-2).AddMinutes(i * 15), 50);
        }

        var before = SegmentFolderBytes();
        var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct);

        var after = SegmentFolderBytes();
        Assert.Equal((60, 1), (result.SegmentsMerged, result.SegmentsWritten));
        Assert.Equal(before, result.BytesBefore);
        Assert.Equal(after, result.BytesAfter);
        Assert.True(after * 3 < before, $"{before} → {after} bytes");
        Assert.Equal(3000, (await store.ListSegmentsAsync(Ct)).Single().Rows);
    }

    [Fact]
    public void Plans_groups_of_at_most_max_rows_and_leaves_big_segments_alone()
    {
        var day = Now.AddDays(-1);
        SegmentInfo Segment(long rows, int minute) =>
            new(Guid.CreateVersion7(), $"s{minute}", day.AddMinutes(minute), day.AddMinutes(minute + 1), rows, 1, [], [], day, []);

        var segments = new[] { Segment(30, 0), Segment(40, 1), Segment(30, 2), Segment(50, 3), Segment(10, 4), Segment(5, 5), Segment(5, Now.Minute + 2000) };

        var groups = DuckDbEventStore.PlanCompaction(segments, Now, maxRows: 100).Select(g => g.Select(s => s.Rows).ToArray()).ToArray();

        // 50 is half of 100: already big enough. 30 + 40 + 30 fills one; 10 + 5 another; the running hour waits.
        Assert.Equal([[30L, 40L, 30L], [10L, 5L]], groups);
    }

    // #281: a merge sorts all its rows, as a seal does, so profile segments are also grouped by their stacks' sizes.
    [Fact]
    public void Plans_profile_groups_of_at_most_max_stack_bytes_and_leaves_big_segments_alone()
    {
        var day = Now.AddDays(-1);
        SegmentInfo Segment(long stackBytes, int minute) =>
            new(Guid.CreateVersion7(), $"s{minute}", day.AddMinutes(minute), day.AddMinutes(minute + 1), 1, 1, [], [], day, []) { StackBytes = stackBytes };

        var segments = new[] { Segment(300, 0), Segment(300, 1), Segment(300, 2), Segment(500, 3), Segment(5000, 4), Segment(200, 5), Segment(100, 6) };

        var groups = DuckDbEventStore.PlanCompaction(segments, Now, maxRows: 100, maxStackBytes: 1000)
            .Select(g => g.Select(s => s.StackBytes!.Value).ToArray()).ToArray();

        // 500 is half of 1000 and 5000 is past it: both left alone, the others still merged. 300 × 3 fills one (another
        // 200 would pass 1000); 200 + 100 another. Rows alone (3 of 100) would have made one group of five.
        Assert.Equal([[300L, 300L, 300L], [200L, 100L]], groups);
    }

    [Fact]
    public void Plans_groups_closed_by_rows_then_by_stack_bytes_in_one_bucket()
    {
        var day = Now.AddDays(-1);
        var minute = 0;
        SegmentInfo Segment(string name, long rows, long? stackBytes) =>
            new(Guid.CreateVersion7(), name, day.AddMinutes(minute), day.AddMinutes(++minute), rows, 1, [], [], day, []) { StackBytes = stackBytes };

        var segments = new[]
        {
            Segment("a", 40, 100), Segment("b", 40, 100), Segment("c", 30, 100), Segment("d", 10, 500), Segment("e", 10, 400),
            Segment("f", 10, 2), Segment("g", 10, 501), Segment("h", 5, null), Segment("i", 5, 3),
        };

        var groups = DuckDbEventStore.PlanCompaction(segments, Now, maxRows: 100, maxStackBytes: 1001)
            .Select(g => string.Concat(g.Select(s => s.Path))).ToArray();

        // Rows close the first group (c would make 110 of 100), bytes the second (f would make 1002 of 1001). Half of 1001
        // rounds up: 500 is under it and merges, 501 isn't and is left alone, and so is h, whose size is unknown.
        Assert.Equal(["ab", "cde", "fi"], groups);
    }

    // #281 r1: the docs say profile segments aren't merged at 0 or less, so empty stacks (0 bytes) aren't either.
    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task Profile_segments_are_not_merged_at_a_stack_byte_limit_of_zero_or_less(long limit)
    {
        var segments = new[] { 0, 1, 2 }.Select(i => new SegmentInfo(
            Guid.CreateVersion7(), $"s{i}", Day(-1).AddHours(i), Day(-1).AddHours(i), 1, 1, [], [], Day(-1), [])
        { StackBytes = 0 });
        Assert.Empty(DuckDbEventStore.PlanCompaction(segments, Now, MaxRows, limit));

        using var store = DuckDbEventStore.Open(_dataPath);
        for (var i = 0; i < 3; i++)
        {
            await SealProfiles(store, Day(-1).AddHours(i), 3, stack: []);
        }

        await Seal(store, Day(-1).AddHours(1), 5);
        await Seal(store, Day(-1).AddHours(2), 5);

        var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, limit, Ct);

        // The events still merge.
        Assert.Equal((2, 1), (result.SegmentsMerged, result.SegmentsWritten));
        Assert.All(await store.ListProfileSegmentsAsync(Ct), s => Assert.Equal((3L, 0L), (s.Rows, s.StackBytes!.Value)));
        Assert.Equal(3, (await store.ListProfileSegmentsAsync(Ct)).Count);
    }

    // #281 r1: the backfill read every profile segment without stack_bytes, so one missing file (DuckDB: "No files
    // found") threw out of every pass and no profile segment merged again. It reads only segments a pass could merge.
    [Fact]
    public async Task A_missing_profile_file_outside_any_group_does_not_stop_the_others_merging()
    {
        SegmentInfo current;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            for (var i = 0; i < 4; i++)
            {
                await SealProfiles(store, Day(-1).AddHours(i), 3);
            }

            current = await SealProfiles(store, Now.AddMinutes(1), 3); // the current hour: not merged yet
        }

        DropStackBytesColumn();
        File.Delete(Path.Combine(_dataPath, current.Path));

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct);

            Assert.Equal((4, 1), (result.SegmentsMerged, result.SegmentsWritten));
            Assert.Empty(result.Unreadable);
            var profiles = await store.ListProfileSegmentsAsync(Ct);
            Assert.Equal([3L, 12L], profiles.Select(s => s.Rows).Order());
            Assert.Null(Assert.Single(profiles, s => s.Id == current.Id).StackBytes);
        }
    }

    [Fact]
    public async Task A_missing_profile_file_in_a_bucket_is_left_alone_until_it_is_back()
    {
        var sealedProfiles = new List<SegmentInfo>();
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            for (var i = 0; i < 4; i++)
            {
                sealedProfiles.Add(await SealProfiles(store, Day(-1).AddHours(i), 3));
            }
        }

        DropStackBytesColumn();
        var missing = sealedProfiles[1];
        var file = Path.Combine(_dataPath, missing.Path);
        File.Move(file, file + ".away");

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct);

            Assert.Equal((3, 1), (result.SegmentsMerged, result.SegmentsWritten));
            Assert.Equal(missing.Path, Assert.Single(result.Unreadable).Path);
            var profiles = await store.ListProfileSegmentsAsync(Ct);
            Assert.Equal([3L, 9L], profiles.Select(s => s.Rows).Order());
            Assert.Null(Assert.Single(profiles, s => s.Id == missing.Id).StackBytes);

            // The next pass tries it again, and still leaves it alone.
            var again = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct);
            Assert.Equal((0, missing.Path), (again.SegmentsMerged, Assert.Single(again.Unreadable).Path));

            // Once the file is back, the next pass reads its total and merges it.
            File.Move(file + ".away", file);
            var back = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct);
            Assert.Equal((2, 1), (back.SegmentsMerged, back.SegmentsWritten));
            Assert.Empty(back.Unreadable);
            Assert.Equal(12L, Assert.Single(await store.ListProfileSegmentsAsync(Ct)).Rows);
        }
    }

    [Fact]
    public async Task Profile_segments_merge_up_to_the_stack_byte_limit_and_other_signals_ignore_it()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var sealedProfiles = new List<SegmentInfo>();
        for (var i = 0; i < 5; i++)
        {
            sealedProfiles.Add(await SealProfiles(store, Day(-1).AddHours(i), 3));
        }

        await Seal(store, Day(-1).AddHours(1), 5);
        await Seal(store, Day(-1).AddHours(2), 5);

        // The catalog records each segment's stacks' sizes summed.
        var size = sealedProfiles[0].StackBytes!.Value;
        Assert.Equal(3 * (long)Sample(Now, 0).StackSize, size);
        Assert.All(sealedProfiles, s => Assert.Equal(size, s.StackBytes));
        Assert.All(await store.ListSegmentsAsync(Ct), s => Assert.Null(s.StackBytes));

        // Room for two segments' stacks (each under half the limit) but not three: rows alone would merge all five.
        var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, 2 * size + size / 2, Ct);

        // Profiles 2 + 2 (the fifth alone), events 2.
        Assert.Equal((6, 3, 0L), (result.SegmentsMerged, result.SegmentsWritten, result.RowsDropped));
        var profiles = await store.ListProfileSegmentsAsync(Ct);
        Assert.Equal([3L, 6L, 6L], profiles.Select(s => s.Rows).Order());
        Assert.Equal([size, 2 * size, 2 * size], profiles.Select(s => s.StackBytes!.Value).Order());
        Assert.Equal(10, Assert.Single(await store.ListSegmentsAsync(Ct)).Rows);
    }

    // Catalogs written before stack_bytes existed: the column is added empty on open, and the next compaction pass reads
    // the total of each segment it could merge from its file, records it, and plans with it.
    [Fact]
    public async Task Profile_segments_cataloged_without_stack_bytes_get_it_from_their_files_and_still_merge()
    {
        long size;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            for (var i = 0; i < 4; i++)
            {
                await SealProfiles(store, Day(-1).AddHours(i), 3);
            }

            await SealProfiles(store, Day(-2), 12); // big: left alone, but its total is still recorded
            size = (await store.ListProfileSegmentsAsync(Ct))[0].StackBytes!.Value;
        }

        DropStackBytesColumn();

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            Assert.All(await store.ListProfileSegmentsAsync(Ct), s => Assert.Null(s.StackBytes));

            var result = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, 2 * size + size / 2, Ct);

            Assert.Equal((4, 2, 0L), (result.SegmentsMerged, result.SegmentsWritten, result.RowsDropped));
        }

        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            var profiles = await store.ListProfileSegmentsAsync(Ct);
            Assert.Equal([(6L, 2 * size), (6L, 2 * size), (12L, 4 * size)], profiles.Select(s => (s.Rows, s.StackBytes!.Value)).Order());
        }
    }

    [Fact]
    public async Task Queries_and_paging_stay_correct_while_compaction_swaps_segments()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        const int PerGroup = 10;
        const int Seeded = 48;

        // Seeded: one segment per group, four per hour over two days.
        for (var g = 0; g < Seeded; g++)
        {
            await SealGroup(store, $"g{g}", Now.AddDays(-2).AddMinutes(g * 15), PerGroup);
        }

        var seeded = await Ids(store);
        var done = false;
        const int Readers = 3;
        var started = 0;
        var readersStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Late events keep arriving for old hours while compaction runs.
        var writer = Task.Run(async () =>
        {
            for (var g = Seeded; g < Seeded + 30; g++)
            {
                await SealGroup(store, $"g{g}", Now.AddDays(-2).AddMinutes((g - Seeded) * 47), PerGroup);
            }
        }, Ct);

        // Compaction waits until every reader is in its first check, and each reader finishes at least one: on a loaded
        // machine a reader's first check could otherwise start only after the last swap.
        var compactor = Task.Run(async () =>
        {
            await readersStarted.Task.WaitAsync(Ct);
            for (var hours = -36; hours <= 48; hours += 6)
            {
                await store.CompactAsync(RetentionPolicy.KeepForever, Now.AddHours(hours), MaxRows, Ct);
            }

            await writer;
            await store.CompactAsync(RetentionPolicy.KeepForever, Now.AddDays(3), MaxRows, Ct);
        }, Ct);

        var readers = Enumerable.Range(0, Readers).Select(r => Task.Run(async () =>
        {
            var checks = 0;
            while (checks == 0 || !Volatile.Read(ref done))
            {
                if (checks == 0 && Interlocked.Increment(ref started) == Readers)
                {
                    readersStarted.SetResult();
                }

                if (r == 0)
                {
                    // A full scan: every group is whole (no segment read twice or missed).
                    var events = await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct);
                    Assert.All(events.GroupBy(e => e.Service), g => Assert.Equal(PerGroup, g.Count()));
                }
                else if (r == 1)
                {
                    // Paging across swaps: no duplicates, nothing seeded missing.
                    var ids = new List<Guid>();
                    EventCursor? after = null;
                    while (true)
                    {
                        var page = await store.SearchAsync(new EventSearch { Limit = 37, After = after }, Ct);
                        ids.AddRange(page.Select(e => e.Id));
                        if (page.Count < 37)
                        {
                            break;
                        }

                        after = new EventCursor(page[^1].Timestamp, page[^1].Id);
                    }

                    Assert.Equal(ids.Count, ids.Distinct().Count());
                    Assert.Superset(seeded.ToHashSet(), ids.ToHashSet());
                }
                else
                {
                    var counts = await store.AggregateAsync(
                        new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) group by @Service"), Limit = 1000 }, Ct);
                    Assert.All(counts.Rows, row => Assert.Equal(PerGroup, Convert.ToInt32(row[1], CultureInfo.InvariantCulture)));
                }

                checks++;
            }

            return checks;
        }, Ct)).ToList();

        await compactor;
        Volatile.Write(ref done, true);
        await Task.WhenAll(readers);
        Assert.All(readers, r => Assert.True(r.Result > 0));

        var segments = await store.ListSegmentsAsync(Ct);
        Assert.Equal(2, segments.Count); // one per day
        Assert.Equal((Seeded + 30) * PerGroup, segments.Sum(s => s.Rows));
        Assert.Equal((Seeded + 30) * PerGroup, (await Ids(store)).Count);
        Assert.Equal(0, store.PendingSegmentDeletes);
        AssertFilesMatchCatalog(segments);
    }

    [Fact]
    public async Task Per_level_rules_rewrite_segments_and_free_disk()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var levels = new[] { LogLevels.Debug, LogLevels.Information, LogLevels.Error };
        foreach (var days in new[] { 1, 5, 40, 100 })
        {
            await store.AppendAsync([.. levels.SelectMany(level => Enumerable.Range(0, 50).Select(i => Event(Now.AddDays(-days).AddSeconds(i), level)))], Ct);
            await store.SealAsync(Ct);
        }

        await store.AppendAsync([Event(Now.AddDays(-50), LogLevels.Debug)], Ct); // hot: waits for the seal
        var policy = Policy(30, ("@Level = 'Debug'", 3), ("@Level = 'Error'", 90));
        var before = SegmentFolderBytes();

        var result = await store.ApplyRetentionAsync(policy, Now, Ct);

        // 100 days: past every rule, deleted whole. 40 and 5 days: rewritten. 1 day: nothing expired.
        Assert.Equal((1, 2), (result.SegmentsDeleted, result.SegmentsRewritten));
        Assert.Equal(150 + 100 + 50, result.RowsDeleted);
        Assert.Equal(before - SegmentFolderBytes(), result.BytesDeleted);
        var kept = (await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct))
            .GroupBy(e => ((int)Math.Round((Now - e.Timestamp).TotalDays), e.Level)).Select(g => g.Key).Order().ToList();
        Assert.Equal(
            [(1, "Debug"), (1, "Error"), (1, "Information"), (5, "Error"), (5, "Information"), (40, "Error"), (50, "Debug")],
            kept);
        AssertFilesMatchCatalog(await store.ListSegmentsAsync(Ct));
        Assert.Equal(0, store.PendingSegmentDeletes);

        // Again: nothing more to do.
        Assert.Equal((0, 0, 0L), Summary(await store.ApplyRetentionAsync(policy, Now, Ct)));
    }

    [Fact]
    public async Task Rules_match_any_filter_first_match_wins_and_compaction_applies_them_too()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await store.AppendAsync(
            [
                Event(Now.AddDays(-10), LogLevels.Error, "checkout"),
                Event(Now.AddDays(-10), LogLevels.Error, "noisy"),
                Event(Now.AddDays(-10), LogLevels.Information, "noisy"),
            ], Ct);
        await store.SealAsync(Ct);
        await store.AppendAsync([Event(Now.AddDays(-10).AddMinutes(1), LogLevels.Information, "checkout")], Ct);
        await store.SealAsync(Ct);

        // Errors kept 30 days, then anything from noisy 2 days; the rest forever.
        var policy = new RetentionPolicy(null, null)
        {
            EventRules = [new(TqlParser.Parse("@Level = 'Error'"), TimeSpan.FromDays(30)), new(TqlParser.Parse("@Service = 'noisy' or @Resource.x = 'y'"), TimeSpan.FromDays(2))],
        };

        var result = await store.CompactAsync(policy, Now, MaxRows, Ct);

        Assert.Equal((2, 1, 1L), (result.SegmentsMerged, result.SegmentsWritten, result.RowsDropped));
        var kept = await store.SearchAsync(new EventSearch { Limit = 100 }, Ct);
        Assert.Equal(["checkout/Error", "checkout/Information", "noisy/Error"], kept.Select(e => $"{e.Service}/{e.Level}").Order());
    }

    [Fact]
    public async Task Compaction_drops_rows_past_the_plain_events_and_spans_ages()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var old = Day(-40).AddHours(12);
        var recent = Day(-20).AddHours(12);

        // Each segment holds one expired and one kept row (so whole-segment retention can't touch it); both pairs end
        // on the same finished day, so they merge.
        for (var i = 0; i < 2; i++)
        {
            await store.AppendAsync([Event(old.AddMinutes(i), LogLevels.Information), Event(recent.AddMinutes(i), LogLevels.Information)], Ct);
            await store.SealAsync(Ct);
            await store.AppendAsync([Span($"old{i}", old.AddMinutes(i)), Span($"new{i}", recent.AddMinutes(i))], Ct);
            await store.SealSpansAsync(Ct);
        }

        var result = await store.CompactAsync(new RetentionPolicy(TimeSpan.FromDays(30), TimeSpan.FromDays(30)), Now, MaxRows, Ct);

        Assert.Equal((4, 2, 4L), (result.SegmentsMerged, result.SegmentsWritten, result.RowsDropped));
        var events = await store.SearchAsync(new EventSearch { Limit = 100 }, Ct);
        Assert.All(events, e => Assert.True(e.Timestamp >= recent));
        Assert.Equal(2, events.Count);
        var spans = Assert.Single(await store.ListSpanSegmentsAsync(Ct));
        Assert.Equal((2L, recent), (spans.Rows, spans.MinTimestamp));
    }

    [Fact]
    public async Task Rewrites_wait_while_not_allowed_but_whole_expired_segments_still_go()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-200), 5);
        var straddling = await Seal(store, Now.AddDays(-20), 5);
        await Seal(store, Now.AddDays(-20).AddMinutes(5), 5);
        var allowed = false;
        store.RewritesAllowed = () => allowed;
        var policy = Policy(30, ("@Level = 'Error'", 10));

        Assert.True((await store.CompactAsync(policy, Now, MaxRows, Ct)).Paused);
        var retention = await store.ApplyRetentionAsync(policy, Now, Ct);

        Assert.Equal((1, 0), (retention.SegmentsDeleted, retention.SegmentsRewritten));
        var segments = await store.ListSegmentsAsync(Ct);
        Assert.Equal(2, segments.Count);
        Assert.Contains(segments, s => s.Id == straddling.Id);

        allowed = true;
        var compacted = await store.CompactAsync(policy, Now, MaxRows, Ct);
        Assert.Equal((2, 1, 2L, false), (compacted.SegmentsMerged, compacted.SegmentsWritten, compacted.RowsDropped, compacted.Paused));
    }

    [Fact]
    public async Task Rewrite_refused_at_commit_leaves_no_file_behind()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await Seal(store, Now.AddDays(-2), 3);
        await Seal(store, Now.AddDays(-2).AddMinutes(1), 3);
        var segments = await store.ListSegmentsAsync(Ct);

        // Allowed when the pass starts, refused right before the swap (a migration started meanwhile).
        var asked = 0;
        store.RewritesAllowed = () => ++asked <= 2;

        Assert.True((await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct)).Paused);
        Assert.Equal(segments.Select(s => s.Id), (await store.ListSegmentsAsync(Ct)).Select(s => s.Id));
        AssertFilesMatchCatalog(segments);
    }

    /// <summary>Midnight UTC, <paramref name="days"/> from <see cref="Now"/>'s day.</summary>
    private static DateTimeOffset Day(int days) => new(Now.UtcDateTime.Date.AddDays(days), TimeSpan.Zero);

    private static RetentionPolicy Policy(int? eventsDays, params (string Filter, int Days)[] rules) =>
        new(eventsDays is { } d ? TimeSpan.FromDays(d) : null, null)
        {
            EventRules = [.. rules.Select(r => new RetentionRule(TqlParser.Parse(r.Filter), TimeSpan.FromDays(r.Days)))],
        };

    private static (int, int, long) Summary(RetentionResult result) => (result.SegmentsDeleted, result.SegmentsRewritten, result.RowsDeleted);

    private void AssertFilesMatchCatalog(IReadOnlyList<SegmentInfo> segments)
    {
        var files = Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder), "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_dataPath, f).Replace('\\', '/'));
        // Each segment's file and its bloom sidecar, nothing else.
        Assert.All(segments, s => Assert.Equal(Path.ChangeExtension(s.Path, DuckDbEventStore.BloomExtension), s.Bloom));
        Assert.Equal(segments.SelectMany(s => new[] { s.Path, s.Bloom! }).Order(), files.Order());
        Assert.All(segments, s => Assert.Equal(new FileInfo(Path.Combine(_dataPath, s.Path)).Length, s.Bytes));
    }

    // Segment files only (cataloged bytes); sidecars aside.
    private long SegmentFolderBytes() =>
        Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.SegmentsFolder), "*.parquet", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    private static async Task<List<Guid>> Ids(DuckDbEventStore store) =>
        [.. (await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit }, Ct)).Select(e => e.Id).Order()];

    /// <summary>Seals <paramref name="count"/> events a second apart from <paramref name="start"/>, every fifth an error.</summary>
    private static async Task<SegmentInfo> Seal(DuckDbEventStore store, DateTimeOffset start, int count)
    {
        await store.AppendAsync([.. Enumerable.Range(0, count).Select(i => Event(start.AddSeconds(i), i % 5 == 4 ? LogLevels.Error : LogLevels.Information))], Ct);
        return (await store.SealAsync(Ct))!;
    }

    /// <summary>
    /// Seals <paramref name="count"/> profile samples a second apart from <paramref name="start"/>, stacks of one size
    /// (or each <paramref name="stack"/>).
    /// </summary>
    internal static async Task<SegmentInfo> SealProfiles(DuckDbEventStore store, DateTimeOffset start, int count, string[]? stack = null)
    {
        await store.AppendAsync([.. Enumerable.Range(0, count).Select(i => Sample(start.AddSeconds(i), i, stack))], Ct);
        return (await store.SealProfilesAsync(Ct))!;
    }

    /// <summary>Drops the catalog's <c>stack_bytes</c>, as in a catalog written before it existed; open adds it back empty.</summary>
    private void DropStackBytesColumn()
    {
        using var duck = new DuckDB.NET.Data.DuckDBConnection($"DataSource={Path.Combine(_dataPath, DuckDbEventStore.FileName)}");
        duck.Open();
        using var drop = duck.CreateCommand();
        drop.CommandText = "ALTER TABLE profile_segments DROP COLUMN stack_bytes";
        drop.ExecuteNonQuery();
    }

    private static Core.Profiles.ProfileSample Sample(DateTimeOffset at, int leaf, string[]? stack = null) => new()
    {
        Timestamp = at,
        EndTime = at,
        Service = "checkout",
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = stack ?? ["main", "work", $"leaf{leaf % 10}"],
        Value = 1,
        ProfileId = "p",
        IngestedAt = Now,
    };

    private static async Task SealGroup(DuckDbEventStore store, string group, DateTimeOffset start, int count)
    {
        await store.AppendAsync([.. Enumerable.Range(0, count).Select(i => Event(start.AddSeconds(i), LogLevels.Information, group))], Ct);
        await store.SealAsync(Ct);
    }

    private static Span Span(string spanId, DateTimeOffset start) => new()
    {
        TraceId = "4bf92f3577b34da6a3ce929d0e0e4736",
        SpanId = spanId,
        Name = "op",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_000,
        Status = SpanStatuses.Ok,
        IngestedAt = Now,
    };

    private static LogEvent Event(DateTimeOffset timestamp, string level, string service = "svc") => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = Now,
        Level = level,
        MessageTemplate = "Hello {N}",
        Message = $"Hello {timestamp:O}",
        TemplateHash = 1,
        Service = service,
        Attributes = new Dictionary<string, System.Text.Json.JsonElement> { ["N"] = System.Text.Json.JsonDocument.Parse("1").RootElement },
    };
}

/// <summary>The background compactor in a running server.</summary>
public sealed class SegmentCompactorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Merges_segments_in_the_background_while_queries_run()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Storage:Compaction:Enabled"] = "true",
            ["Storage:Compaction:Interval"] = "00:00:00.200",
        });
        var client = server.CreateAuthenticatedClient();
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var yesterday = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1).AddHours(12), TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            var batch = Enumerable.Range(0, 4).Select(j => new { message = $"m{i}.{j}", timestamp = yesterday.AddMinutes(i).AddSeconds(j) });
            (await client.PostAsJsonAsync("/api/ingest/json", batch, Ct)).EnsureSuccessStatusCode();
            await store.SealAsync(Ct);
        }

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while ((await store.ListSegmentsAsync(Ct)).Count > 1)
        {
            Assert.Equal(20, (await client.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events.Count);
            Assert.True(DateTime.UtcNow < deadline, "Segments were not compacted.");
            await Task.Delay(50, Ct);
        }

        Assert.Equal(20, (await store.ListSegmentsAsync(Ct)).Single().Rows);
        Assert.Equal(20, (await client.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events.Count);
    }

    // #303: a pass also rewrites, with frame ids, a profile segment written before them that compaction leaves alone (alone in
    // its day here).
    [Fact]
    public async Task A_pass_rewrites_a_profile_segment_from_before_frame_ids()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>());
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var older = await CompactionTests.SealProfiles(store, new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1).AddHours(12), TimeSpan.Zero), 3);
        store.WriteFormat = SegmentInfo.CurrentFormat;

        var result = await server.Services.GetRequiredService<TellTail.Server.SegmentCompactor>().RunAsync(Ct);

        Assert.Equal(0, result.SegmentsMerged);
        var segment = Assert.Single(await store.ListProfileSegmentsAsync(Ct));
        Assert.Equal((SegmentInfo.FrameIdsFormat, older.Rows), (segment.Format, segment.Rows));
        Assert.NotNull(segment.Frames);
    }

    // The server passes Storage:Compaction:MaxProfileStackBytes through: at 0 a pass merges no profile segments, and rewrites
    // none from before frame ids either (#303: a rewrite sorts its rows as a merge does).
    [Fact]
    public async Task The_configured_stack_byte_limit_reaches_the_server_pass()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Storage:Compaction:MaxProfileStackBytes"] = "0",
        });
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var yesterday = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1).AddHours(12), TimeSpan.Zero);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        var older = await CompactionTests.SealProfiles(store, yesterday.AddHours(-1), 3);
        store.WriteFormat = SegmentInfo.CurrentFormat;
        for (var i = 0; i < 3; i++)
        {
            await CompactionTests.SealProfiles(store, yesterday.AddHours(i), 3);
        }

        var result = await server.Services.GetRequiredService<TellTail.Server.SegmentCompactor>().RunAsync(Ct);

        Assert.Equal(0, result.SegmentsMerged);
        var segments = await store.ListProfileSegmentsAsync(Ct);
        Assert.Equal(4, segments.Count);
        Assert.Equal(SegmentInfo.FrameIdsFormat - 1, Assert.Single(segments, s => s.Id == older.Id).Format);
    }

    // #303: the upgrade's progress line is logged when a pass rewrites a segment or the count left as they are (over the limit
    // on stack bytes) changes: once when only such segments remain, not every pass after.
    [Fact]
    public async Task The_upgrade_progress_is_logged_when_it_changes()
    {
        var logs = new ListLoggerProvider();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string> { ["Storage:Compaction:MaxProfileStackBytes"] = "1" },
            services => services.AddSingleton<ILoggerProvider>(logs));
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var compactor = server.Services.GetRequiredService<TellTail.Server.SegmentCompactor>();
        var yesterday = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-1).AddHours(12), TimeSpan.Zero);
        store.WriteFormat = SegmentInfo.FrameIdsFormat - 1;
        await CompactionTests.SealProfiles(store, yesterday, 3);

        await compactor.RunAsync(Ct);
        await compactor.RunAsync(Ct);
        Assert.Equal(["0 still to do; 1 left as they are"], Progress());

        await CompactionTests.SealProfiles(store, yesterday.AddDays(-1), 3);
        await compactor.RunAsync(Ct);
        await compactor.RunAsync(Ct);
        Assert.Equal(["0 still to do; 1 left as they are", "0 still to do; 2 left as they are"], Progress());

        // A segment whose size the catalog lacks and whose file is gone: warned about, but no progress line on that alone.
        var gone = await CompactionTests.SealProfiles(store, yesterday.AddDays(-2), 3);
        using (var duck = new DuckDB.NET.Data.DuckDBConnection($"DataSource={Path.Combine(server.DataPath, DuckDbEventStore.FileName)}"))
        {
            await duck.OpenAsync(Ct);
            await using var command = duck.CreateCommand();
            command.CommandText = $"UPDATE profile_segments SET stack_bytes = NULL WHERE id = '{gone.Id}'";
            await command.ExecuteNonQueryAsync(Ct);
        }

        File.Move(Path.Combine(server.DataPath, gone.Path), Path.Combine(server.DataPath, gone.Path) + ".gone");
        await compactor.RunAsync(Ct);
        Assert.Equal(2, Progress().Length);
        Assert.Single(logs.Messages, m => m.Level == LogLevel.Warning && m.Text.Contains(gone.Path, StringComparison.Ordinal));

        string[] Progress() => [.. logs.Messages
            .Select(m => m.Text)
            .Where(t => t.StartsWith("Rewrote ", StringComparison.Ordinal) && t.Contains("frame ids", StringComparison.Ordinal))
            .Select(t => t[(t.IndexOf("; ", StringComparison.Ordinal) + 2)..t.IndexOf(", their", StringComparison.Ordinal)])];
    }
}
