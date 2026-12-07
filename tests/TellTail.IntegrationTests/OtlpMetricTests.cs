using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary><c>POST /v1/metrics</c> (and gRPC), <c>GET /api/metrics</c> and metric queries on <c>POST /api/query</c>.</summary>
public sealed class OtlpMetricTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    /// <summary>The first data point's time.</summary>
    internal static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Fact]
    public async Task Protobuf_metrics_are_listed_and_queried()
    {
        var run = Run();
        var response = await factory.CreateClient().PostAsync("/v1/metrics", Protobuf(Request(run)), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-protobuf", response.Content.Headers.ContentType?.MediaType);
        var export = ExportMetricsServiceResponse.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(1, export.PartialSuccess.RejectedDataPoints);
        Assert.Contains("Summary", export.PartialSuccess.ErrorMessage, StringComparison.Ordinal);

        var metrics = await _client.GetFromJsonAsync<JsonElement>($"/api/metrics?from={Iso(T0.AddHours(-1))}&to={Iso(T0.AddHours(1))}", Ct);
        Assert.False(metrics.GetProperty("truncated").GetBoolean());
        var mine = metrics.GetProperty("metrics").EnumerateArray().Where(m => m.GetProperty("name").GetString()!.Contains(run, StringComparison.Ordinal)).ToList();
        Assert.Equal(
            [($"test.{run}.cpu", "gauge"), ($"test.{run}.latency", "histogram"), ($"test.{run}.requests", "sum")],
            mine.Select(m => (m.GetProperty("name").GetString(), m.GetProperty("type").GetString())));
        var requests = mine[2];
        Assert.Equal(("{request}", "Cumulative", true, 4), (
            requests.GetProperty("unit").GetString(), requests.GetProperty("temporality").GetString(),
            requests.GetProperty("monotonic").GetBoolean(), requests.GetProperty("points").GetInt32()));

        var attributes = await _client.GetFromJsonAsync<JsonElement>($"/api/metrics/attributes?name=test.{run}.cpu", Ct);
        Assert.Equal(["host"], attributes.GetProperty("attributes").EnumerateArray().Select(a => a.GetString()));
        Assert.Contains("service.name", attributes.GetProperty("resource").EnumerateArray().Select(a => a.GetString()));

        // Cumulative: 10 → 40 → 100, then a reset (new start time) to 5. The first point is the baseline (the series
        // started before the range).
        Assert.Equal(95.0, await ValueAsync($"metric increase(test.{run}.requests)"));
        Assert.Equal(4.0, await ValueAsync($"metric count(test.{run}.requests)"));
        Assert.Equal(5.0, await ValueAsync($"metric last(test.{run}.requests)"));
        // Without time(): over the whole range (69 minutes).
        Assert.Equal(Math.Round(95.0 / 4140, 9), await ValueAsync($"metric rate(test.{run}.requests)"));

        // Gauges: each host's latest value, added up; or grouped.
        Assert.Equal(7.0, await ValueAsync($"metric last(test.{run}.cpu)"));
        var byHost = await QueryAsync($"metric max(test.{run}.cpu) where @Service = 'checkout' group by host");
        Assert.Equal(
            [("a", 3.0), ("b", 5.0)],
            byHost.GetProperty("rows").EnumerateArray().Select(r => (r[0].GetString(), r[1].GetDouble())));
        Assert.Equal(["host", $"max(test.{run}.cpu)"], byHost.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(2.0, await ValueAsync($"metric min(test.{run}.cpu) where host = 'a'"));

        // Histogram (cumulative): from (count 2, sum 60, buckets [1, 1, 0]) to (count 6, sum 400, buckets [2, 3, 1]).
        Assert.Equal(4.0, await ValueAsync($"metric count(test.{run}.latency)"));
        Assert.Equal(340.0, await ValueAsync($"metric sum(test.{run}.latency)"));
        Assert.Equal(85.0, await ValueAsync($"metric avg(test.{run}.latency)"));
        Assert.Equal(55.0, await ValueAsync($"metric percentile(test.{run}.latency, 50)"));

        // Per minute: the increase within each bucket.
        var perMinute = await QueryAsync($"metric increase(test.{run}.requests) group by time(1m)");
        Assert.Equal(
            [(T0, 30.0), (T0.AddMinutes(1), 60.0), (T0.AddMinutes(2), 5.0)],
            perMinute.GetProperty("rows").EnumerateArray().Select(r => (r[0].GetDateTimeOffset(), r[1].GetDouble())));
    }

    [Fact]
    public async Task Json_metrics_are_ingested_and_a_function_that_does_not_apply_is_a_400()
    {
        var run = Run();
        var json = $$$"""
            {"resourceMetrics":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"api"}}]},
              "scopeMetrics":[{"metrics":[
                {"name":"test.{{{run}}}.queue","unit":"1","gauge":{"dataPoints":[
                  {"timeUnixNano":"{{{Nanos(T0)}}}","asInt":"12"},
                  {"timeUnixNano":"{{{Nanos(T0.AddSeconds(30))}}}","asDouble":8.5}]}}]}]}]}
            """;

        var response = await factory.CreateClient().PostAsync("/v1/metrics", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(JsonParser.Default.Parse<ExportMetricsServiceResponse>(await response.Content.ReadAsStringAsync(Ct)).PartialSuccess);
        Assert.Equal(10.25, await ValueAsync($"metric avg(test.{run}.queue)"));

        var invalid = await _client.PostAsJsonAsync("/api/query", new { query = $"metric rate(test.{run}.queue)", from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var problem = await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(
            $"rate() doesn't apply to test.{run}.queue, a gauge; use avg, min, max, sum, count, last.",
            problem.GetProperty("errors").GetProperty("query")[0].GetString());

        var signals = await _client.PostAsJsonAsync("/api/query", new { query = $"metric avg(test.{run}.queue)", signals = new[] { 1 } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, signals.StatusCode);
    }

    [Fact]
    public async Task Grpc_metrics_are_ingested()
    {
        var run = Run();
        var response = await OtlpGrpcTests.Invoker(factory).AsyncUnaryCall(OtlpGrpc.ExportMetrics, null, new(cancellationToken: Ct), Request(run));

        Assert.Equal(1, response.PartialSuccess.RejectedDataPoints);
        Assert.Equal(95.0, await ValueAsync($"metric increase(test.{run}.requests)"));
    }

    [Fact]
    public async Task Histograms_whose_bucket_counts_overflow_or_dont_add_up_are_rejected_and_the_rest_stored()
    {
        var run = Run();
        var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Delta };
        histogram.DataPoints.Add(new HistogramDataPoint { TimeUnixNano = Nanos(T0), Count = 2, ExplicitBounds = { 10 }, BucketCounts = { ulong.MaxValue, ulong.MaxValue } });
        histogram.DataPoints.Add(new HistogramDataPoint { TimeUnixNano = Nanos(T0), Count = 3, ExplicitBounds = { 10 }, BucketCounts = { 1, 1 } });
        histogram.DataPoints.Add(new HistogramDataPoint { TimeUnixNano = Nanos(T0), Count = 2, ExplicitBounds = { 10 }, BucketCounts = { 1, 1 } });
        var request = new ExportMetricsServiceRequest
        {
            ResourceMetrics = { new ResourceMetrics { ScopeMetrics = { new ScopeMetrics { Metrics = { new Metric { Name = $"test.{run}.sizes", Histogram = histogram } } } } } },
        };

        var response = await factory.CreateClient().PostAsync("/v1/metrics", Protobuf(request), Ct);

        var export = ExportMetricsServiceResponse.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(2, export.PartialSuccess.RejectedDataPoints);
        Assert.Equal($"A histogram's 'bucket_counts' can't be over {long.MaxValue}.", export.PartialSuccess.ErrorMessage);
        Assert.Equal(2.0, await ValueAsync($"metric count(test.{run}.sizes)"));
    }

    [Fact]
    public async Task Metric_reads_need_a_user_and_ingest_isnt_a_cookie_endpoint()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/metrics", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateAuthenticatedClient(Role.Viewer).GetAsync("/api/metrics", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/metrics/attributes", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.CreateClient().PostAsync("/v1/metric", Protobuf(new ExportMetricsServiceRequest()), Ct)).StatusCode);
    }

    private async Task<JsonElement> QueryAsync(string query)
    {
        var response = await _client.PostAsJsonAsync("/api/query", new { query, from = T0.AddHours(-1), to = T0.AddMinutes(9) }, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<double?> ValueAsync(string query)
    {
        var result = await QueryAsync(query);
        var row = Assert.Single(result.GetProperty("rows").EnumerateArray());
        var value = row[row.GetArrayLength() - 1];
        return value.ValueKind == JsonValueKind.Null ? null : Math.Round(value.GetDouble(), 9);
    }

    private static string Run() => "r" + Guid.NewGuid().ToString("N")[..12];

    private static string Iso(DateTimeOffset at) => Uri.EscapeDataString(at.ToString("O"));

    internal static ulong Nanos(DateTimeOffset at) => (ulong)(at - DateTimeOffset.UnixEpoch).Ticks * 100;

    internal static ByteArrayContent Protobuf(ExportMetricsServiceRequest request)
    {
        var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.ContentType = new("application/x-protobuf");
        return content;
    }

    /// <summary>
    /// <c>test.{run}.cpu</c> (gauge, hosts a and b), <c>test.{run}.requests</c> (cumulative monotonic sum with a reset),
    /// <c>test.{run}.latency</c> (cumulative histogram, bounds 10 and 100) and a summary, which is rejected.
    /// </summary>
    internal static ExportMetricsServiceRequest Request(string run)
    {
        // Started before the ranges queried, so a series' first point is its baseline (not growth in the range).
        var start = Nanos(T0.AddHours(-2));
        NumberDataPoint Number(DateTimeOffset at, double value, ulong startTime = 0, params KeyValue[] attributes)
        {
            var point = new NumberDataPoint { TimeUnixNano = Nanos(at), StartTimeUnixNano = startTime, AsDouble = value };
            point.Attributes.Add(attributes);
            return point;
        }

        HistogramDataPoint Histogram(DateTimeOffset at, ulong count, double sum, ulong[] buckets) => new()
        {
            TimeUnixNano = Nanos(at),
            StartTimeUnixNano = start,
            Count = count,
            Sum = sum,
            Min = 1,
            Max = 500,
            ExplicitBounds = { 10, 100 },
            BucketCounts = { buckets },
        };

        var requests = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true };
        requests.DataPoints.Add([
            Number(T0, 10, start),
            Number(T0.AddSeconds(30), 40, start),
            Number(T0.AddSeconds(60), 100, start),
            Number(T0.AddSeconds(150), 5, Nanos(T0.AddSeconds(120))),
        ]);
        var cpu = new Gauge();
        cpu.DataPoints.Add([
            Number(T0, 2, 0, Kv("host", "a")),
            Number(T0.AddSeconds(10), 3, 0, Kv("host", "a")),
            Number(T0, 5, 0, Kv("host", "b")),
            Number(T0.AddSeconds(10), 4, 0, Kv("host", "b")),
        ]);
        var latency = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative };
        latency.DataPoints.Add([Histogram(T0, 2, 60, [1, 1, 0]), Histogram(T0.AddSeconds(60), 6, 400, [2, 3, 1])]);
        var summary = new Summary();
        summary.DataPoints.Add(new SummaryDataPoint { TimeUnixNano = Nanos(T0), Count = 1, Sum = 1 });

        var scope = new ScopeMetrics { Scope = new InstrumentationScope { Name = "tests", Version = "1.0" } };
        scope.Metrics.Add([
            new Metric { Name = $"test.{run}.requests", Unit = "{request}", Description = "Requests served", Sum = requests },
            new Metric { Name = $"test.{run}.cpu", Unit = "1", Gauge = cpu },
            new Metric { Name = $"test.{run}.latency", Unit = "ms", Histogram = latency },
            new Metric { Name = $"test.{run}.summary", Summary = summary },
        ]);
        var resource = new ResourceMetrics { Resource = new Resource { Attributes = { Kv("service.name", "checkout"), Kv("deployment.environment", "prod") } } };
        resource.ScopeMetrics.Add(scope);
        return new ExportMetricsServiceRequest { ResourceMetrics = { resource } };
    }

    private static KeyValue Kv(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };
}
