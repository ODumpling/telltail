using System.Globalization;
using System.Text.Json;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Query.Sql;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// That a spill limit lowers what a ClickHouse query holds in memory (#317), not only that it writes parts to disk. The
/// conformance spill reruns check results and spill counters on a few spans; these need more rows than every backend
/// should seed, so they run on ClickHouse alone: the oldest release the conformance suite runs on here. The store runs as
/// on a server of 16 cores, whatever this one's (#350): the reads that spill at 32 MiB on 4 threads, as on a CI runner.
/// </summary>
public sealed class ClickHouseSpillMemoryTests(ClickHouseBackend fixture) : ClickHouseSpillMemoryTests<ClickHouseBackend>(fixture)
{
    protected override bool FlameGraphPeaksWellAboveTheLimit => true;

    protected override bool MetricWindowsFromTheSeriesStartCostFarMore => true;

    protected override bool UsageByEventTypeStaysFlat => false;

    protected override (bool LimitByInOrder, bool SpillAggregationsByKeys) ServerSpilling => (false, true);

    protected override bool SpillsCandidateSets => false;

    // 3 runs on 16 cores, 2 on 4 and one on a CI runner (#350): operations 0.457 to 0.465, map 0.543 to 0.639 (0.62 to
    // 0.64 on 4, 0.553 on CI), long root names 0.432 to 0.449; trace search 0.664 to 0.811, reported.
    protected override IReadOnlyDictionary<string, double> ThreadCapPeaks { get; } = new Dictionary<string, double>
    {
        ["service operations"] = 0.54,
        ["service map"] = 0.74,
        ["trace search, long root names"] = 0.52,
    };
}

/// <summary>The same on a current ClickHouse release (see <see cref="CurrentClickHouseBackend"/>; #320).</summary>
public sealed class CurrentClickHouseSpillMemoryTests(CurrentClickHouseBackend fixture) : ClickHouseSpillMemoryTests<CurrentClickHouseBackend>(fixture)
{
    protected override bool FlameGraphPeaksWellAboveTheLimit => false;

    protected override bool MetricWindowsFromTheSeriesStartCostFarMore => false;

    protected override bool UsageByEventTypeStaysFlat => true;

    protected override (bool LimitByInOrder, bool SpillAggregationsByKeys) ServerSpilling => (true, false);

    protected override bool SpillsCandidateSets => true;

    // 3 runs on 16 cores, 2 on 4 and one on a CI runner (#350), all reported: operations 0.511 to 0.532 locally (64 sort
    // files against 128), but 0.758 on CI (64 against 85: the run without the cap wrote fewer files there); map 0.439 to
    // 0.800 (0.478 on CI), trace search 0.823 to 0.879 and long root names 1.000 (one sort stream either way).
    protected override IReadOnlyDictionary<string, double> ThreadCapPeaks { get; } = new Dictionary<string, double>();
}

