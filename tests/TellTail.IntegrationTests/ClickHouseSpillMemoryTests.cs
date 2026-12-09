using System.Globalization;
using System.Text.Json;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// That a spill limit lowers what a ClickHouse query holds in memory (#317), not only that it writes parts to disk. The
/// conformance spill reruns check results and spill counters on a few spans; these need more rows than every backend
/// should seed, so they run on ClickHouse alone.
/// </summary>
public sealed class ClickHouseSpillMemoryTests(ClickHouseBackend fixture) : IClassFixture<ClickHouseBackend>
{
    // The limit of the runs that spill: well below what the queries hold without one. (A sort's limit is divided among
    // the query's threads, one per core by default, so its files are smaller on a larger server.)
    private const long SpillBytes = 32L * 1024 * 1024;

    // The limit of the runs that don't spill: more than the server has.
    private const long NoSpillBytes = 64L * 1024 * 1024 * 1024;

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_trace_search_that_spills_peaks_below_the_same_search_without_spilling_and_below_default_blocks()
    {
        // 120,000 traces of ten spans: 1.2 million candidate spans for the first-copy step. Its sort spills, but the step
        // still holds a key per span (LIMIT BY) and the search the candidate trace ids, so the peak grows with the spans
        // (#321). Merging its spilled files back in the default 16 MiB blocks, the search peaked above the same search
        // without spilling (464 against 369, 453 against 426, 444 against 361 MiB, #317); in 1 MiB blocks, 55 to 66 % of
        // the default blocks' peak (runs vary by tens of MiB). 4 MiB blocks are reported, not asserted.
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        await SeedAsync(store, Enumerable.Range(1, 120_000).SelectMany(i =>
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            return Enumerable.Range(1, 10).Select(s => Span(trace, s, T0.AddMilliseconds(i), parent: s == 1 ? null : s - 1, $"step {s}"));
        }));
        var search = new TraceSearch { Limit = 101 };

