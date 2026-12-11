using System.Globalization;
using System.Text.Json;
using ClickHouse.Driver.Utility;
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
        // What the limit guarantees: the query peaks well below itself without it (measured 95 to 107 against 124 to 133
        // MiB, #320). Beside the query before #320 at this size it peaks about the same (104 against 106 MiB, either way by
        // a percent or two between runs): its windows hold a row per stack, which only shows past millions of stacks, so
        // that comparison allows a tenth. Durations are reported, not asserted.
        Assert.True(spill.Spill.MemoryBytes < free.Spill.MemoryBytes * 9 / 10, $"without spilling: {free.Spill}; with: {spill.Spill}");
        Assert.True(spill.Spill.MemoryBytes <= previous.Spill.MemoryBytes * 11 / 10, $"before #320: {previous.Spill}; now: {spill.Spill}");
    }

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
    public async Task A_metric_increase_over_two_million_points_peaks_below_the_same_query_with_windows_from_the_series_start()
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
        // Measured over two series of a million points: 66.7 against 89.3 MiB (#320); one series holds twice as many.
        Assert.True(row.Spill.MemoryBytes < start.Spill.MemoryBytes * 85 / 100, $"from the previous point: {row.Spill}; from the series' start: {start.Spill}");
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
        // Copying the second checks its staged rows against the first's, already in ClickHouse: the light key picks the
        // candidates before the key's heavy columns are read. Reported, not asserted: each move's and count's peak and
        // time (from query_log), and the whole backfill's.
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
                since = await ClickHouseQueryLog.NowAsync(client, Ct);
                watch = System.Diagnostics.Stopwatch.StartNew();
                Assert.Equal(2, await migration.BackfillAsync(cancellationToken: Ct));
                watch.Stop();
                baseline = await migration.PrepareCutOverAsync([], cancellationToken: Ct, store: embedded);

                await client.ExecuteNonQueryAsync("ALTER TABLE spans DELETE WHERE kind = 'Client' SETTINGS mutations_sync = 1", null, null, Ct);
                var forcedSince = await ClickHouseQueryLog.NowAsync(client, Ct);
                migration.ForceTwoLevelCount = true;
                migration.CountSpillBytes = ForcedSpillBytes;
                forced = await migration.PrepareCutOverAsync([], cancellationToken: Ct, store: embedded);
                spills = await ClickHouseQueryLog.SpillsAsync(client, forcedSince, ForcedSpillBytes, expected: 3, Ct, dispose: false);

                await client.ExecuteNonQueryAsync("SYSTEM FLUSH LOGS", null, null, Ct);
                var parameters = new ClickHouse.Driver.ADO.Parameters.ClickHouseParameterCollection();
                parameters.AddParameter("since", since);
                using var reader = await client.ExecuteReaderAsync(
                    """
                    SELECT multiIf(endsWith(query_id, 'move'), 'move', endsWith(query_id, 'copies'), 'copies', endsWith(query_id, 'verdict'), 'check',
                                   endsWith(query_id, 'repair'), 'repair', endsWith(query_id, 'verdict-after'), 'check again',
                                   query LIKE 'SELECT count() FROM spans WHERE%', 'present', 'fingerprints') AS kind,
                           formatReadableSize(memory_usage), query_duration_ms, formatReadableSize(read_bytes)
                    FROM system.query_log
                    WHERE type = 'QueryFinish' AND current_database = currentDatabase() AND toUnixTimestamp64Micro(event_time_microseconds) >= {since:Int64}
                      AND (endsWith(query_id, 'move') OR endsWith(query_id, 'copies') OR endsWith(query_id, 'verdict') OR endsWith(query_id, 'repair')
                           OR endsWith(query_id, 'verdict-after') OR query LIKE 'SELECT count() FROM spans WHERE%'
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
            // again, spilling (its count, the repair's keys and the count again).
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
        using var client = new ClickHouse.Driver.ClickHouseClient(connectionString);
        var since = await ClickHouseQueryLog.NowAsync(client, Ct);
        var result = JsonSerializer.Serialize(await read());
        return (result, Assert.Single(await ClickHouseQueryLog.SpillsAsync(client, since, spillBytes, expected: 1, Ct, dispose: false)));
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
