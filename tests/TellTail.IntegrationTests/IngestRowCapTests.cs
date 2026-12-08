using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Metrics.V1;
using TellTail.Server;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace TellTail.IntegrationTests;

/// <summary>
/// A request with more rows than the ingest queue holds (here 2) is refused while it is built, at the first row past the
/// cap: 413 (gRPC <c>RESOURCE_EXHAUSTED</c>), nothing stored, as when the queue refuses it. One at the cap is stored.
/// </summary>
public sealed class IngestRowCapTests : IAsyncDisposable
{
    private const int Cap = 2;
    private const string TooMany = "send at most 2 per request";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:QueueCapacity"] = $"{Cap}" });

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Theory]
    [InlineData("/ingest/clef")]
    [InlineData("/api/events/raw")]
    [InlineData("/api/events/raw?clef")]
    public async Task Clef_over_the_cap_is_a_413_and_stores_nothing(string path)
    {
        var client = _server.CreateClient();
        var over = Run();
        var under = Run();

        var refused = await client.PostAsync(path, Clef(over, Cap + 1), Ct);
        var stored = await client.PostAsync(path, Clef(under, Cap), Ct);

        await AssertProblem(refused, "Too many events in one request");
        Assert.Equal(HttpStatusCode.Created, stored.StatusCode);
        Assert.Equal(Cap, (await Events()).Count(e => Run(e) == under));
        Assert.DoesNotContain(await Events(), e => Run(e) == over);
    }

    // Invalid lines aren't events, so they don't count.
    [Fact]
    public async Task Clef_rejected_lines_dont_count_toward_the_cap()
    {
        var run = Run();
        var body = new StringContent(await Clef(run, Cap).ReadAsStringAsync(Ct) + "not json\n{\"@t\":\"10:30\"}\n", Encoding.UTF8, "application/x-ndjson");

        var response = await _server.CreateClient().PostAsync("/ingest/clef", body, Ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("rejected").GetInt32());
    }

    [Fact]
    public async Task Json_over_the_cap_is_a_413_and_stores_nothing()
    {
        var client = _server.CreateClient();
        var over = Run();
        var under = Run();

        var refused = await client.PostAsync("/api/ingest/json", Json(over, Cap + 1), Ct);
        var stored = await client.PostAsync("/api/ingest/json", Json(under, Cap), Ct);

        await AssertProblem(refused, "Too many events in one request");
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        Assert.Equal(Cap, (await Events()).Count(e => Run(e) == under));
        Assert.DoesNotContain(await Events(), e => Run(e) == over);
    }

    [Theory]
    [InlineData("application/x-protobuf")]
    [InlineData("application/json")]
    public async Task Otlp_logs_over_the_cap_are_a_413_and_store_nothing(string contentType)
    {
        var client = _server.CreateClient();
        var over = Run();
        var under = Run();

        var refused = await client.PostAsync("/v1/logs", Otlp(Logs(over, Cap + 1), contentType), Ct);
        var stored = await client.PostAsync("/v1/logs", Otlp(Logs(under, Cap), contentType), Ct);

        await AssertOtlpStatus(refused, contentType, "Too many events in one request");
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        Assert.Equal(Cap, (await Events()).Count(e => Run(e) == under));
        Assert.DoesNotContain(await Events(), e => Run(e) == over);
    }

    [Theory]
    [InlineData("application/x-protobuf")]
    [InlineData("application/json")]
    public async Task Otlp_spans_over_the_cap_are_a_413_and_store_nothing(string contentType)
    {
        var client = _server.CreateClient();
        var over = OtlpTraceTests.NewTraceId();
        var under = OtlpTraceTests.NewTraceId();

        var refused = await client.PostAsync("/v1/traces", Otlp(Spans(over, Cap + 1), contentType), Ct);
        var stored = await client.PostAsync("/v1/traces", Otlp(Spans(under, Cap), contentType), Ct);

        await AssertOtlpStatus(refused, contentType, "Too many spans in one request");
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
        var admin = _server.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/traces/{under}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/traces/{over}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Otlp_metric_points_over_the_cap_are_a_413()
    {
        var client = _server.CreateClient();

        var refused = await client.PostAsync("/v1/metrics", OtlpMetricTests.Protobuf(Points(Run(), Cap + 1)), Ct);
        var stored = await client.PostAsync("/v1/metrics", OtlpMetricTests.Protobuf(Points(Run(), Cap)), Ct);

        await AssertOtlpStatus(refused, "application/x-protobuf", "Too many data points in one request");
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
    }

    [Fact]
    public async Task Grpc_over_the_cap_is_resource_exhausted()
    {
        var invoker = OtlpGrpcTests.Invoker(_server);
        var options = new CallOptions(cancellationToken: Ct);

        var logs = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(OtlpGrpc.ExportLogs, null, options, Logs(Run(), Cap + 1)).ResponseAsync);
        var spans = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(OtlpGrpc.ExportTraces, null, options, Spans(OtlpTraceTests.NewTraceId(), Cap + 1)).ResponseAsync);
        var points = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(OtlpGrpc.ExportMetrics, null, options, Points(Run(), Cap + 1)).ResponseAsync);

        foreach (var (ex, what) in new[] { (logs, "events"), (spans, "spans"), (points, "data points") })
        {
            Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
            Assert.Equal($"Too many {what} in one request; {TooMany}.", ex.Status.Detail);
        }

        // At the cap, stored.
        await invoker.AsyncUnaryCall(OtlpGrpc.ExportLogs, null, options, Logs(Run(), Cap));
        await invoker.AsyncUnaryCall(OtlpGrpc.ExportTraces, null, options, Spans(OtlpTraceTests.NewTraceId(), Cap));
        await invoker.AsyncUnaryCall(OtlpGrpc.ExportMetrics, null, options, Points(Run(), Cap));
    }

    // With the compat header too; rows count as built, before the key's minimum level drops any.
    [Fact]
    public async Task A_key_sent_in_the_compat_header_is_refused_alike_before_its_minimum_level_applies()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:QueueCapacity"] = $"{Cap}",
            ["Ingest:RequireApiKey"] = "true",
        });
        var created = await server.CreateAuthenticatedClient().PostAsJsonAsync("/api/apikeys", new { title = "clef", minimumLevel = "Warning" }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/events/raw?clef") { Content = Clef(Run(), Cap + 1) };
        request.Headers.Add(ApiKeyAuthentication.CompatHeader, token);

        var response = await server.CreateClient().SendAsync(request, Ct);

        await AssertProblem(response, "Too many events in one request");
    }

    private static async Task AssertProblem(HttpResponseMessage response, string title)
    {
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal($"{title}; {TooMany}.", problem.GetProperty("title").GetString());
    }

    private static async Task AssertOtlpStatus(HttpResponseMessage response, string contentType, string message)
    {
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        var status = contentType == "application/json"
            ? JsonParser.Default.Parse<Google.Rpc.Status>(Encoding.UTF8.GetString(bytes))
            : Google.Rpc.Status.Parser.ParseFrom(bytes);
        Assert.Equal(8, status.Code); // RESOURCE_EXHAUSTED
        Assert.Equal($"{message}; {TooMany}.", status.Message);
    }

    private async Task<List<EventDto>> Events() =>
        (await _server.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct))!.Events;

    private static string Run() => Guid.NewGuid().ToString("N");

    private static string? Run(EventDto e) => e.Attributes.TryGetValue("Run", out var run) ? run.GetString() : null;

    private static StringContent Clef(string run, int count) => new(
        string.Concat(Enumerable.Range(0, count).Select(i => $$"""{"@t":"2026-12-03T10:00:00Z","@m":"e{{i}}","Run":"{{run}}"}""" + "\n")),
        Encoding.UTF8,
        "application/x-ndjson");

    private static StringContent Json(string run, int count) => new(
        JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => new Dictionary<string, object> { ["message"] = $"e{i}", ["Run"] = run })),
        Encoding.UTF8,
        "application/json");

    // OTLP/JSON as OTLP/HTTP clients send it: ids in hex, not protobuf JSON's base64.
    private static ByteArrayContent Otlp(IMessage request, string contentType)
    {
        if (contentType != "application/json")
        {
            var protobuf = new ByteArrayContent(request.ToByteArray());
            protobuf.Headers.ContentType = new(contentType);
            return protobuf;
        }

        var json = JsonNode.Parse(JsonFormatter.Default.Format(request))!;
        HexIds(json);
        return new StringContent(json.ToJsonString(), Encoding.UTF8, contentType);
    }

    private static void HexIds(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj.ToList())
                {
                    if (name is "traceId" or "spanId" or "parentSpanId" && value is JsonValue id)
                    {
                        obj[name] = Convert.ToHexStringLower(Convert.FromBase64String(id.GetValue<string>()));
                    }
                    else
                    {
                        HexIds(value);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    HexIds(item);
                }

                break;
        }
    }

    private static OpenTelemetry.Proto.Collector.Logs.V1.ExportLogsServiceRequest Logs(string run, int count)
    {
        var request = OtlpIngestTests.Request(run);
        var records = request.ResourceLogs[0].ScopeLogs[0].LogRecords;
        while (records.Count < count)
        {
            records.Add(records[0].Clone());
        }

        return request;
    }

    private static ExportTraceServiceRequest Spans(string traceId, int count)
    {
        var id = ByteString.CopyFrom(Convert.FromHexString(traceId));
        var request = new ExportTraceServiceRequest
        {
            ResourceSpans = { new OpenTelemetry.Proto.Trace.V1.ResourceSpans { ScopeSpans = { new OpenTelemetry.Proto.Trace.V1.ScopeSpans() } } },
        };
        for (var i = 1; i <= count; i++)
        {
            request.ResourceSpans[0].ScopeSpans[0].Spans.Add(new OtlpSpan
            {
                TraceId = id,
                SpanId = ByteString.CopyFrom(BitConverter.GetBytes((long)i)),
                Name = $"s{i}",
                StartTimeUnixNano = 1_796_299_200_000_000_000,
                EndTimeUnixNano = 1_796_299_200_001_000_000,
            });
        }

        return request;
    }

    private static ExportMetricsServiceRequest Points(string run, int count)
    {
        var gauge = new Gauge();
        for (var i = 0; i < count; i++)
        {
            gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = OtlpMetricTests.Nanos(OtlpMetricTests.T0.AddSeconds(i)), AsDouble = i });
        }

        var metric = new Metric { Name = $"test.{run}.cap", Gauge = gauge };
        return new() { ResourceMetrics = { new ResourceMetrics { ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } } };
    }
}
