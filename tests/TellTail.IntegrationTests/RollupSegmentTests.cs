using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Rollups;
using TellTail.Query;
using TellTail.Query.Rollups;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// The embedded store's rollup segments (#356): old buckets sealed out of the hot database into Parquet files, read back
/// as they were, unsealed by a write that replaces their range, and deleted with the rollup, its retention or a rebuild;
/// a seal that never commits leaves the rows hot and its file for the next open to delete.
/// </summary>
public sealed class RollupSegmentTests : IDisposable
{
    private const string Query = "select count(*), sum(Bytes), min(Bytes), max(Bytes) group by @Service";

    private static readonly RollupShape Shape = RollupShape.Parse(Query, TimeSpan.FromHours(1));

    // Ten days of events ending 10 days ago (every one of them old enough to seal), two services an hour.
    private static readonly DateTimeOffset Day0 = new(DateTime.UtcNow.Date.AddDays(-20), TimeSpan.Zero);

    private static readonly DateTimeOffset End = Day0.AddDays(10);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-rollup-segments-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Old_days_are_sealed_and_read_back_as_they_were()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var key = await BuildAsync(store);
        var hot = await FromRollupAsync(store, key, Day0, End);
        var hotExport = (await store.ListRollupExportsAsync(Ct))[key];
        var hotSize = (await store.RollupSizesAsync(Ct))[key];
        Assert.Equal(480L, hotSize.Rows);
        Assert.Equal(480L * DuckDbEventStore.RollupHotRowBytes, hotSize.Bytes);

        // Too young: nothing (the last 7 days before now are left hot).
        Assert.Equal(0, (await store.SealRollupsAsync(Day0.AddDays(7), Ct)).Sealed);

        var pass = await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Equal((10, 480L, false), (pass.Sealed, pass.Rows, pass.More));
        Assert.True(pass.Merged >= 1, "the days of a month are merged");
        var files = await store.ListRollupSegmentsAsync(key, Ct);
        Assert.Equal(480L, files.Sum(f => f.Rows));
        Assert.Equal(Day0, files[0].From);
        Assert.Equal(End, files[^1].To);
        Assert.All(files, f => Assert.True(File.Exists(Path.Combine(_dataPath, f.Path)), f.Path));
        Assert.All(files, f => Assert.StartsWith($"{DuckDbEventStore.RollupSegmentsFolder}/{key:D}/seg-", f.Path, StringComparison.Ordinal));

        // The same rows, results and fingerprint; the size from the files.
        Assert.Equal(hot, await FromRollupAsync(store, key, Day0, End));
        Assert.Equal(await FromEventsAsync(store, Day0.AddHours(30), End.AddHours(-30)), await FromRollupAsync(store, key, Day0.AddHours(30), End.AddHours(-30)));
        Assert.Equal(hotExport, (await store.ListRollupExportsAsync(Ct))[key]);
        var size = (await store.RollupSizesAsync(Ct))[key];
        Assert.Equal((480L, files.Sum(f => f.Bytes)), (size.Rows, size.Bytes));

