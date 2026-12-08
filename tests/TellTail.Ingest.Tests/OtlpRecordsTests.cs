using System.Buffers;
using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using TellTail.Ingest.Otlp;

namespace TellTail.Ingest.Tests;

/// <summary>
/// OTLP requests are counted on their bytes before they are parsed (<see cref="OtlpRecords"/>): the count is what parsing
/// would build, and a request over the cap is refused having allocated next to nothing, however many records it sends.
/// </summary>
public sealed class OtlpRecordsTests
{
    private const int Cap = 1000;

    // An empty record is 2 bytes and about 150 parsed: a million of them, 2 MB of protobuf (a few KB gzipped), parsed to
    // about 150 MB before the normalizer's cap could refuse them.
    private const int Sent = 1_000_000;

    // Far below what parsing what was sent costs (hundreds of MB), and below the body's own size.
    private const long Bounded = 256 * 1024;

    [Fact]
    public void Protobuf_over_the_cap_is_refused_on_its_bytes_before_parsing()
    {
        var empty = Len(2, []);
        var cases = new (byte[] Body, Func<byte[], object> Parse, string What)[]
        {
            (Len(1, Len(2, Repeat(empty, Sent))), b => OtlpPayload.Parse<ExportLogsServiceRequest>(b, OtlpEncoding.Protobuf, Cap), "events"),
            (Len(1, Len(2, Repeat(empty, Sent))), b => OtlpPayload.Parse<ExportTraceServiceRequest>(b, OtlpEncoding.Protobuf, Cap), "spans"),
            (Len(1, Len(2, Len(2, Len(Metric.GaugeFieldNumber, Repeat(Len(1, []), Sent))))),
                b => OtlpPayload.Parse<ExportMetricsServiceRequest>(b, OtlpEncoding.Protobuf, Cap), "data points"),
        };

        foreach (var (body, parse, what) in cases)
        {
            Assert.Throws<TooManyRowsException>(() => parse(body)); // warm-up: first use of the parser and descriptors

            var (exception, allocated) = Measure(() => Assert.Throws<TooManyRowsException>(() => parse(body)));

            Assert.Equal($"Too many {what} in one request; send at most {Cap} per request.", exception.Message);
            Assert.True(allocated < Bounded, $"{what}: refusing {body.Length / 1024} KB allocated {allocated / 1024} KB.");
        }
    }

    // OTLP/gRPC hands the message over in segments; records split across them count alike.
    [Fact]
    public void Grpc_messages_are_counted_across_segments()
    {
        var record = Len(2, [0x08, 0x01]); // with a field, so tags and lengths straddle segments
        var over = Segments(Len(1, Len(2, Repeat(record, Sent))), 7);
        var under = Segments(Len(1, Len(2, Repeat(record, Cap))), 7);

        Assert.Throws<TooManyRowsException>(() => OtlpPayload.ParseProtobuf<ExportLogsServiceRequest>(over, Cap));
        var (exception, allocated) = Measure(() => Assert.Throws<TooManyRowsException>(() => OtlpPayload.ParseProtobuf<ExportLogsServiceRequest>(over, Cap)));

        Assert.Equal($"Too many events in one request; send at most {Cap} per request.", exception.Message);
        Assert.True(allocated < Bounded, $"Refusing allocated {allocated / 1024} KB.");
        Assert.Equal(Cap, OtlpPayload.ParseProtobuf<ExportLogsServiceRequest>(under, Cap).ResourceLogs[0].ScopeLogs[0].LogRecords.Count);
    }

