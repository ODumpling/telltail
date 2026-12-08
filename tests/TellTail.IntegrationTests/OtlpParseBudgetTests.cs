using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Collector.Logs.V1;
using TellTail.Ingest.Otlp;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// An OTLP request that would take more than <c>Ingest:OtlpMaxExpansion</c> times its size once parsed (20 by default, at
/// least 64 MiB) is refused on its bytes before it is parsed: 413 with a <c>google.rpc.Status</c> of
/// <c>RESOURCE_EXHAUSTED</c> over HTTP, <c>RESOURCE_EXHAUSTED</c> over gRPC, counted in
/// <c>telltail.ingest.requests.too_large_to_parse</c>. Here one log record of 2 million empty attributes: 4 MB of
/// protobuf, about 130 MB parsed.
/// </summary>
public sealed class OtlpParseBudgetTests : IAsyncDisposable
{
    private const int Attributes = 2_000_000;
    private const string TooLarge = "The request would take more than ";

    // The bytes sent as they are (a raw marshaller, rather than building 2 million attributes here).
    private static readonly Method<byte[], ExportLogsServiceResponse> Raw = new(
        MethodType.Unary, OtlpGrpc.ExportLogs.ServiceName, OtlpGrpc.ExportLogs.Name, Marshallers.Create(b => b, b => b), OtlpGrpc.ExportLogs.ResponseMarshaller);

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
        Assert.Contains("Ingest:OtlpMaxExpansion", status.Message);
        Assert.Equal(HttpStatusCode.OK, stored.StatusCode);
    }

    [Fact]
    public async Task Tiny_nested_values_past_the_budget_are_resource_exhausted_over_grpc()
    {
        var invoker = OtlpGrpcTests.Invoker(_server);
        var options = new CallOptions(cancellationToken: Ct);

        var refused = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(Raw, null, options, EmptyAttributes("application/x-protobuf")).ResponseAsync);
        await invoker.AsyncUnaryCall(OtlpGrpc.ExportLogs, null, options, OtlpIngestTests.Request(Guid.NewGuid().ToString("N")));

        Assert.Equal(StatusCode.ResourceExhausted, refused.StatusCode);
        Assert.StartsWith(TooLarge, refused.Status.Detail);
    }

    // Each refusal is counted, by signal, apart from refusals for too many records.
    [Fact]
    public async Task Refusals_are_counted_in_a_metric()
    {
        var scope = _server.Services.GetRequiredService<IMeterFactory>();
        var counted = new List<(string Name, long Value, string? Signal)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == scope && instrument.Name.StartsWith("telltail.ingest.requests.too_", StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            string? signal = null;
            foreach (var tag in tags)
            {
                signal = tag.Key == "signal" ? tag.Value as string : signal;
            }

            lock (counted)
            {
                counted.Add((instrument.Name, value, signal));
            }
        });
        listener.Start();

        await _server.CreateClient().PostAsync("/v1/logs", Content(EmptyAttributes("application/x-protobuf"), "application/x-protobuf"), Ct);
        await Assert.ThrowsAsync<RpcException>(() => OtlpGrpcTests.Invoker(_server)
            .AsyncUnaryCall(Raw, null, new CallOptions(cancellationToken: Ct), EmptyAttributes("application/x-protobuf")).ResponseAsync);

        lock (counted)
        {
            Assert.Equal([("telltail.ingest.requests.too_large_to_parse", 1L, "logs"), ("telltail.ingest.requests.too_large_to_parse", 1L, "logs")], counted);
        }
    }

    // 0 turns the check off: the same requests are parsed and stored, over HTTP (protobuf and OTLP/JSON) and gRPC.
    [Fact]
    public async Task Zero_turns_the_check_off()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:OtlpMaxExpansion"] = "0" });
        var client = server.CreateClient();

        var protobuf = await client.PostAsync("/v1/logs", Content(EmptyAttributes("application/x-protobuf"), "application/x-protobuf"), Ct);
        var json = await client.PostAsync("/v1/logs", Content(EmptyAttributes("application/json"), "application/json"), Ct);
        await OtlpGrpcTests.Invoker(server).AsyncUnaryCall(Raw, null, new CallOptions(cancellationToken: Ct), EmptyAttributes("application/x-protobuf")).ResponseAsync;

        Assert.Equal(HttpStatusCode.OK, protobuf.StatusCode);
        Assert.Equal(HttpStatusCode.OK, json.StatusCode);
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

    private static byte[] Encode(ExportLogsServiceRequest request, string contentType) =>
        OtlpPayload.Encode(request, contentType == "application/json" ? OtlpEncoding.Json : OtlpEncoding.Protobuf);

    private static ByteArrayContent Content(byte[] body, string contentType)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new(contentType);
        return content;
    }
}
