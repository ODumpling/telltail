using System.Net;
using System.Net.Http.Json;
using Grpc.Core;
using Grpc.Net.Client;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Logs.V1;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>OTLP/gRPC <c>Export</c> for logs and traces, through a gRPC client on the in-memory server.</summary>
public sealed class OtlpGrpcTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logs_are_ingested_like_otlp_http(bool gzip)
    {
        var run = Guid.NewGuid().ToString("N");
        var headers = gzip ? new Metadata { { "grpc-internal-encoding-request", "gzip" } } : null;

        var response = await Invoker(factory).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(headers, cancellationToken: Ct), OtlpIngestTests.Request(run));

        Assert.Null(response.PartialSuccess);
        var page = await _client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        var e = Assert.Single(page!.Events, e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run);
        Assert.Equal(("Order 1042 failed", "Error", "checkout", "prod"), (e.Message, e.Level, e.Service, e.Environment));
        Assert.Equal(("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7"), (e.TraceId, e.SpanId));
    }

    [Fact]
    public async Task Rejected_records_are_reported_as_partial_success()
    {
        var request = OtlpIngestTests.Request(Guid.NewGuid().ToString("N"));
        request.ResourceLogs[0].ScopeLogs[0].LogRecords.Add(new LogRecord { Body = new() { StringValue = "nul \0" } });

        var response = await Invoker(factory).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), request);

        Assert.Equal(1, response.PartialSuccess.RejectedLogRecords);
        Assert.Contains("NUL", response.PartialSuccess.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Traces_are_ingested_and_readable_as_a_trace()
    {
        var traceId = OtlpTraceTests.NewTraceId();

        var response = await Invoker(factory).AsyncUnaryCall(OtlpGrpc.ExportTraces, null, new(cancellationToken: Ct), OtlpTraceTests.Request(traceId));

        Assert.Null(response.PartialSuccess);
        var trace = await _client.GetFromJsonAsync<TraceDto>($"/api/traces/{traceId}", Ct);
        Assert.Equal(["GET /orders/{id}", "SELECT orders"], trace!.Spans.Select(s => s.Name));
    }

    [Fact]
    public async Task Malformed_request_is_invalid_argument_and_an_oversized_one_resource_exhausted()
    {
        var raw = new Method<byte[], byte[]>(
            MethodType.Unary, OtlpGrpc.ExportLogs.ServiceName, OtlpGrpc.ExportLogs.Name, Marshallers.Create(b => b, b => b), Marshallers.Create(b => b, b => b));
        var invoker = Invoker(factory);

        var malformed = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(raw, null, new(cancellationToken: Ct), [0x0a, 0xff]).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, malformed.StatusCode);
        Assert.Equal("3", await GzipFlaggedStatus(factory, [1, 2, 3])); // not gzip: INVALID_ARGUMENT

        // Over the 30 MB request limit, also when it only gets there once decompressed.
        var gzip = new CallOptions(new Metadata { { "grpc-internal-encoding-request", "gzip" } }, cancellationToken: Ct);
        var huge = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(raw, null, gzip, new byte[40_000_000]).ResponseAsync);
        Assert.Equal(StatusCode.ResourceExhausted, huge.StatusCode);
        var plain = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(raw, null, new(cancellationToken: Ct), new byte[40_000_000]).ResponseAsync);
        Assert.Equal(StatusCode.ResourceExhausted, plain.StatusCode);
    }

    [Fact]
    public async Task Request_with_more_records_than_the_queue_holds_is_resource_exhausted()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:QueueCapacity"] = "1" });
        var request = OtlpIngestTests.Request("big");
        request.ResourceLogs[0].ScopeLogs[0].LogRecords.Add(request.ResourceLogs[0].ScopeLogs[0].LogRecords[0].Clone());

        var ex = await Assert.ThrowsAsync<RpcException>(() => Invoker(server).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), request).ResponseAsync);

        Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
    }

    // Profiles are refused at the first row past the queue's capacity, before the rest are built.
    [Fact]
    public async Task Profiles_with_more_rows_than_the_queue_holds_are_resource_exhausted()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:QueueCapacity"] = "1" });

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            Invoker(server).AsyncUnaryCall(OtlpGrpc.ExportProfiles, null, new(cancellationToken: Ct), ProfileIngestTests.Request("big")).ResponseAsync);

        Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
        Assert.Contains("at most 1", ex.Status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Empty_url_turns_otlp_grpc_off()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:OtlpGrpcUrl"] = "" });

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            Invoker(server).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), OtlpIngestTests.Request("off")).ResponseAsync);

        // Not mapped, so it is a web-app path, which takes GET and HEAD only: 404 for a gRPC call (UseUnservedPaths), the same
        // with or without a sign-in (it used to fall to the sign-in policy: Unauthenticated).
        Assert.Equal(StatusCode.Unimplemented, ex.StatusCode);
    }

    /// <summary>The <c>grpc-status</c> for a raw Export call whose one message is flagged gzip-compressed.</summary>
    private static async Task<string> GzipFlaggedStatus(TellTailFactory server, byte[] payload)
    {
        byte[] frame = [1, 0, 0, 0, (byte)payload.Length, .. payload];
        var request = new HttpRequestMessage(HttpMethod.Post, OtlpGrpc.ExportLogs.FullName) { Version = HttpVersion.Version20, Content = new ByteArrayContent(frame) };
        request.Content.Headers.ContentType = new("application/grpc");
        request.Headers.Add("grpc-encoding", "gzip");
        request.Headers.TE.Add(new("trailers"));
        var response = await server.CreateClient().SendAsync(request, Ct);
        await response.Content.ReadAsByteArrayAsync(Ct);
        return (response.TrailingHeaders.TryGetValues("grpc-status", out var trailer) ? trailer : response.Headers.GetValues("grpc-status")).Single();
    }

    /// <summary>A gRPC client on <paramref name="server"/>'s in-memory handler.</summary>
    internal static CallInvoker Invoker(TellTailFactory server) =>
        GrpcChannel.ForAddress(server.Server.BaseAddress, new GrpcChannelOptions { HttpHandler = server.Server.CreateHandler() }).CreateCallInvoker();
}