    [Fact]
    public void Json_over_the_cap_is_refused_before_parsing()
    {
        var body = Encoding.UTF8.GetBytes($$"""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{{string.Join(",", Enumerable.Repeat("{}", Sent))}}]}]}]}""");

        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, Cap));
        var (exception, allocated) = Measure(() => Assert.Throws<TooManyRowsException>(
            () => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, Cap)));

        Assert.Equal($"Too many events in one request; send at most {Cap} per request.", exception.Message);
        Assert.True(allocated < Bounded, $"Refusing {body.Length / 1024} KB allocated {allocated / 1024} KB.");
    }

    // Kept, a million unknown fields in one record cost tens of MB parsed; they are dropped as they are read.
    [Fact]
    public void Unknown_fields_are_dropped()
    {
        var unknown = Repeat([0xA0, 0x06, 0x00], Sent); // field 100, varint 0
        var body = Len(1, Len(2, Len(2, [.. unknown, 0x2A, 0x03, 0x0A, 0x01, (byte)'x']))); // ... and body "x"

        OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, Cap);
        var (request, allocated) = Measure(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, Cap));

        var record = request.ResourceLogs[0].ScopeLogs[0].LogRecords.Single();
        Assert.Equal("x", record.Body.StringValue);
        Assert.Equal(new LogRecord { Body = new() { StringValue = "x" } }.CalculateSize(), record.CalculateSize());
        Assert.True(allocated < Bounded, $"Parsing allocated {allocated / 1024} KB.");
    }

    // Everything off the way to the records is skipped as parsing skips it: other fields of every wire type, groups, and
    // the path's own field numbers with another wire type (unknown fields to the parser).
    [Fact]
    public void The_count_is_what_parsing_builds()
    {
        byte[] Noise(int field) =>
        [
            .. Varint(field, 300), .. Fixed64(field + 1), .. Fixed32(field + 2), .. Len(field + 3, [1, 2, 3]),
            .. Group(field + 4, [.. Varint(1, 1), .. Group(2, Len(3, [9])), .. Len(2, Len(2, []))]),
            .. Varint(2, 7), // a path field number as a varint
        ];
        byte[] Records(int n) => Repeat(Len(2, [.. Len(5, Len(1, Encoding.UTF8.GetBytes("x"))), .. Noise(50)]), n);
        byte[] Scope(int n) => Len(2, [.. Noise(40), .. Len(1, Len(1, [])), .. Records(n), .. Noise(60)]);
        byte[] Resource(params int[] scopes) => Len(1, [.. Len(1, []), .. scopes.SelectMany(Scope), .. Noise(30)]);
        var body = (byte[])[.. Noise(20), .. Resource(3, 0, 4), .. Resource(), .. Resource(5), .. Noise(70)];

        var parsed = ExportLogsServiceRequest.Parser.ParseFrom(body);

        Assert.Equal(12, parsed.ResourceLogs.Sum(r => r.ScopeLogs.Sum(s => s.LogRecords.Count)));
        Assert.Equal(12, OtlpRecords.Logs.Count(new ReadOnlySequence<byte>(body)));
        Assert.Equal(12, OtlpRecords.Logs.Count(Segments(body, 3)));
        Assert.Equal(12, OtlpRecords.Spans.Count(new ReadOnlySequence<byte>(body))); // the same field numbers
        Assert.Equal(Cap + 1, OtlpRecords.Logs.Count(new ReadOnlySequence<byte>(Len(1, Len(2, Repeat(Len(2, []), Sent)))), Cap));
    }

    // Every kind of data point counts, as sent: ones with no recorded value, or of a kind that isn't stored, too.
    [Fact]
    public void Metric_data_points_of_every_kind_count()
    {
        var noValue = new NumberDataPoint { Flags = (uint)DataPointFlags.NoRecordedValueMask };
        var request = new ExportMetricsServiceRequest
        {
            ResourceMetrics =
            {
                new ResourceMetrics
                {
                    ScopeMetrics =
                    {
                        new ScopeMetrics
                        {
                            Metrics =
                            {
                                new Metric { Name = "g", Gauge = new Gauge { DataPoints = { new NumberDataPoint { AsInt = 1 }, noValue } } },
                                new Metric { Name = "s", Sum = new Sum { DataPoints = { new NumberDataPoint { AsDouble = 1 } } } },
                                new Metric { Name = "h", Histogram = new Histogram { DataPoints = { new HistogramDataPoint(), new HistogramDataPoint() } } },
                                new Metric { Name = "e", ExponentialHistogram = new ExponentialHistogram { DataPoints = { new ExponentialHistogramDataPoint() } } },
                                new Metric { Name = "q", Summary = new Summary { DataPoints = { new SummaryDataPoint(), new SummaryDataPoint() } } },
                                new Metric { Name = "none" },
                            },
                        },
                    },
                },
            },
        };

        Assert.Equal(8, OtlpRecords.DataPoints.Count(new ReadOnlySequence<byte>(request.ToByteArray())));
        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(request.ToByteArray(), OtlpEncoding.Protobuf, 7));
        Assert.Equal(request, OtlpPayload.Parse<ExportMetricsServiceRequest>(request.ToByteArray(), OtlpEncoding.Protobuf, 8));

        var json = Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(request));
        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(json, OtlpEncoding.Json, 7));
        Assert.Equal(request, OtlpPayload.Parse<ExportMetricsServiceRequest>(json, OtlpEncoding.Json, 8));
    }

    // A message whose length runs past the end: parsing builds what is there before failing, so that much counts.
    [Fact]
    public void Records_past_a_length_that_runs_out_still_count()
    {
        var records = Repeat(Len(2, []), Cap + 1);
        var body = (byte[])[0x0A, 0xFF, 0xFF, 0xFF, 0x07, .. Len(2, records)]; // resource_logs claiming 16 MB

        Assert.Equal(Cap + 1, OtlpRecords.Logs.Count(new ReadOnlySequence<byte>(body)));
        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, Cap));
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, Cap + 1));
    }

    // OTLP/JSON takes the proto field names too, and escapes in names; records under other fields don't count.
    [Theory]
    [InlineData("""{"resource_logs":[{"scope_logs":[{"log_records":[{},{},{}]}]}]}""", 3)]
    [InlineData("""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{},{}]},{"logRecords":[{"body":{"stringValue":"x"}}]}]}]}""", 3)]
    [InlineData("""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{}]}],"x":{"logRecords":[{},{},{}]}}],"logRecords":[{},{}]}""", 1)]
    [InlineData("""{"resourceLogs":[{"scopeLogs":[{"scope":{"logRecords":[{},{},{}]},"logRecords":[{"attributes":[{"key":"logRecords","value":{"arrayValue":{"values":[{},{}]}}}]}]}]}]}""", 1)]
    public void Json_records_are_counted_where_they_are(string json, int records)
    {
        var body = Encoding.UTF8.GetBytes(json);

        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, records - 1));
        var parsed = OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, records);
        Assert.Equal(records, parsed.ResourceLogs.Sum(r => r.ScopeLogs.Sum(s => s.LogRecords.Count)));
    }

    // Rewritten token by token, OTLP/JSON parses to the message it encodes: hex ids, escapes, non-ASCII text, numbers.
    [Fact]
    public void Json_parses_to_the_message_it_encodes()
    {
        var json = """
            {"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"api é 😀 \"q\""}}]},
              "scopeLogs":[{"logRecords":[{"timeUnixNano":"1796299200000000000","severityNumber":9,"traceId":"4BF92F3577B34DA6A3CE929D0E0E4736",
                "span_id":"00f067aa0ba902b7","body":{"stringValue":"naïve 日本 \n\t"},"flags":1,"droppedAttributesCount":2,
                "attributes":[{"key":"d","value":{"doubleValue":1.5e3}},{"key":"b","value":{"boolValue":true}},{"key":"n","value":null}]}]}]}]}
            """;

        var parsed = OtlpPayload.Parse<ExportLogsServiceRequest>(Encoding.UTF8.GetBytes(json), OtlpEncoding.Json, Cap);

        var resource = parsed.ResourceLogs[0].Resource.Attributes.Single();
        Assert.Equal("api é 😀 \"q\"", resource.Value.StringValue);
        var record = parsed.ResourceLogs[0].ScopeLogs[0].LogRecords.Single();
        Assert.Equal(Convert.FromHexString("4bf92f3577b34da6a3ce929d0e0e4736"), record.TraceId.ToByteArray());
        Assert.Equal(Convert.FromHexString("00f067aa0ba902b7"), record.SpanId.ToByteArray());
        Assert.Equal("naïve 日本 \n\t", record.Body.StringValue);
        Assert.Equal((1796299200000000000UL, SeverityNumber.Info, 1u, 2u), (record.TimeUnixNano, record.SeverityNumber, record.Flags, record.DroppedAttributesCount));
        Assert.Equal(1500, record.Attributes[0].Value.DoubleValue);
        Assert.True(record.Attributes[1].Value.BoolValue);
        Assert.Equal(AnyValue.ValueOneofCase.None, record.Attributes[2].Value?.ValueCase ?? AnyValue.ValueOneofCase.None);
    }

    [Theory]
    [InlineData("""{"resourceLogs":[]} {}""")]
    [InlineData("""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"traceId":"abc"}]}]}]}""")]
    [InlineData("""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"\udc00"}}]}]}]}""")]
    [InlineData("""{"resource\ud800Logs":[]}""")]
    [InlineData("""{"resourceLogs":[/* c */]}""")]
    [InlineData("null")]
    [InlineData("")]
    public void Malformed_json_is_invalid(string json)
    {
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(Encoding.UTF8.GetBytes(json), OtlpEncoding.Json, Cap));
    }

    [Fact]
    public void Json_text_that_is_not_utf8_is_invalid()
    {
        byte[] body = [.. "{\"resourceLogs\":[{\"scopeLogs\":[{\"logRecords\":[{\"body\":{\"stringValue\":\""u8, 0xC3, 0x28, .. "\"}}]}]}]}"u8];

        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, Cap));
    }

    private static (T Result, long Allocated) Measure<T>(Func<T> action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = action();
        return (result, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static byte[] Tag(int field, WireFormat.WireType type) => Raw(c => c.WriteTag(field, type));

    private static byte[] Len(int field, byte[] inner) => [.. Tag(field, WireFormat.WireType.LengthDelimited), .. Raw(c => c.WriteLength(inner.Length)), .. inner];

    private static byte[] Varint(int field, ulong value) => [.. Tag(field, WireFormat.WireType.Varint), .. Raw(c => c.WriteUInt64(value))];

    private static byte[] Fixed64(int field) => [.. Tag(field, WireFormat.WireType.Fixed64), 1, 2, 3, 4, 5, 6, 7, 8];

    private static byte[] Fixed32(int field) => [.. Tag(field, WireFormat.WireType.Fixed32), 1, 2, 3, 4];

    private static byte[] Group(int field, byte[] inner) =>
        [.. Tag(field, WireFormat.WireType.StartGroup), .. inner, .. Tag(field, WireFormat.WireType.EndGroup)];

    private static byte[] Raw(Action<CodedOutputStream> write)
    {
        var stream = new MemoryStream();
        var output = new CodedOutputStream(stream);
        write(output);
        output.Flush();
        return stream.ToArray();
    }

    private static byte[] Repeat(byte[] item, int count)
    {
        var bytes = new byte[item.Length * count];
        for (var i = 0; i < count; i++)
        {
            item.CopyTo(bytes, i * item.Length);
        }

        return bytes;
    }

    // The bytes in segments of `size`.
    private static ReadOnlySequence<byte> Segments(byte[] bytes, int size)
    {
        Segment? first = null, last = null;
        for (var offset = 0; offset < bytes.Length; offset += size)
        {
            var memory = bytes.AsMemory(offset, Math.Min(size, bytes.Length - offset));
            last = last is null ? first = new Segment(memory, 0) : last.Append(memory);
        }

        return first is null ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(first, 0, last!, last!.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }
}
