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
    // The limit of the runs that spill: well below what the queries hold without one, and, shared among the CI runner's
    // four threads, still many times a spilled block, so that the sort's merge of its files back holds little.
    private const long SpillBytes = 32L * 1024 * 1024;

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z", CultureInfo.InvariantCulture);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_trace_search_that_spills_peaks_at_under_four_fifths_of_the_memory_without_a_limit()
    {
        // 120,000 traces of ten spans: 1.2 million candidate spans for the first-copy step. Its sort spills, but the step
        // still holds a key per span (LIMIT BY) and the search the candidate trace ids, so the peak grows with the spans
        // (#321): this checks that spilling lowers it, which with the merge of spilled files in default blocks it didn't.
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        await SeedAsync(store, Enumerable.Range(1, 120_000).SelectMany(i =>
        {
            var trace = i.ToString("x32", CultureInfo.InvariantCulture);
            return Enumerable.Range(1, 10).Select(s => Span(trace, s, T0.AddMilliseconds(i), parent: s == 1 ? null : s - 1, $"step {s}"));
        }));
        var search = new TraceSearch { Limit = 101 };

        var free = await RunAsync(connectionString, store.TraceSpillBytes, () => store.ListTracesAsync(search, Ct));
        var spillBytes = store.TraceSpillBytes;
        store.TraceSpillBytes = SpillBytes;
        try
        {
            var spill = await RunAsync(connectionString, SpillBytes, () => store.ListTracesAsync(search, Ct));
            AssertSpilled("trace search", free, spill);
            Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes * 4 / 5, $"without a limit: {free.Spill}; with: {spill.Spill}");
        }
        finally
        {
            store.TraceSpillBytes = spillBytes;
        }
    }

    [Fact]
    public async Task A_service_operations_ranking_that_spills_holds_less_than_half_its_names()
    {
        // 250,000 operations of one service, one request each, whose names (an id, then a 2 KiB query string) make up
        // most of the ranked rows: 500 MiB of names, which the aggregations and the sort spill. A ranking window that kept
        // its partition (the default frame) would hold them all after the sort.
        const int operations = 250_000;
        var queryString = new string('q', 2048);
        var (store, connectionString) = await OpenAsync();
        using var _ = store;
        await SeedAsync(store, Enumerable.Range(1, operations).Select(i =>
            Span(i.ToString("x32", CultureInfo.InvariantCulture), 1, T0.AddMilliseconds(i), parent: null, $"GET /items/{i:D7}?{queryString}")));
        var nameBytes = operations * (long)(19 + queryString.Length);
        var query = new ServicePerformanceQuery { Service = "api", From = T0, To = T0.AddHours(1), Limit = 100, Sort = RequestSort.P95 };

        var free = await RunAsync(connectionString, store.ServicePerformanceSpillBytes, () => store.GetOperationsAsync(query, Ct));
        var spillBytes = store.ServicePerformanceSpillBytes;
        store.ServicePerformanceSpillBytes = SpillBytes;
        try
        {
            var spill = await RunAsync(connectionString, SpillBytes, () => store.GetOperationsAsync(query, Ct));
            AssertSpilled("service operations", free, spill);
            Assert.True(spill.Spill.MemoryBytes < nameBytes / 2 && spill.Spill.MemoryBytes < free.Spill.MemoryBytes / 2,
                $"names: {nameBytes / (1024 * 1024)} MiB; without a limit: {free.Spill}; with: {spill.Spill}");
        }
        finally
        {
            store.ServicePerformanceSpillBytes = spillBytes;
        }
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
