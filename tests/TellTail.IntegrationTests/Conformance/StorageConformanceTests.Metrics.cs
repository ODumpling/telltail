using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts;
using TellTail.Core.Metrics;
using TellTail.Data.Alerts;
using TellTail.Query;
using TellTail.Server;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>Metrics: OTLP ingest, the metric list, and metric queries (increases across segments, resets, histograms).</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly DateTimeOffset M0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z");

    public static TheoryData<string, string> MetricQueries => new()
    {
        // Cumulative sums: differences between each series' consecutive points (the first is the baseline: the series
        // started before the range), a new start time a reset; /a goes 10 → 40 → 100, then restarts at 5; /b goes 0 → 20.
        { "metric increase(requests)", "115" },
        { "metric increase(requests) group by @Service", "billing 20; checkout 95" },
        { "metric increase(requests) group by route", "/a 95; /b 20" },
        { "metric increase(requests) where route = '/a' and @Environment = 'prod'", "95" },
        { "metric rate(requests) group by time(1m)", "12:00:00 0.5; 12:01:00 1.333333; 12:02:00 0.083333" },
        { "metric rate(requests) group by time(1m), route", "12:00:00 /a 0.5; 12:00:00 /b null; 12:01:00 /a 1; 12:01:00 /b 0.333333; 12:02:00 /a 0.083333" },
        { "metric count(requests)", "6" },
        { "metric sum(requests)", "175" },
        { "metric last(requests) group by route", "/a 5; /b 20" },

        // Delta sums: every point is an increase.
        { "metric increase(jobs)", "12" },
        { "metric rate(jobs) group by time(1m)", "12:00:00 0.116667; 12:01:00 0.083333" },

        // Gauges.
        { "metric last(cpu)", "7" },
        { "metric max(cpu) group by host", "a 3; b 5" },
        { "metric avg(cpu) where @Resource.host.name = 'web-1'", "2.5" },
        { "metric min('cpu') group by @Resource.host.name", "web-1 2; web-2 4" },
        { "metric count(cpu) where host in ['a', 'c']", "2" },

        // A cumulative histogram: from (2 observations summing 60, buckets [1, 1, 0]) to (6, 400, [2, 3, 1]), bounds 10 and 100.
        { "metric count(latency)", "4" },
        { "metric increase(latency)", "4" },
        { "metric sum(latency)", "340" },
        { "metric avg(latency)", "85" },
        { "metric percentile(latency, 50)", "55" },
        { "metric min(latency)", "1" },
        { "metric max(latency)", "500" },

        // A delta histogram (bound 5): [1, 1] then [0, 2], 4 observations summing 28, the largest 12.
        { "metric avg(size)", "7" },
        { "metric percentile(size, 50)", "7.333333" },
        { "metric percentile(size, 100)", "12" },

        // No data points.
        { "metric avg(nothing)", "" },
        { "metric avg(cpu) where host = 'z'", "null" },
    };

    [Theory]
    [MemberData(nameof(MetricQueries))]
    public async Task Metric_queries_give_the_same_results_on_every_store(string query, string expected)
    {
        var data = await MetricsAsync();

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from = M0.AddHours(-1), to = M0.AddHours(1) }, Ct);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(expected, string.Join("; ", result.GetProperty("rows").EnumerateArray().Select(r => string.Join(" ", r.EnumerateArray().Select(Cell)))));
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Theory]
    [InlineData("metric last(latency)", "last() doesn't apply to latency, a histogram; use avg, min, max, sum, count, rate, increase, percentile.")]
    [InlineData("metric rate(cpu)", "rate() doesn't apply to cpu, a gauge; use avg, min, max, sum, count, last.")]
    [InlineData("metric percentile(requests, 90)", "percentile() doesn't apply to requests, a sum; use avg, min, max, sum, count, last, rate, increase.")]
    public async Task A_function_that_doesnt_apply_to_the_metric_type_is_a_400(string query, string message)
    {
        var data = await MetricsAsync();

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from = M0.AddHours(-1), to = M0.AddHours(1) }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(message, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("query")[0].GetString());
    }

    // A metric panel's line opens the metrics explorer narrowed to it: the query as the web writes it from the
    // drilldown gives just that line's row.
    [Fact]
    public async Task A_metric_rows_drilldown_gives_just_that_row()
    {
        var data = await MetricsAsync();
        var bounds = new { from = M0.AddHours(-1), to = M0.AddHours(1) };

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "metric max(cpu) where host != 'z' group by host", bounds.from, bounds.to }, Ct);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var drilldown = result.GetProperty("drilldown");
        Assert.True(
            JsonNode.DeepEquals(JsonNode.Parse("""{"where":"host != 'z'","keys":["host",null],"bucket":null,"metric":"metric max(cpu)","groupBy":"host"}"""), WithoutRun(drilldown, bounds.from, bounds.to)),
            drilldown.GetRawText());

        var row = result.GetProperty("rows")[0];
        var narrowed = $"metric max(cpu) where host != 'z' and host = '{row[0].GetString()}' group by host";
        var drilled = await (await data.Client.PostAsJsonAsync("/api/query", new { query = narrowed, bounds.from, bounds.to }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal($"[{row.GetRawText()}]", drilled.GetProperty("rows").GetRawText());
    }

    // A number expression key that overflows joins its group of no value, as on events (Gemini r4: the drilldown opened
    // "= null" alone, which leaves the overflow out): the group's drilldown, as the web writes it, gives that row.
    [Fact]
    public async Task A_metric_number_expressions_null_group_opens_its_overflows_too()
    {
        MetricPoint Point(double? n, double value) => new()
        {
            Name = "drill.overflow",
            Unit = "1",
            Type = MetricType.Gauge,
            Timestamp = M0,
            Value = value,
            Attributes = n is { } v ? Attributes(("N", v)) : Attributes(("host", "x")),
            IngestedAt = M0,
        };
        var data = await Backend.DatasetAsync("metric-overflow", new[] { Point(1e308, 100), Point(null, 1), Point(2, 7) });
        var bounds = new { from = M0.AddHours(-1), to = M0.AddHours(1) };

        var result = await (await data.Client.PostAsJsonAsync("/api/query", new { query = "metric max(drill.overflow) group by N * 10", bounds.from, bounds.to }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        var row = Assert.Single(result.GetProperty("rows").EnumerateArray(), r => r[0].ValueKind == JsonValueKind.Null);
        Assert.Equal(100, row[1].GetDouble());
        var drilldown = result.GetProperty("drilldown");
        var nulls = drilldown.GetProperty("nulls")[0].GetString();

        var narrowed = $"{drilldown.GetProperty("metric").GetString()} where {nulls} group by {drilldown.GetProperty("groupBy").GetString()}";
        var drilled = await (await data.Client.PostAsJsonAsync("/api/query", new { query = narrowed, bounds.from, bounds.to }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal($"[{row.GetRawText()}]", drilled.GetProperty("rows").GetRawText());
    }

    [Fact]
    public async Task Rows_past_the_limit_are_truncated()
    {
        var data = await MetricsAsync();

        var response = await data.Client.PostAsJsonAsync(
            "/api/query", new { query = "metric max(cpu) group by host", from = M0.AddHours(-1), to = M0.AddHours(1), limit = 1 }, Ct);

        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("a", Assert.Single(result.GetProperty("rows").EnumerateArray())[0].GetString());
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Metrics_are_listed_with_their_type_unit_and_points()
    {
        var data = await MetricsAsync();

        var metrics = await data.Metrics.ListMetricsAsync(new MetricListQuery { From = M0.AddHours(-1), To = M0.AddHours(1) }, Ct);

        Assert.Equal(
            [
                ("cpu", MetricType.Gauge, "1", "Unspecified", false, 4L),
                ("jobs", MetricType.Sum, "{job}", "Delta", true, 3L),
                ("latency", MetricType.Histogram, "ms", "Cumulative", false, 2L),
                ("requests", MetricType.Sum, "{request}", "Cumulative", true, 6L),
                ("size", MetricType.Histogram, "By", "Delta", false, 2L),
            ],
            metrics.Select(m => (m.Name, m.Type, m.Unit, m.Temporality, m.Monotonic, m.Points)));
        Assert.Equal("Requests served", metrics[3].Description);
        Assert.Equal(M0.AddSeconds(150), metrics[3].LastSeen);
        Assert.Equal(["cpu"], (await data.Metrics.ListMetricsAsync(new MetricListQuery { Name = "cpu" }, Ct)).Select(m => m.Name));
        Assert.Empty(await data.Metrics.ListMetricsAsync(new MetricListQuery { From = M0.AddHours(1) }, Ct));

        var attributes = await data.Metrics.ListMetricAttributesAsync(new MetricAttributeQuery("cpu"), Ct);
        Assert.Equal(["host"], attributes.Attributes);
        Assert.Equal(["host.name", "service.name"], attributes.Resource);
    }

    [Fact]
    public async Task Otlp_metrics_over_http_and_grpc_are_stored()
    {
        var data = Backend.New();
        var response = await data.Server.CreateClient().PostAsync("/v1/metrics", OtlpMetricTests.Protobuf(OtlpMetricTests.Request("http")), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var grpc = await OtlpGrpcTests.Invoker(data.Server).AsyncUnaryCall(OtlpGrpc.ExportMetrics, null, new(cancellationToken: Ct), OtlpMetricTests.Request("grpc"));
        Assert.Equal(1, grpc.PartialSuccess.RejectedDataPoints);

        foreach (var run in new[] { "http", "grpc" })
        {
            var result = await data.Metrics.RunAsync(
                TqlParser.ParseMetric($"metric increase(test.{run}.requests) group by @Service, @Environment"),
                OtlpMetricTests.T0.AddHours(-1), OtlpMetricTests.T0.AddHours(1), DateTimeOffset.UtcNow, 100, Ct);
            Assert.Equal(["checkout", "prod", 95.0], Assert.Single(result.Rows));
        }
    }

    [Fact]
    public async Task A_grouped_metric_alert_returns_the_groups_furthest_past_the_threshold_first()
    {
        var data = await MetricsAsync();
        var query = AlertQuery.ParseMetric("metric increase(requests) group by route");

        var above = await AlertEvaluator.MetricGroupsAsync(data.Metrics, query, AlertOperator.GreaterThan, 1, M0.AddHours(-1), M0.AddHours(1), M0, Ct);
        var below = await AlertEvaluator.MetricGroupsAsync(data.Metrics, query, AlertOperator.LessThan, 5, M0.AddHours(-1), M0.AddHours(1), M0, Ct);

        Assert.Equal((95.0, true), (Assert.Single(above.Groups).Value, above.Capped));
        Assert.Equal([20.0, 95.0], below.Groups.Select(g => g.Value));
        Assert.False(below.Capped);
    }

    [Theory]
    [InlineData("metric rate(counter)", "1")]
    [InlineData("metric increase(counter)", "300")]
    [InlineData("metric increase(counter) group by time(1m)", "12:00:00 60; 12:01:00 60; 12:02:00 60; 12:03:00 60; 12:04:00 60")]
    [InlineData("metric count(sizes)", "5")]
    [InlineData("metric percentile(sizes, 50)", "5")]
    public async Task A_cumulative_series_first_increase_in_the_range_is_from_its_last_point_before_it(string query, string expected)
    {
        // 1 a second, exported every 60 s at :30, from 11:58:30; cumulative histograms one observation (in (0, 10]) a minute.
        var data = await Backend.DatasetAsync("metric-baselines", BaselinePoints().Where(p => p.Timestamp < M0).ToArray(), BaselinePoints().Where(p => p.Timestamp >= M0).ToArray());

        // A 5 minute range: its first point (12:00:30) increases from the 11:59:30 one; earlier points aren't counted.
        var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from = M0, to = M0.AddMinutes(5) }, Ct);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(expected, string.Join("; ", result.GetProperty("rows").EnumerateArray().Select(r => string.Join(" ", r.EnumerateArray().Select(Cell)))));
    }

    [Fact]
    public async Task Baseline_points_are_read_but_never_counted()
    {
        var data = await Backend.DatasetAsync("metric-baselines", BaselinePoints().Where(p => p.Timestamp < M0).ToArray(), BaselinePoints().Where(p => p.Timestamp >= M0).ToArray());

        // From 12:04:31: the points of the 10 minutes before are read as baselines, but none is in the range.
        var late = await data.Metrics.QueryMetricAsync(
            new MetricAggregation { Query = TqlParser.ParseMetric("metric increase(counter)"), Type = MetricType.Sum, From = M0.AddMinutes(4).AddSeconds(31), To = M0.AddMinutes(20) },
            Ct);
        Assert.Null(Assert.Single(Assert.Single(late.Rows)));
    }

    // Series whose resource or attributes, joined with the separators series ids were hashed from, read the same (#438):
    // a resource value holding U+0001 and a key holding it, an attribute key holding U+0001 and U+0000 and two
    // attributes. Each pair is two counters: one goes 0 → 10 → 20, the other, exported between them, 100 → 105. As one
    // series, every point after the first would count as a reset or a jump (225); as two, the increases are 20 and 5.
    [Theory]
    [InlineData("metric increase(collide_resource)", "25")]
    [InlineData("metric increase(collide_attributes)", "25")]
    [InlineData("metric last(collide_resource)", "125")]
    [InlineData("metric last(collide_attributes)", "125")]
    [InlineData("metric increase(collide_attributes) group by x", "1 5; null 20")]
    public async Task Series_whose_maps_join_to_the_same_text_stay_apart(string query, string expected)
    {
        MetricPoint Point(string name, int seconds, double value, Dictionary<string, string> resource, Dictionary<string, JsonElement> attributes) => new()
        {
            Name = name,
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = M0.AddSeconds(seconds),
            Value = value,
            Resource = resource,
            Attributes = attributes,
            IngestedAt = M0,
        };
        IEnumerable<MetricPoint> Pair(string name, Dictionary<string, string> oneResource, Dictionary<string, JsonElement> oneAttributes, Dictionary<string, string> otherResource, Dictionary<string, JsonElement> otherAttributes) =>
        [
            Point(name, 0, 0, oneResource, oneAttributes),
            Point(name, 30, 100, otherResource, otherAttributes),
            Point(name, 60, 10, oneResource, oneAttributes),
            Point(name, 90, 105, otherResource, otherAttributes),
            Point(name, 120, 20, oneResource, oneAttributes),
        ];
        var points = Pair("collide_resource", new() { ["a"] = "b\u0001c" }, [], new() { ["a\u0001b"] = "c" }, [])
            .Concat(Pair("collide_attributes", [], Attributes(("x\u00011\0y", 2)), [], Attributes(("x", 1), ("y", 2))))
            .ToArray();
        var data = await Backend.DatasetAsync("metric-collisions", points.Where(p => p.Timestamp < M0.AddSeconds(60)).ToArray(), points.Where(p => p.Timestamp >= M0.AddSeconds(60)).ToArray());

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from = M0.AddHours(-1), to = M0.AddHours(1) }, Ct);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(expected, string.Join("; ", result.GetProperty("rows").EnumerateArray().Select(r => string.Join(" ", r.EnumerateArray().Select(Cell)))));
    }

    [Fact]
    public async Task Percentiles_of_bucket_counts_past_64_bits_are_computed()
    {
        // Two points each counting 2^63 - 1 observations (valid on their own); their buckets add up past a 64-bit integer.
        MetricPoint Point(int seconds) => new()
        {
            Name = "huge",
            Type = MetricType.Histogram,
            Temporality = MetricTemporalities.Delta,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = M0.AddSeconds(seconds - 30),
            Count = long.MaxValue,
            Bounds = [10],
            BucketCounts = [1L << 62, (1L << 62) - 1],
            IngestedAt = M0,
        };
        var data = await Backend.DatasetAsync("metric-huge", new MetricPoint[] { Point(0) }, new MetricPoint[] { Point(30) });

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "metric percentile(huge, 25) group by time(1h)", from = M0.AddHours(-1), to = M0.AddHours(1) }, Ct);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("12:00:00 5", string.Join("; ", result.GetProperty("rows").EnumerateArray().Select(r => string.Join(" ", r.EnumerateArray().Select(Cell)))));
    }

    public static TheoryData<string, string> BaselineEdgeQueries => new()
    {
        // A reset between the baseline and the first point in the range: a new start time, or a monotonic sum going down.
        { "metric increase(reset_start)", "10" },
        { "metric increase(reset_start) group by time(1m)", "12:00:00 7; 12:01:00 3" },
        { "metric increase(reset_down)", "9" },

        // A series first exported inside the range: all of it is growth in the range when it started after reading starts
        // (in the range or the 10 minute lookback, a known start time before the point's), else its first point only
        // sets the baseline.
        { "metric increase(new_series)", "10" },
        { "metric increase(new_series) group by time(1m)", "12:01:00 6; 12:02:00 4" },
        { "metric increase(zs)", "13" },
        { "metric increase(early_series)", "12" },
        { "metric increase(early_series) group by time(1m)", "12:01:00 9; 12:02:00 3" },
        { "metric increase(late_series)", "15" },
        { "metric increase(unknown_start)", "3" },
        { "metric count(new_hist)", "3" },
        { "metric percentile(new_hist, 50)", "5" },

        // A zero-width point (start time = time) is a reset with an unknown start: only a baseline, as a series' first
        // point or after a baseline.
        { "metric increase(zw)", "60" },
        { "metric increase(zw) group by time(1m)", "12:00:00 null; 12:01:00 60" },
        { "metric rate(zw)", "0.2" },
        { "metric increase(zr)", "60" },
        { "metric count(zw_hist)", "3" },
        { "metric count(zw_hist) group by time(1m)", "12:00:00 null; 12:01:00 3" },
        { "metric sum(zw_hist)", "30" },
        { "metric percentile(zw_hist, 50) group by time(1m)", "12:00:00 null; 12:01:00 5" },
        { "metric increase(zr_hist)", "3" },

        // A start time after the point's time (ingest stores it as unknown; only other writers leave it): a baseline only, as
        // a zero-width point is.
        { "metric increase(late_start)", "null" },
        { "metric increase(late_start) group by time(1m)", "12:00:00 null; 12:01:00 null" },
        { "metric count(late_start)", "2" },

        // A point exactly at the range's start is in it; several lookback points: the latest is the baseline.
        { "metric increase(at_from)", "30" },
        { "metric increase(lookbacks)", "30" },
        { "metric rate(lookbacks)", "0.1" },
        { "metric increase(lookbacks) group by time(1m)", "12:00:00 30" },

        // Delta sums and gauges: their points before the range are never counted.
        { "metric increase(delta_jobs)", "7" },
        { "metric rate(delta_jobs)", "0.023333" },
        { "metric avg(gauge_temp)", "3" },
        { "metric count(gauge_temp)", "2" },

        // A cumulative histogram with a baseline, per minute.
        { "metric increase(hist)", "5" },
        { "metric count(hist) group by time(1m)", "12:00:00 2; 12:01:00 3; 12:02:00 0" },
        { "metric percentile(hist, 25)", "6.25" },
        { "metric percentile(hist, 25) group by time(1m)", "12:00:00 5; 12:01:00 7.5; 12:02:00 null" },
    };

    [Theory]
    [MemberData(nameof(BaselineEdgeQueries))]
    public async Task Baselines_handle_resets_new_series_and_points_at_the_edges(string query, string expected)
    {
        var points = EdgePoints();
        var data = await Backend.DatasetAsync("metric-edges", points.Where(p => p.Timestamp < M0).ToArray(), points.Where(p => p.Timestamp >= M0).ToArray());

        // A 5 minute range from M0; points up to 11 minutes before it.
        var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from = M0, to = M0.AddMinutes(5) }, Ct);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(expected, string.Join("; ", result.GetProperty("rows").EnumerateArray().Select(r => string.Join(" ", r.EnumerateArray().Select(Cell)))));
    }

    [Fact]
    public async Task Percentiles_over_160_buckets_sum_each_bucket_in_place()
    {
        // Bounds 1..159 (160 buckets). Host a: a cumulative series (its first point the baseline); host b: a delta series
        // with those bounds, one with every other bound (80 buckets) and a point with no buckets at all.
        var wide = Enumerable.Range(1, 159).Select(b => (double)b).ToArray();
        var narrow = Enumerable.Range(1, 79).Select(b => b * 2.0).ToArray();
        long[] Counts(int length, Func<int, long> count) => [.. Enumerable.Range(0, length).Select(count)];
        var first = Counts(160, i => i % 7);
        var second = Counts(160, i => (i % 7) + ((i * 3) % 11));
        var third = Counts(160, i => (i % 7) + ((i * 3) % 11) + (i % 5 == 0 ? 4 : 0));
        var delta = Counts(160, i => (i * 5) % 13);
        var half = Counts(80, j => (j % 4) + 1);

        MetricPoint Point(int seconds, string host, string temporality, double[] bounds, long[] buckets) => new()
        {
            Name = "wide",
            Type = MetricType.Histogram,
            Temporality = temporality,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = temporality == MetricTemporalities.Delta ? M0.AddSeconds(seconds - 30) : M0.AddHours(-2),
            Count = buckets.Sum(),
            Bounds = bounds,
            BucketCounts = buckets,
            Attributes = Attributes(("host", host)),
            IngestedAt = M0.AddSeconds(seconds),
        };

        var data = await Backend.DatasetAsync(
            "metric-wide",
            new[] { Point(0, "a", MetricTemporalities.Cumulative, wide, first), Point(0, "b", MetricTemporalities.Delta, wide, delta) },
            new[]
            {
                Point(30, "a", MetricTemporalities.Cumulative, wide, second),
                Point(60, "a", MetricTemporalities.Cumulative, wide, third),
                Point(30, "b", MetricTemporalities.Delta, narrow, half),
                Point(60, "b", MetricTemporalities.Delta, [], []),
            });

        // Host a: the increases, third - first. Host b: onto the bounds of both, each bucket where it ends.
        var a = new MetricResults.Histogram(wide, [.. third.Zip(first, (t, f) => (double)(t - f))], null, null);
        var merged = delta.Select(c => (double)c).ToArray();
        for (var j = 0; j < half.Length; j++)
        {
            merged[j < narrow.Length ? (int)narrow[j] - 1 : 159] += half[j];
        }

        var b = new MetricResults.Histogram(wide, merged, null, null);
        foreach (var p in new[] { 1.0, 25, 50, 90, 99 })
        {
            var response = await data.Client.PostAsJsonAsync(
                "/api/query", new { query = $"metric percentile(wide, {p.ToString(CultureInfo.InvariantCulture)}) group by host", from = M0.AddHours(-1), to = M0.AddHours(1) }, Ct);

            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
            var rows = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray().ToList();
            Assert.Equal(["a", "b"], rows.Select(r => r[0].GetString()));
            Assert.Equal(MetricResults.Percentile(p, a)!.Value, rows[0][1].GetDouble(), 9);
            Assert.Equal(MetricResults.Percentile(p, b)!.Value, rows[1][1].GetDouble(), 9);
        }
    }

    [Theory]
    [InlineData("metric count(big)", 9223372036854775808.0)]
    [InlineData("metric increase(big)", 9223372036854775808.0)]
    [InlineData("metric rate(big)", 9223372036854775808.0 / 7200)]
    public async Task Histogram_counts_past_64_bits_are_added_up(string query, double expected)
    {
        // Two delta points each counting 2^62 observations: 2^63 in all, one past the largest 64-bit integer.
        MetricPoint Point(int seconds) => new()
        {
            Name = "big",
            Type = MetricType.Histogram,
            Temporality = MetricTemporalities.Delta,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = M0.AddSeconds(seconds - 30),
            Count = 1L << 62,
            Sum = 1,
            Bounds = [10],
            BucketCounts = [1L << 62, 0],
            IngestedAt = M0,
        };
        var data = await Backend.DatasetAsync("metric-big", new MetricPoint[] { Point(0) }, new MetricPoint[] { Point(30) });

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from = M0.AddHours(-1), to = M0.AddHours(1) }, Ct);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var value = Assert.Single(Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray()).EnumerateArray()).GetDouble();
        Assert.Equal(1, value / expected, 12);
    }

    [Theory]
    [InlineData("metric increase(tied)", "10")]
    [InlineData("metric last(tied)", "20")]
    [InlineData("metric last(tied_start)", "5")]
    [InlineData("metric last(tied_nan)", "null")]
    [InlineData("metric last(tied_nan_after)", "null")]
    [InlineData("metric increase(tied_hist)", "3")]
    [InlineData("metric percentile(tied_buckets, 50)", "-1")]
    [InlineData("metric percentile(tied_buckets, 90)", "1.8")]
    public async Task A_series_points_at_one_time_ingested_together_are_taken_smaller_first(string query, string expected)
    {
        // A counter at 10 (the baseline), then two points at one time ingested together, 20 stored before 12; a histogram
        // the same, counts 2, then 5 and 3. Smaller first, as a counter's would be (#320): 12 then 20 is an increase of
        // 10 (20 then 12 would be a reset, 22), and the latest value is 20, whichever order the store reads them in. And
        // a histogram whose tied points differ only in their bucket counts ([2, 0, 2] stored before [0, 4, 0], from none):
        // the smaller array first (#320), so the buckets' increases add up to [2, 0, 2] rather than [0, 4, 0]. Start time
        // comes before value: of two tied points, 30 started an hour before and 5 half an hour before, 5 is the latest. NaN
        // is above every number, on both stores (council r7): of 7 and NaN, tied in all but value, NaN is the latest (and
        // a sum with it is no number), stored before 7 or after it in the same batch. Behaviour only: both stores' maximums
        // already order NaN above every number, so these pass without the order's isNaN(value) too (the SQL goldens in
        // MetricQueryTests pin that); they fail if a store's order or a translation stops putting NaN last.
        MetricPoint Sum(int seconds, double value, string name = "tied", int startMinutes = -60) => new()
        {
            Name = name,
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = M0.AddMinutes(startMinutes),
            Value = value,
            IngestedAt = M0.AddSeconds(seconds),
        };
        MetricPoint Histogram(int seconds, long count) => new()
        {
            Name = "tied_hist",
            Type = MetricType.Histogram,
            Temporality = MetricTemporalities.Cumulative,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = M0.AddHours(-1),
            Count = count,
            Sum = count * 5,
            Bounds = [10],
            BucketCounts = [count, 0],
            IngestedAt = M0.AddSeconds(seconds),
        };
        MetricPoint Buckets(int seconds, long[] buckets) => new()
        {
            Name = "tied_buckets",
            Type = MetricType.Histogram,
            Temporality = MetricTemporalities.Cumulative,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = M0.AddHours(-1),
            Count = buckets.Sum(),
            Sum = 0,
            Min = -2,
            Max = 2,
            Bounds = [-1, 1],
            BucketCounts = buckets,
            IngestedAt = M0.AddSeconds(seconds),
        };
        var data = await Backend.DatasetAsync(
            "metric-ties",
            new[] { Sum(-30, 10), Histogram(-30, 2), Buckets(-30, [0, 0, 0]), Sum(30, 20), Histogram(30, 5), Buckets(30, [2, 0, 2]), Sum(30, 30, "tied_start"), Sum(30, double.NaN, "tied_nan"), Sum(30, 7, "tied_nan_after"), Sum(30, double.NaN, "tied_nan_after") },
            new[] { Sum(30, 12), Histogram(30, 3), Buckets(30, [0, 4, 0]), Sum(30, 5, "tied_start", startMinutes: -30), Sum(30, 7, "tied_nan") });

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from = M0, to = M0.AddMinutes(5) }, Ct);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(expected, string.Join("; ", result.GetProperty("rows").EnumerateArray().Select(r => string.Join(" ", r.EnumerateArray().Select(Cell)))));
    }

    private static List<MetricPoint> EdgePoints()
    {
        var before = M0.AddHours(-1);
        var points = new List<MetricPoint>();

        void Sum(string name, int seconds, double value, DateTimeOffset start, string temporality = MetricTemporalities.Cumulative) => points.Add(new()
        {
            Name = name,
            Type = MetricType.Sum,
            Temporality = temporality,
            Monotonic = true,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = start,
            Value = value,
            IngestedAt = M0.AddSeconds(seconds),
        });

        void Histogram(string name, int seconds, long[] buckets, DateTimeOffset start) => points.Add(new()
        {
            Name = name,
            Type = MetricType.Histogram,
            Temporality = MetricTemporalities.Cumulative,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = start,
            Count = buckets.Sum(),
            Sum = buckets.Sum() * 10,
            Min = 0,
            Max = 100,
            Bounds = [10],
            BucketCounts = buckets,
            IngestedAt = M0.AddSeconds(seconds),
        });

        // Restarts (a new start time) after its baseline: 7, then 3 more.
        Sum("reset_start", -90, 100, before);
        Sum("reset_start", 30, 7, M0.AddSeconds(10));
        Sum("reset_start", 90, 10, M0.AddSeconds(10));

        // Goes down after its baseline: 4, then 5 more.
        Sum("reset_down", -30, 100, before);
        Sum("reset_down", 30, 4, before);
        Sum("reset_down", 90, 9, before);

        // First exported in the range: started there (6, then 4 more), before it (only 15 more), or at an unknown time.
        Sum("new_series", 90, 6, M0.AddSeconds(60));
        Sum("new_series", 150, 10, M0.AddSeconds(60));
        Sum("late_series", 90, 50, before);
        Sum("late_series", 150, 65, before);
        Sum("unknown_start", 90, 5, DateTimeOffset.UnixEpoch);
        Sum("unknown_start", 150, 8, DateTimeOffset.UnixEpoch);
        Histogram("new_hist", 90, [3, 0], M0.AddSeconds(60));

        // Started 20 s before its first point, in the range: 7, then 6 more. Started in the lookback (5 minutes before the
        // range), first exported in it: 9, then 3 more.
        Sum("zs", 60, 7, M0.AddSeconds(40));
        Sum("zs", 120, 13, M0.AddSeconds(40));
        Sum("early_series", 60, 9, M0.AddMinutes(-5));
        Sum("early_series", 120, 12, M0.AddMinutes(-5));

        // Zero-width (start time = time): first exported at 12:00:30, a baseline, then 60 more; a reset after its 11:59
        // baseline, again only a baseline, then 60 more. Histograms alike: 3 more, summing 30.
        Sum("zw", 30, 1_000_000, M0.AddSeconds(30));
        Sum("zw", 90, 1_000_060, M0.AddSeconds(30));
        Sum("zr", -60, 500, before);
        Sum("zr", 60, 2_000_000, M0.AddSeconds(60));
        Sum("zr", 120, 2_000_060, M0.AddSeconds(60));
        Histogram("zw_hist", 30, [100, 0], M0.AddSeconds(30));
        Histogram("zw_hist", 90, [103, 0], M0.AddSeconds(30));
        Histogram("zr_hist", -60, [2, 0], before);
        Histogram("zr_hist", 60, [50, 50], M0.AddSeconds(60));
        Histogram("zr_hist", 120, [51, 52], M0.AddSeconds(60));

        // Started after its points' time (as stored data only: ingest stores such a start as unknown).
        Sum("late_start", 30, 5, M0.AddMinutes(10));
        Sum("late_start", 90, 8, M0.AddMinutes(10));

        // A point exactly at the range's start: 15 from its baseline, then 15 more.
        Sum("at_from", -60, 10, before);
        Sum("at_from", 0, 25, before);
        Sum("at_from", 60, 40, before);

        // Lookback points (one before the 10 minutes): the latest, 50, is the baseline.
        Sum("lookbacks", -660, 0, before);
        Sum("lookbacks", -540, 1, before);
        Sum("lookbacks", -300, 20, before);
        Sum("lookbacks", -60, 50, before);
        Sum("lookbacks", 30, 80, before);

        // Delta sums and gauges before the range.
        Sum("delta_jobs", -120, 100, M0.AddSeconds(-150), MetricTemporalities.Delta);
        Sum("delta_jobs", -30, 100, M0.AddSeconds(-60), MetricTemporalities.Delta);
        Sum("delta_jobs", 30, 3, M0, MetricTemporalities.Delta);
        Sum("delta_jobs", 90, 4, M0.AddSeconds(60), MetricTemporalities.Delta);
        foreach (var (seconds, value) in new[] { (-60, 1000.0), (30, 2), (90, 4) })
        {
            points.Add(new() { Name = "gauge_temp", Type = MetricType.Gauge, Timestamp = M0.AddSeconds(seconds), Value = value, IngestedAt = M0.AddSeconds(seconds) });
        }

        // A cumulative histogram (bound 10, observations 0 to 100): [2, 0] before the range, then [3, 1], [4, 3], [4, 3].
        Histogram("hist", -30, [2, 0], before);
        Histogram("hist", 30, [3, 1], before);
        Histogram("hist", 90, [4, 3], before);
        Histogram("hist", 150, [4, 3], before);
        return points;
    }

    private static IEnumerable<MetricPoint> BaselinePoints()
    {
        var start = M0.AddHours(-1);
        for (var i = -2; i < 5; i++)
        {
            var at = M0.AddSeconds(30 + (i * 60));
            var seconds = (at - start).TotalSeconds;
            yield return new MetricPoint
            {
                Name = "counter",
                Type = MetricType.Sum,
                Temporality = MetricTemporalities.Cumulative,
                Monotonic = true,
                Timestamp = at,
                StartTime = start,
                Value = seconds,
                IngestedAt = at,
            };
            yield return new MetricPoint
            {
                Name = "sizes",
                Type = MetricType.Histogram,
                Temporality = MetricTemporalities.Cumulative,
                Timestamp = at,
                StartTime = start,
                Count = i + 3,
                Sum = (i + 3) * 5,
                Bounds = [10],
                BucketCounts = [i + 3, 0],
                IngestedAt = at,
            };
        }
    }

    [Fact]
    public async Task Metric_queries_over_thousands_of_points_are_the_same_when_they_spill()
    {
        // Three cumulative series of 3,000 points a second (route /a counting by 1, /b by 2, /c by 3), each started before
        // the range (its first point a baseline), in two batches: increases read every point by series and time, last()
        // aggregates by series, count() by group. The same results when those aggregations spill to disk (#320).
        const int points = 3000;
        MetricPoint Point(int i, string route, int step) => new()
        {
            Name = "spill.requests",
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = M0.AddSeconds(i),
            StartTime = M0.AddHours(-2),
            Value = i * step,
            Attributes = Attributes(("route", route)),
            IngestedAt = M0,
        };
        var series = new[] { ("/a", 1), ("/b", 2), ("/c", 3) };
        // And a delta histogram, a point a second: its percentiles by time aggregate the buckets by time alone (r4).
        MetricPoint Histogram(int i) => new()
        {
            Name = "spill.latency",
            Type = MetricType.Histogram,
            Temporality = MetricTemporalities.Delta,
            Timestamp = M0.AddSeconds(i),
            StartTime = M0.AddSeconds(i - 1),
            Count = 3,
            Sum = 30 + (i % 50),
            Bounds = [10, 100],
            BucketCounts = [2, i % 2, 1 - (i % 2)],
            IngestedAt = M0,
        };
        var all = series.SelectMany(s => Enumerable.Range(0, points).Select(i => Point(i, s.Item1, s.Item2)))
            .Concat(Enumerable.Range(0, points).Select(Histogram)).ToList();
        var data = Backend.New();
        await Backend.SeedAsync(data, all.Where((_, k) => k % 2 == 0).ToArray(), all.Where((_, k) => k % 2 == 1).ToArray());
        // Whether the query aggregates with a spill limit: a query of increases only when grouped by a key, or by time
        // over a range with room for many buckets (the wide one: 60 days of 1s buckets), not by time alone over a narrower
        // one, or not at all (see MetricGroupByLimit).
        // (A null result: whatever the query returns without spilling, on every backend.)
        var queries = new (string Query, string? Expected, bool Aggregates, bool Wide)[]
        {
            ("metric increase(spill.requests)", "17994", false, false),
            ("metric increase(spill.requests) group by route", "/a 2999; /b 5998; /c 8997", true, false),
            ("metric last(spill.requests) group by route", "/a 2999; /b 5998; /c 8997", true, false),
            ("metric count(spill.requests) group by time(10m)", "12:00:00 1800; 12:10:00 1800; 12:20:00 1800; 12:30:00 1800; 12:40:00 1800", true, false),
            ("metric percentile(spill.latency, 90) group by time(10m)", null, true, false),
            // 3,000 distinct time buckets, each a few numbers (council r7): with a spill limit only over the wide range.
            ("metric increase(spill.requests) group by time(1s)", null, false, false),
            ("metric increase(spill.requests) group by time(1s)", null, true, true),
        };

        async Task<string> RunAsync(string query, bool wide)
        {
            var from = wide ? M0.AddDays(-60) : M0.AddHours(-1);
            var response = await data.Client.PostAsJsonAsync("/api/query", new { query, from, to = M0.AddHours(1), limit = 5000 }, Ct);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            return string.Join("; ", result.GetProperty("rows").EnumerateArray().Select(r => string.Join(" ", r.EnumerateArray().Select(Cell))));
        }

        static string Key(string query, bool wide) => wide ? query + " (wide)" : query;
        var results = new Dictionary<string, string>();
        foreach (var (query, expected, _, wide) in queries)
        {
            results[Key(query, wide)] = await RunAsync(query, wide);
            Assert.Equal(expected ?? results[Key(query, wide)], results[Key(query, wide)]);
        }

        Assert.Equal(5, results["metric percentile(spill.latency, 90) group by time(10m)"].Split("; ").Length);
        // A row a second, the same over either range but the first: the series' start (two hours before its first point)
        // is in the wide range, so that point counts in full; in the narrow one it is only a baseline.
        var narrowRows = results["metric increase(spill.requests) group by time(1s)"].Split("; ");
        var wideRows = results[Key("metric increase(spill.requests) group by time(1s)", true)].Split("; ");
        Assert.Equal((3000, 3000, "12:00:00 null", "12:00:00 0"), (narrowRows.Length, wideRows.Length, narrowRows[0], wideRows[0]));
        Assert.Equal(narrowRows.Skip(1), wideRows.Skip(1));

        // ClickHouse: the same with the aggregations spilling at 64 KiB, two-level from their first key, and the sort's
        // limit (a guard) at 64 KiB too.
        if (data.Metrics is ClickHouseEventStore clickHouse)
        {
            const long spillBytes = 64 * 1024;
            var limit = clickHouse.MetricSpillBytes;
            var twoLevel = clickHouse.ForceTwoLevelAggregation;
            clickHouse.MetricSpillBytes = spillBytes;
            clickHouse.ForceTwoLevelAggregation = true;
            var spills = new List<ClickHouseQueryLog.Spill>();
            try
            {
                foreach (var (query, _, aggregates, wide) in queries)
                {
                    var spilling = await ClickHouseQueryLog.NowAsync(data, Ct);
                    Assert.Equal(results[Key(query, wide)], await RunAsync(query, wide));
                    var spill = Assert.Single(await ClickHouseQueryLog.SpillsAsync(data, spilling, spillBytes, expected: 1, Ct));
                    // Sent with the sort's limit, at it whatever the server's memory, in small blocks. (No sort part is
                    // asserted: ClickHouse reads the points in the order of the table's key, by name, series and time,
                    // and has little left to sort.) The aggregations by series or group spill parts; a query of
                    // increases by time alone has no aggregation limit.
                    Assert.True(spill.SortBytes == spillBytes && spill.SortByBytesAlone && spill.SmallSortBlocks, spill.ToString());
                    Assert.True(aggregates ? spill.GroupByBytes == spillBytes && spill.AggregationParts > 0 : spill.GroupByBytes == 0, $"{query}: {spill}");
                    spills.Add(spill);
                }
            }
            finally
            {
                clickHouse.MetricSpillBytes = limit;
                clickHouse.ForceTwoLevelAggregation = twoLevel;
            }

            ClickHouseQueryLog.Note($"{ClickHouseQueryLog.Backend(data)} metric queries, spilling", string.Join("; ", spills));
        }
    }

    private Task<Dataset> MetricsAsync()
    {
        var points = MetricPoints();
        return Backend.DatasetAsync(
            "metrics",
            points.Where(p => p.Timestamp <= M0).ToArray(),
            points.Where(p => p.Timestamp > M0 && p.Timestamp <= M0.AddSeconds(60)).ToArray(),
            points.Where(p => p.Timestamp > M0.AddSeconds(60)).ToArray());
    }

    private static MetricPoint[] MetricPoints()
    {
        var ingested = M0.AddMinutes(10);
        // Before the ranges queried: a cumulative series' first point is its baseline, not growth in the range.
        var start = M0.AddHours(-2);
        var web1 = new Dictionary<string, string> { ["service.name"] = "checkout", ["host.name"] = "web-1" };
        var web2 = new Dictionary<string, string> { ["service.name"] = "checkout", ["host.name"] = "web-2" };

        MetricPoint Requests(int seconds, double value, string route, string service, DateTimeOffset? startTime = null) => new()
        {
            Name = "requests",
            Description = "Requests served",
            Unit = "{request}",
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = startTime ?? start,
            Value = value,
            Service = service,
            Environment = "prod",
            Attributes = Attributes(("route", route)),
            Resource = new Dictionary<string, string> { ["service.name"] = service },
            IngestedAt = ingested,
        };

        MetricPoint Jobs(int seconds, double value) => new()
        {
            Name = "jobs",
            Unit = "{job}",
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Delta,
            Monotonic = true,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = M0.AddSeconds(seconds - 30),
            Value = value,
            IngestedAt = ingested,
        };

        MetricPoint Cpu(int seconds, double value, string host, Dictionary<string, string> resource) => new()
        {
            Name = "cpu",
            Unit = "1",
            Type = MetricType.Gauge,
            Timestamp = M0.AddSeconds(seconds),
            Value = value,
            Service = "checkout",
            Attributes = Attributes(("host", host)),
            Resource = resource,
            IngestedAt = ingested,
        };

        MetricPoint Histogram(string name, string unit, string temporality, int seconds, long count, double sum, double[] bounds, long[] buckets, double max) => new()
        {
            Name = name,
            Unit = unit,
            Type = MetricType.Histogram,
            Temporality = temporality,
            Timestamp = M0.AddSeconds(seconds),
            StartTime = temporality == MetricTemporalities.Delta ? M0.AddSeconds(seconds - 30) : start,
            Count = count,
            Sum = sum,
            Min = 1,
            Max = max,
            Bounds = bounds,
            BucketCounts = buckets,
            IngestedAt = ingested,
        };

        return
        [
            Requests(0, 10, "/a", "checkout"),
            Requests(30, 40, "/a", "checkout"),
            Requests(60, 100, "/a", "checkout"),
            Requests(150, 5, "/a", "checkout", M0.AddSeconds(120)),
            Requests(0, 0, "/b", "billing"),
            Requests(60, 20, "/b", "billing"),
            Jobs(0, 3),
            Jobs(30, 4),
            Jobs(90, 5),
            Cpu(0, 2, "a", web1),
            Cpu(10, 3, "a", web1),
            Cpu(0, 5, "b", web2),
            Cpu(10, 4, "b", web2),
            Histogram("latency", "ms", MetricTemporalities.Cumulative, 0, 2, 60, [10, 100], [1, 1, 0], 500),
            Histogram("latency", "ms", MetricTemporalities.Cumulative, 60, 6, 400, [10, 100], [2, 3, 1], 500),
            Histogram("size", "By", MetricTemporalities.Delta, 0, 2, 8, [5], [1, 1], 6),
            Histogram("size", "By", MetricTemporalities.Delta, 30, 2, 20, [5], [0, 2], 12),
        ];
    }

    private static Dictionary<string, JsonElement> Attributes(params (string Key, object Value)[] attributes) =>
        attributes.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value));

    private static string Cell(JsonElement cell) => cell.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.Number => Math.Round(cell.GetDouble(), 6).ToString(CultureInfo.InvariantCulture),
        JsonValueKind.String when cell.TryGetDateTimeOffset(out var at) && cell.GetString()!.Contains('T', StringComparison.Ordinal) =>
            at.ToUniversalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
        JsonValueKind.String => cell.GetString()!,
        _ => cell.GetRawText(),
    };
}