        store.TraceSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, () => store.ListTracesAsync(search, Ct));
        Assert.Equal(0, free.Spill.SortParts + free.Spill.AggregationParts);
        store.TraceSpillBytes = SpillBytes;
        store.SpilledSortBlockBytes = 16L * 1024 * 1024;
        var defaultBlocks = await RunAsync(connectionString, SpillBytes, () => store.ListTracesAsync(search, Ct));
        store.SpilledSortBlockBytes = 4L * 1024 * 1024;
        var middleBlocks = await RunAsync(connectionString, SpillBytes, () => store.ListTracesAsync(search, Ct));
        store.SpilledSortBlockBytes = 1024 * 1024;
        var spill = await RunAsync(connectionString, SpillBytes, () => store.ListTracesAsync(search, Ct));

        AssertSpilled("trace search, 16 MiB blocks", free, defaultBlocks);
        AssertSpilled("trace search, 4 MiB blocks", free, middleBlocks);
        AssertSpilled("trace search, 1 MiB blocks", free, spill);
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes && spill.Spill.MemoryBytes < defaultBlocks.Spill.MemoryBytes * 4 / 5,
            $"without spilling: {free.Spill}; 16 MiB blocks: {defaultBlocks.Spill}; 1 MiB blocks: {spill.Spill}");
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

        AssertSpilled("service operations, 1 MiB blocks", free, spill);
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes / 3, $"without spilling: {free.Spill}; with: {spill.Spill}");
    }

    [Fact]
    public async Task A_flame_graph_of_a_million_stacks_that_spills_peaks_below_the_same_flame_graph_without_spilling()
    {
        // A million stacks, one sample each: the aggregations by stack (the top's, twice, and the totals') hold a row per
        // stack. Reported beside them: the query as it was before #320, whose total and stack count were windows over every
        // stack (OVER (), one partition), which hold a row per stack after the aggregation, spilled or not.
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
        var windows = await RunAsync(connectionString, SpillBytes, () => ScalarAsync(connectionString, WindowedTotals,
            new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = SpillBytes }));

        ClickHouseQueryLog.Note($"ClickHouse flame graph, peak memory without and with a {SpillBytes / (1024 * 1024)} MiB limit, and with the windows before #320",
            $"{free.Spill} | {spill.Spill} | {windows.Spill}");
        Assert.Equal(free.Result, spill.Result);
        Assert.True(spill.Spill.AggregationParts > 0, spill.Spill.ToString());
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes, $"without spilling: {free.Spill}; with: {spill.Spill}");
    }

    // The total and stack count of the flame graph before #320: windows over every stack of the aggregation by stack.
    private const string WindowedTotals =
        """
        SELECT sum(p_sum), max(p_all), max(p_stacks) FROM (
            SELECT stack_id AS p_id, sum(toInt128(value)) AS p_sum, sum(p_sum) OVER () AS p_all, count() OVER () AS p_stacks
            FROM profile_samples WHERE profile_type = 'cpu' AND unit = 'nanoseconds' GROUP BY stack_id
            ORDER BY p_sum DESC, stack_id LIMIT 50000
        )
        """;

    [Fact]
    public async Task A_metric_increase_over_two_million_points_peaks_below_the_same_query_with_windows_from_the_series_start()
    {
        // Two cumulative series of a million points each. A query of increases sorts the points by series and time, then
        // reads each with the one before it: in windows whose frame is that point and the one before (#320). Measured
        // beside it, the same windows with the frame from the series' start, as before #320, which hold every point of the
        // series in memory until its end; and the store's query without and with a spill limit.
        const int points = 1_000_000;
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        foreach (var route in new[] { "/a", "/b" })
        {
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
                    Attributes = new Dictionary<string, JsonElement> { ["route"] = JsonSerializer.SerializeToElement(route) },
                    IngestedAt = T0,
                }).ToList(), Ct);
            }
        }

        var aggregation = new MetricAggregation
        {
            Query = TqlParser.ParseMetric("metric increase(requests) group by route"),
            Type = MetricType.Sum,
            From = T0.AddHours(-1),
            To = T0.AddDays(30),
        };

        store.MetricSpillBytes = NoSpillBytes;
        var free = await RunAsync(connectionString, NoSpillBytes, () => store.QueryMetricAsync(aggregation, Ct));
        store.MetricSpillBytes = SpillBytes;
        var spill = await RunAsync(connectionString, SpillBytes, () => store.QueryMetricAsync(aggregation, Ct));
        var settings = new Dictionary<string, object>
        {
            ["max_bytes_before_external_sort"] = SpillBytes,
            [ClickHouseEventStore.SortRatioSetting] = 0,
            [ClickHouseEventStore.SortBlockSetting] = 1024 * 1024,
        };
        var row = await RunAsync(connectionString, SpillBytes, () => ScalarAsync(connectionString, Increases("ROWS BETWEEN 1 PRECEDING AND CURRENT ROW"), settings));
        var start = await RunAsync(connectionString, SpillBytes, () => ScalarAsync(connectionString, Increases("ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW"), settings));

        ClickHouseQueryLog.Note($"ClickHouse metric increases, peak memory without and with a {SpillBytes / (1024 * 1024)} MiB limit", $"{free.Spill} | {spill.Spill}");
        ClickHouseQueryLog.Note("ClickHouse metric increases' windows, peak memory with the frame from the previous point and from the series' start", $"{row.Spill} | {start.Spill}");
        Assert.Equal(free.Result, spill.Result);
        Assert.Equal(row.Result, start.Result);
        Assert.True(row.Spill.MemoryBytes < start.Spill.MemoryBytes, $"from the previous point: {row.Spill}; from the series' start: {start.Spill}");
    }

    // A sum of increases as the metric queries read them: each point less the one before it in its series (none for its
    // first point), in windows with frame.
    private static string Increases(string frame) =>
        $"""
        SELECT sum(if(m_rn = 1, 0, m_v - m_pv)) FROM (
            SELECT row_number() OVER (PARTITION BY series_id ORDER BY timestamp, ingested_at {frame}) AS m_rn, value AS m_v,
                   lagInFrame(value, 1) OVER (PARTITION BY series_id ORDER BY timestamp, ingested_at {frame}) AS m_pv
            FROM metric_points WHERE name = 'requests' AND type = 'Sum'
        )
        """;

    // Runs sql with settings and returns its first value, as text.
    private static async Task<string> ScalarAsync(string connectionString, string sql, Dictionary<string, object> settings)
    {
        using var client = new ClickHouse.Driver.ClickHouseClient(connectionString);
        return Convert.ToString(await client.ExecuteScalarAsync(sql, null, new ClickHouse.Driver.QueryOptions { CustomSettings = settings }, Ct), CultureInfo.InvariantCulture)!;
    }

    // The runs without and with the limit returned the same, and the one with it wrote sort parts to disk.
    private static void AssertSpilled(string query, (string Result, ClickHouseQueryLog.Spill Spill) free, (string Result, ClickHouseQueryLog.Spill Spill) spill)
    {
        ClickHouseQueryLog.Note($"ClickHouse {query}, peak memory without and with a {SpillBytes / (1024 * 1024)} MiB limit", $"{free.Spill} | {spill.Spill}");
        Assert.Equal(free.Result, spill.Result);
        Assert.True(spill.Spill.SortParts > 0, spill.Spill.ToString());
    }

    // Runs the read and returns its result (as JSON) and its query_log row, found by its spill limit.
    private static async Task<(string Result, ClickHouseQueryLog.Spill Spill)> RunAsync<T>(string connectionString, long spillBytes, Func<Task<T>> read)
    {
        var since = await ClickHouseQueryLog.NowAsync(new ClickHouse.Driver.ClickHouseClient(connectionString), Ct);
        var result = JsonSerializer.Serialize(await read());
        var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(new ClickHouse.Driver.ClickHouseClient(connectionString), since, spillBytes, expected: 1, Ct));
        return (result, spill);
    }

    private async Task<(ClickHouseEventStore Store, string ConnectionString)> OpenAsync()
    {
        var connectionString = fixture.ConnectionString("s" + Guid.NewGuid().ToString("N"));
        return (await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = connectionString }, Ct), connectionString);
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