/// <summary>The memory tests, on the ClickHouse of <typeparamref name="TBackend"/>.</summary>
public abstract class ClickHouseSpillMemoryTests<TBackend>(TBackend fixture) : IClassFixture<TBackend>
    where TBackend : ClickHouseBackend
{
    // The limit of the runs that spill: well below what the queries hold without one. (A sort's limit is divided among
    // the query's threads, one per core by default, so its files are smaller on a larger server.)
    private const long SpillBytes = 32L * 1024 * 1024;

    // The threads (cores) of the large server the tests stand for (#350): the cap's numbers were measured against it.
    private const int LargeServerThreads = 16;

    // The limit of the runs that don't spill: more than the server has.
    private const long NoSpillBytes = 64L * 1024 * 1024 * 1024;

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Whether this release's flame graph of a million stacks must peak well above the spill limit without it (over 3×),
    /// so that the limit must lower the peak: 25.8 does (117 to 121 MiB against 32), and a run that drifts below the
    /// line fails with its numbers instead of quietly asserting less. Where it's false (26.11, 65 to 78 MiB), only the
    /// weak claim gates, whatever a run measures, and the strong comparisons are reported.
    /// </summary>
    protected abstract bool FlameGraphPeaksWellAboveTheLimit { get; }

    /// <summary>
    /// Whether this release's metric increases over two million points, with windows from the series' start (as before
    /// #320), must peak at over 1.5× the same with windows from the previous point: 25.8 does (224.6 against 105.2 to
    /// 108.9 MiB). Where it's false (26.11, where the two cost about the same: 101.3 to 102.7 against 86.5 to 103.0 MiB),
    /// the previous point's frame only mustn't peak more than a tenth above, and the ratio is reported.
    /// </summary>
    protected abstract bool MetricWindowsFromTheSeriesStartCostFarMore { get; }

    /// <summary>
    /// Whether this release's usage breakdown by event type, spilling at the limit, peaks about the same however many
    /// types there are, so that at four million it must peak under half the query before #330 (26.11: 57.2 MiB from 2 to
    /// 8 million types on 4 cores, against 178.1 to 179.4 MiB at four million; 78.7 to 79.7 against 183.7 to 187.7 MiB on
    /// 16 cores). Where it's false (25.8, where merging the spilled sums back grows with the types and the cores, and with
    /// when the aggregation happens to spill), the two can't be told apart by a run: over 36 CI runs it peaked at 0.43 to
    /// 1.25 times that query, 90.1 to 258.8 MiB (#365). It must only peak a tenth under what it takes without spilling
    /// there: 345.5 to 370.2 MiB, and on 16 cores 339 to 380 MiB against 263 to 287 MiB with it.
    /// </summary>
    protected abstract bool UsageByEventTypeStaysFlat { get; }

    /// <summary>
    /// What the store reads from this release at open (#321): whether its LIMIT BY streams over sorted input (26.8 on),
    /// so trace search keeps LIMIT 1 BY for its first copies, and whether its aggregations spill by the query's memory
    /// (before 26.9), so the heavy reads have them spill by their keys.
    /// </summary>
    protected abstract (bool LimitByInOrder, bool SpillAggregationsByKeys) ServerSpilling { get; }

    /// <summary>
    /// Whether this release spills a trace search's candidate trace ids to disk (<c>max_bytes_before_external_set</c>,
    /// from ClickHouse 26.10; #414), so a search with more than fit under its cap runs rather than being refused.
    /// </summary>
    protected abstract bool SpillsCandidateSets { get; }

    /// <summary>
    /// The reads whose peak on a server of 16 cores, spilling at 32 MiB, the thread cap must lower on this release (#350),
    /// each with the most its peak with the cap (4 threads) may be as a share of its peak without it (16): the worst of 3
    /// runs on a 16-core machine, 2 with the server on 4 of its cores and one on a 4-core CI runner × 1.15, rounded up, where that is no
    /// more than 0.8. Those reads must also write at most half the sort files. A read missing here (its worst run × 1.15
    /// over 0.8) is reported, and the cap must only not raise its peak (by a tenth) or its files. Which claims gate is
    /// this pin alone, never a run's measurement; durations are reported.
    /// </summary>
    protected abstract IReadOnlyDictionary<string, double> ThreadCapPeaks { get; }

    [Fact]
    public async Task A_trace_search_that_spills_peaks_below_the_same_search_without_spilling_and_below_its_shape_before_321()
    {
        // 120,000 traces of ten spans: 1.2 million candidate spans for the first-copy step, whose sort spills. Before #321
        // the step was LIMIT 1 BY, which on servers before 26.8 holds a key per span until the query ends, and the
        // aggregation by trace after it, fed by the spilled sort's merge once the query was over its limit, wrote a file
        // per block (about 260) and held part of each merging them back: the search peaked at 295 MiB in 2.4 s on 25.8 (4
        // cores), against 185 MiB in 2.0 s now. The key batches end once the query has grown to twice its limit, which
        // this one passes at 32 MiB; kept throughout, 121 MiB in 0.48 s (353 against 219 MiB, 2.8 s against 0.52, on 16
        // cores). At the default 512 MiB over 10 million spans, where they hold: 1.8 GiB in 20 s before, 720 to 830 MiB
        // in 3 to 3.8 s now (830 MiB in 12.5 s with the window alone). Where LIMIT BY streams
        // over the sorted spans (26.8 on), the step stays it, and the window is reported. In the server's default 16 MiB
        // blocks, a spilled sort's merge holds each file whole (each smaller than a block): 1 MiB blocks peaked at 31 to 60 %
        // of that (#317).
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        Assert.Equal(ServerSpilling, (store.LimitByInOrder, store.SpillAggregationsByKeys));
        // The server's memory limit, from system.server_settings (the default user may read it); the profile sets no cap.
        Assert.True(store.ServerMemoryLimit > 0 && store.QueryMemoryLimit == 0, store.ServerSpilling);
        await SeedAsync(store, Enumerable.Range(1, 120_000).SelectMany(i =>
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            return Enumerable.Range(1, 10).Select(s => Span(trace, s, T0.AddMilliseconds(i), parent: s == 1 ? null : s - 1, $"step {s}"));
        }));
        var search = new TraceSearch { Limit = 101 };
        Task<IReadOnlyList<TraceSummary>> Search() => store.ListTracesAsync(search, Ct);

        store.TraceSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, Search);
        Assert.Equal(0, free.Spill.SortParts + free.Spill.AggregationParts);
        store.TraceSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, Search);
        var uncapped = await UncappedAsync(store, connectionString, Search);
        store.SpilledSortBlockBytes = 16L * 1024 * 1024;
        var defaultBlocks = await RunAsync(connectionString, SpillBytes, Search);
        store.SpilledSortBlockBytes = ClickHouseOptions.DefaultSpilledSortBlockBytes;
        store.LimitByInOrder = !ServerSpilling.LimitByInOrder;
        var otherShape = await RunAsync(connectionString, SpillBytes, Search);
        (store.LimitByInOrder, store.SpillAggregationsByKeys) = (true, false);
        var before = await RunAsync(connectionString, SpillBytes, Search);

        AssertSpilled("trace search", free, spill);
        AssertThreadCap("trace search", free, spill, uncapped);
        AssertSpilled("trace search, 16 MiB blocks", free, defaultBlocks);
        AssertSpilled($"trace search, {(ServerSpilling.LimitByInOrder ? "the window" : "LIMIT 1 BY")} in place of the server's first copies", free, otherShape);
        AssertSpilled("trace search as before #321 (LIMIT 1 BY, aggregations spilling by the query's memory)", free, before);
        ClickHouseQueryLog.Note("ClickHouse trace search, peak against before #321", Ratio(spill.Spill.MemoryBytes, before.Spill.MemoryBytes));
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes && spill.Spill.MemoryBytes < defaultBlocks.Spill.MemoryBytes * 4 / 5,
            $"without spilling: {free.Spill}; 16 MiB blocks: {defaultBlocks.Spill}; 1 MiB blocks: {spill.Spill}");
        if (!ServerSpilling.LimitByInOrder)
        {
            Assert.True(spill.Spill.MemoryBytes < before.Spill.MemoryBytes * 3 / 4, $"before #321: {before.Spill}; now: {spill.Spill}");
        }
    }

    [Fact]
    public async Task A_newest_first_trace_search_reads_its_newest_window_first_and_spills_or_refuses_too_many_candidate_traces()
    {
        // 120,000 traces of ten spans over a day (one every 720 ms), searched newest first up to the end of the data
        // (#349): its last 15 minutes hold 1,250 traces, which fill the page, so the search with windows reads their
        // candidates alone, in one query, against the whole day's without.
        const int traces = 120_000;
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        await SeedAsync(store, Enumerable.Range(1, traces).SelectMany(i =>
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            return Enumerable.Range(1, 10).Select(s => Span(trace, s, T0.AddMilliseconds(720L * i), parent: s == 1 ? null : s - 1, $"step {s}"));
        }));
        var end = T0.AddMilliseconds(720L * traces).AddSeconds(1);
        var search = new TraceSearch { Limit = 101, To = end, Now = end };
        Task<IReadOnlyList<TraceSummary>> Search() => store.ListTracesAsync(search, Ct);

        store.TraceSpillBytes = SpillBytes;
        store.TraceSearchWindows = false;
        var whole = await RunAsync(connectionString, SpillBytes, Search);
        store.TraceSearchWindows = true;
        var windowed = await RunAsync(connectionString, SpillBytes, Search);

        ClickHouseQueryLog.Note($"ClickHouse {await VersionAsync(connectionString)} trace search newest first, 1.2 million spans over a day, peak memory without and with windows",
            $"{whole.Spill} | {windowed.Spill} | memory {Ratio(windowed.Spill.MemoryBytes, whole.Spill.MemoryBytes)}, duration {Ratio(windowed.Spill.DurationMs, whole.Spill.DurationMs)}");
        Assert.Equal(whole.Result, windowed.Result);
        Assert.Equal(Enumerable.Range(traces - 100, 101).Reverse().Select(i => i.ToString("x32", CultureInfo.InvariantCulture)),
            JsonSerializer.Deserialize<TraceSummary[]>(windowed.Result)!.Select(t => t.TraceId));
        Assert.True(windowed.Spill.MemoryBytes < whole.Spill.MemoryBytes / 2, $"without windows: {whole.Spill}; with: {windowed.Spill}");

        // The candidate ids' set, reported: about the smallest max_bytes_in_set that holds the day's (doubling from 1 MiB,
        // then halving the step 4 times). SET_SIZE_LIMIT_EXCEEDED (191) past it, on every release.
        async Task<bool> Fits(long bytes)
        {
            try
            {
                await ScalarAsync(connectionString, "SELECT count() FROM spans WHERE trace_id IN (SELECT trace_id FROM spans)",
                    new Dictionary<string, object> { [ClickHouseEventStore.CandidateSetSetting] = bytes, [ClickHouseEventStore.CandidateSetOverflowSetting] = "throw" });
                return true;
            }
            catch (ClickHouse.Driver.ClickHouseServerException e) when (e.ErrorCode == 191)
            {
                return false;
            }
        }

        var (fails, fits) = (0L, 1L << 20);
        while (!await Fits(fits))
        {
            Assert.True(fits < 1L << 30, "The candidates' set didn't fit in 1 GiB.");
            (fails, fits) = (fits, fits * 2);
        }

        for (var step = 0; step < 4 && fails > 0; step++)
        {
            var middle = (fails + fits) / 2;
            (fails, fits) = await Fits(middle) ? (fails, middle) : (middle, fits);
        }

        ClickHouseQueryLog.Note($"ClickHouse {await VersionAsync(connectionString)} trace search, the set of {traces} candidate trace ids",
            string.Create(CultureInfo.InvariantCulture, $"fits in {fits / 1048576.0:F2} MiB, not in {fails / 1048576.0:F2} MiB: {fits / (double)traces:F0} bytes a trace"));

        // Past TraceSpillBytes, newest first or longest first (newest first, read over the whole range at once, as when no
        // window fills the page): from ClickHouse 26.10 the candidates' set spills to disk once the query holds half of it
        // (a cap of 32 MiB or less; #414), and passes the cap at 16 bytes an id; before, the set is refused
        // (SET_SIZE_LIMIT_EXCEEDED), a 400, the server having rejected the spill settings and run the search again without
        // them.
        store.TraceSearchWindows = false;
        foreach (var sort in (TraceSort[])[TraceSort.Start, TraceSort.Duration])
        {
            Task<IReadOnlyList<TraceSummary>> Sorted() => store.ListTracesAsync(search with { Sort = sort }, Ct);
            store.TraceSpillBytes = fails;
            if (SpillsCandidateSets)
            {
                var spilled = await RunAsync(connectionString, fails, Sorted);
                (store.CandidateSetBytes, store.ExternalSetBytes) = (0, 0);
                var inMemory = await RunAsync(connectionString, fails, Sorted);
                (store.CandidateSetBytes, store.ExternalSetBytes) = (null, null);
                ClickHouseQueryLog.Note($"ClickHouse {await VersionAsync(connectionString)} trace search {sort}, {traces} candidate traces past a {fails / 1048576.0:F2} MiB cap, the set spilled and in memory",
                    $"{spilled.Spill} | {inMemory.Spill} | memory {Ratio(spilled.Spill.MemoryBytes, inMemory.Spill.MemoryBytes)}, duration {Ratio(spilled.Spill.DurationMs, inMemory.Spill.DurationMs)}");
                Assert.Equal(inMemory.Result, spilled.Result);
                Assert.Equal(101, JsonSerializer.Deserialize<TraceSummary[]>(spilled.Result)!.Length);
                Assert.True(spilled.Spill.SetParts > 0 && inMemory.Spill.SetParts == 0, $"spilled: {spilled.Spill}; in memory: {inMemory.Spill}");
            }
            else
            {
                var refused = await Assert.ThrowsAsync<QueryTooLargeException>(Sorted);
                Assert.Equal(ClickHouseEventStore.TooManyTraces, refused.Message);
            }
        }

        // A set spilled while it is built still counts 16 bytes an id against the cap (council r1, r2): at the
        // 1 MiB minimum, spilling at 512 KiB, these 120,000 traces are still refused, the same 400 (26.11 took 50,000 and
        // refused 80,000 so, against 8,000 and 9,000 in memory), after the set spilled (council r3: its parts, in the
        // failed query's row).
        if (SpillsCandidateSets)
        {
            store.TraceSpillBytes = 1L << 20;
            var sent = "";
            store.TraceSearchSent = (id, _) => sent = id;
            var refused = await Assert.ThrowsAsync<QueryTooLargeException>(() => store.ListTracesAsync(search, Ct));
            store.TraceSearchSent = null;
            Assert.Equal(ClickHouseEventStore.TooManyTraces, refused.Message);
            Assert.True(await RefusedSetPartsAsync(connectionString, sent) > 0, $"The refused search {sent} didn't spill its set.");
        }
    }

    [Fact]
    public async Task The_waterfall_of_a_trace_of_millions_of_spans_peaks_lower_with_the_window_than_with_LIMIT_1_BY()
    {
        // A runaway trace (#349): before 26.8, LIMIT 1 BY holds a key per span (a 128-bit hash and a count, in a table that
        // doubles) until the query ends; the window over the sorted copies holds a block or two. It shows where the sort
        // spills, so the merge of its files, not the sorted spans held whole, makes the rest of the peak: on 25.8 (4 CPUs,
        // 32 MiB), 2 million spans, just under the table's doubling (2,097,152 keys), peaked at 200 to 205 MiB with the
        // window against 272 to 274 with LIMIT 1 BY; 2.5 million at 233 to 236 against 614 to 623 (this test: 319 against
        // 642 on a 16-core machine); 4 million at 339 to 350 against 720 to 723. Without spilling (512 MiB), 2 million
        // peaked alike (446 to 458 against 450 to 484 MiB). Where LIMIT BY streams (26.8 on), both are reported.
        const int spans = 2_500_000;
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        var trace = 1.ToString("x32", CultureInfo.InvariantCulture);
        await SeedAsync(store, Enumerable.Range(1, spans).Select(s => Span(trace, s, T0, parent: s == 1 ? null : 1, "op")));
        Task<IReadOnlyList<Span>> Read() => store.GetTraceAsync(trace, cancellationToken: Ct);

        store.TraceSpillBytes = SpillBytes;
        store.LimitByInOrder = false;
        var window = await RunAsync(connectionString, SpillBytes, Read);
        store.LimitByInOrder = true;
        var limitBy = await RunAsync(connectionString, SpillBytes, Read);
        store.LimitByInOrder = ServerSpilling.LimitByInOrder;

        ClickHouseQueryLog.Note($"ClickHouse {await VersionAsync(connectionString)} waterfall of {spans} spans, peak memory with the window and with LIMIT 1 BY, at a {SpillBytes / (1024 * 1024)} MiB limit",
            $"{window.Spill} | {limitBy.Spill} | {(limitBy.Spill.MemoryBytes - window.Spill.MemoryBytes) / (1024.0 * 1024):F1} MiB lower, duration {Ratio(window.Spill.DurationMs, limitBy.Spill.DurationMs)}");
        Assert.Equal(limitBy.Result, window.Result);
        Assert.Equal(Core.Traces.ITraceQuery.MaxSpans, JsonSerializer.Deserialize<Span[]>(window.Result)!.Length);
        if (!ServerSpilling.LimitByInOrder)
        {
            Assert.True(window.Spill.MemoryBytes + (100L << 20) <= limitBy.Spill.MemoryBytes, $"the window: {window.Spill}; LIMIT 1 BY: {limitBy.Spill}");
        }
    }

    [Fact]
    public async Task The_waterfall_of_everyday_traces_takes_about_as_long_with_the_window_as_with_LIMIT_1_BY()
    {
        // #349's rule for the waterfall's first copies before 26.8: the window for every trace if a 10-span trace takes
        // no more than 10 ms longer than with LIMIT 1 BY, and a 10,000-span trace no more than 1.5 times as long (the
        // median of 200 runs after 20 warm-ups, each shape in turn). Reported, not asserted: times are noisy.
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        var version = await VersionAsync(connectionString);
        var small = 1.ToString("x32", CultureInfo.InvariantCulture);
        var large = 2.ToString("x32", CultureInfo.InvariantCulture);
        await SeedAsync(store, Enumerable.Range(1, 10).Select(s => Span(small, s, T0, parent: s == 1 ? null : 1, $"step {s}"))
            .Concat(Enumerable.Range(1, 10_000).Select(s => Span(large, s, T0, parent: s == 1 ? null : 1, $"step {s}"))));
        store.TraceSpillBytes = ClickHouseOptions.DefaultSpillBytes;

        foreach (var (trace, spans) in new[] { (small, 10), (large, 10_000) })
        {
            var times = new Dictionary<bool, List<double>> { [true] = [], [false] = [] };
            for (var run = 0; run < 220; run++)
            {
                foreach (var limitBy in (bool[])[true, false])
                {
                    store.LimitByInOrder = limitBy;
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var read = await store.GetTraceAsync(trace, cancellationToken: Ct);
                    watch.Stop();
                    Assert.Equal(Math.Min(spans, Core.Traces.ITraceQuery.MaxSpans), read.Count);
                    if (run >= 20)
                    {
                        times[limitBy].Add(watch.Elapsed.TotalMilliseconds);
                    }
                }
            }

            static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);
            var (limitByMs, windowMs) = (Median(times[true]), Median(times[false]));
            ClickHouseQueryLog.Note($"ClickHouse {version} waterfall of {spans} spans, median of 200 runs, LIMIT 1 BY against the window",
                string.Create(CultureInfo.InvariantCulture, $"{limitByMs:F2} ms | {windowMs:F2} ms | +{windowMs - limitByMs:F2} ms, {windowMs / limitByMs:F2}×"));
        }

        store.LimitByInOrder = ServerSpilling.LimitByInOrder;
    }

    [Fact]
    public async Task A_service_operations_ranking_that_spills_peaks_at_under_a_third_of_the_same_ranking_without_spilling()
    {
        // 250,000 operations of one service, one request each, whose names (an id, then a 2 KiB query string) make up
        // most of the ranked rows: 500 MiB of names, which the aggregations and the sort spill. Measured on the same data
        // (#317, council r2 and r3): without spilling the query peaks at about 1.5 GiB; spilling at 32 MiB, 404 to 428 MiB
        // (this test) with the ranking's frame the row itself. A copy of the query with the default frame, which keeps every
        // ranked row after the sort, peaked at 688 MiB against 375 MiB for the same copy with the row frame. Not much lower
        // than that: merging each aggregation's spilled files back holds part of each file, and the aggregation by name
        // writes one per block of the deduplication's output (about 260 here) once the query is over its limit (ClickHouse
        // checks the query's memory, not the aggregation's), so the aggregations alone held about 340 MiB in that copy.
        // 16 and 4 MiB blocks are reported, not asserted.
        const int operations = 250_000;
        var queryString = new string('q', 2048);
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        await SeedAsync(store, Enumerable.Range(1, operations).Select(i =>
            Span(i.ToString("x32", CultureInfo.InvariantCulture), 1, T0.AddMilliseconds(i), parent: null, $"GET /items/{i:D7}?{queryString}")));
        var query = new ServicePerformanceQuery { Service = "api", From = T0, To = T0.AddHours(1), Limit = 100, Sort = RequestSort.P95 };

        store.ServicePerformanceSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, () => store.GetOperationsAsync(query, Ct));
        Assert.Equal(0, free.Spill.SortParts + free.Spill.AggregationParts);
        store.ServicePerformanceSpillBytes = SpillBytes;
        foreach (var blockBytes in new[] { 16L, 4L })
        {
            store.SpilledSortBlockBytes = blockBytes * 1024 * 1024;
            AssertSpilled($"service operations, {blockBytes} MiB blocks", free,
                await RunAsync(connectionString, SpillBytes, () => store.GetOperationsAsync(query, Ct)));
        }

        store.SpilledSortBlockBytes = 1024 * 1024;
        var spill = await RunAsync(connectionString, SpillBytes, () => store.GetOperationsAsync(query, Ct));
        var uncapped = await UncappedAsync(store, connectionString, () => store.GetOperationsAsync(query, Ct));
        // Aggregations spilling by the query's memory, on a release whose aggregations don't measure their own (before
        // #321), or in key batches on one that does (which the store doesn't send there: on 26.11 they peaked higher, 394
        // against 303 MiB on 4 cores).
        store.SpillAggregationsByKeys = !ServerSpilling.SpillAggregationsByKeys;
        var otherAggregations = await RunAsync(connectionString, SpillBytes, () => store.GetOperationsAsync(query, Ct));
        store.SpillAggregationsByKeys = ServerSpilling.SpillAggregationsByKeys;

        AssertSpilled("service operations, 1 MiB blocks", free, spill);
        AssertThreadCap("service operations", free, spill, uncapped);
        AssertSpilled($"service operations, aggregations spilling by {(ServerSpilling.SpillAggregationsByKeys ? "the query's memory (before #321)" : "their keys")}", free, otherAggregations);
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes / 3, $"without spilling: {free.Spill}; with: {spill.Spill}");
        if (ServerSpilling.SpillAggregationsByKeys)
        {
            // Where the store sends key batches: throughout (the query's growth stays under the byte threshold of a
            // limit 64 times its own; at twice it, as the store sends, merging the deduplication's spilled files alone
            // passes it here, and the batches end), against spilling by the query's memory. On 25.8 the second wrote 322
            // aggregation files against 61 and peaked at 402 MiB against 304, in 2.9 s against 1.5 (4 cores; 348 files
            // against 81, at about the same peak and time, on 16); at twice the limit, 311 files and 404 MiB in 2.3 s. So
            // the files are asserted, the peak and time reported.
            store.AggregationSpillGrowth = 64;
            var batches = await RunAsync(connectionString, SpillBytes, () => store.GetOperationsAsync(query, Ct));
            AssertSpilled("service operations, key batches throughout", free, batches);
            Assert.True(batches.Spill.AggregationParts < otherAggregations.Spill.AggregationParts / 2, $"before #321: {otherAggregations.Spill}; key batches: {batches.Spill}");
        }
    }

    [Fact]
    public async Task A_service_map_that_spills_peaks_below_the_same_map_without_spilling_and_in_default_blocks()
    {
        // The trace search's 1.2 million spans: the map's first copies (an aggregation by span) and the window over each
        // span's children spill. Spilling at 32 MiB on 4 cores (#321), the map peaked at 1,153 MiB on 25.8 and 1,225 on
        // 26.11 when its window's sort was merged back in the default 16 MiB blocks, above the same map without spilling on
        // 26.11 (1,674 and 850 MiB without), and at 346 to 353 and 488 to 564 MiB in 1 MiB blocks, in about the same time.
        // On 25.8, its aggregations spilling by the query's memory wrote 1,028 files and peaked at 663 MiB in 6.1 s,
        // against 76 files, 353 MiB and 2.1 s in key batches throughout (on 16 cores, 1,106 files against 95, 1,225
        // against 1,171 MiB, 5.7 s against 1.6): the files are asserted, the peak and time reported. The batches as the
        // store sends them end once the query has grown to twice its limit, which merging the spilled sort's files alone
        // passes here (994 files, 668 MiB, 5.9 s); a limit 64 times this one keeps them throughout.
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        await SeedAsync(store, Enumerable.Range(1, 120_000).SelectMany(i =>
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            return Enumerable.Range(1, 10).Select(s => Span(trace, s, T0.AddMilliseconds(i), parent: s == 1 ? null : s - 1, $"step {s}"));
        }));
        var query = new ServiceMapQuery { From = T0, To = T0.AddHours(1) };
        Task<ServiceMap> Map() => store.GetServiceMapAsync(query, Ct);

        store.ServiceMapSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, Map);
        Assert.Equal(0, free.Spill.SortParts + free.Spill.AggregationParts);
        store.ServiceMapSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, Map);
        var uncapped = await UncappedAsync(store, connectionString, Map);
        store.SpilledSortBlockBytes = 0;
        var defaultBlocks = await RunAsync(connectionString, SpillBytes, Map);
        store.SpilledSortBlockBytes = ClickHouseOptions.DefaultSpilledSortBlockBytes;
        store.SpillAggregationsByKeys = !ServerSpilling.SpillAggregationsByKeys;
        var otherAggregations = await RunAsync(connectionString, SpillBytes, Map);
        store.SpillAggregationsByKeys = ServerSpilling.SpillAggregationsByKeys;

        AssertSpilled("service map", free, spill);
        AssertThreadCap("service map", free, spill, uncapped);
        AssertSpilled("service map, default blocks (before #321)", free, defaultBlocks);
        AssertSpilled($"service map, aggregations spilling by {(ServerSpilling.SpillAggregationsByKeys ? "the query's memory (before #321)" : "their keys")}", free, otherAggregations);
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes && spill.Spill.MemoryBytes < defaultBlocks.Spill.MemoryBytes * 3 / 4,
            $"without spilling: {free.Spill}; default blocks: {defaultBlocks.Spill}; 1 MiB blocks: {spill.Spill}");
        if (ServerSpilling.SpillAggregationsByKeys)
        {
            // Where the store sends key batches: throughout, with a limit 64 times this one.
            store.AggregationSpillGrowth = 64;
            var batches = await RunAsync(connectionString, SpillBytes, Map);
            AssertSpilled("service map, key batches throughout", free, batches);
            Assert.True(batches.Spill.AggregationParts < otherAggregations.Spill.AggregationParts / 2, $"before #321: {otherAggregations.Spill}; key batches: {batches.Spill}");
        }
    }

    [Fact]
    public async Task A_trace_search_of_a_few_thousand_traces_with_long_root_names_still_spills_its_aggregation()
    {
        // 6,000 traces of one span whose name is 32 KiB long (192 MiB of names): fewer traces than the aggregation's key
        // batches (10,000), so on a release whose aggregations don't measure their own size it spills by the byte
        // threshold alone, at twice the limit of the query's growth. Council r1 (#321) found the batches as first written,
        // with that threshold at 0, never let such an aggregation become two-level, so it never spilled and held every root
        // name; so would a few operations' quantile states over millions of requests. At 32 MiB on 25.8 (4 cores): 232 MiB
        // in 44 aggregation files, against 500 MiB in none at 0, and 200 MiB before #321 (723 MiB without spilling).
        var name = new string('n', 32 * 1024);
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        await SeedAsync(store, Enumerable.Range(1, 6_000).Select(i =>
            Span(i.ToString("x32", CultureInfo.InvariantCulture), 1, T0.AddMilliseconds(i), parent: null, $"{i:D5} {name}")));
        var search = new TraceSearch { Limit = 101 };
        Task<IReadOnlyList<TraceSummary>> Search() => store.ListTracesAsync(search, Ct);

        store.TraceSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, Search);
        store.TraceSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, Search);
        var uncapped = await UncappedAsync(store, connectionString, Search);
        (store.LimitByInOrder, store.SpillAggregationsByKeys) = (true, false);
        var before = await RunAsync(connectionString, SpillBytes, Search);
        (store.LimitByInOrder, store.SpillAggregationsByKeys) = ServerSpilling;

        AssertSpilled("trace search, long root names", free, spill);
        AssertThreadCap("trace search, long root names", free, spill, uncapped);
        AssertSpilled("trace search, long root names, as before #321", free, before);
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes, $"without spilling: {free.Spill}; with: {spill.Spill}");
        if (ServerSpilling.SpillAggregationsByKeys)
        {
            // Where the store sends key batches (from 26.9 it sends neither shape change, so nothing differs). No memory
            // cap known, or a threshold of 0 would leave no room above the limit and send no batches.
            (store.AggregationSpillGrowth, store.QueryMemoryLimit, store.ServerMemoryLimit) = (0, 0, 0);
            var keysAlone = await RunAsync(connectionString, SpillBytes, Search);
            AssertSpilled("trace search, long root names, key batches alone (council r1)", free, keysAlone);
            Assert.Equal(0, keysAlone.Spill.AggregationParts);
            Assert.True(spill.Spill.AggregationParts > 0 && spill.Spill.MemoryBytes < keysAlone.Spill.MemoryBytes * 3 / 4,
                $"key batches alone: {keysAlone.Spill}; with the byte threshold: {spill.Spill}");
        }
    }

    [Fact]
    public async Task A_flame_graph_of_a_million_stacks_spills_without_peaking_above_the_same_flame_graph_unspilled()
    {
        // A million stacks, one sample each: the aggregations by stack (the top's, twice, and the totals') hold a row per
        // stack. Measured beside them, at the same limit: the query as it was before #320, whose total and stack count were
        // windows over every stack (OVER (), one partition), which hold a row per stack after the aggregation, spilled or not.
        const int stacks = 1_000_000;
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        foreach (var batch in Enumerable.Range(1, stacks).Chunk(25_000))
        {
            await store.AppendAsync(batch.Select(n => new ProfileSample
            {
                Timestamp = T0,
                EndTime = T0,
                Service = "api",
                Type = "cpu",
                Unit = "nanoseconds",
                Stack = ["main", $"f{n:D7}"],
                Value = n,
                ProfileId = "p",
                IngestedAt = T0,
            }).ToList(), Ct);
        }

        var filter = new ProfileFilter { Type = "cpu", Unit = "nanoseconds", From = T0.AddHours(-1), To = T0.AddHours(1) };
        Task<ProfileStacks> Read() => store.ReadStacksAsync(filter, FlameGraph.MaxStacks, FlameGraph.MaxStackSize, Ct);

        store.ProfileSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, Read);
        Assert.Equal(0, free.Spill.SortParts + free.Spill.AggregationParts);
        store.ProfileSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, Read);
        var previous = await RunAsync(connectionString, SpillBytes, () => ScalarAsync(connectionString, PreviousFlameGraph,
            new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = SpillBytes }));

        ClickHouseQueryLog.Note($"ClickHouse flame graph, peak memory without and with a {SpillBytes / (1024 * 1024)} MiB limit, and the query before #320 with it",
            $"{free.Spill} | {spill.Spill} | {previous.Spill}");
        Assert.Equal(free.Result, spill.Result);
        Assert.True(spill.Spill.AggregationParts > 0, spill.Spill.ToString());
        // What the limit guarantees, where the query without it peaks well above the limit (25.8: 117 to 121 MiB): it peaks
        // well below that (80 to 84 MiB), and below the query before #320, by about a fifth (82.5 against 104.9 MiB, 83.7
        // against 108.0), which the comparison allows a tenth over (its windows hold a row per stack, which only shows past
        // millions of stacks). A server that needs little more than the limit anyway (26.11: 65 to 78 MiB without it, 60
        // to 64 MiB with it, in 1,024 parts) has little to lower: there the limit only mustn't raise the peak. Which claims
        // gate is the release's pin alone (FlameGraphPeaksWellAboveTheLimit), never a run's measurement; the strong
        // comparisons are reported where they don't gate. Durations are reported, not asserted.
        if (FlameGraphPeaksWellAboveTheLimit)
        {
            Assert.True(
                free.Spill.MemoryBytes > 3 * SpillBytes,
                $"expected the flame graph without the limit to peak above 3 × {SpillBytes / (1024 * 1024)} MiB on this release: {free.Spill}");
            Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes * 9 / 10, $"without spilling: {free.Spill}; with: {spill.Spill}");
            Assert.True(spill.Spill.MemoryBytes <= previous.Spill.MemoryBytes * 11 / 10, $"before #320: {previous.Spill}; now: {spill.Spill}");
        }
        else
        {
            ClickHouseQueryLog.Note("ClickHouse flame graph, peak with the limit over without it and over the query before #320 (not asserted here)",
                $"{Ratio(spill.Spill.MemoryBytes, free.Spill.MemoryBytes)} | {Ratio(spill.Spill.MemoryBytes, previous.Spill.MemoryBytes)}");
            Assert.True(spill.Spill.MemoryBytes <= free.Spill.MemoryBytes * 21 / 20, $"without spilling: {free.Spill}; with: {spill.Spill}");
        }
    }

    [Fact]
    public async Task A_usage_breakdown_of_four_million_event_types_spills_and_peaks_lower()
    {
        // Four million event types, one event each: the aggregation by type holds a row per type, and spills past the limit.
        // Measured beside it, at the same limit: the query before #330, whose totals and group count were windows over
        // every type (OVER (), one partition), which hold a row per type after the aggregation, spilled or not. Four
        // million, as below about two million the two peak about the same, either ahead by when the aggregation spills
        // (on a CI runner, 2 million types on 25.8: 123.0 MiB against 110.4 MiB before #330).
        const int types = 4_000_000;
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        foreach (var batch in Enumerable.Range(1, types).Chunk(25_000))
        {
            await store.AppendAsync(batch.Select(n => new LogEvent
            {
                Id = Guid.CreateVersion7(T0),
                Timestamp = T0,
                IngestedAt = T0,
                Level = "Information",
                MessageTemplate = $"Type {n:D7} {{Value}}",
                Message = $"Type {n:D7} {n}",
                TemplateHash = (uint)n,
            }).ToList(), Ct);
        }

        var query = new EventUsageQuery { By = UsageGroup.EventType, From = T0.AddHours(-1), To = T0.AddHours(1) };
        Task<EventUsage> Read() => store.UsageAsync(query, Ct);

        store.UsageSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, Read);
        Assert.Equal(0, free.Spill.SortParts + free.Spill.AggregationParts);
        store.UsageSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, Read);
        var previous = await RunAsync(connectionString, SpillBytes, () => ScalarAsync(connectionString, PreviousUsage,
            new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = SpillBytes }));

        ClickHouseQueryLog.Note($"ClickHouse usage by event type, peak memory without and with a {SpillBytes / (1024 * 1024)} MiB limit, and the query before #330 with it",
            $"{free.Spill} | {spill.Spill} | {previous.Spill}");
        Assert.Equal(free.Result, spill.Result);
        var usage = JsonSerializer.Deserialize<JsonElement>(spill.Result);
        Assert.Equal((types, types, 10), (usage.GetProperty("Total").GetProperty("Events").GetInt64(), usage.GetProperty("Groups").GetInt64(), usage.GetProperty("Rows").GetArrayLength()));
        // The largest: the types whose message has a 7-digit value (from 1,000,000), alike in size, so the smallest first.
        Assert.Equal(
            Enumerable.Range(1_000_000, 10).Select(n => $"{n} Type {n:D7} {{Value}}"),
            usage.GetProperty("Rows").EnumerateArray().Select(r => $"{r.GetProperty("Key").GetInt64()} {r.GetProperty("Label").GetString()}"));
        Assert.Equal(JsonSerializer.Serialize($"{types}|{types}"), previous.Result);
        Assert.True(spill.Spill.AggregationParts > 0, spill.Spill.ToString());
        // Which claim gates is the release's pin alone (UsageByEventTypeStaysFlat), never a run's measurement; the ratio is
        // reported either way.
        ClickHouseQueryLog.Note("ClickHouse usage by event type, peak over the query before #330",
            Ratio(spill.Spill.MemoryBytes, previous.Spill.MemoryBytes));
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes * 9 / 10, $"without spilling: {free.Spill}; with: {spill.Spill}");
        if (UsageByEventTypeStaysFlat)
        {
            Assert.True(spill.Spill.MemoryBytes < previous.Spill.MemoryBytes / 2, $"before #330: {previous.Spill}; now: {spill.Spill}");
        }
    }

    // The usage breakdown by event type before #330, as UsageAsync sent it (no time range: every event is in it), counted
    // into one row so that it runs to the end: its totals and group count were windows over every type (OVER (), one
    // partition), which hold a row per type after the aggregation, spilled or not.
    private static readonly string PreviousUsage =
        "SELECT toString(any(u_total_events)) || '|' || toString(any(u_groups)) FROM ("
        + "SELECT u_key, u_events, u_bytes, CAST(sum(u_events) OVER () AS BIGINT) AS u_total_events, "
        + "CAST(sum(u_bytes) OVER () AS BIGINT) AS u_total_bytes, CAST(count(*) OVER () AS BIGINT) AS u_groups, u_label "
        + "FROM (SELECT template_hash AS u_key, CAST(count(*) AS BIGINT) AS u_events, "
        + $"CAST(sum({SqlTranslator.EventBytes(ClickHouseDialect.Instance)}) AS BIGINT) AS u_bytes, min(message_template) AS u_label "
        + "FROM events GROUP BY u_key) AS u ORDER BY u_bytes DESC, u_events DESC, u_key ASC NULLS LAST LIMIT 10)";

    // The flame graph's query before #320, whole (filter, limits and the frames' join as ReadStacksAsync sent them), counted
    // into one row so that it runs to the end: its total and stack count were windows over every stack of the aggregation
    // by stack (OVER (), one partition), which hold a row per stack after the aggregation, spilled or not, in each of
    // the top's two reads.
    private static readonly string PreviousFlameGraph = PreviousFlameGraphQuery();

    private static string PreviousFlameGraphQuery()
    {
        const string Where = "profile_type = 'cpu' AND unit = 'nanoseconds'";
        static string ClampedSum(string sum) =>
            $"toInt64(greatest(least({sum}, toInt128({ProfileSample.MaxValue})), toInt128(-{ProfileSample.MaxValue})))";
        var top =
            $"""
            SELECT p_id, p_sum, p_all, p_stacks, p_size,
                   sum(p_size) OVER (ORDER BY p_sum DESC, p_id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS p_read
            FROM (
                SELECT stack_id AS p_id, sum(toInt128(value)) AS p_sum, toUInt64(max(stack_size)) AS p_size,
                       sum(p_sum) OVER () AS p_all, count() OVER () AS p_stacks
                FROM profile_samples WHERE {Where} GROUP BY stack_id ORDER BY p_sum DESC, stack_id LIMIT {FlameGraph.MaxStacks}
            )
            """;
        return
            $"""
            SELECT count(), sum(p_value), any(p_total), any(p_stacks), sum(length(p_stack)) FROM (
                SELECT {ClampedSum("p_sum")} AS p_value, {ClampedSum("p_all")} AS p_total, p_stacks, p_stack, toInt64(p_read) AS p_read_size, p_found
                FROM ({top}) AS p_top
                LEFT JOIN (
                    SELECT stack_id AS p_frames_id, any(stack) AS p_stack, toUInt8(1) AS p_found FROM profile_samples
                    WHERE {Where} AND stack_id IN (SELECT p_id FROM ({top}) WHERE p_read <= {FlameGraph.MaxStackSize}) GROUP BY stack_id
                ) AS p_frames ON p_top.p_id = p_frames.p_frames_id
                WHERE p_read - p_size <= {FlameGraph.MaxStackSize}
                ORDER BY p_sum DESC, p_id
            )
            """;
    }

    [Fact]
    public async Task A_metric_increase_over_two_million_points_peaks_no_higher_than_the_same_query_with_windows_from_the_series_start()
    {
        // One cumulative series of two million points. A query of increases reads the points by series and time, each
        // with the one before it: in windows whose frame is that point and the one before (#320). Measured beside it, the
        // same query with the frame from the series' start, as before #320, which holds every point of the series in
        // memory until its end; and the store's query without and with a spill limit.
        const int points = 2_000_000;
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        foreach (var batch in Enumerable.Range(0, points).Chunk(25_000))
        {
            await store.AppendAsync(batch.Select(i => new MetricPoint
            {
                Name = "requests",
                Type = MetricType.Sum,
                Temporality = MetricTemporalities.Cumulative,
                Monotonic = true,
                Timestamp = T0.AddSeconds(i),
                StartTime = T0.AddDays(-1),
                Value = i,
                Attributes = new Dictionary<string, JsonElement> { ["route"] = JsonSerializer.SerializeToElement("/a") },
                IngestedAt = T0,
            }).ToList(), Ct);
        }

        var query = TqlParser.ParseMetric("metric increase(requests)");
        var aggregation = new MetricAggregation { Query = query, Type = MetricType.Sum, From = T0.AddHours(-1), To = T0.AddDays(30) };

        store.MetricSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, () => store.QueryMetricAsync(aggregation, Ct));
        store.MetricSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, () => store.QueryMetricAsync(aggregation, Ct));

        // The windows' query as the store's translation writes it (without the range: every point), and with the frame
        // from the series' start; the sort settings the store sends.
        var statement = SqlTranslator.TranslateMetric(query, MetricType.Sum, ClickHouseDialect.Instance, "metric_points", [], "10");
        var parameters = statement.Parameters.ToDictionary(p => p.Name, p => p.Value);
        var settings = new Dictionary<string, object>
        {
            ["max_bytes_before_external_sort"] = SpillBytes,
            [ClickHouseEventStore.SortRatioSetting] = 0,
            [ClickHouseEventStore.SortBlockSetting] = 1024 * 1024,
        };
        Assert.Contains(ISqlDialect.PreviousFrame, statement.Sql, StringComparison.Ordinal);
        var row = await RunAsync(connectionString, SpillBytes, () => ScalarAsync(connectionString, statement.Sql, settings, parameters));
        var start = await RunAsync(connectionString, SpillBytes, () => ScalarAsync(connectionString,
            statement.Sql.Replace(ISqlDialect.PreviousFrame, "ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW", StringComparison.Ordinal), settings, parameters));

        ClickHouseQueryLog.Note($"ClickHouse metric increases, peak memory without and with a {SpillBytes / (1024 * 1024)} MiB limit", $"{free.Spill} | {spill.Spill}");
        ClickHouseQueryLog.Note("ClickHouse metric increases' windows, peak memory with the frame from the previous point and from the series' start", $"{row.Spill} | {start.Spill}");
        Assert.Equal(free.Result, spill.Result);
        Assert.Equal(row.Result, start.Result);
        // The frame from the previous point holds less than the one from the series' start on 25.8: under two thirds of it
        // (105.2 to 108.9 against 224.6 MiB). On 26.11, whose windows hold less, the two cost about the same (86.5 against
        // 101.3 MiB in one run, 103.0 against 102.7 in another), so there it only mustn't peak more than a tenth above,
        // and the ratio is reported. Which claim gates is the release's pin alone (MetricWindowsFromTheSeriesStartCostFarMore).
        var peaks = $"from the previous point: {row.Spill}; from the series' start: {start.Spill}";
        ClickHouseQueryLog.Note("ClickHouse metric increases' windows, peak from the previous point over from the series' start",
            Ratio(row.Spill.MemoryBytes, start.Spill.MemoryBytes));
        if (MetricWindowsFromTheSeriesStartCostFarMore)
        {
            Assert.True(
                row.Spill.MemoryBytes < start.Spill.MemoryBytes * 2 / 3,
                $"expected the windows from the series' start to peak above 1.5 × those from the previous point on this release: {peaks}");
        }
        else
        {
            Assert.True(row.Spill.MemoryBytes <= start.Spill.MemoryBytes * 11 / 10, peaks);
        }
        // The limit saves nothing here (ClickHouse reads the points in order, and the query has no aggregation limit),
        // and costs nothing: no more than a tenth above the same query without it.
        Assert.True(spill.Spill.MemoryBytes <= free.Spill.MemoryBytes * 11 / 10, $"without the limit: {free.Spill}; with: {spill.Spill}");
    }

    [Fact]
    public async Task A_metric_increase_grouped_by_an_attribute_of_200_000_values_is_measured_with_and_without_its_aggregation_limit()
    {
        // 200,000 series (one route each) of ten points: a query of increases grouped by route has as many groups, and
        // keeps its aggregation limit (#320). Reported, not asserted: its peak and time without the limit, with it, and
        // the same query grouped by time alone (no aggregation limit) beside them.
        const int series = 200_000;
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        foreach (var batch in Enumerable.Range(0, series).Chunk(2_500))
        {
            await store.AppendAsync(batch.SelectMany(s => Enumerable.Range(0, 10).Select(i => new MetricPoint
            {
                Name = "requests",
                Type = MetricType.Sum,
                Temporality = MetricTemporalities.Cumulative,
                Monotonic = true,
                Timestamp = T0.AddSeconds(i * 10),
                StartTime = T0.AddDays(-1),
                Value = i,
                Attributes = new Dictionary<string, JsonElement> { ["route"] = JsonSerializer.SerializeToElement($"/r/{s:D6}") },
                IngestedAt = T0,
            })).ToList(), Ct);
        }

        MetricAggregation Query(string text) => new() { Query = TqlParser.ParseMetric(text), Type = MetricType.Sum, From = T0.AddHours(-1), To = T0.AddDays(1), Limit = series };
        var byRoute = Query("metric increase(requests) group by route");
        store.MetricSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, () => store.QueryMetricAsync(byRoute, Ct));
        store.MetricSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, () => store.QueryMetricAsync(byRoute, Ct));
        var byTime = await RunAsync(connectionString, SpillBytes, () => store.QueryMetricAsync(Query("metric increase(requests) group by time(1m)"), Ct));

        ClickHouseQueryLog.Note(
            $"ClickHouse metric increase by an attribute of {series} values, without and with a {SpillBytes / (1024 * 1024)} MiB limit, and by time alone",
            $"{free.Spill} | {spill.Spill} | {byTime.Spill}");
        Assert.Equal(free.Result, spill.Result);
        Assert.Equal((NoSpillBytes, SpillBytes, 0L), (free.Spill.GroupByBytes, spill.Spill.GroupByBytes, byTime.Spill.GroupByBytes));
    }

    [Fact]
    public async Task Migrating_wide_spans_of_overlapping_segments_is_measured()
    {
        // Two span segments over the same minute, 40,000 spans each with about 2 KB of attributes, the second's spans
        // copies of the first's ingested later (a retry), but 2,000 at the same instant with another kind (#320).
        // Copying the second counts each staged row's copies against the first's, already in ClickHouse, by identity (an
        // aggregation that spills): the light key picks the candidates before their heavy columns are read. Reported, not
        // asserted: each step's peak and time (from query_log), and the whole backfill's.
        const int spans = 40_000;
        var dataPath = Path.Combine(Path.GetTempPath(), "telltail-migration-measure-" + Guid.NewGuid().ToString("N"));
        var database = "s" + Guid.NewGuid().ToString("N");
        var connectionString = fixture.ConnectionString(database);
        try
        {
            var padding = new string('p', 2_000);
            Span Wide(int i, DateTimeOffset ingested) => new()
            {
                TraceId = (i / 10).ToString("x32", CultureInfo.InvariantCulture),
                SpanId = i.ToString("x16", CultureInfo.InvariantCulture),
                Name = "op",
                Kind = SpanKinds.Server,
                Start = T0.AddMilliseconds(i),
                DurationNs = 1_000,
                Status = SpanStatuses.Ok,
                Service = "api",
                Attributes = new Dictionary<string, JsonElement>
                {
                    ["i"] = JsonSerializer.SerializeToElement(i),
                    ["pad"] = JsonSerializer.SerializeToElement(padding),
                },
                IngestedAt = ingested,
            };
            using (var embedded = Storage.Embedded.DuckDbEventStore.Open(dataPath))
            {
                foreach (var batch in Enumerable.Range(0, spans).Chunk(10_000))
                {
                    await embedded.AppendAsync(batch.Select(i => Wide(i, T0)).ToList(), Ct);
                }

                await embedded.SealSpansAsync(Ct);
                foreach (var batch in Enumerable.Range(0, spans).Chunk(10_000))
                {
                    await embedded.AppendAsync(batch.Select(i => i % 20 == 0 ? Wide(i, T0) with { Kind = SpanKinds.Client } : Wide(i, T0.AddMinutes(1))).ToList(), Ct);
                }

                await embedded.SealSpansAsync(Ct);
            }

            // The migration creates the database when it opens, so the clock is read through it only after that. After the
            // backfill, the cutover's baseline (PrepareCutOverAsync): each day's rows and fingerprint on both sides, which
            // match. Then, with the copies at the same instant (another kind) deleted in ClickHouse, the baseline again,
            // made to spill (council r4, r5: two-level from the first key, at 1 MiB): the day's fingerprints differ, so it
            // is checked row by row, an aggregation by row identity with a spill limit, and the missing rows copied again.
            const long ForcedSpillBytes = 1024 * 1024;
            using var client = new ClickHouse.Driver.ClickHouseClient(connectionString);
            long since;
            System.Diagnostics.Stopwatch watch;
            Migration.Events.CutOverBaseline baseline, forced;
            IReadOnlyList<ClickHouseQueryLog.Spill> spills;
            var lines = new List<string>();
            using (var migration = await Migration.Events.ClickHouseMigration.OpenAsync(dataPath, connectionString, Ct))
            using (var embedded = Storage.Embedded.DuckDbEventStore.Open(dataPath))
            {
                since = await ClickHouseQueryLog.NowAsync(client, Ct, dispose: false);
                watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
                watch.Stop();
                baseline = await migration.PrepareCutOverAsync([], cancellationToken: Ct, store: embedded);

                await client.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE kind = 'Client' SETTINGS mutations_sync = 1", null, null, Ct);
                var forcedSince = await ClickHouseQueryLog.NowAsync(client, Ct, dispose: false);
                migration.ForceTwoLevelCount = true;
                migration.CountSpillBytes = ForcedSpillBytes;
                forced = await migration.PrepareCutOverAsync([], cancellationToken: Ct, store: embedded);
                spills = await ClickHouseQueryLog.SpillsAsync(client, forcedSince, ForcedSpillBytes, expected: 3, Ct, dispose: false);

                await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
                var parameters = new ClickHouse.Driver.ADO.Parameters.ClickHouseParameterCollection();
                parameters.AddParameter("since", since);
                using var reader = await client.ExecuteReaderAsync(
                    """
                    SELECT multiIf(endsWith(query_id, ':need'), 'copies to make', endsWith(query_id, ':move'), 'move', endsWith(query_id, ':copies'), 'copies',
                                   endsWith(query_id, ':absent'), 'present', endsWith(query_id, ':verdict'), 'check',
                                   endsWith(query_id, ':repair-need'), 'rows to repair', endsWith(query_id, ':repair'), 'repair',
                                   endsWith(query_id, ':verdict-after'), 'check again', 'fingerprints') AS kind,
                           formatReadableSize(memory_usage), query_duration_ms, formatReadableSize(read_bytes)
                    FROM system.query_log
                    WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND toUnixTimestamp64Micro(event_time_microseconds) >= {since:Int64}
                      AND (match(query_id, ':(need|move|copies|absent|verdict|repair-need|repair|verdict-after)$')
                           OR (query LIKE '%sumWithOverflow(sipHash64%' AND query LIKE '%FROM spans WHERE%'))
                    ORDER BY event_time_microseconds
                    """, parameters, null, Ct);
                while (await reader.ReadAsync(Ct))
                {
                    lines.Add($"{reader.GetString(0)}: {reader.GetString(1)}, {reader.GetValue(2)} ms, read {reader.GetString(3)}");
                }
            }

            // The retries are other rows (ingested later), and so are the copies at the same instant (another kind): the
            // day's fingerprints match, nothing to check. Made to differ, the check finds the deleted copies and copies them
            // again, spilling (its count, the rows to repair and the count again; the repair itself aggregates nothing).
            var day = DateOnly.FromDateTime(T0.UtcDateTime);
            Assert.Equal(2L * spans, baseline.ClickHouse["spans"].Values.Sum(p => p.Rows));
            Assert.Empty(baseline.CheckedDays!["spans"]);
            var verdict = Assert.Single(forced.CheckedDays!["spans"]).Value.Verdict;
            Assert.Equal((day, 2L * spans, 2L * spans, 0L, 0L, spans / 20L), (verdict.Day, verdict.Embedded, verdict.ClickHouse, verdict.Duplicates, verdict.Missing, verdict.Inserted));
            Assert.Equal(3, spills.Count);
            Assert.True(spills.Sum(s => s.AggregationParts) > 0, string.Join("; ", spills));
            Assert.Equal(2L * spans, Convert.ToInt64(await client.ExecuteScalarAsync("SELECT count() FROM spans", null, null, Ct), CultureInfo.InvariantCulture));
            Assert.Contains(lines, l => l.StartsWith("fingerprints:", StringComparison.Ordinal));
            Assert.Contains(lines, l => l.StartsWith("repair:", StringComparison.Ordinal));

            ClickHouseQueryLog.Note($"ClickHouse migration of two overlapping segments of {spans} wide spans ({watch.ElapsedMilliseconds} ms in all)", string.Join("; ", lines));
        }
        finally
        {
            if (Directory.Exists(dataPath))
            {
                Directory.Delete(dataPath, recursive: true);
            }
        }
    }

    // The server's version, for the measurements reported.
    private static async Task<string> VersionAsync(string connectionString)
    {
        using var client = new ClickHouse.Driver.ClickHouseClient(connectionString);
        return (string)(await client.ExecuteScalarAsync("SELECT version()", null, null, Ct))!;
    }

    // Runs sql with settings (and parameters) and returns its first value, as text.
    private static async Task<string> ScalarAsync(
        string connectionString, string sql, Dictionary<string, object> settings, IReadOnlyDictionary<string, object>? parameters = null)
    {
        using var client = new ClickHouse.Driver.ClickHouseClient(connectionString);
        var bound = new ClickHouse.Driver.ADO.Parameters.ClickHouseParameterCollection();
        foreach (var (name, value) in parameters ?? new Dictionary<string, object>())
        {
            bound.AddParameter(name, value);
        }

        return Convert.ToString(await client.ExecuteScalarAsync(sql, bound, new ClickHouse.Driver.QueryOptions { CustomSettings = settings }, Ct), CultureInfo.InvariantCulture)!;
    }

    // A ratio of two peaks, to three places, for the measurements reported rather than asserted.
    private static string Ratio(long numerator, long denominator) =>
        ((double)numerator / denominator).ToString("0.000", CultureInfo.InvariantCulture);

    // The runs without and with the limit returned the same, and the one with it wrote sort parts to disk.
    private static void AssertSpilled(string query, (string Result, ClickHouseQueryLog.Spill Spill) free, (string Result, ClickHouseQueryLog.Spill Spill) spill)
    {
        ClickHouseQueryLog.Note($"ClickHouse {query}, peak memory without and with a {SpillBytes / (1024 * 1024)} MiB limit", $"{free.Spill} | {spill.Spill}");
        Assert.Equal(free.Result, spill.Result);
        Assert.True(spill.Spill.SortParts > 0, spill.Spill.ToString());
    }

    // The read again as on a server of LargeServerThreads cores without the cap (#350): the store's cap at that many, on
    // a server of more, sends max_threads = LargeServerThreads, as such a server runs a query by default. A query's
    // streams, and so its spilled sort's files, follow max_threads, not the cores, so this stands for 16 cores on any.
    private static async Task<(string Result, ClickHouseQueryLog.Spill Spill)> UncappedAsync<T>(ClickHouseEventStore store, string connectionString, Func<Task<T>> read)
    {
        var (spillThreads, serverThreads) = (store.SpillThreads, store.ServerThreads);
        (store.SpillThreads, store.ServerThreads) = (LargeServerThreads, LargeServerThreads + 1);
        try
        {
            return await RunAsync(connectionString, SpillBytes, read);
        }
        finally
        {
            (store.SpillThreads, store.ServerThreads) = (spillThreads, serverThreads);
        }
    }

    // The read on a server of LargeServerThreads cores with the cap (at SpillBytes, 4 threads) against without it (#350),
    // as ThreadCapPeaks has it for this release.
    private void AssertThreadCap(
        string query, (string Result, ClickHouseQueryLog.Spill Spill) free, (string Result, ClickHouseQueryLog.Spill Spill) capped,
        (string Result, ClickHouseQueryLog.Spill Spill) uncapped)
    {
        ClickHouseQueryLog.Note($"ClickHouse {query}, peak memory on {LargeServerThreads} threads with the cap and without it, at a {SpillBytes / (1024 * 1024)} MiB limit",
            $"{capped.Spill} | {uncapped.Spill} | memory {Ratio(capped.Spill.MemoryBytes, uncapped.Spill.MemoryBytes)}, duration {Ratio(capped.Spill.DurationMs, uncapped.Spill.DurationMs)}");
        Assert.Equal(free.Result, uncapped.Result);
        Assert.Equal((ClickHouseEventStore.MinSpillThreads, LargeServerThreads), (capped.Spill.Threads, uncapped.Spill.Threads));
        var peaks = $"with the cap: {capped.Spill}; without: {uncapped.Spill}";
        if (ThreadCapPeaks.TryGetValue(query, out var share))
        {
            Assert.True(2 * capped.Spill.SortParts <= uncapped.Spill.SortParts, peaks);
            Assert.True(capped.Spill.MemoryBytes < uncapped.Spill.MemoryBytes * share, $"expected a peak under {share} of the read's without the cap; {peaks}");
        }
        else
        {
            Assert.True(capped.Spill.SortParts <= uncapped.Spill.SortParts, peaks);
            Assert.True(capped.Spill.MemoryBytes <= uncapped.Spill.MemoryBytes * 11 / 10, peaks);
        }
    }

    // Runs the read and returns its result (as JSON) and its query_log row, found by its spill limit.
    private static async Task<(string Result, ClickHouseQueryLog.Spill Spill)> RunAsync<T>(string connectionString, long spillBytes, Func<Task<T>> read)
    {
        using var client = new ClickHouse.Driver.ClickHouseClient(connectionString);
        var since = await ClickHouseQueryLog.NowAsync(client, Ct, dispose: false);
        var result = JsonSerializer.Serialize(await read());
        return (result, Assert.Single(await ClickHouseQueryLog.SpillsAsync(client, since, spillBytes, expected: 1, Ct, dispose: false)));
    }

    // The parts of IN sets a failed query wrote (ExternalSetWritePart in its query_log exception row: 26.11 logs a set
    // refused as it is built, in CreatingSetsTransform, as ExceptionBeforeStart), read again
    // for up to 10 seconds until the row is there.
    private static async Task<long> RefusedSetPartsAsync(string connectionString, string queryId)
    {
        using var client = new ClickHouse.Driver.ClickHouseClient(connectionString);
        var parameters = new ClickHouse.Driver.ADO.Parameters.ClickHouseParameterCollection();
        parameters.AddParameter("id", queryId);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
            var parts = await client.ExecuteScalarAsync(
                """
                SELECT ProfileEvents['ExternalSetWritePart'] FROM system.query_log
                WHERE type IN ('ExceptionBeforeStart', 'ExceptionWhileProcessing') AND query_id = {id:String} LIMIT 1
                """,
                parameters, null, Ct);
            if (parts is not null and not DBNull || waited.Elapsed >= TimeSpan.FromSeconds(10))
            {
                return parts is null or DBNull ? 0 : Convert.ToInt64(parts, CultureInfo.InvariantCulture);
            }

            await Task.Delay(200, Ct);
        }
    }

    private async Task<(ClickHouseEventStore Store, string ConnectionString)> OpenAsync()
    {
        var connectionString = fixture.ConnectionString("s" + Guid.NewGuid().ToString("N"));
        var store = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connectionString }, Ct);
        // The store found the server's threads (#350), and runs as on a server of LargeServerThreads cores, whatever this
        // one's: its reads that spill at SpillBytes are capped at 4 threads (on a server of 4 cores, as before).
        Assert.True(store.ServerThreads > 0, store.ServerSpilling);
        store.ServerThreads = LargeServerThreads;
        // A newest-first trace search reads the whole range in one query, as the tests measure it (#349; their data is
        // older than the windows from now).
        store.TraceSearchWindows = false;
        return (store, connectionString);
    }

    private static async Task SeedAsync(ClickHouseEventStore store, IEnumerable<Span> spans)
    {
        foreach (var batch in spans.Chunk(25_000))
        {
            await store.AppendAsync(batch, Ct);
        }
    }

    private static Span Span(string trace, int id, DateTimeOffset start, int? parent, string name) => new()
    {
        TraceId = trace,
        SpanId = id.ToString("x16", CultureInfo.InvariantCulture),
        ParentSpanId = parent?.ToString("x16", CultureInfo.InvariantCulture),
        Name = name,
        Kind = parent is null ? SpanKinds.Server : SpanKinds.Internal,
        Start = start.AddMilliseconds(id),
        DurationNs = (20 - id) * 1_000_000L,
        Status = SpanStatuses.Unset,
        IngestedAt = T0,
        Service = "api",
    };
}