public sealed class OtlpGrpcKeyTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Export_needs_an_ingest_key_in_either_metadata_header_and_the_key_settings_apply()
    {
        var admin = factory.CreateAuthenticatedClient();
        var created = await admin.PostAsJsonAsync(
            "/api/apikeys", new { title = "otel", minimumLevel = "Warning", appliedProperties = new { env = "prod" } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
        var readOnly = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "r", permissions = new[] { "read" } }, Ct))
            .Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
        var run = Guid.NewGuid().ToString("N");

        Assert.Equal(StatusCode.Unauthenticated, await Status(null));
        Assert.Equal(StatusCode.Unauthenticated, await Status(new() { { "authorization", "Bearer nope" } }));
        Assert.Equal(StatusCode.PermissionDenied, await Status(new() { { "authorization", $"Bearer {readOnly}" } }));
        Assert.Equal(StatusCode.OK, await Status(new() { { "authorization", $"Bearer {token}" } }));
        Assert.Equal(StatusCode.OK, await Status(new() { { ApiKeyAuthentication.CompatHeader.ToLowerInvariant(), token } }));

        var debug = OtlpIngestTests.Request(run);
        debug.ResourceLogs[0].ScopeLogs[0].LogRecords[0].SeverityNumber = SeverityNumber.Debug;
        Assert.Equal(StatusCode.OK, await Status(new() { { "authorization", $"Bearer {token}" } }, debug));

        var page = await admin.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        var events = page!.Events.Where(e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run).ToList();
        Assert.Equal(2, events.Count); // the Debug record is below the key's minimum level
        Assert.All(events, e => Assert.Equal(("Error", "prod"), (e.Level, e.Attributes["env"].GetString())));
        Assert.All(events, e => Assert.NotNull(e.ApiKeyId));

        async Task<StatusCode> Status(Metadata? headers, ExportLogsServiceRequest? request = null)
        {
            try
            {
                await OtlpGrpcTests.Invoker(factory).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(headers, cancellationToken: Ct), request ?? OtlpIngestTests.Request(run));
                return StatusCode.OK;
            }
            catch (RpcException ex)
            {
                return ex.StatusCode;
            }
        }
    }
}
