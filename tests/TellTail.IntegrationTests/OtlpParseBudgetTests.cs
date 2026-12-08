using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using TellTail.Ingest;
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

    private static readonly Method<byte[], ExportMetricsServiceResponse> RawMetrics = new(
        MethodType.Unary, OtlpGrpc.ExportMetrics.ServiceName, OtlpGrpc.ExportMetrics.Name, Marshallers.Create(b => b, b => b), OtlpGrpc.ExportMetrics.ResponseMarshaller);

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

    // A refusal is logged as a warning naming the setting, at most once a minute, whatever the clock's timestamps start at.
    [Fact]
    public void Refusals_are_logged_at_most_once_a_minute()
    {
        var clock = new ManualClock(-TimeSpan.FromDays(1).Ticks);
        var logger = new CapturingLogger();
        var refusals = new OtlpParseRefusals(_server.Services.GetRequiredService<IngestMetrics>(), logger, clock);
        var refused = new TooLargeToParseException(OtlpParseCost.MinBudget, 20);

        refusals.Refused("logs", refused);
        clock.Advance(TimeSpan.FromSeconds(59));
        refusals.Refused("traces", refused);
        var first = logger.Warnings.ToArray();
        clock.Advance(TimeSpan.FromSeconds(2));
        refusals.Refused("metrics", refused);

        var warning = Assert.Single(first);
        Assert.Contains("OTLP logs request was refused", warning);
        Assert.Contains("Ingest:OtlpMaxExpansion", warning);
        Assert.Equal(2, logger.Warnings.Count);
        Assert.Contains("OTLP metrics request was refused", logger.Warnings[1]);
    }

    // Which limit a request is refused for, over HTTP (protobuf and OTLP/JSON) and gRPC: past the record cap (here 1),
    // that, unless bytes before the record past it don't read; then bytes that don't read anywhere, past the budget or
    // not (a packed value cut short among them); then the budget.
    [Theory]
    [InlineData("application/x-protobuf")]
    [InlineData("application/json")]
    [InlineData("grpc")]
    public async Task The_record_cap_then_malformed_bytes_then_the_budget(string transport)
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Ingest:QueueCapacity"] = "1" });
        var client = server.CreateClient();
        var invoker = OtlpGrpcTests.Invoker(server);
        var encoding = transport == "application/json" ? "application/json" : "application/x-protobuf";
        var (big, small, bad) = (EmptyAttributes(encoding, record: true), Small(encoding), Bad(encoding));
        var cases = new (string Name, byte[] Body, string Refused)[]
        {
            ("past the budget, then the cap", Records(encoding, big, small), "records"),
            ("past the cap, then the budget", Records(encoding, small, small, big), "records"),
            ("malformed, then past the budget", Records(encoding, bad, big), "malformed"),
            ("past the budget, then malformed", [.. Records(encoding, big), .. Trailing(encoding)], "malformed"),
            ("malformed, then past the cap", Records(encoding, bad, small, small), "malformed"),
            ("past the cap, then malformed", Records(encoding, small, small, bad), "records"),
            ("past the budget alone", Records(encoding, big), "budget"),
        };

        foreach (var (name, body, expected) in cases)
        {
            var (status, message) = transport == "grpc"
                ? await Grpc(invoker, Raw, body)
                : await Http(client, "/v1/logs", body, encoding);
            AssertRefused(expected, status, message, name);
        }

        if (encoding == "application/x-protobuf")
        {
            // A metric's data points: the first's bucket counts cut short (a varint without its end), then two more.
            var points = Len(1, Len(2, Len(2, Len(10, [.. Len(1, Len(8, Len(2, [0x01, 0x80]))), .. Len(1, []), .. Len(1, [])]))));
            var (status, message) = transport == "grpc"
                ? await Grpc(invoker, RawMetrics, points)
                : await Http(client, "/v1/metrics", points, encoding);
            AssertRefused("malformed", status, message, "a packed value cut short, then past the cap");
        }
    }

    private static void AssertRefused(string expected, int status, string message, string name)
    {
        var (code, prefix) = expected switch
        {
            "records" => (8, "Too many "),
            "budget" => (8, TooLarge),
            _ => (3, "Malformed OTLP "), // INVALID_ARGUMENT
        };
        Assert.True(code == status && message.StartsWith(prefix, StringComparison.Ordinal), $"{name}: {status} {message}");
    }

    // The google.rpc.Status of an HTTP refusal, checked against its HTTP status.
    private static async Task<(int Code, string Message)> Http(HttpClient client, string path, byte[] body, string contentType)
    {
        var response = await client.PostAsync(path, Content(body, contentType), Ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        var status = contentType == "application/json"
            ? JsonParser.Default.Parse<Google.Rpc.Status>(Encoding.UTF8.GetString(bytes))
            : Google.Rpc.Status.Parser.ParseFrom(bytes);
        Assert.Equal(status.Code == 3 ? HttpStatusCode.BadRequest : HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        return (status.Code, status.Message);
    }

    private static async Task<(int Code, string Message)> Grpc<TResponse>(CallInvoker invoker, Method<byte[], TResponse> method, byte[] body)
        where TResponse : class
    {
        var refused = await Assert.ThrowsAsync<RpcException>(() => invoker.AsyncUnaryCall(method, null, new CallOptions(cancellationToken: Ct), body).ResponseAsync);
        return ((int)refused.StatusCode, refused.Status.Detail);
    }

    // One scope's log records, in a resource: as protobuf, or OTLP/JSON.
    private static byte[] Records(string contentType, params byte[][] records)
    {
        if (contentType == "application/x-protobuf")
        {
            return Len(1, Len(2, [.. records.SelectMany(r => r)]));
        }

        using var json = new MemoryStream();
        json.Write("""{"resourceLogs":[{"scopeLogs":[{"logRecords":["""u8);
        for (var i = 0; i < records.Length; i++)
        {
            json.Write(i == 0 ? [] : ","u8);
            json.Write(records[i]);
        }

        json.Write("]}]}]}"u8);
        return json.ToArray();
    }

    private static byte[] Small(string contentType) => contentType == "application/x-protobuf" ? Len(2, []) : "{}"u8.ToArray();

    // A record that doesn't read: a field of wire type 6; a control character in a string.
    private static byte[] Bad(string contentType) => contentType == "application/x-protobuf" ? Len(2, [0x0E]) : "{\"severityText\":\"\u0001\"}"u8.ToArray();

    // Bytes after the request that don't read: a field of wire type 6 at its top level; text after its JSON object.
    private static byte[] Trailing(string contentType) => contentType == "application/x-protobuf" ? [0x16] : " x"u8.ToArray();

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

    // A request of a record whose attributes are all empty (or, `record`, the record alone): 2 bytes each as protobuf, 3
    // as OTLP/JSON.
    private static byte[] EmptyAttributes(string contentType, bool record = false)
    {
        if (contentType == "application/json")
        {
            var attributes = string.Join(",", Enumerable.Repeat("{}", Attributes));
            var json = $$"""{"body":{"stringValue":"x"},"attributes":[{{attributes}}]}""";
            return Encoding.UTF8.GetBytes(record ? json : $$$"""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{{{json}}}]}]}]}""");
        }

        var fields = new byte[(2 * Attributes) + 2];
        fields[0] = 0x2A; // body, empty
        for (var i = 2; i < fields.Length; i += 2)
        {
            fields[i] = 0x32; // attributes, empty
        }

        return record ? Len(2, fields) : Len(1, Len(2, Len(2, fields)));
    }

    private sealed class ManualClock(long ticks) : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ticks;

        public void Advance(TimeSpan by) => ticks += by.Ticks;
    }

    private sealed class CapturingLogger : ILogger<OtlpParseRefusals>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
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
