using System.Globalization;
using System.Text.Json;
using TellTail.Core.Traces;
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
