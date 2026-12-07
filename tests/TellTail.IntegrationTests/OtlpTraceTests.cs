using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using TellTail.Server;
using TellTail.Storage.Embedded;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace TellTail.IntegrationTests;

/// <summary><c>POST /v1/traces</c> and <c>GET /api/traces/{traceId}</c>.</summary>
public sealed class OtlpTraceTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Protobuf_traces_are_ingested_and_returned_as_a_trace(bool gzip)
    {
        var traceId = NewTraceId();
        var bytes = Request(traceId).ToByteArray();
        var content = new ByteArrayContent(gzip ? Gzip(bytes) : bytes);
        content.Headers.ContentType = new("application/x-protobuf");
        if (gzip)
        {
            content.Headers.ContentEncoding.Add("gzip");
        }

        var response = await factory.CreateClient().PostAsync("/v1/traces", content, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-protobuf", response.Content.Headers.ContentType?.MediaType);
        Assert.Null(ExportTraceServiceResponse.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(Ct)).PartialSuccess);

        var trace = await GetTrace(traceId.ToUpperInvariant());
        Assert.Equal(traceId, trace.TraceId);
        Assert.False(trace.Truncated);
        Assert.Equal(["GET /orders/{id}", "SELECT orders"], trace.Spans.Select(s => s.Name));
        var (root, child) = (trace.Spans[0], trace.Spans[1]);
        Assert.Null(root.ParentSpanId);
        Assert.Equal(root.SpanId, child.ParentSpanId);
        Assert.Equal(("Server", "Error", "boom"), (root.Kind, root.Status, root.StatusMessage));
        Assert.Equal(("checkout", "prod"), (root.Service, root.Environment));
        Assert.Equal(250_000_000, root.DurationNs);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T12:00:00Z"), root.Start);
        Assert.Equal("/orders/{id}", root.Attributes["http.route"].GetString());
        Assert.Equal("exception", Assert.Single(root.Events).Name);
        Assert.Equal("boom", root.Events[0].Attributes["exception.message"].GetString());
        Assert.Equal("Client", child.Kind);
    }

    [Fact]
    public async Task Json_traces_with_hex_ids_are_ingested_and_rejected_spans_reported_as_partial_success()
    {
        var traceId = NewTraceId();
        var json = $$$"""
            {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"api"}}]},
              "scopeSpans":[{"spans":[
                {"traceId":"{{{traceId}}}","spanId":"00f067aa0ba902b7","name":"work","kind":2,
                 "startTimeUnixNano":"1796299200000000000","endTimeUnixNano":"1796299200001000000",
                 "links":[{"traceId":"0af7651916cd43dd8448eb211c80319c","spanId":"b7ad6b7169203331"}]},
                {"traceId":"","spanId":"00f067aa0ba902b8","name":"no trace"}]}]}]}
            """;

        var response = await factory.CreateClient().PostAsync("/v1/traces", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = JsonParser.Default.Parse<ExportTraceServiceResponse>(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1, result.PartialSuccess.RejectedSpans);
        var span = Assert.Single((await GetTrace(traceId)).Spans);
        Assert.Equal(("work", "Server", "api", 1_000_000L), (span.Name, span.Kind, span.Service, span.DurationNs));
        Assert.Equal(("0af7651916cd43dd8448eb211c80319c", "b7ad6b7169203331"), (span.Links[0].TraceId, span.Links[0].SpanId));
    }

    [Theory]
    [InlineData("S/kvNXezTaajzpKdDg5HNg==", "00f067aa0ba902b7")] // base64 of 16 bytes
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736", "APBnqgupArc=")] // base64 of 8 bytes
    public async Task Json_ids_must_be_hex(string traceId, string spanId)
    {
        var json = $$"""{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"{{traceId}}","spanId":"{{spanId}}","name":"work"}]}]}]}""";

        var response = await factory.CreateClient().PostAsync("/v1/traces", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("application/x-protobuf", "\u000aÿ", null, HttpStatusCode.BadRequest)]
    [InlineData("application/x-protobuf", "", "br", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("text/plain", "", null, HttpStatusCode.UnsupportedMediaType)]
    public async Task Bad_trace_payloads_get_an_error_status_body(string contentType, string body, string? encoding, HttpStatusCode expected)
    {
        var content = new ByteArrayContent(Encoding.Latin1.GetBytes(body));
        content.Headers.ContentType = new(contentType);
        if (encoding is not null)
        {
            content.Headers.ContentEncoding.Add(encoding);
        }

        var response = await factory.CreateClient().PostAsync("/v1/traces", content, Ct);

        Assert.Equal(expected, response.StatusCode);
        Assert.NotEmpty(Google.Rpc.Status.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(Ct)).Message);
    }

    [Fact]
    public async Task Trace_api_validates_the_id_404s_unknown_traces_and_needs_a_signed_in_user()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/traces/not-a-trace", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/traces/{new string('g', 32)}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/traces/{NewTraceId()}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync($"/api/traces/{NewTraceId()}", Ct)).StatusCode);
    }

    internal static string NewTraceId() => Guid.NewGuid().ToString("N");

    internal static ExportTraceServiceRequest Request(string traceId)
    {
        var id = ByteString.CopyFrom(Convert.FromHexString(traceId));
        const ulong start = 1_796_299_200_000_000_000;
        return new ExportTraceServiceRequest
        {
            ResourceSpans =
            {
                new ResourceSpans
                {
                    Resource = new Resource { Attributes = { Kv("service.name", "checkout"), Kv("deployment.environment.name", "prod") } },
                    ScopeSpans =
                    {
                        new ScopeSpans
                        {
                            Spans =
                            {
                                new OtlpSpan
                                {
                                    TraceId = id,
                                    SpanId = ByteString.CopyFrom(Convert.FromHexString("1111111111111111")),
                                    Name = "SELECT orders",
                                    Kind = OtlpSpan.Types.SpanKind.Client,
                                    ParentSpanId = ByteString.CopyFrom(Convert.FromHexString("00f067aa0ba902b7")),
                                    StartTimeUnixNano = start + 10_000_000,
                                    EndTimeUnixNano = start + 60_000_000,
                                },
                                new OtlpSpan
                                {
                                    TraceId = id,
                                    SpanId = ByteString.CopyFrom(Convert.FromHexString("00f067aa0ba902b7")),
                                    Name = "GET /orders/{id}",
                                    Kind = OtlpSpan.Types.SpanKind.Server,
                                    StartTimeUnixNano = start,
                                    EndTimeUnixNano = start + 250_000_000,
                                    Status = new Status { Code = Status.Types.StatusCode.Error, Message = "boom" },
                                    Attributes = { Kv("http.route", "/orders/{id}") },
                                    Events = { new OtlpSpan.Types.Event { Name = "exception", TimeUnixNano = start + 200_000_000, Attributes = { Kv("exception.message", "boom") } } },
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    internal static ByteArrayContent Protobuf(ExportTraceServiceRequest request)
    {
        var content = new ByteArrayContent(request.ToByteArray());
        content.Headers.ContentType = new("application/x-protobuf");
        return content;
    }

    private static KeyValue Kv(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            gzip.Write(data);
        }

        return output.ToArray();
    }

    private async Task<TraceDto> GetTrace(string traceId) =>
        (await _client.GetFromJsonAsync<TraceDto>($"/api/traces/{traceId}", Ct))!;
}

public sealed class OtlpTraceKeyTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Traces_need_an_ingest_key_not_a_cookie_and_the_key_is_applied()
    {
        var admin = factory.CreateAuthenticatedClient();
        var created = await admin.PostAsJsonAsync("/api/apikeys", new { title = "otel", appliedProperties = new { env = "prod" } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
        var traceId = OtlpTraceTests.NewTraceId();

        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/traces") { Content = OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().SendAsync(request, Ct)).StatusCode);

        var trace = await admin.GetFromJsonAsync<TraceDto>($"/api/traces/{traceId}", Ct);
        Assert.Equal(2, trace!.Spans.Count);

        // Reading traces works like reading events: a signed-in user or a key with read permission.
        var reader = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "r", permissions = new[] { "read" } }, Ct))
            .Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
        var read = new HttpRequestMessage(HttpMethod.Get, $"/api/traces/{traceId}");
        read.Headers.Authorization = new AuthenticationHeaderValue("Bearer", reader);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().SendAsync(read, Ct)).StatusCode);
        Assert.All(trace.Spans, s => Assert.Equal("prod", s.Attributes["env"].GetString()));
        Assert.All(trace.Spans, s => Assert.NotNull(s.ApiKeyId));
    }
}

/// <summary>Spans sealed by the background sealer are still served by the trace API.</summary>
public sealed class SpanSealerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-span-sealer-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Row_count_trigger_seals_spans_and_the_trace_stays_readable_across_a_restart()
    {
        var settings = new Dictionary<string, string> { ["Storage:Seal:MaxRows"] = "2" };
        var traceId = OtlpTraceTests.NewTraceId();
        await using (var server = TellTailFactory.WithDataPath(_dataPath, settings))
        {
            (await server.CreateClient().PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).EnsureSuccessStatusCode();

            var store = server.Services.GetRequiredService<DuckDbEventStore>();
            for (var i = 0; i < 100 && (store.SpanHotRowCount > 0 || (await store.ListSpanSegmentsAsync(Ct)).Count == 0); i++)
            {
                await Task.Delay(100, Ct);
            }

            Assert.Equal(2, Assert.Single(await store.ListSpanSegmentsAsync(Ct)).Rows);
        }

        await using var restarted = TellTailFactory.WithDataPath(_dataPath, settings);
        var trace = await restarted.CreateAuthenticatedClient().GetFromJsonAsync<TraceDto>($"/api/traces/{traceId}", Ct);
        Assert.Equal(["GET /orders/{id}", "SELECT orders"], trace!.Spans.Select(s => s.Name));
    }
}

internal sealed record TraceDto(string TraceId, List<SpanDto> Spans, bool Truncated);

internal sealed record SpanDto(
    string TraceId,
    string SpanId,
    string? ParentSpanId,
    string Name,
    string Kind,
    DateTimeOffset Start,
    long DurationNs,
    string Status,
    string? StatusMessage,
    string? Service,
    string? Environment,
    Dictionary<string, JsonElement> Attributes,
    List<SpanEventDto> Events,
    List<SpanLinkDto> Links,
    Dictionary<string, string> Resource,
    uint? ApiKeyId,
    string? ErrorGroup = null);

internal sealed record SpanEventDto(string Name, DateTimeOffset Timestamp, Dictionary<string, JsonElement> Attributes);

internal sealed record SpanLinkDto(string TraceId, string SpanId, Dictionary<string, JsonElement> Attributes);
