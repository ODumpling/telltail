using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Traces;
using TellTail.Storage.ClickHouse;
using static TellTail.Server.ServicePerformanceEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Service performance (<c>GET /api/traces/services</c> and the per-service endpoints): which spans are requests, both
/// periods' counts, error rates and percentiles, the sort orders, the latency histogram and the series.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static string PerformanceRange => $"from={Uri.EscapeDataString(T0.ToString("O"))}&to={Uri.EscapeDataString(T0.AddHours(1).ToString("O"))}";

    private Task<Dataset> PerformanceDatasetAsync()
    {
        const string Orders = "GET /orders";
        static Span Request(string trace, string id, DateTimeOffset start, int ms, string name = Orders, string? service = "api",
            string kind = SpanKinds.Server, string? parent = null, string status = SpanStatuses.Unset) =>
            Span(trace, id, start, ms, parent: parent, name: name, service: service, kind: kind, status: status);

        // The range is [T0, T0 + 1 h), the previous period [T0 - 1 h, T0).
        return Backend.DatasetAsync("service-performance",
            new[]
            {
                // api, in the range: GET /orders 10, 20 (failed), 30 ms as roots and 40 ms as a server span whose parent
                // (another service's) isn't stored; an internal root (cron tick, 5 ms) and a span naming itself as its
                // parent (self, 1 ms).
                Request("a0000000000000000000000000000001", "0000000000000001", T0.AddMinutes(1), 10),
                Request("a0000000000000000000000000000002", "0000000000000002", T0.AddMinutes(2), 20, status: SpanStatuses.Error),
                Request("a0000000000000000000000000000003", "0000000000000003", T0.AddMinutes(3), 30),
                Request("a0000000000000000000000000000004", "0000000000000004", T0.AddMinutes(4), 40, parent: "00000000000000ff"),
                Request("a0000000000000000000000000000005", "0000000000000005", T0.AddMinutes(5), 5, name: "cron tick", kind: SpanKinds.Internal),
                Request("a0000000000000000000000000000006", "0000000000000006", T0.AddMinutes(5).AddSeconds(30), 1, name: "self", kind: SpanKinds.Internal, parent: "0000000000000006"),
                // Not requests: an internal, a client and a producer child of a request.
                Request("a0000000000000000000000000000001", "0000000000000011", T0.AddMinutes(1), 3, name: "load", kind: SpanKinds.Internal, parent: "0000000000000001"),
                Request("a0000000000000000000000000000001", "0000000000000012", T0.AddMinutes(1), 2, name: "SELECT", kind: SpanKinds.Client, parent: "0000000000000001"),
                Request("a0000000000000000000000000000001", "0000000000000013", T0.AddMinutes(1), 2, name: "publish", kind: SpanKinds.Producer, parent: "0000000000000001"),
            },
            new[]
            {
                // worker: a consumer span under api's producer span.
                Request("a0000000000000000000000000000001", "0000000000000021", T0.AddMinutes(1), 100, name: "process order", service: "worker", kind: SpanKinds.Consumer, parent: "0000000000000013"),
                // db sends no kinds: its root counts, its child doesn't.
                Request("b0000000000000000000000000000001", "0000000000000031", T0.AddMinutes(10), 2, name: "query", service: "db", kind: SpanKinds.Unspecified),
                Request("b0000000000000000000000000000001", "0000000000000032", T0.AddMinutes(10), 1, name: "parse", service: "db", kind: SpanKinds.Unspecified, parent: "0000000000000031"),
                // A request without a service.
                Request("b0000000000000000000000000000002", "0000000000000041", T0.AddMinutes(20), 1, name: "GET /", service: null),
                // The previous period: api's GET /orders at its very start (failed), and GET /legacy; a service only there.
                Request("c0000000000000000000000000000001", "0000000000000051", T0.AddHours(-1), 50, status: SpanStatuses.Error),
                Request("c0000000000000000000000000000002", "0000000000000052", T0.AddMinutes(-30), 8, name: "GET /legacy"),
                Request("c0000000000000000000000000000003", "0000000000000053", T0.AddMinutes(-10), 7, name: "GET /old", service: "legacy"),
                // Outside both periods: just before the previous one, and at the end of the range.
                Request("c0000000000000000000000000000004", "0000000000000054", T0.AddHours(-1).AddTicks(-10), 900),
                Request("c0000000000000000000000000000005", "0000000000000055", T0.AddHours(1), 900),
            },
            new[]
            {
                // A copy of the 10 ms request stored again later (a retried export) counts once, as the first copy.
                Request("a0000000000000000000000000000001", "0000000000000001", T0.AddMinutes(1), 999) with { IngestedAt = T0.AddDays(1) },
            });
    }

    [Fact]
    public async Task Service_performance_counts_requests_per_service_in_both_periods()
    {
        var data = await PerformanceDatasetAsync();

        var services = await PerformanceAsync<ServicesDto>(data, "/api/traces/services?" + PerformanceRange);

        Assert.False(services.Truncated);
        Assert.Equal((T0, T0.AddHours(1), T0.AddHours(-1)), (services.From, services.To, services.PreviousFrom));
        Assert.Equal(
            ["api 6/1 (2/1)", "(none) 1/0 (0/0)", "db 1/0 (0/0)", "worker 1/0 (0/0)", "legacy 0/0 (1/0)"],
            services.Services.Select(s => $"{s.Name ?? "(none)"} {s.Current.Requests}/{s.Current.Errors} ({s.Previous.Requests}/{s.Previous.Errors})"));

        // api: 1, 5, 10, 20, 30 and 40 ms, interpolated between ranks.
        var api = services.Services[0];
        AssertNear([6 / 3600.0, 1 / 6.0, 15e6, 37.5e6, 39.5e6],
            [api.Current.Rate, api.Current.ErrorRate, api.Current.P50Ns, api.Current.P95Ns, api.Current.P99Ns]);
        // The previous period: 8 and 50 ms.
        AssertNear([0.5, 29e6, 49.58e6], [api.Previous.ErrorRate, api.Previous.P50Ns, api.Previous.P99Ns]);
        // Without requests in a period, no error rate or percentiles.
        var legacy = services.Services[^1];
        Assert.Equal((0d, null, null), (legacy.Current.Rate, legacy.Current.ErrorRate, legacy.Current.P50Ns));
        AssertNear([7e6], [legacy.Previous.P95Ns]);

        // Sorted by a percentile, the slowest first: worker (100 ms) and api (37.5 ms) before db and the service-less span.
        var slowest = await PerformanceAsync<ServicesDto>(data, "/api/traces/services?sort=P95&" + PerformanceRange);
        Assert.Equal(["worker", "api", "db", null, "legacy"], slowest.Services.Select(s => s.Name));

        // ClickHouse: the same numbers when the aggregations spill to disk.
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            var spillBytes = clickHouse.ServicePerformanceSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.ServicePerformanceSpillBytes = 1;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                Assert.Equal(
                    JsonSerializer.Serialize(services),
                    JsonSerializer.Serialize(await PerformanceAsync<ServicesDto>(data, "/api/traces/services?" + PerformanceRange)));
            }
            finally
            {
                clickHouse.ServicePerformanceSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            // The rerun spilled (it compares results only, so it would pass with nothing spilled): its one query wrote
            // aggregation parts to disk, and set the ranking sort's limit and ratio too (its limit is divided across the
            // query's streams, so 1 byte is 0 in each, which is off: A_services_thousands_of_operations_rank_the_same_when_their_sort_spills
            // checks that it spills).
            var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, spillBytes: 1, expected: 1, Ct));
            Assert.True(spill.AggregationParts > 0 && spill.SortBytes == 1 && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString());
        }
    }

    [Theory]
    [InlineData("", "GET /orders 4/1 (1/1), cron tick 1/0 (0/0), self 1/0 (0/0), GET /legacy 0/0 (1/0)")]
    [InlineData("requests", "GET /orders 4/1 (1/1), cron tick 1/0 (0/0), self 1/0 (0/0), GET /legacy 0/0 (1/0)")]
    [InlineData("p95", "GET /orders 4/1 (1/1), cron tick 1/0 (0/0), self 1/0 (0/0), GET /legacy 0/0 (1/0)")]
    [InlineData("errorRate", "GET /orders 4/1 (1/1), cron tick 1/0 (0/0), self 1/0 (0/0), GET /legacy 0/0 (1/0)")]
    [InlineData("p50", "GET /orders 4/1 (1/1), cron tick 1/0 (0/0), self 1/0 (0/0), GET /legacy 0/0 (1/0)")]
    public async Task Service_performance_lists_a_services_operations(string sort, string expected)
    {
        var data = await PerformanceDatasetAsync();

        var operations = await PerformanceAsync<OperationsDto>(data, $"/api/traces/services/api/operations?sort={sort}&{PerformanceRange}");

        Assert.Equal(("api", false), (operations.Service, operations.Truncated));
        Assert.Equal(expected, string.Join(", ", operations.Operations.Select(o =>
            $"{o.Name} {o.Current.Requests}/{o.Current.Errors} ({o.Previous.Requests}/{o.Previous.Errors})")));
        // The service's own numbers alongside.
        Assert.Equal(("api", 6L, 1L, 2L), (operations.Total.Name, operations.Total.Current.Requests, operations.Total.Current.Errors, operations.Total.Previous.Requests));
        AssertNear([37.5e6], [operations.Total.Current.P95Ns]);
        var orders = operations.Operations[0].Current;
        AssertNear([25e6, 38.5e6, 39.7e6], [orders.P50Ns, orders.P95Ns, orders.P99Ns]);
    }

    [Fact]
    public async Task Service_performance_sorts_ties_by_previous_requests_then_name_and_limits_rows()
    {
        var data = await PerformanceDatasetAsync();

        // By errors: GET /orders (1), then the rest without errors by previous requests (none), then by name.
        var byErrors = await PerformanceAsync<OperationsDto>(data, $"/api/traces/services/api/operations?sort=errors&{PerformanceRange}");
        Assert.Equal(["GET /orders", "cron tick", "self", "GET /legacy"], byErrors.Operations.Select(o => o.Name));
        // p99: cron tick (5 ms) before self (1 ms).
        var byP99 = await PerformanceAsync<OperationsDto>(data, $"/api/traces/services/api/operations?sort=p99&limit=3&{PerformanceRange}");
        Assert.Equal(["GET /orders", "cron tick", "self"], byP99.Operations.Select(o => o.Name));
        Assert.True(byP99.Truncated);
        Assert.Null(byP99.Selected);

        // A service without requests has no operations, and no numbers.
        var none = await PerformanceAsync<OperationsDto>(data, $"/api/traces/services/nothing/operations?{PerformanceRange}");
        Assert.Empty(none.Operations);
        Assert.Equal(("nothing", 0L, 0L, null), (none.Total.Name, none.Total.Current.Requests, none.Total.Previous.Requests, none.Total.Current.P50Ns));

        var invalid = await data.Client.GetAsync($"/api/traces/services?sort=latency&{PerformanceRange}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var backwards = await data.Client.GetAsync($"/api/traces/services?from={Uri.EscapeDataString(T0.ToString("O"))}&to={Uri.EscapeDataString(T0.ToString("O"))}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, backwards.StatusCode);
    }

    [Fact]
    public async Task Service_performance_gives_the_selected_operations_numbers_whether_listed_or_not()
    {
        var data = await PerformanceDatasetAsync();
        var operations = (string operation, string query) =>
            PerformanceAsync<OperationsDto>(data, $"/api/traces/services/api/operations?operation={Uri.EscapeDataString(operation)}&{query}{PerformanceRange}");

        // Cut off by the limit: still its numbers, and neither it nor the total counts toward the limit.
        var cut = await operations("GET /legacy", "limit=2&");
        Assert.Equal(("GET /orders, cron tick", true), (string.Join(", ", cut.Operations.Select(o => o.Name)), cut.Truncated));
        Assert.Equal(("GET /legacy", 0L, 1L), (cut.Selected!.Name, cut.Selected.Current.Requests, cut.Selected.Previous.Requests));
        AssertNear([8e6], [cut.Selected.Previous.P50Ns]);
        Assert.Equal(("api", 6L, 2L), (cut.Total.Name, cut.Total.Current.Requests, cut.Total.Previous.Requests));

        // Listed: the same numbers as its row.
        var listed = await operations("GET /orders", "");
        Assert.Equal(JsonSerializer.Serialize(listed.Operations[0]), JsonSerializer.Serialize(listed.Selected));
        Assert.Equal(4, listed.Operations.Count);

        // Without requests in either period (or another service's), none; a blank operation is every operation.
        Assert.Null((await operations("process order", "")).Selected);
        var blank = await operations("", "");
        Assert.Null(blank.Selected);
        Assert.Equal(4, blank.Operations.Count);
        var latency = await PerformanceAsync<LatencyDto>(data, $"/api/traces/services/api/latency?operation=&{PerformanceRange}");
        Assert.Equal((null, 6), (latency.Operation, latency.Buckets.Count));
        var series = await PerformanceAsync<SeriesDto>(data, $"/api/traces/services/api/series?operation=&{PerformanceRange}");
        Assert.Equal((null, 5), (series.Operation, series.Points.Count));

        // ClickHouse: the same numbers when the aggregation (and its grouping sets) spills to disk.
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            var spillBytes = clickHouse.ServicePerformanceSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.ServicePerformanceSpillBytes = 1;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                Assert.Equal(JsonSerializer.Serialize(cut), JsonSerializer.Serialize(await operations("GET /legacy", "limit=2&")));
            }
            finally
            {
                clickHouse.ServicePerformanceSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            // The rerun spilled (it compares results only, so it would pass with nothing spilled): its one query wrote
            // aggregation parts to disk, and set the ranking sort's limit and ratio too.
            var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, spillBytes: 1, expected: 1, Ct));
            Assert.True(spill.AggregationParts > 0 && spill.SortBytes == 1 && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString());
        }
    }

    [Fact]
    public async Task A_services_thousands_of_operations_rank_the_same_when_their_sort_spills()
    {
        // 5,000 operations of api (an id in each name), each one request in the range (10 to 59 ms, one in ten failing),
        // every other one a request in the previous period too: the ranking sorts 5,000 rows.
        const int names = 5000;
        var data = Backend.New();
        await Backend.SeedAsync(data, Enumerable.Range(1, names).SelectMany(i =>
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"GET /items/{i:D5}");
            var current = Span(i.ToString("x32", CultureInfo.InvariantCulture), "0000000000000001", T0.AddMilliseconds(i), 10 + (i % 50),
                name: name, status: i % 10 == 0 ? SpanStatuses.Error : SpanStatuses.Unset);
            return i % 2 == 0
                ? new[] { current, Span((names + i).ToString("x32", CultureInfo.InvariantCulture), "0000000000000002", T0.AddMinutes(-30).AddMilliseconds(i), 5, name: name) }
                : [current];
        }).ToArray());
        var query = $"/api/traces/services/api/operations?sort=p95&limit=100&operation={Uri.EscapeDataString("GET /items/00001")}&{PerformanceRange}";

        var operations = await PerformanceAsync<OperationsDto>(data, query);

        // The slowest (59 ms: every name whose number ends in 49 or 99, none of them in the previous period) by name; the
        // selected one past the limit; the service's numbers.
        Assert.Equal(
            Enumerable.Range(1, names).Where(i => i % 50 == 49).Select(i => string.Create(CultureInfo.InvariantCulture, $"GET /items/{i:D5} 1/0 (0/0)")),
            operations.Operations.Select(o => $"{o.Name} {o.Current.Requests}/{o.Current.Errors} ({o.Previous.Requests}/{o.Previous.Errors})"));
        Assert.True(operations.Truncated);
        Assert.Equal(("GET /items/00001", 1L, 0L), (operations.Selected!.Name, operations.Selected.Current.Requests, operations.Selected.Previous.Requests));
        Assert.Equal((5000L, 500L, 2500L), (operations.Total.Current.Requests, operations.Total.Current.Errors, operations.Total.Previous.Requests));

        // ClickHouse: the same operations when the ranking's sort spills to disk. Its limit is divided across the query's
        // streams (one per thread), so at 64 KiB each stream still has a limit (1 byte would be 0, which is off), and the
        // ranked rows (5,000, each with two quantile arrays: well over 64 KiB) pass it in every stream that has them.
        if (data.Traces is ClickHouseEventStore clickHouse)
        {
            const long sortSpillBytes = 64 * 1024;
            var spillBytes = clickHouse.ServicePerformanceSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
            clickHouse.ServicePerformanceSpillBytes = sortSpillBytes;
            clickHouse.ForceTwoLevelAggregation = true;
            try
            {
                Assert.Equal(JsonSerializer.Serialize(operations), JsonSerializer.Serialize(await PerformanceAsync<OperationsDto>(data, query)));
            }
            finally
            {
                clickHouse.ServicePerformanceSpillBytes = spillBytes;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            // The sort wrote parts to disk, though the query used nowhere near the server's memory: it set the sort's limit
            // and turned off the wait for a ratio of the server's memory (max_bytes_ratio_before_external_sort; a server
            // without that setting, before ClickHouse 24.12, spills at the limit alone).
            var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, sortSpillBytes, expected: 1, Ct));
            Assert.True(spill.SortParts > 0, spill.ToString());
            Assert.True(spill.SortBytes == sortSpillBytes && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString());
            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} service operations, ranking sort spilling", spill.ToString());
        }
    }

    [Fact]
    public async Task Service_performance_defaults_to_now_in_whole_milliseconds()
    {
        var data = await PerformanceDatasetAsync();

        // The panels send the range back as JavaScript dates (milliseconds): they then read exactly the list's window.
        var operations = await PerformanceAsync<OperationsDto>(data, "/api/traces/services/api/operations");

        Assert.Equal(0, operations.To.UtcTicks % TimeSpan.TicksPerMillisecond);
        Assert.Equal(operations.To - TimeSpan.FromHours(1), operations.From);
    }

    [Fact]
    public async Task Service_performance_histograms_latency_in_log_buckets_for_both_periods()
    {
        var data = await PerformanceDatasetAsync();

        var service = await PerformanceAsync<LatencyDto>(data, $"/api/traces/services/api/latency?{PerformanceRange}");
        Assert.Equal(
            ["1-2 ms 1/0", "2-5 ms 0/0", "5-10 ms 1/1", "10-20 ms 1/0", "20-50 ms 3/0", "50-100 ms 0/1"],
            service.Buckets.Select(Bucket));
        Assert.Null(service.Operation);

        // One operation (its name escaped in the query string).
        var orders = await PerformanceAsync<LatencyDto>(data, $"/api/traces/services/api/latency?operation={Uri.EscapeDataString("GET /orders")}&{PerformanceRange}");
        Assert.Equal("GET /orders", orders.Operation);
        Assert.Equal(["10-20 ms 1/0", "20-50 ms 3/0", "50-100 ms 0/1"], orders.Buckets.Select(Bucket));

        var none = await PerformanceAsync<LatencyDto>(data, $"/api/traces/services/api/latency?operation=missing&{PerformanceRange}");
        Assert.Empty(none.Buckets);

        // The trace search a bucket links to (@Duration in milliseconds, min inclusive, max exclusive) finds its requests'
        // traces, a request on a bound in the bucket it starts.
        foreach (var (bucket, traces) in new[]
        {
            (service.Buckets[2], new[] { "a0000000000000000000000000000005" }),
            (service.Buckets[3], ["a0000000000000000000000000000001"]),
            (service.Buckets[4], ["a0000000000000000000000000000002", "a0000000000000000000000000000003", "a0000000000000000000000000000004"]),
        })
        {
            var filter = string.Create(CultureInfo.InvariantCulture, $"@Service = 'api' and @Duration >= {bucket.MinNs / 1e6:R} and @Duration < {bucket.MaxNs!.Value / 1e6:R}");
            var list = await ListTracesAsync(data, filter, "&" + PerformanceRange);
            Assert.Equal(traces, list.Traces.Select(t => t.TraceId).Order());
        }

        static string Bucket(LatencyBucket b) => $"{b.MinNs / 1_000_000}-{b.MaxNs / 1_000_000} ms {b.Current}/{b.Previous}";
    }

    [Fact]
    public async Task Service_performance_series_has_the_steps_with_requests()
    {
        var data = await PerformanceDatasetAsync();

        var series = await PerformanceAsync<SeriesDto>(data, $"/api/traces/services/api/series?{PerformanceRange}");

        Assert.Equal((60L, "api"), (series.StepSeconds, series.Service));
        Assert.Equal(
            ["1 1/0", "2 1/1", "3 1/0", "4 1/0", "5 2/0"],
            series.Points.Select(p => $"{(p.Start - T0).TotalMinutes} {p.Stats.Requests}/{p.Stats.Errors}"));
        AssertNear([2 / 60.0, 3e6], [series.Points[^1].Stats.Rate, series.Points[^1].Stats.P50Ns]);

        var orders = await PerformanceAsync<SeriesDto>(data, $"/api/traces/services/api/series?operation={Uri.EscapeDataString("GET /orders")}&{PerformanceRange}");
        Assert.Equal([1d, 2, 3, 4], orders.Points.Select(p => (p.Start - T0).TotalMinutes));
    }

    [Fact]
    public async Task Service_performance_reads_a_service_with_a_slash_in_its_name()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data, new[] { Span(TraceA, "0000000000000001", T0.AddMinutes(1), 10, service: "team/api", name: "op") });

        var operations = await PerformanceAsync<OperationsDto>(data, $"/api/traces/services/{Uri.EscapeDataString("team/api")}/operations?{PerformanceRange}");

        Assert.Equal(("team/api", "op"), (operations.Service, Assert.Single(operations.Operations).Name));
    }

    [Fact]
    public async Task Service_performance_counts_a_request_stored_twice_as_its_first_copy_on_ties_too()
    {
        var data = Backend.New();
        var at = T0.AddMinutes(30);
        // Copies alike in ingest time, start, duration and status: the one with a service before the one without (nulls
        // last), then the lesser name.
        await Backend.SeedAsync(data, new[]
        {
            Span(TraceA, "0000000000000001", T0.AddMinutes(1), 10, service: null, name: "op", kind: SpanKinds.Server) with { IngestedAt = at },
            Span(TraceA, "0000000000000001", T0.AddMinutes(1), 10, service: "copies", name: "op", kind: SpanKinds.Server) with { IngestedAt = at },
            Span(TraceA, "0000000000000002", T0.AddMinutes(2), 10, service: "copies", name: "b", kind: SpanKinds.Server) with { IngestedAt = at },
            Span(TraceA, "0000000000000002", T0.AddMinutes(2), 10, service: "copies", name: "a", kind: SpanKinds.Server) with { IngestedAt = at },
        });

        var services = await PerformanceAsync<ServicesDto>(data, "/api/traces/services?" + PerformanceRange);
        var operations = await PerformanceAsync<OperationsDto>(data, $"/api/traces/services/copies/operations?{PerformanceRange}");

        Assert.Equal("copies 2", string.Join(", ", services.Services.Select(s => $"{s.Name ?? "(none)"} {s.Current.Requests}")));
        Assert.Equal("a 1, op 1", string.Join(", ", operations.Operations.Select(o => $"{o.Name} {o.Current.Requests}")));
    }

    // Each actual value is set and within a millionth (relative) of the expected one.
    private static void AssertNear(double[] expected, double?[] actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.True(actual[i] is { } value && Math.Abs(value - expected[i]) <= Math.Abs(expected[i]) * 1e-6, $"[{i}]: expected {expected[i]}, got {actual[i]}");
        }
    }

    private static async Task<T> PerformanceAsync<T>(Dataset data, string path)
    {
        using var response = await data.Client.GetAsync(path, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<T>(Ct))!;
    }
}
