using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Server;

namespace TellTail.IntegrationTests;

public sealed class OtlpIngestTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Protobuf_logs_are_ingested_with_resource_service_level_and_trace_ids(bool gzip)
    {
        var run = Guid.NewGuid().ToString("N");
        var content = new ByteArrayContent(gzip ? Gzip(Request(run).ToByteArray()) : Request(run).ToByteArray());
        content.Headers.ContentType = new("application/x-protobuf");
        if (gzip)
        {
            content.Headers.ContentEncoding.Add("gzip");
        }

        var response = await _client.PostAsync("/v1/logs", content, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-protobuf", response.Content.Headers.ContentType?.MediaType);
        var result = ExportLogsServiceResponse.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync(Ct));
        Assert.Null(result.PartialSuccess);

        var e = Assert.Single(await EventsOfRun(run));
        Assert.Equal("Order 1042 failed", e.Message);
        Assert.Equal("Order {OrderId} failed", e.MessageTemplate);
        Assert.Equal("Error", e.Level);
        Assert.Equal("checkout", e.Service);
        Assert.Equal("prod", e.Environment);
        Assert.Equal("host-1", e.Resource["host.name"]);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", e.TraceId);
        Assert.Equal("00f067aa0ba902b7", e.SpanId);
        Assert.Equal(1042, e.Attributes["OrderId"].GetInt32());
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T12:00:00Z"), e.Timestamp);
    }

    [Fact]
    public async Task Json_logs_are_ingested_and_rejected_records_reported_as_partial_success()
    {
        var run = Guid.NewGuid().ToString("N");
        var json = $$$"""
            {"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"api"}}]},
              "scopeLogs":[{"logRecords":[
                {"timeUnixNano":"1796299200000000000","severityNumber":13,"body":{"stringValue":"slow"},
                 "traceId":"4bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b7",
                 "attributes":[{"key":"Run","value":{"stringValue":"{{{run}}}"}}]},
                {"body":{"stringValue":"nul \u0000"},"attributes":[{"key":"Run","value":{"stringValue":"{{{run}}}"}}]}]}]}]}
            """;

        var response = await _client.PostAsync("/v1/logs", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var result = JsonParser.Default.Parse<ExportLogsServiceResponse>(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(1, result.PartialSuccess.RejectedLogRecords);
        Assert.Contains("NUL", result.PartialSuccess.ErrorMessage, StringComparison.Ordinal);

        var e = Assert.Single(await EventsOfRun(run));
        Assert.Equal(("slow", "Warning", "api"), (e.Message, e.Level, e.Service));
        Assert.Equal(("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7"), (e.TraceId, e.SpanId));
    }

    [Theory]
    [InlineData("application/x-protobuf", "\u000aÿ", null, HttpStatusCode.BadRequest)]
    [InlineData("application/json", "{\"resourceLogs\":", null, HttpStatusCode.BadRequest)]
    [InlineData("application/x-protobuf", "not gzip", "gzip", HttpStatusCode.BadRequest)]
    [InlineData("application/x-protobuf", "", "br", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("text/plain", "", null, HttpStatusCode.UnsupportedMediaType)]
    public async Task Bad_payloads_get_an_error_status_body(string contentType, string body, string? encoding, HttpStatusCode expected)
    {
        var content = new ByteArrayContent(Encoding.Latin1.GetBytes(body));
        content.Headers.ContentType = new(contentType);
        if (encoding is not null)
        {
            content.Headers.ContentEncoding.Add(encoding);
        }

        var response = await _client.PostAsync("/v1/logs", content, Ct);

        Assert.Equal(expected, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        var status = contentType == "application/json"
            ? JsonParser.Default.Parse<Google.Rpc.Status>(Encoding.UTF8.GetString(bytes))
            : Google.Rpc.Status.Parser.ParseFrom(bytes);
        Assert.NotEmpty(status.Message);
    }

    [Fact]
    public async Task Gzip_bomb_is_rejected_as_too_large()
    {
        var content = new ByteArrayContent(Gzip(new byte[40_000_000]));
        content.Headers.ContentType = new("application/x-protobuf");
        content.Headers.ContentEncoding.Add("gzip");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await _client.PostAsync("/v1/logs", content, Ct)).StatusCode);
    }

    [Fact]
    public async Task Unknown_otlp_paths_are_404_not_spa()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/v1/nope", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/v1/logs", Ct)).StatusCode);
    }

    internal static ExportLogsServiceRequest Request(string run) => new()
    {
        ResourceLogs =
        {
            new ResourceLogs
            {
                Resource = new Resource
                {
                    Attributes =
                    {
                        Kv("service.name", "checkout"), Kv("deployment.environment.name", "prod"), Kv("host.name", "host-1"),
                    },
                },
                ScopeLogs =
                {
                    new ScopeLogs
                    {
                        LogRecords =
                        {
                            new LogRecord
                            {
                                TimeUnixNano = 1_796_299_200_000_000_000,
                                SeverityNumber = SeverityNumber.Error,
                                Body = new AnyValue { StringValue = "Order {OrderId} failed" },
                                TraceId = ByteString.CopyFrom(Convert.FromHexString("4bf92f3577b34da6a3ce929d0e0e4736")),
                                SpanId = ByteString.CopyFrom(Convert.FromHexString("00f067aa0ba902b7")),
                                Attributes = { new KeyValue { Key = "OrderId", Value = new AnyValue { IntValue = 1042 } }, Kv("Run", run) },
                            },
                        },
                    },
                },
            },
        },
    };

    internal static ByteArrayContent Protobuf(ExportLogsServiceRequest request)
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

    private async Task<List<EventDto>> EventsOfRun(string run)
    {
        var page = await _client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        return [.. page!.Events.Where(e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run)];
    }
}