        // Exported for a migration: the same rows as all-hot.
        var exported = await store.ExportRollupAsync(key, Path.Combine(_dataPath, "export.parquet"), Ct);
        Assert.Equal(hotExport, exported);
    }

    // A write of a range in a sealed day (late events) loads the day's file back into the hot table and replaces the range
    // there; the day is sealed again only a day later.
    [Fact]
    public async Task A_late_write_into_a_sealed_day_unseals_it()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var key = await BuildAsync(store);
        await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
        var sealedFiles = await store.ListRollupSegmentsAsync(key, Ct);

        var late = Day0.AddDays(3).AddHours(5);
        await store.AppendAsync([Event(late.AddMinutes(30), "api", 7), Event(late.AddMinutes(31), "new", 9)], Ct);
        await store.WriteRollupAsync(new RollupWrite(key, Shape, late, late.AddHours(1), Advance: false), Ct);

        var overlapping = sealedFiles.Where(f => f.From <= late && f.To > late).ToList();
        Assert.Single(overlapping);
        Assert.DoesNotContain(await store.ListRollupSegmentsAsync(key, Ct), f => f.Id == overlapping[0].Id);
        Assert.False(File.Exists(Path.Combine(_dataPath, overlapping[0].Path)));
        Assert.Equal(await FromEventsAsync(store, Day0, End), await FromRollupAsync(store, key, Day0, End));
        Assert.Equal(481L, (await store.RollupSizesAsync(Ct))[key].Rows);

        // Unsealed just now: left hot for a day, then sealed again.
        Assert.Equal(0, (await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct)).Sealed);
        store.RollupClock = () => DateTimeOffset.UtcNow.AddDays(2);
        var again = await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Equal((overlapping[0].To - overlapping[0].From).Days, again.Sealed);
        Assert.Equal(481L, (await store.ListRollupSegmentsAsync(key, Ct)).Sum(f => f.Rows));
        Assert.Equal(await FromEventsAsync(store, Day0, End), await FromRollupAsync(store, key, Day0, End));
    }

    // A seal that fails before it commits deletes its file and leaves the rows hot; one that a crash stops between
    // publishing the file and committing leaves an uncataloged file, which the next open deletes.
    [Fact]
    public async Task A_seal_that_never_commits_leaves_the_rows_hot_and_no_file()
    {
        Guid key;
        IReadOnlyList<object?[]> expected;
        var stash = Path.Combine(_dataPath, "stash.parquet");
        string? published = null;
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            key = await BuildAsync(store);
            expected = await FromRollupAsync(store, key, Day0, End);

            store.RollupSealStep = step => Assert.NotEqual("registered", step);
            await Assert.ThrowsAnyAsync<Exception>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct));
            Assert.Empty(await store.ListRollupSegmentsAsync(null, Ct));
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.RollupSegmentsFolder), "*", SearchOption.AllDirectories));
            Assert.Equal(expected, await FromRollupAsync(store, key, Day0, End));

            // "Crash" once the file is published: it stays where it was, uncataloged, beside a temp file.
            store.RollupSealStep = step =>
            {
                if (step == "published")
                {
                    published = Directory.EnumerateFiles(Path.Combine(_dataPath, DuckDbEventStore.RollupSegmentsFolder), "*.parquet", SearchOption.AllDirectories).Single();
                    File.Copy(published, stash);
                    throw new InvalidOperationException("crash");
                }
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct));
        }

        File.Move(stash, published!);
        await File.WriteAllTextAsync(published + ".tmp", "partial", Ct);
        using (var store = DuckDbEventStore.Open(_dataPath))
        {
            Assert.False(File.Exists(published));
            Assert.False(File.Exists(published + ".tmp"));
            Assert.Equal(expected, await FromRollupAsync(store, key, Day0, End));
            Assert.Equal(480L, (await store.RollupSizesAsync(Ct))[key].Rows);
        }
    }

    // Retention deletes the files wholly before its boundary (one straddling it stays, read from the floor); deleting a
    // rollup and starting it again (a rebuild) delete its files.
    [Fact]
    public async Task Expire_delete_and_start_remove_the_files()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var key = await BuildAsync(store);
        await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
        var files = await store.ListRollupSegmentsAsync(key, Ct);

        // Into the first file: it straddles the floor (or it is a day of its own, wholly before it).
        var floor = Day0.AddHours(12);
        await store.ExpireRollupAsync(key, floor, Ct);
        Assert.Equal(files.Where(f => f.To > floor).Select(f => f.Id), (await store.ListRollupSegmentsAsync(key, Ct)).Select(f => f.Id));
        Assert.Equal(await FromEventsAsync(store, floor, End), await FromRollupAsync(store, key, floor, End));

        // A write into the straddling file loads back only its rows from the floor on.
        await store.WriteRollupAsync(new RollupWrite(key, Shape, Day0.AddHours(20), Day0.AddHours(21), Advance: false), Ct);
        Assert.Equal(await FromEventsAsync(store, floor, End), await FromRollupAsync(store, key, floor, End));
        Assert.Equal(480L - 24, (await store.RollupSizesAsync(Ct))[key].Rows);

        store.RollupClock = () => DateTimeOffset.UtcNow.AddDays(2);
        await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
        var left = await store.ListRollupSegmentsAsync(key, Ct);
        Assert.NotEmpty(left);
        var past = left.Max(f => f.To);
        await store.ExpireRollupAsync(key, past, Ct);
        Assert.Empty(await store.ListRollupSegmentsAsync(key, Ct));
        Assert.All(left, f => Assert.False(File.Exists(Path.Combine(_dataPath, f.Path)), f.Path));

        // Started again (a rebuild), and deleted.
        foreach (var change in new Func<Guid, Task>[]
        {
            k => store.StartRollupAsync(k, Shape.Signature, Day0, cancellationToken: Ct),
            k => store.DeleteRollupAsync(k, Ct),
        })
        {
            var other = await BuildAsync(store, append: false);
            await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
            var sealedFiles = await store.ListRollupSegmentsAsync(other, Ct);
            Assert.NotEmpty(sealedFiles);
            await change(other);
            Assert.Empty(await store.ListRollupSegmentsAsync(other, Ct));
            Assert.All(sealedFiles, f => Assert.False(File.Exists(Path.Combine(_dataPath, f.Path)), f.Path));
        }
    }

    // A rollup deleted by a version that predates rollup files (its progress and hot rows gone, its files' catalog rows
    // left): the next seal pass drops them and deletes the files.
    [Fact]
    public async Task Files_of_a_rollup_with_no_progress_left_are_deleted()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var key = await HotRowsAsync(store, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), days: 3);
        var kept = await HotRowsAsync(store, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), days: 3);
        await SealAllAsync(store);
        var files = await store.ListRollupSegmentsAsync(key, Ct);
        Assert.NotEmpty(files);

        await store.RunSqlForBenchmarksAsync($"DELETE FROM rollup_state WHERE key = '{key:D}'::UUID", Ct);
        await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Empty(await store.ListRollupSegmentsAsync(key, Ct));
        Assert.All(files, f => Assert.False(File.Exists(Path.Combine(_dataPath, f.Path)), f.Path));
        Assert.Equal(72L, (await store.ListRollupSegmentsAsync(kept, Ct)).Sum(f => f.Rows));
    }

    // A read that listed a file keeps it while it runs, though a write unseals it meanwhile.
    [Fact]
    public async Task Files_a_read_listed_stay_until_it_ends()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var key = await BuildAsync(store);
        await store.SealRollupsAsync(DateTimeOffset.UtcNow, Ct);
        var files = await store.ListRollupSegmentsAsync(key, Ct);

        using (store.EnterReaderForTests())
        {
            await store.WriteRollupAsync(new RollupWrite(key, Shape, Day0, End, Advance: false), Ct);
            Assert.Empty(await store.ListRollupSegmentsAsync(key, Ct));
            Assert.All(files, f => Assert.True(File.Exists(Path.Combine(_dataPath, f.Path)), f.Path));
        }

        Assert.All(files, f => Assert.False(File.Exists(Path.Combine(_dataPath, f.Path)), f.Path));
        Assert.Equal(await FromEventsAsync(store, Day0, End), await FromRollupAsync(store, key, Day0, End));
    }

    // Merged: consecutive files of one month, while their rows add up to at most RollupCompactedRows, and never across a
    // day of the key's still hot (its rows would then be in two places' ranges).
    [Fact]
    public void Merge_runs_stop_at_the_row_cap_and_at_a_hot_day()
    {
        var key = Guid.NewGuid();
        var start = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        RollupSegment Day(int day, long rows) => new(Guid.NewGuid(), key, $"f{day}", start.AddDays(day), start.AddDays(day + 1), rows, 100);

        var cap = DuckDbEventStore.RollupCompactedRows;
        List<RollupSegment> files = [Day(0, 10), Day(1, 10), Day(2, cap - 20), Day(3, 1), Day(4, 5), Day(6, 5), Day(7, 5)];
        var runs = DuckDbEventStore.MergeRuns(files, hotDays: [start.AddDays(5)]).Select(r => r.Select(f => f.Path).ToArray()).ToList();

        // 0..2 add up to the cap exactly; 3 would pass it, so starts the next run; 5 is hot, so 4 and 6 aren't merged.
        Assert.Equal([["f0", "f1", "f2"], ["f3", "f4"], ["f6", "f7"]], runs);
        Assert.Empty(DuckDbEventStore.MergeRuns([Day(0, cap), Day(1, 1)], []));
    }

    // Days of two months are sealed and merged, never into a file across the month's end.
    [Fact]
    public async Task Files_are_merged_within_a_month()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var key = await HotRowsAsync(store, new DateTimeOffset(2025, 1, 27, 0, 0, 0, TimeSpan.Zero), days: 10);

        await SealAllAsync(store);
        var files = await store.ListRollupSegmentsAsync(key, Ct);
        Assert.Equal(
            [(new DateTimeOffset(2025, 1, 27, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero)),
             (new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2025, 2, 6, 0, 0, 0, TimeSpan.Zero))],
            files.Select(f => (f.From, f.To)));
        Assert.Equal(240L, files.Sum(f => f.Rows));
    }

    // A pass seals at most RollupFilesPerPass days and says more are waiting; the next seals the rest and merges.
    [Fact]
    public async Task A_pass_seals_a_bounded_number_of_days()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var days = DuckDbEventStore.RollupFilesPerPass + 6;
        var key = await HotRowsAsync(store, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), days);

        var first = await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct);
        Assert.Equal((DuckDbEventStore.RollupFilesPerPass, 0, true), (first.Sealed, first.Merged, first.More));
        var second = await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct);
        Assert.Equal(6, second.Sealed);
        Assert.True(second.Merged >= 1);
        Assert.Equal(days * 24L, (await store.ListRollupSegmentsAsync(key, Ct)).Sum(f => f.Rows));
    }

    // A day that can't be sealed fails the pass, but only after the other rollups' days were sealed.
    [Fact]
    public async Task A_day_that_fails_to_seal_holds_no_other_rollup_back()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var start = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var broken = await HotRowsAsync(store, start, days: 2);
        var fine = await HotRowsAsync(store, start, days: 2);

        // One row of the first day with a list of another length: its day can't be written as columns.
        await store.RunSqlForBenchmarksAsync($"UPDATE rollup_rows SET texts = ['api', 'extra'] WHERE key = '{broken:D}'::UUID AND bucket = '2025-01-01 05:00:00+00'::TIMESTAMPTZ", Ct);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
        Assert.Contains($"Rollup {broken}'s day 2025-01-01", error.Message, StringComparison.Ordinal);
        Assert.Equal(48L, (await store.ListRollupSegmentsAsync(fine, Ct)).Sum(f => f.Rows));
        Assert.Empty(await store.ListRollupSegmentsAsync(broken, Ct));
        Assert.Equal(48L, (await store.RollupSizesAsync(Ct))[broken].Rows);
    }

    // A broken key with more days than a pass takes, older than another rollup's: its other days take no room in the
    // failing pass, so the other rollup is sealed in it; the broken day waits RollupRetryFailedAfter, the key's other
    // days are sealed in the next passes.
    [Fact]
    public async Task A_failing_key_with_many_days_takes_no_room_in_the_pass()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var days = DuckDbEventStore.RollupFilesPerPass + 6;
        var broken = await HotRowsAsync(store, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), days);
        var fine = await HotRowsAsync(store, new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero), days: 2);
        await store.RunSqlForBenchmarksAsync($"UPDATE rollup_rows SET texts = ['api', 'extra'] WHERE key = '{broken:D}'::UUID AND bucket = '2025-01-01 05:00:00+00'::TIMESTAMPTZ", Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
        Assert.Equal(48L, (await store.ListRollupSegmentsAsync(fine, Ct)).Sum(f => f.Rows));
        Assert.Empty(await store.ListRollupSegmentsAsync(broken, Ct));

        // The broken day is left alone for a while; the key's other days go.
        var next = await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct);
        Assert.Equal((DuckDbEventStore.RollupFilesPerPass, true), (next.Sealed, next.More));
        await SealAllAsync(store);
        Assert.Equal((days - 1) * 24L, (await store.ListRollupSegmentsAsync(broken, Ct)).Sum(f => f.Rows));
        Assert.Equal(days * 24L, (await store.RollupSizesAsync(Ct))[broken].Rows);

        // Tried again later: still failing.
        store.RollupClock = () => DateTimeOffset.UtcNow + DuckDbEventStore.RollupRetryFailedAfter;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
    }

    // A second day of a key failing within RollupRetryFailedAfter of another (not one bad day: a full disk, say) holds all
    // of the key's days back for RollupRetryFailedAfter, so passes don't fail a day further on every time.
    [Fact]
    public async Task A_key_whose_days_keep_failing_waits_as_a_whole()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var key = await HotRowsAsync(store, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), days: 5);
        await store.RunSqlForBenchmarksAsync(
            $"UPDATE rollup_rows SET texts = ['api', 'extra'] WHERE key = '{key:D}'::UUID AND bucket IN ('2025-01-01 05:00:00+00'::TIMESTAMPTZ, '2025-01-02 05:00:00+00'::TIMESTAMPTZ)", Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
        var waiting = await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct);
        Assert.Equal((0, false), (waiting.Sealed, waiting.More));
        Assert.Empty(await store.ListRollupSegmentsAsync(key, Ct));

        // An hour on, its good days are sealed first; then its bad days fail again, one a pass, and the key waits again.
        store.RollupClock = () => DateTimeOffset.UtcNow + DuckDbEventStore.RollupRetryFailedAfter;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
        var files = await store.ListRollupSegmentsAsync(key, Ct);
        Assert.Equal((new DateTimeOffset(2025, 1, 3, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2025, 1, 6, 0, 0, 0, TimeSpan.Zero), 72L), (files[0].From, files[^1].To, files.Sum(f => f.Rows)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
        Assert.False((await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct)).More);
        Assert.Equal(120L, (await store.RollupSizesAsync(Ct))[key].Rows);
        Assert.Equal(72L, (await store.ListRollupSegmentsAsync(key, Ct)).Sum(f => f.Rows));
    }

    // Files of one rollup that fail to merge (a catalog row's count is off) don't stop the other rollups' merges or the
    // pass's checkpoint; the pass fails with the error, and that rollup's merges wait RollupRetryFailedAfter.
    [Fact]
    public async Task A_failing_merge_holds_no_other_rollup_back()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var broken = await HotRowsAsync(store, new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), DuckDbEventStore.RollupFilesPerPass);

        // Its days fill the pass: sealed, not merged yet (more to do).
        var first = await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct);
        Assert.Equal((DuckDbEventStore.RollupFilesPerPass, 0, true), (first.Sealed, first.Merged, first.More));
        var brokenFiles = await store.ListRollupSegmentsAsync(broken, Ct);
        await store.RunSqlForBenchmarksAsync($"UPDATE rollup_segments SET rows = rows + 1 WHERE id = '{brokenFiles[0].Id:D}'::UUID", Ct);
        var fine = await HotRowsAsync(store, new DateTimeOffset(2025, 6, 1, 0, 0, 0, TimeSpan.Zero), days: 3);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
        Assert.Contains($"Rollup {broken}'s files from 2025-01-01", error.Message, StringComparison.Ordinal);
        Assert.Single(await store.ListRollupSegmentsAsync(fine, Ct));
        Assert.Equal(brokenFiles.Select(f => f.Id), (await store.ListRollupSegmentsAsync(broken, Ct)).Select(f => f.Id));

        Assert.False((await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct)).More);
        store.RollupClock = () => DateTimeOffset.UtcNow + DuckDbEventStore.RollupRetryFailedAfter;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct));
    }

    // Seals every day with hot rows, whatever its age, a pass at a time.
    private static async Task SealAllAsync(DuckDbEventStore store)
    {
        while ((await store.SealRollupsAsync(DateTimeOffset.UtcNow, RollupSealing.All, Ct)).More)
        {
        }
    }

    // A rollup of `days` days from `start` whose rows (one an hour, of service api) are written straight to the hot table.
    private static async Task<Guid> HotRowsAsync(DuckDbEventStore store, DateTimeOffset start, int days)
    {
        var key = Guid.NewGuid();
        await store.StartRollupAsync(key, Shape.Signature, start, cancellationToken: Ct);
        var states = string.Join(", ", Enumerable.Repeat("1.0", Shape.States.Count));
        await store.RunSqlForBenchmarksAsync(
            $"INSERT INTO rollup_rows SELECT '{key:D}'::UUID, '{start.UtcDateTime:yyyy-MM-dd} 00:00:00+00'::TIMESTAMPTZ + to_hours(h), ['api'], []::DOUBLE[], [{states}] FROM range({days * 24}) t(h)",
            Ct);
        return key;
    }

    // A rollup built over the ten days (events appended first unless `append` is false), its key.
    private static async Task<Guid> BuildAsync(DuckDbEventStore store, bool append = true)
    {
        if (append)
        {
            var events = new List<LogEvent>();
            for (var hour = Day0; hour < End; hour = hour.AddHours(1))
            {
                events.Add(Event(hour.AddMinutes(10), "api", hour.Hour * 10));
                events.Add(Event(hour.AddMinutes(20), "web", hour.Hour + 1));
            }

            await store.AppendAsync(events, Ct);
        }

        var key = Guid.NewGuid();
        await store.StartRollupAsync(key, Shape.Signature, Day0, cancellationToken: Ct);
        await store.WriteRollupAsync(new RollupWrite(key, Shape, Day0, End, Advance: true), Ct);
        return key;
    }

    private static async Task<IReadOnlyList<object?[]>> FromRollupAsync(DuckDbEventStore store, Guid key, DateTimeOffset from, DateTimeOffset to)
    {
        var query = TqlParser.ParseAggregate(Query + " order by @Service");
        return (await store.AggregateRollupAsync(
            new RollupAggregation
            {
                Key = key,
                Match = RollupMatcher.Match(query, Shape)!,
                Events = new EventAggregation { Query = query, From = from, To = to, Limit = 100 },
                RowsFrom = from,
                RowsTo = to,
            },
            Ct)).Rows;
    }

    private static async Task<IReadOnlyList<object?[]>> FromEventsAsync(DuckDbEventStore store, DateTimeOffset from, DateTimeOffset to) =>
        (await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate(Query + " order by @Service"), From = from, To = to, Limit = 100 }, Ct)).Rows;

    private static LogEvent Event(DateTimeOffset at, string service, int bytes) => new()
    {
        Id = Guid.CreateVersion7(at),
        Timestamp = at,
        IngestedAt = at,
        Level = "Information",
        MessageTemplate = "m",
        Message = "m",
        TemplateHash = 1,
        Service = service,
        Attributes = new Dictionary<string, JsonElement> { ["Bytes"] = JsonSerializer.SerializeToElement(bytes) },
    };
}
