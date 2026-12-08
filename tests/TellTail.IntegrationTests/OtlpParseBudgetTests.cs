using System.Net;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using OpenTelemetry.Proto.Collector.Logs.V1;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// An OTLP request that would take more than <c>Ingest:OtlpMaxExpansion</c> times its size once parsed (20 by default, at
/// least 64 MiB) is refused on its bytes before it is parsed: 413 with a <c>google.rpc.Status</c> of
/// <c>RESOURCE_EXHAUSTED</c> over HTTP, <c>RESOURCE_EXHAUSTED</c> over gRPC. Here one log record of 2 million empty
/// attributes: 4 MB of protobuf, about 130 MB parsed.
/// </summary>
public sealed class OtlpParseBudgetTests : IAsyncDisposable
{
    private const int Attributes = 2_000_000;
    private const string TooLarge = "The request would take more than ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string>());

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Theory]
    [InlineData("application/x-protobuf")]
    [InlineData("application/json")]
    public async Task Tiny_nested_values_past_the_budget_are_a_413(string contentType)
    {
        var client = _server.CreateClient();
        var run = Guid.NewGuid().ToString("N");

        var refused = await client.PostAsync("/v1/logs", Content(EmptyAttributes(contentType), contentType), Ct);
        var stored = await client.PostAsync("/v1/logs", Content(Encode(OtlpIngestTests.Request(run), contentType), contentType), Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        var bytes = await refused.Content.ReadAsByteArrayAsync(Ct);
        var status = contentType == "application/json"
            ? JsonParser.Default.Parse<Google.Rpc.Status>(Encoding.UTF8.GetString(bytes))
            : Google.Rpc.Status.Parser.ParseFrom(bytes);
        Assert.Equal(8, status.Code); // RESOURCE_EXHAUSTED
        Assert.StartsWith(TooLarge, status.Message);
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
    }

    // Over gRPC the bytes are sent as they are (a raw marshaller, rather than building 2 million attributes here).
    [Fact]
    public async Task Tiny_nested_values_past_the_budget_are_resource_exhausted_over_grpc()
    {
        var raw = new Method<byte[], ExportLogsServiceResponse>(
            MethodType.Unary, OtlpGrpc.ExportLogs.ServiceName, OtlpGrpc.ExportLogs.Name, Marshallers.Create(b => b, b => b), OtlpGrpc.ExportLogs.ResponseMarshaller);
        var invoker = OtlpGrpcTests.Invoker(_server);
        var options = new CallOptions(cancellationToken: Ct);

        var refused = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(raw, null, options, EmptyAttributes("application/x-protobuf")).ResponseAsync);
        await invoker.AsyncUnaryCall(OtlpGrpc.ExportLogs, null, options, OtlpIngestTests.Request(Guid.NewGuid().ToString("N")));

        Assert.Equal(StatusCode.ResourceExhausted, refused.StatusCode);
        Assert.StartsWith(TooLarge, refused.Status.Detail);
    }

    // 0 turns the check off: the same request is parsed and stored.
    [Fact]
    public async Task Zero_turns_the_check_off()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:OtlpMaxExpansion"] = "0" });

        var response = await server.CreateClient().PostAsync("/v1/logs", Content(EmptyAttributes("application/x-protobuf"), "application/x-protobuf"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // A record whose attributes are all empty: 2 bytes each as protobuf, 3 as OTLP/JSON.
    private static byte[] EmptyAttributes(string contentType)
    {
        if (contentType == "application/json")
        {
            var attributes = string.Join(",", Enumerable.Repeat("{}", Attributes));
            return Encoding.UTF8.GetBytes($$$"""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"x"},"attributes":[{{{attributes}}}]}]}]}]}""");
        }

        var record = new byte[(2 * Attributes) + 2];
        record[0] = 0x2A; // body, empty
        for (var i = 2; i < record.Length; i += 2)
        {
            record[i] = 0x32; // attributes, empty
        }

        return Len(1, Len(2, Len(2, record)));
    }

    private static byte[] Len(int field, byte[] inner)
    {
        using var stream = new MemoryStream();
        var output = new CodedOutputStream(stream);
        output.WriteTag(field, WireFormat.WireType.LengthDelimited);
        output.WriteLength(inner.Length);
        output.Flush();
        stream.Write(inner);
        return stream.ToArray();
    }

    // OTLP/JSON's ids are hex, where the proto3 JSON formatter writes base64: this one has none.
    private static byte[] Encode(ExportLogsServiceRequest request, string contentType)
    {
        if (contentType != "application/json")
        {
            return request.ToByteArray();
        }

        var record = request.ResourceLogs[0].ScopeLogs[0].LogRecords[0];
        record.TraceId = ByteString.Empty;
        record.SpanId = ByteString.Empty;
        return Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(request));
    }

    private static ByteArrayContent Content(byte[] body, string contentType)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new(contentType);
        return content;
    }
}