public sealed class OtlpIngestKeyTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _admin = factory.CreateAuthenticatedClient();

    [Fact]
    public async Task Logs_need_an_ingest_key_via_either_header_and_the_key_settings_apply()
    {
        var anonymous = factory.CreateClient();
        var created = await _admin.PostAsJsonAsync(
            "/api/apikeys", new { title = "otel", minimumLevel = "Warning", appliedProperties = new { env = "prod" } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
        var readOnly = (await (await _admin.PostAsJsonAsync("/api/apikeys", new { title = "r", permissions = new[] { "read" } }, Ct))
            .Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
        var run = Guid.NewGuid().ToString("N");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(OtlpIngestTests.Request(run)), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(anonymous, "Bearer", "nope", run)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(anonymous, "Bearer", readOnly, run)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(anonymous, "Bearer", token, run)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(anonymous, ApiKeyAuthentication.CompatHeader, token, run)).StatusCode);

        // A signed-in browser session is no substitute for a key, and keyed ingest needs no CSRF header.
        _admin.DefaultRequestHeaders.Remove(UserAuthentication.CsrfHeader);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _admin.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(OtlpIngestTests.Request(run)), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(_admin, "Bearer", token, run)).StatusCode);

        var debug = OtlpIngestTests.Request(run);
        debug.ResourceLogs[0].ScopeLogs[0].LogRecords[0].SeverityNumber = SeverityNumber.Debug;
        Assert.Equal(HttpStatusCode.OK, (await Send(anonymous, "Bearer", token, run, debug)).StatusCode);

        _admin.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var page = await _admin.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        var events = page!.Events.Where(e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run).ToList();
        Assert.Equal(3, events.Count); // the Debug record is below the key's minimum level
        Assert.All(events, e => Assert.Equal(("Error", "prod"), (e.Level, e.Attributes["env"].GetString())));
        Assert.All(events, e => Assert.NotNull(e.ApiKeyId));
    }

    private Task<HttpResponseMessage> Send(HttpClient client, string header, string token, string run, ExportLogsServiceRequest? body = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/logs") { Content = OtlpIngestTests.Protobuf(body ?? OtlpIngestTests.Request(run)) };
        if (header == "Bearer")
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        else
        {
            request.Headers.Add(header, token);
        }

        return client.SendAsync(request, Ct);
    }
}
