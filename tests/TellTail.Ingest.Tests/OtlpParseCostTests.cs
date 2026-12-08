using System.Buffers;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Profiles.V1Development;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Profiles.V1Development;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using TellTail.Ingest.Otlp;

namespace TellTail.Ingest.Tests;

/// <summary>
/// What parsing an OTLP request takes is worked out on its bytes (<see cref="OtlpParseCost"/>), and a request that would
/// take more than its budget is refused before it is parsed: many tiny nested values cost 2 bytes each on the wire and
/// 50 to 160 parsed, while real telemetry takes a few times its size.
/// </summary>
/// <remarks>Allocation is measured on the test's own thread (<c>GC.GetAllocatedBytesForCurrentThread</c>), so tests running
/// beside it don't count.</remarks>
public sealed class OtlpParseCostTests
{
    private const int Expansion = 20; // Ingest:OtlpMaxExpansion's default
    private const long Megabyte = 1024 * 1024;

    // Tiny nested values, `n` of them in one request; `Dense`: values parsing keeps in an array of numbers (a few times
    // their size, so not refused).
    private static readonly Shape[] Shapes =
    [
        Shape.Of<ExportLogsServiceRequest>("log attributes", n => Logs(Repeat(Len(6, []), n)), n => JsonLogs($$$"""{"attributes":[{{{Items("{}", n)}}}]}""")),
        Shape.Of<ExportLogsServiceRequest>("AnyValue array", n => Logs(Len(5, Len(5, Repeat(Len(1, []), n)))), n => JsonLogs($$$$"""{"body":{"arrayValue":{"values":[{{{{Items("{}", n)}}}}]}}}""")),
        Shape.Of<ExportLogsServiceRequest>("AnyValue kvlist", n => Logs(Len(5, Len(6, Repeat(Len(1, []), n)))), n => JsonLogs($$$$"""{"body":{"kvlistValue":{"values":[{{{{Items("{}", n)}}}}]}}}""")),
        Shape.Of<ExportTraceServiceRequest>("span events", n => Traces(Repeat(Len(11, []), n)), n => JsonTraces($$$"""{"events":[{{{Items("{}", n)}}}]}""")),
        Shape.Of<ExportTraceServiceRequest>("span links", n => Traces(Repeat(Len(13, []), n)), n => JsonTraces($$$"""{"links":[{{{Items("{}", n)}}}]}""")),
        Shape.Of<ExportMetricsServiceRequest>("exemplars", n => Metrics(Len(5, Len(1, Repeat(Len(5, []), n)))),
            n => JsonMetrics($$$"""{"gauge":{"dataPoints":[{"exemplars":[{{{Items("{}", n)}}}]}]}}""")),
        Shape.Of<ExportMetricsServiceRequest>("JSON bucket counts", n => Metrics(Len(9, Len(1, Len(6, new byte[8 * n])))),
            n => JsonMetrics($$$"""{"histogram":{"dataPoints":[{"bucketCounts":[{{{Items("0", n)}}}]}]}}"""), denseProtobuf: true),
        Shape.Of<ExportProfilesServiceRequest>("profile samples", n => Len(1, Len(2, Len(2, Repeat(Len(2, []), n)))),
            n => $$$"""{"resourceProfiles":[{"scopeProfiles":[{"profiles":[{"samples":[{{{Items("{}", n)}}}]}]}]}]}"""),
        Shape.Of<ExportProfilesServiceRequest>("profile locations", n => Len(2, Repeat(Len(2, []), n)),
            n => $$$"""{"dictionary":{"locationTable":[{{{Items("{}", n)}}}]}}"""),
        Shape.Of<ExportMetricsServiceRequest>("exponential bucket counts", n => Metrics(Len(10, Len(1, Len(8, Len(2, new byte[n]))))), null, denseProtobuf: true),
        Shape.Of<ExportProfilesServiceRequest>("stack location indices", n => Len(2, Len(7, Len(1, new byte[n]))),
            n => $$$"""{"dictionary":{"stackTable":[{"locationIndices":[{{{Items("0", n)}}}]}]}}""", denseProtobuf: true),
        Shape.Of<ExportLogsServiceRequest>("empty byte strings", n => Logs(Len(5, Len(5, Repeat(Len(1, [0x3A, 0x00]), n)))), null),

        // Packed fixed-size values are added at once, into an array just large enough; one more doubles it.
        Shape.Of<ExportMetricsServiceRequest>("packed then unpacked bounds", n => Metrics(Len(9, Len(1, [.. Len(7, new byte[8 * n]), 0x39, .. new byte[8]]))), null, denseProtobuf: true),
        Shape.Of<ExportMetricsServiceRequest>("bounds packed one at a time", n => Metrics(Len(9, Len(1, Repeat(Len(7, new byte[8]), n)))), null, denseProtobuf: true),

        // A message field that isn't repeated, sent twice: merged (exponential buckets), or copied then merged (a oneof's).
        Shape.Of<ExportMetricsServiceRequest>("exponential buckets sent twice", n => Metrics(Len(10, Len(1, [.. Len(8, Len(2, new byte[n / 2])), .. Len(8, Len(2, new byte[n / 2]))]))), null, denseProtobuf: true),
        Shape.Of<ExportMetricsServiceRequest>("metric data sent twice", n => Metrics([.. Len(7, Repeat(Len(1, []), n / 2)), .. Len(7, Repeat(Len(1, []), n / 2))]), null),
    ];

    // A message field that isn't repeated, sent `k` times in one message: K squared to parse.
    private static readonly Shape[] Merges =
    [
        Shape.Of<ExportLogsServiceRequest>("AnyValue kvlist sent again and again", k => Logs(Repeat(Len(5, Len(6, Len(1, Len(1, "abcdefgh"u8.ToArray())))), k)), null),
        Shape.Of<ExportLogsServiceRequest>("AnyValue array sent again and again", k => Logs(Repeat(Len(5, Len(5, Len(1, Len(1, "abcdefgh"u8.ToArray())))), k)), null),
        Shape.Of<ExportMetricsServiceRequest>("Metric sum sent again and again", k => Metrics(Repeat(Len(7, Len(1, [0x31, .. new byte[8]])), k)), null),
        Shape.Of<ExportMetricsServiceRequest>("exponential buckets sent again and again", k => Metrics(Len(10, Len(1, Repeat(Len(8, Len(2, [0x01])), k)))), null),

        // Merged into: an AnyValue sent twice, the first time an array of 2,000 values, the second `k` empty arrays, each
        // copying the first's (a oneof's value, merged into the earlier occurrence's).
        Shape.Of<ExportLogsServiceRequest>("log body merged into", k => Logs(MergedInto(5, k)), null),
        Shape.Of<ExportLogsServiceRequest>("attribute value merged into", k => Logs(Len(6, MergedInto(2, k))), null),
        Shape.Of<ExportProfilesServiceRequest>("profile attribute value merged into", k => Len(2, Len(6, MergedInto(2, k))), null),
        Shape.Of<ExportLogsServiceRequest>("attribute value merged into, in a body's map", k => Logs(Len(5, Len(6, Len(1, MergedInto(2, k))))), null),
    ];

    public static TheoryData<string> ShapeNames => [.. Shapes.Select(s => s.Name)];

    public static TheoryData<string> RefusedShapeNames => [.. Shapes.Where(s => !s.DenseProtobuf).Select(s => s.Name)];

    public static TheoryData<string> JsonShapeNames => [.. Shapes.Where(s => s.Json is not null).Select(s => s.Name)];

    public static TheoryData<string> RealShapeNames => [.. RealShapes.Select(s => s.Name)];

    public static TheoryData<string> MergeNames => [.. Merges.Select(s => s.Name)];

    // Real telemetry: what SDKs and the Collector send.
    private static IEnumerable<(string Name, Func<int, IMessage> Request)> RealShapes =>
    [
        ("SDK logs", n => SdkLogs(n / 400)),
        ("SDK spans with events and links", n => SpansWithEvents(n / 450)),
        ("gauges with two attributes", n => Gauges(n / 50)),
        ("exponential histograms with small counts", n => ExponentialHistograms(n / 250)),
        ("log records of 20 one-letter int attributes", n => ShortAttributes(n / 200)),
        ("a profile", n => Profile(n / 100)),
    ];

    [Fact]
    public void The_budget_grows_with_the_body_from_64_MiB()
    {
        Assert.Equal(64 * Megabyte, OtlpParseCost.MinBudget);
        Assert.Equal(OtlpParseCost.MinBudget, OtlpParseCost.Budget(0, Expansion));
        Assert.Equal(OtlpParseCost.MinBudget, OtlpParseCost.Budget(3 * Megabyte, Expansion));
        Assert.Equal(20 * 30_000_000L, OtlpParseCost.Budget(30_000_000, Expansion));
        Assert.Equal(long.MaxValue, OtlpParseCost.Budget(30_000_000, 0));
        Assert.Equal(long.MaxValue, OtlpParseCost.Budget(30_000_000, -1));
    }

    // The cost is what the parsed request holds: parsing allocates that, plus the arrays its lists outgrow (up to as much
    // again); an array of packed fixed-size values is sized to fit, up to half the cost's.
    [Theory]
    [MemberData(nameof(ShapeNames))]
    public void The_cost_is_what_parsing_allocates_within_twice(string name)
    {
        var shape = Find(name);
        var body = shape.Protobuf(100_000);
        shape.Parse(body, OtlpEncoding.Protobuf, 0); // warm-up

        var cost = shape.Cost(body, OtlpEncoding.Protobuf);
        var (_, allocated) = Measure(() => shape.Parse(body, OtlpEncoding.Protobuf, 0));

        Assert.True(cost <= 2 * allocated && allocated <= (2 * cost) + (64 * 1024), $"{name}: cost {cost / 1024} KB, allocated {allocated / 1024} KB.");
    }

    // OTLP/JSON's cost counts its message as protobuf's does, plus each property name and value read; what the JSON parser
    // allocates besides is short-lived (tokens, text), up to about 3 times the cost for an array of small numbers.
    [Theory]
    [MemberData(nameof(JsonShapeNames))]
    public void Json_cost_counts_the_message_and_its_tokens(string name)
    {
        var shape = Find(name);
        var json = Encoding.UTF8.GetBytes(shape.Json!(100_000));
        var protobuf = shape.Protobuf(100_000);
        shape.Parse(json, OtlpEncoding.Json, 0); // warm-up

        var cost = shape.Cost(json, OtlpEncoding.Json);
        var (_, allocated) = Measure(() => shape.Parse(json, OtlpEncoding.Json, 0));

        Assert.True(cost > shape.Cost(protobuf, OtlpEncoding.Protobuf) / 2, $"{name}: cost {cost / 1024} KB.");
        Assert.True(allocated <= (4 * cost) + (4 * json.Length), $"{name}: cost {cost / 1024} KB, allocated {allocated / 1024} KB.");
    }

    // 4 million tiny values: 8 MB of protobuf, 160 MB of budget, 200 to 650 MB parsed. Refused on the bytes, over HTTP and
    // gRPC (in segments), having allocated next to nothing; without a limit (queue inputs), parsed.
    [Theory]
    [MemberData(nameof(RefusedShapeNames))]
    public void Tiny_nested_values_are_refused_before_parsing(string name)
    {
        var shape = Find(name);
        var body = shape.Protobuf(4_000_000);
        Assert.Throws<TooLargeToParseException>(() => shape.Parse(body, OtlpEncoding.Protobuf, Expansion)); // warm-up

        var (exception, allocated) = Measure(() => Assert.Throws<TooLargeToParseException>(() => shape.Parse(body, OtlpEncoding.Protobuf, Expansion)));
        var (_, grpc) = Measure(() => Assert.Throws<TooLargeToParseException>(() => shape.ParseGrpc(Segments(body, 4096), Expansion)));

        Assert.Equal(OtlpParseCost.Budget(body.Length, Expansion), exception.Budget);
        Assert.StartsWith($"The request would take more than {exception.Budget / Megabyte} MiB once parsed", exception.Message);
        Assert.Contains("Ingest:OtlpMaxExpansion", exception.Message);
        Assert.True(allocated < Megabyte && grpc < Megabyte, $"{name}: refusing allocated {allocated / 1024} KB, over gRPC {grpc / 1024} KB.");
    }

    // OTLP/JSON is refused as it is rewritten, having allocated about what the rewritten text took so far.
    [Theory]
    [MemberData(nameof(JsonShapeNames))]
    public void Tiny_nested_json_values_are_refused_before_parsing(string name)
    {
        var shape = Find(name);
        var json = Encoding.UTF8.GetBytes(shape.Json!(3_000_000));
        Assert.Throws<TooLargeToParseException>(() => shape.Parse(json, OtlpEncoding.Json, Expansion)); // warm-up

        var (_, allocated) = Measure(() => Assert.Throws<TooLargeToParseException>(() => shape.Parse(json, OtlpEncoding.Json, Expansion)));

        Assert.True(allocated < 4L * json.Length, $"{name}: refusing {json.Length / 1024} KB allocated {allocated / 1024} KB.");
    }

    // The budget bounds what any request takes: one just within it allocates at most twice it parsing (protobuf), and
    // one a little over it is refused.
    [Theory]
    [InlineData("log attributes")]
    [InlineData("profile samples")]
    public void Parsing_allocates_at_most_twice_the_budget(string name)
    {
        var shape = Find(name);
        var count = Largest(n => shape.Cost(shape.Protobuf(n), OtlpEncoding.Protobuf));
        var body = shape.Protobuf(count);

        var (_, allocated) = Measure(() => shape.Parse(body, OtlpEncoding.Protobuf, Expansion));

        Assert.True(allocated <= 2 * OtlpParseCost.MinBudget, $"{name}: {count} values allocated {allocated / Megabyte} MB.");
        Assert.Throws<TooLargeToParseException>(() => shape.Parse(shape.Protobuf(count + (count / 10)), OtlpEncoding.Protobuf, Expansion));
    }

    // OTLP/JSON's parser allocates more than the cost besides (short-lived tokens and text), at most about 3 times it.
    [Fact]
    public void Json_parsing_allocates_at_most_four_times_the_budget()
    {
        var shape = Find("JSON bucket counts");
        var count = Largest(n => shape.Cost(Encoding.UTF8.GetBytes(shape.Json!(n)), OtlpEncoding.Json));
        var json = Encoding.UTF8.GetBytes(shape.Json!(count));

        var (_, allocated) = Measure(() => shape.Parse(json, OtlpEncoding.Json, Expansion));

        Assert.True(allocated <= 4 * OtlpParseCost.MinBudget, $"{count} values allocated {allocated / Megabyte} MB.");
    }

    // Real telemetry takes 4 to 17 times its size as protobuf, and up to about 11 as OTLP/JSON: within the default of 20.
    [Theory]
    [MemberData(nameof(RealShapeNames))]
    public void Real_telemetry_is_well_within_the_budget(string name)
    {
        var request = RealShapes.Single(s => s.Name == name).Request(4_000_000);
        var protobuf = request.ToByteArray();
        var json = OtlpPayload.Encode(request, OtlpEncoding.Json);

        var (protobufCost, jsonCost) = request switch
        {
            ExportLogsServiceRequest => (Cost<ExportLogsServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportLogsServiceRequest>(json, OtlpEncoding.Json)),
            ExportTraceServiceRequest => (Cost<ExportTraceServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportTraceServiceRequest>(json, OtlpEncoding.Json)),
            ExportMetricsServiceRequest => (Cost<ExportMetricsServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportMetricsServiceRequest>(json, OtlpEncoding.Json)),
            _ => (Cost<ExportProfilesServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportProfilesServiceRequest>(json, OtlpEncoding.Json)),
        };

        Assert.True(protobuf.Length > 3_000_000, $"{name}: {protobuf.Length} bytes");
        Assert.True(protobufCost < 17 * protobuf.Length, $"{name}: protobuf takes {(double)protobufCost / protobuf.Length:F1} times its size.");
        Assert.True(jsonCost < 13 * json.Length, $"{name}: OTLP/JSON takes {(double)jsonCost / json.Length:F1} times its size.");
    }

    // Large requests of real telemetry, past the size at which the budget grows with the body, parse.
    [Fact]
    public void Large_real_requests_parse()
    {
        var logs = SdkLogs(25_000);
        var protobuf = logs.ToByteArray();
        var json = OtlpPayload.Encode(logs, OtlpEncoding.Json);
        var histograms = ExponentialHistograms(30_000).ToByteArray();

        Assert.True(protobuf.Length > 8_000_000 && histograms.Length > 8_000_000, $"{protobuf.Length}, {histograms.Length} bytes");
        Assert.Equal(25_000, OtlpPayload.Parse<ExportLogsServiceRequest>(protobuf, OtlpEncoding.Protobuf, int.MaxValue, Expansion).ResourceLogs[0].ScopeLogs[0].LogRecords.Count);
        Assert.Equal(25_000, OtlpPayload.Parse<ExportLogsServiceRequest>(json, OtlpEncoding.Json, int.MaxValue, Expansion).ResourceLogs[0].ScopeLogs[0].LogRecords.Count);
        Assert.Equal(30_000, OtlpPayload.Parse<ExportMetricsServiceRequest>(histograms, OtlpEncoding.Protobuf, int.MaxValue, Expansion).ResourceMetrics[0].ScopeMetrics[0].Metrics.Count);
    }

    // Fields parsing drops (unknown ones, or known ones sent with another wire type) take nothing.
    [Fact]
    public void Dropped_fields_cost_nothing()
    {
        var unknown = Logs([.. Repeat(Len(99, []), 4_000_000), .. Repeat([0x30, 0x01], 1000)]); // field 99; attributes as a varint
        var empty = Logs([]);

        Assert.Equal(Cost<ExportLogsServiceRequest>(empty, OtlpEncoding.Protobuf), Cost<ExportLogsServiceRequest>(unknown, OtlpEncoding.Protobuf));
        Assert.Empty(OtlpPayload.Parse<ExportLogsServiceRequest>(unknown, OtlpEncoding.Protobuf, int.MaxValue, Expansion).ResourceLogs[0].ScopeLogs[0].LogRecords[0].Attributes);
    }

    // The record cap is checked first, and malformed bytes within the budget are still malformed.
    [Fact]
    public void Too_many_records_and_malformed_bytes_are_told_apart()
    {
        var records = Len(1, Len(2, Repeat(Len(2, Repeat(Len(6, []), 10)), 1_000_000))); // 22 MB, a million records
        var malformed = (byte[])[.. Logs(Repeat(Len(6, []), 100)), 0x0E]; // wire type 6

        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(records, OtlpEncoding.Protobuf, 1000, Expansion));
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(malformed, OtlpEncoding.Protobuf, 1000, Expansion));
    }

    // A request past the record cap is refused for that, wherever the budget is passed: before the record past the cap,
    // or after it (here, by a record of 4 million empty attributes).
    [Theory]
    [InlineData(OtlpEncoding.Protobuf)]
    [InlineData(OtlpEncoding.Json)]
    public void The_record_cap_is_refused_for_wherever_the_budget_is_passed(OtlpEncoding encoding)
    {
        var (big, small) = (LargeRecord(encoding), SmallRecord(encoding));

        Assert.Throws<TooLargeToParseException>(() => ParseLogs(Records(encoding, big), encoding, maxRows: 1));
        Assert.Throws<TooManyRowsException>(() => ParseLogs(Records(encoding, big, small), encoding, maxRows: 1));
        Assert.Throws<TooManyRowsException>(() => ParseLogs(Records(encoding, small, big), encoding, maxRows: 1));
    }

    // Bytes that don't read are malformed (400) wherever they are, past the budget or not; past the record cap, a request
    // is refused for that unless they come before the record past it (as without a budget).
    [Theory]
    [InlineData(OtlpEncoding.Protobuf)]
    [InlineData(OtlpEncoding.Json)]
    public void Malformed_bytes_are_refused_before_the_budget_and_after_the_record_cap(OtlpEncoding encoding)
    {
        var (big, small, bad) = (LargeRecord(encoding), SmallRecord(encoding), BadRecord(encoding));
        var overBudget = Records(encoding, big);
        var overCap = Records(encoding, small, small);

        Assert.Throws<InvalidEventException>(() => ParseLogs(Records(encoding, bad, big), encoding, maxRows: 1000));
        Assert.Throws<InvalidEventException>(() => ParseLogs([.. overBudget, .. Trailing(encoding)], encoding, maxRows: 1000));
        Assert.Throws<InvalidEventException>(() => ParseLogs(Records(encoding, bad, small, small), encoding, maxRows: 1));
        Assert.Throws<TooManyRowsException>(() => ParseLogs([.. overCap, .. Trailing(encoding)], encoding, maxRows: 1));
        Assert.Throws<TooManyRowsException>(() => ParseLogs(Records(encoding, small, small, bad), encoding, maxRows: 1));
    }

    // Packed values parsing refuses are malformed as other bytes that don't read: in a data point before the one past the
    // record cap, in a request past its budget (before or after what passes it), or with neither limit.
    [Theory]
    [InlineData("fixed-size values that don't fill the field")]
    [InlineData("a varint without its end")]
    [InlineData("a varint of 11 bytes")]
    public void Packed_values_that_dont_read_are_malformed_before_either_limit(string name)
    {
        // A histogram's bucket counts (fixed64), or an exponential histogram's (varints); where each point's exemplars are.
        var (metric, point, exemplar) = name switch
        {
            "fixed-size values that don't fill the field" => (9, Len(1, Len(6, new byte[12])), 8),
            "a varint without its end" => (10, Len(1, Len(8, Len(2, [0x01, 0x80]))), 11),
            _ => (10, Len(1, Len(8, Len(2, [.. Repeat([0xFF], 10), 0x01]))), 11),
        };
        var exemplars = Len(1, Repeat(Len(exemplar, []), 4_000_000)); // a point of 4 million empty exemplars: past the budget
        var overCap = Metrics(Len(metric, [.. point, .. Len(1, []), .. Len(1, [])]));

        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(overCap, OtlpEncoding.Protobuf, 1, Expansion));
        foreach (var points in new[] { point, [.. point, .. exemplars], [.. exemplars, .. point] })
        {
            var body = Metrics(Len(metric, points));
            Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(body, OtlpEncoding.Protobuf, int.MaxValue, Expansion));
            Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(body, OtlpEncoding.Protobuf));
        }
    }

    // Packed varints are refused on the bytes exactly when parsing refuses them, whatever they hold and however they are
    // split into segments, by the scan and by the costed walk; the costed walk counts them as parsing does.
    [Fact]
    public void Packed_varints_are_refused_exactly_when_parsing_refuses_them()
    {
        var random = new Random(7);
        var wire = OtlpWire.For<ExportMetricsServiceRequest>();
        for (var t = 0; t < 3000; t++)
        {
            var counts = new byte[random.Next(0, 300)];
            var high = random.NextDouble(); // the share of bytes with the high bit
            for (var i = 0; i < counts.Length; i++)
            {
                counts[i] = (byte)(random.NextDouble() < high ? 0x80 | random.Next(128) : random.Next(128));
            }

            var body = Metrics(Len(10, Len(1, Len(8, Len(2, counts)))));
            var parsed = Parse(body);
            foreach (var size in new[] { body.Length, 7, 64, 65 })
            {
                var segments = Segments(body, size);
                Assert.Equal(parsed is not null, Reads(() => wire.Count(segments)));
                Assert.Equal(parsed is not null, Reads(() => wire.Cost(segments)));
            }

            if (parsed is not null)
            {
                var values = new OtlpParseCost.FieldState();
                var array = values.Add(parsed.ResourceMetrics[0].ScopeMetrics[0].Metrics[0].ExponentialHistogram.DataPoints[0].Positive.BucketCounts.Count, 8, bulk: false);
                Assert.Equal(Cost<ExportMetricsServiceRequest>(Metrics(Len(10, Len(1, Len(8, Len(2, []))))), OtlpEncoding.Protobuf) + array, wire.Cost(new ReadOnlySequence<byte>(body)));
            }
        }

        static ExportMetricsServiceRequest? Parse(byte[] body)
        {
            try
            {
                return ExportMetricsServiceRequest.Parser.ParseFrom(body);
            }
            catch (InvalidProtocolBufferException)
            {
                return null;
            }
        }

        static bool Reads(Func<long> read)
        {
            try
            {
                read();
                return true;
            }
            catch (InvalidEventException)
            {
                return false;
            }
        }
    }

    // Packed varints are read 64 bytes at a time, then 16, then byte by byte: a run of 9 or 10 bytes with the high bit,
    // at every place in fields of every length around those sizes (and split into segments there), is refused exactly
    // when parsing refuses it, and the values that read are counted as parsing counts them.
    [Fact]
    public void Packed_varints_are_read_as_parsing_reads_them_across_the_sizes_they_are_read_in()
    {
        var wire = OtlpWire.For<ExportMetricsServiceRequest>();
        var empty = Cost<ExportMetricsServiceRequest>(Metrics(Len(10, Len(1, Len(8, Len(2, []))))), OtlpEncoding.Protobuf);
        for (var length = 1; length <= 150; length++)
        {
            for (var start = 0; start < length; start++)
            {
                foreach (var run in new[] { 9, 10 })
                {
                    var counts = new byte[length];
                    for (var i = start; i < Math.Min(length, start + run); i++)
                    {
                        counts[i] = 0x80;
                    }

                    var body = Metrics(Len(10, Len(1, Len(8, Len(2, counts)))));
                    var parsed = ParseMetrics(body);
                    foreach (var size in new[] { body.Length, 1, 16, 17 })
                    {
                        var segments = Segments(body, size);
                        Assert.True(parsed is not null == Reads(() => wire.Count(segments)), $"{length} bytes, {run} from {start}, in {size}: scanned");
                        Assert.True(parsed is not null == Reads(() => wire.Cost(segments)), $"{length} bytes, {run} from {start}, in {size}: walked");
                    }

                    if (parsed is not null)
                    {
                        var values = new OtlpParseCost.FieldState();
                        var array = values.Add(parsed.ResourceMetrics[0].ScopeMetrics[0].Metrics[0].ExponentialHistogram.DataPoints[0].Positive.BucketCounts.Count, 8, bulk: false);
                        Assert.Equal(empty + array, wire.Cost(new ReadOnlySequence<byte>(body)));
                    }
                }
            }
        }

        static ExportMetricsServiceRequest? ParseMetrics(byte[] body)
        {
            try
            {
                return ExportMetricsServiceRequest.Parser.ParseFrom(body);
            }
            catch (InvalidProtocolBufferException)
            {
                return null;
            }
        }

        static bool Reads(Func<long> read)
        {
            try
            {
                read();
                return true;
            }
            catch (InvalidEventException)
            {
                return false;
            }
        }
    }

    // Packed values that read are read as parsing reads them: a varint of 10 bytes, whatever its last byte holds; also
    // across the segments of a gRPC message.
    [Fact]
    public void Packed_varints_of_10_bytes_read()
    {
        var counts = (byte[])[0x05, .. Repeat([0xFF], 9), 0x7F, 0x80, 0x01, 0x05];
        var body = Metrics(Len(10, Len(1, Len(8, Len(2, counts)))));
        var tooLong = Metrics(Len(10, Len(1, Len(8, Len(2, [0x05, .. Repeat([0xFF], 10), 0x7F])))));

        var request = OtlpPayload.Parse<ExportMetricsServiceRequest>(body, OtlpEncoding.Protobuf, int.MaxValue, Expansion);

        Assert.Equal(4, request.ResourceMetrics[0].ScopeMetrics[0].Metrics[0].ExponentialHistogram.DataPoints[0].Positive.BucketCounts.Count);
        foreach (var size in new[] { 1, 2, 3, 5 })
        {
            OtlpPayload.ParseProtobuf<ExportMetricsServiceRequest>(Segments(body, size), int.MaxValue, Expansion);
            Assert.Throws<InvalidEventException>(() => OtlpPayload.ParseProtobuf<ExportMetricsServiceRequest>(Segments(tooLong, size), int.MaxValue, Expansion));
        }
    }

    // A message field that isn't repeated, sent K times in one message, is merged (a oneof's copied first) K times: K
    // squared. Each occurrence counts the earlier ones again, more than merging allocates; so sent 10,000 times (too small
    // to be costed otherwise) or 50,000 times, it is refused having allocated next to nothing, where 50,000 kvlist values
    // of 16 bytes took 30 GB.
    [Theory]
    [MemberData(nameof(MergeNames))]
    public void Merged_message_fields_count_what_merging_allocates(string name)
    {
        var shape = Merges.Single(s => s.Name == name);
        var body = shape.Protobuf(2_000);
        shape.Parse(body, OtlpEncoding.Protobuf, 0); // warm-up

        var cost = shape.Cost(body, OtlpEncoding.Protobuf);
        var (_, allocated) = Measure(() => shape.Parse(body, OtlpEncoding.Protobuf, 0));

        Assert.True(allocated <= (2 * cost) + (64 * 1024), $"{name}: cost {cost / 1024} KB, allocated {allocated / 1024} KB.");
        foreach (var times in new[] { 10_000, 50_000 })
        {
            var large = shape.Protobuf(times);
            Assert.Throws<TooLargeToParseException>(() => shape.Parse(large, OtlpEncoding.Protobuf, Expansion)); // warm-up
            var (_, refusing) = Measure(() => Assert.Throws<TooLargeToParseException>(() => shape.Parse(large, OtlpEncoding.Protobuf, Expansion)));
            Assert.True(refusing < Megabyte, $"{name}, {times} times: refusing allocated {refusing / 1024} KB.");
        }
    }

    // A message field merged into (sent again) merges its own message fields into theirs: a oneof's copied each time it is
    // sent there, however deep, so each counts the earlier occurrences again. An array of 524,288 values then 650 empty
    // ones (1 MB) took 2.6 GB, and one of 100,000 values then 300 (200 KB, too small to be costed otherwise) 235 MB; both
    // are refused having allocated next to nothing.
    [Theory]
    [InlineData(524_288, 650)]
    [InlineData(100_000, 300)]
    public void A_message_merged_into_counts_the_earlier_occurrences_at_every_depth(int values, int times)
    {
        var bodies = new[]
        {
            Logs([.. Len(5, Len(5, Repeat(Len(1, []), values))), .. Len(5, Repeat([0x2A, 0x00], times))]),
            Logs(Len(6, [.. Len(2, Len(5, Repeat(Len(1, []), values))), .. Len(2, Repeat([0x2A, 0x00], times))])),
            Logs(Len(5, Len(6, Len(1, [.. Len(2, Len(5, Repeat(Len(1, []), values))), .. Len(2, Repeat([0x2A, 0x00], times))])))),
        };

        foreach (var body in bodies)
        {
            Assert.Throws<TooLargeToParseException>(() => ParseLogs(body, OtlpEncoding.Protobuf, int.MaxValue)); // warm-up
            var (_, refusing) = Measure(() => Assert.Throws<TooLargeToParseException>(() => ParseLogs(body, OtlpEncoding.Protobuf, int.MaxValue)));
            Assert.True(refusing < Megabyte, $"{body.Length} bytes: refusing allocated {refusing / 1024} KB.");
        }

        var profile = Len(2, Len(6, [.. Len(2, Len(5, Repeat(Len(1, []), values))), .. Len(2, Repeat([0x2A, 0x00], times))]));
        Assert.Throws<TooLargeToParseException>(() => OtlpPayload.Parse<ExportProfilesServiceRequest>(profile, OtlpEncoding.Protobuf, int.MaxValue, Expansion));
    }

    // Switching a oneof's case (a map, then an array, then a map again) copies nothing parsing, but each case's field
    // sent again counts its earlier occurrences: more than it takes, never less.
    [Fact]
    public void A_oneof_switching_cases_counts_at_least_what_it_takes()
    {
        var map = Len(6, Len(1, Len(1, "abcdefgh"u8.ToArray())));
        var array = Len(5, Len(1, Len(1, "abcdefgh"u8.ToArray())));
        var body = Logs(Len(5, [.. Repeat([.. map, .. array], 2_000)]));
        OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf); // warm-up

        var (_, allocated) = Measure(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf));

        Assert.True(allocated <= Cost<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf), $"allocated {allocated / 1024} KB.");
    }

    // Sent once or twice, as a client may, a message field costs what it holds: a request of one is parsed.
    [Fact]
    public void A_resource_sent_twice_is_parsed()
    {
        var resource = Len(1, Len(1, Len(1, "service.name"u8.ToArray())));
        var body = Len(1, [.. resource, .. resource, .. Len(2, Len(2, []))]);

        var request = OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, 1000, Expansion);

        Assert.Equal(2, request.ResourceLogs[0].Resource.Attributes.Count);
        Assert.InRange(Cost<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf), 1, 4096);
    }

    // OTLP/JSON values of a repeated field sent under both its names go in one list, as parsing adds them: counted as one
    // list of them all (the second name and its array's start are tokens of their own).
    [Fact]
    public void Json_values_under_both_names_of_a_field_count_as_one_list()
    {
        var one = Encoding.UTF8.GetBytes(JsonMetrics($$$"""{"histogram":{"dataPoints":[{"bucketCounts":[{{{Items("0", 10)}}}]}]}}"""));
        var both = Encoding.UTF8.GetBytes(JsonMetrics($$$"""{"histogram":{"dataPoints":[{"bucketCounts":[{{{Items("0", 5)}}}],"bucket_counts":[{{{Items("0", 5)}}}]}]}}"""));

        Assert.Equal(Cost<ExportMetricsServiceRequest>(one, OtlpEncoding.Json) + (2 * OtlpParseCost.JsonToken), Cost<ExportMetricsServiceRequest>(both, OtlpEncoding.Json));
        Assert.Equal(10, OtlpPayload.Parse<ExportMetricsServiceRequest>(both, OtlpEncoding.Json).ResourceMetrics[0].ScopeMetrics[0].Metrics[0].Histogram.DataPoints[0].BucketCounts.Count);
    }

    // OTLP/JSON numbers in an array are 2 bytes each and about 74 bytes to the JSON parser (a token, its text and value):
    // refused at the default. In a field the message doesn't have, they are left out of what is parsed, costing nothing.
    [Fact]
    public void Json_arrays_of_small_numbers_are_refused()
    {
        var unknown = Encoding.UTF8.GetBytes(JsonLogs($$$"""{"x":[{{{Items("0", 3_000_000)}}}]}"""));
        var indices = Encoding.UTF8.GetBytes(Find("stack location indices").Json!(3_000_000));

        Assert.Equal(Cost<ExportLogsServiceRequest>(Encoding.UTF8.GetBytes(JsonLogs("{}")), OtlpEncoding.Json), Cost<ExportLogsServiceRequest>(unknown, OtlpEncoding.Json));
        Assert.True(Cost<ExportProfilesServiceRequest>(indices, OtlpEncoding.Json) > 22 * indices.Length);
        Assert.Throws<TooLargeToParseException>(() => OtlpPayload.Parse<ExportProfilesServiceRequest>(indices, OtlpEncoding.Json, int.MaxValue, Expansion));
    }

    // An OTLP/JSON property its message doesn't have, which parsing would skip, is left out of what is parsed: it costs
    // nothing and allocates next to nothing, however large. Its text is checked as the rest is, and what follows it read.
    [Fact]
    public void Json_properties_the_message_doesnt_have_are_left_out()
    {
        var text = new string('x', 65_536);
        var plain = Encoding.UTF8.GetBytes(JsonLogs("""{"body":{"stringValue":"a"},"severityText":"b"}"""));
        var unknown = Encoding.UTF8.GetBytes(JsonLogs($$$"""{"metadata":"{{{text}}}","body":{"stringValue":"a","x":{"y":[1,{"z":"{{{text}}}"}],"w":null}},"v":true,"severityText":"b","u":[]}"""));
        OtlpPayload.Parse<ExportLogsServiceRequest>(plain, OtlpEncoding.Json); // warm-up
        OtlpPayload.Parse<ExportLogsServiceRequest>(unknown, OtlpEncoding.Json);

        var (_, plainAllocated) = Measure(() => OtlpPayload.Parse<ExportLogsServiceRequest>(plain, OtlpEncoding.Json));
        var (request, allocated) = Measure(() => OtlpPayload.Parse<ExportLogsServiceRequest>(unknown, OtlpEncoding.Json, int.MaxValue, Expansion));

        Assert.Equal(Cost<ExportLogsServiceRequest>(plain, OtlpEncoding.Json), Cost<ExportLogsServiceRequest>(unknown, OtlpEncoding.Json));
        Assert.True(allocated < plainAllocated + (16 * 1024), $"allocated {allocated / 1024} KB, {plainAllocated / 1024} KB without them.");
        var record = request.ResourceLogs[0].ScopeLogs[0].LogRecords[0];
        Assert.Equal(("a", "b"), (record.Body.StringValue, record.SeverityText));
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(Encoding.UTF8.GetBytes(JsonLogs("""{"x":{"y":"\ud800"}}""")), OtlpEncoding.Json));
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>((byte[])[.. "{\"resourceLogs\":[{\"scopeLogs\":[{\"logRecords\":[{\"x\":[\""u8, 0xFF, .. "\"]}]}]}]}"u8], OtlpEncoding.Json));
    }

    // Numbers in an OTLP/JSON property its message doesn't have are checked as parsing checked them skipping it: one past
    // a double's range is malformed, at any depth, and one that reads (however small or long) isn't.
    [Theory]
    [InlineData("""{"x":1e400}""", false)]
    [InlineData("""{"x":-1E+309}""", false)]
    [InlineData("""{"x":[1,{"y":[2e400]}]}""", false)]
    [InlineData("""{"body":{"stringValue":"a","x":1e400}}""", false)]
    [InlineData("""{"x":1e308,"y":[-1e-400,0.1]}""", true)]
    [InlineData("""{"x":1.0000000000000000000000000000000000000000000000000000000000000000000000000001e308}""", true)]
    public void Json_numbers_the_message_doesnt_have_are_checked_as_parsing_did(string record, bool reads)
    {
        var json = JsonLogs(record);
        var parses = true;
        try
        {
            new JsonParser(JsonParser.Settings.Default.WithIgnoreUnknownFields(true)).Parse<ExportLogsServiceRequest>(json);
        }
        catch (InvalidJsonException)
        {
            parses = false;
        }

        Assert.Equal(reads, parses);
        var body = Encoding.UTF8.GetBytes(json);
        if (reads)
        {
            OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, int.MaxValue, Expansion);
        }
        else
        {
            var exception = Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, int.MaxValue, Expansion));
            Assert.Contains("out of range", exception.Message);
        }
    }

    // The JSON parser reads a token's text into a string (and a buffer as large again), however little it holds: a number
    // of 4 million digits costs that string, as bytes, a number or an enum's name sent as text do, and a string field's
    // value. Parsing allocates that twice, and the rewritten text (about the body's size, in a stream that doubles).
    [Theory]
    [InlineData("""{"body":{"doubleValue":1.#}}""", '0')]
    [InlineData("""{"timeUnixNano":1.#}""", '0')]
    [InlineData("""{"body":{"arrayValue":{"values":[{"doubleValue":1.#}]}}}""", '0')]
    [InlineData("""{"body":{"doubleValue":"1.#"}}""", '0')]
    [InlineData("""{"severityNumber":"#"}""", 'x')]
    [InlineData("""{"body":{"bytesValue":"#"}}""", 'A')]
    [InlineData("""{"body":{"stringValue":"#"}}""", 'x')]
    public void Long_json_tokens_cost_their_text(string record, char filler)
    {
        var json = Encoding.UTF8.GetBytes(JsonLogs(record.Replace("#", new string(filler, 4_000_000))));
        OtlpPayload.Parse<ExportLogsServiceRequest>(json, OtlpEncoding.Json); // warm-up

        var cost = Cost<ExportLogsServiceRequest>(json, OtlpEncoding.Json);
        var (_, allocated) = Measure(() => OtlpPayload.Parse<ExportLogsServiceRequest>(json, OtlpEncoding.Json));

        Assert.True(cost >= 2 * (json.Length - 100), $"cost {cost / 1024} KB for {json.Length / 1024} KB.");
        Assert.True(allocated <= (2 * cost) + (3 * json.Length), $"cost {cost / 1024} KB, allocated {allocated / 1024} KB.");
    }

    // A request is costed only when it could pass its budget: when it is larger than the budget over MaxPerByte, or sends
    // a message field that isn't repeated twice in one message. So no field of OTLP's messages may cost more than
    // MaxPerByte for the fewest bytes it can be sent in, as protobuf or OTLP/JSON: a message type added by a proto update
    // that breaks it fails here. (A repeated field's array counts as if each value began it: at most 8 values' room and
    // twice its own.)
    [Fact]
    public void No_field_costs_more_than_MaxPerByte_for_its_bytes()
    {
        var nodes = new HashSet<OtlpWire.Node>();
        foreach (var root in new[]
        {
            OtlpWire.For<ExportLogsServiceRequest>().Root, OtlpWire.For<ExportTraceServiceRequest>().Root,
            OtlpWire.For<ExportMetricsServiceRequest>().Root, OtlpWire.For<ExportProfilesServiceRequest>().Root,
        })
        {
            Collect(root, nodes);
        }

        var worst = (Ratio: 0.0, Where: "");
        foreach (var node in nodes)
        {
            foreach (var field in node.Fields)
            {
                foreach (var (encoding, cost, bytes) in Fewest(field))
                {
                    if ((double)cost / bytes > worst.Ratio)
                    {
                        worst = ((double)cost / bytes, $"{encoding} field {field.Number} of a {node.Size}-byte message");
                    }
                }
            }
        }

        Assert.True(nodes.Count > 40, $"only {nodes.Count} message types reached");
        Assert.True(worst.Ratio <= OtlpParseCost.MaxPerByte, $"{worst.Where} costs {worst.Ratio:F0} a byte.");
        Assert.True(worst.Ratio > OtlpParseCost.MaxPerByte / 2, $"at most {worst.Ratio:F0} a byte: MaxPerByte could be lower.");
        Assert.True(2 * OtlpParseCost.JsonToken / 4.0 <= OtlpParseCost.MaxPerByte); // a property in an object parsing doesn't build, "":0 (4 bytes)

        static void Collect(OtlpWire.Node node, HashSet<OtlpWire.Node> nodes)
        {
            if (nodes.Add(node))
            {
                foreach (var field in node.Fields)
                {
                    if (field.Message is { } message)
                    {
                        Collect(message, nodes);
                    }
                }
            }
        }
    }

    // What a field costs, sent in the fewest bytes it can be with values of up to 16 bytes, as protobuf and OTLP/JSON.
    private static IEnumerable<(string Encoding, long Cost, long Bytes)> Fewest(OtlpWire.FieldInfo field)
    {
        var tag = field.Number < 16 ? 1 : 2;
        var list = field.Repeated ? OtlpParseCost.Array(8, field.ElementSize) + (2 * field.ElementSize) : 0;
        var name = Math.Min(field.JsonName.Length, field.Name?.Length ?? int.MaxValue) + 3; // "name":
        for (var n = 0; n <= 16; n++)
        {
            // Protobuf: a tag and a value, one by one; packed, n values in one field.
            var (value, bytes) = field switch
            {
                { Message: { } message } => (message.Size, 1),
                { Kind: FieldType.String } => (OtlpParseCost.String(n), 1 + n),
                { Kind: FieldType.Bytes } => (OtlpParseCost.Bytes(n), 1 + n),
                _ => (field.Boxed ? OtlpParseCost.Box : 0, Math.Max(1, field.FixedSize)),
            };
            yield return ("protobuf", value + list, tag + bytes);
            if (field.Packable && n > 0)
            {
                yield return ("packed", list + (2L * field.ElementSize * n), tag + 1 + (n * Math.Max(1, field.FixedSize)));
            }

            // OTLP/JSON: a property and its value; a repeated field's, an array, and each value with its comma.
            var (json, text) = field switch
            {
                { Message: { } message } => (message.Size, 2), // {}
                { Kind: FieldType.String } => (OtlpParseCost.String(n), 2 + n),
                { Kind: FieldType.Bytes } => (n == 0 ? 0 : OtlpParseCost.Bytes(((3L * n) + 3) / 4), 2 + n),
                _ => (field.Boxed ? OtlpParseCost.Box : 0, 1),
            };
            json += OtlpParseCost.JsonToken;
            if (field.Repeated)
            {
                yield return ("JSON", 2 * OtlpParseCost.JsonToken, name + 2); // "name":[]
                yield return ("JSON", json + list, text + 1);
            }
            else
            {
                yield return ("JSON", OtlpParseCost.JsonToken + json, name + text);
            }
        }
    }

    private static ExportLogsServiceRequest ParseLogs(byte[] body, OtlpEncoding encoding, int maxRows) =>
        OtlpPayload.Parse<ExportLogsServiceRequest>(body, encoding, maxRows, Expansion);

    // A log record of 4 million empty attributes (8 MB of protobuf, 12 MB of OTLP/JSON), past its budget.
    private static byte[] LargeRecord(OtlpEncoding encoding) => encoding == OtlpEncoding.Protobuf
        ? Len(2, Repeat(Len(6, []), 4_000_000))
        : Encoding.UTF8.GetBytes($$$"""{"attributes":[{{{Items("{}", 4_000_000)}}}]}""");

    private static byte[] SmallRecord(OtlpEncoding encoding) => encoding == OtlpEncoding.Protobuf ? Len(2, []) : "{}"u8.ToArray();

    // A record that doesn't read: a field of wire type 6; a control character in a string.
    private static byte[] BadRecord(OtlpEncoding encoding) => encoding == OtlpEncoding.Protobuf
        ? Len(2, [0x0E])
        : "{\"severityText\":\"\u0001\"}"u8.ToArray();

    // Bytes after the request that don't read: a field of wire type 6 at its top level; text after its JSON object.
    private static byte[] Trailing(OtlpEncoding encoding) => encoding == OtlpEncoding.Protobuf ? [0x16] : " x"u8.ToArray();

    // One scope's log records, in a resource.
    private static byte[] Records(OtlpEncoding encoding, params byte[][] records)
    {
        if (encoding == OtlpEncoding.Protobuf)
        {
            return Len(1, Len(2, [.. records.SelectMany(r => r)]));
        }

        var json = new MemoryStream();
        json.Write("""{"resourceLogs":[{"scopeLogs":[{"logRecords":["""u8);
        for (var i = 0; i < records.Length; i++)
        {
            json.Write(i == 0 ? [] : ","u8);
            json.Write(records[i]);
        }

        json.Write("]}]}]}"u8);
        return json.ToArray();
    }

    // /api/ingest/json counts its items on the bytes, allocating nothing, before it builds the document.
    [Fact]
    public void Json_items_are_counted_without_building_them()
    {
        var json = Encoding.UTF8.GetBytes($"[{Items("{}", 3_000_000)}]");
        var options = JsonItems.ReaderOptions(JsonSerializerOptions.Web);
        JsonItems.Count(json, options); // warm-up

        var (items, allocated) = Measure(() => JsonItems.Count(json, options));

        Assert.Equal(3_000_000, items);
        Assert.True(allocated < 64 * 1024, $"Counting allocated {allocated / 1024} KB.");
        Assert.Null(JsonItems.Count("""{"a":[1,2]}"""u8, options));
        Assert.Equal(0, JsonItems.Count(" [ ] "u8, options));
        Assert.Equal(2, JsonItems.Count("""[{"a":[1,2]}, [3]]"""u8, options));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[{}")]
    [InlineData("[{}] x")]
    [InlineData("[{}] []")]
    [InlineData("[{},]")]
    [InlineData("[/* c */]")]
    public void Json_items_of_text_that_isnt_one_value_throw(string json)
    {
        var options = JsonItems.ReaderOptions(JsonSerializerOptions.Web);
        Assert.ThrowsAny<JsonException>(() => JsonItems.Count(Encoding.UTF8.GetBytes(json), options));
    }

    private static Shape Find(string name) => Shapes.Single(s => s.Name == name);

    private static long Cost<T>(byte[] body, OtlpEncoding encoding)
        where T : IMessage<T>, new() => OtlpPayload.Cost<T>(body, encoding);

    // A count of values within 3% of the most whose cost is within the budget: the cost of 100,000, scaled, then less until
    // it fits (an array's doubling makes the cost a little more than linear).
    private static int Largest(Func<int, long> cost)
    {
        var count = (int)(OtlpParseCost.MinBudget * 100_000.0 / cost(100_000));
        while (cost(count) > OtlpParseCost.MinBudget)
        {
            count -= count / 33;
        }

        return count;
    }

    private static (T Result, long Allocated) Measure<T>(Func<T> action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = action();
        return (result, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static string Items(string item, int count) => string.Join(",", Enumerable.Repeat(item, count));

    private static string JsonLogs(string record) => $$$"""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{{{record}}}]}]}]}""";

    private static string JsonTraces(string span) => $$$"""{"resourceSpans":[{"scopeSpans":[{"spans":[{{{span}}}]}]}]}""";

    private static string JsonMetrics(string metric) => $$$"""{"resourceMetrics":[{"scopeMetrics":[{"metrics":[{{{metric}}}]}]}]}""";

    private static byte[] Logs(byte[] record) => Len(1, Len(2, Len(2, record)));

    private static byte[] Traces(byte[] span) => Len(1, Len(2, Len(2, span)));

    private static byte[] Metrics(byte[] metric) => Len(1, Len(2, Len(2, metric)));

    // An AnyValue `field` sent twice: an array of 2,000 empty values, then `k` empty arrays.
    private static byte[] MergedInto(int field, int k) => [.. Len(field, Len(5, Repeat(Len(1, []), 2_000))), .. Len(field, Repeat([0x2A, 0x00], k))];

    private static byte[] Len(int field, byte[] inner)
    {
        var stream = new MemoryStream();
        var output = new CodedOutputStream(stream);
        output.WriteTag(field, WireFormat.WireType.LengthDelimited);
        output.WriteLength(inner.Length);
        output.Flush();
        stream.Write(inner);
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

    private static ReadOnlySequence<byte> Segments(byte[] bytes, int size)
    {
        Segment? first = null, last = null;
        for (var offset = 0; offset < bytes.Length; offset += size)
        {
            var memory = bytes.AsMemory(offset, Math.Min(size, bytes.Length - offset));
            last = last is null ? first = new Segment(memory, 0) : last.Append(memory);
        }

        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    private static KeyValue Kv(string key, AnyValue value) => new() { Key = key, Value = value };

    private static AnyValue Text(string value) => new() { StringValue = value };

    private static AnyValue Int(long value) => new() { IntValue = value };

    private static ByteString Id(Random random, int length)
    {
        var bytes = new byte[length];
        random.NextBytes(bytes);
        return ByteString.CopyFrom(bytes);
    }

    private static Resource ServiceResource() => new()
    {
        Attributes = { Kv("service.name", Text("checkout")), Kv("deployment.environment", Text("production")), Kv("host.name", Text("web-3")) },
    };

    private static ExportLogsServiceRequest SdkLogs(int count)
    {
        var random = new Random(1);
        var scope = new ScopeLogs { Scope = new InstrumentationScope { Name = "Shop.Api", Version = "1.0.0" } };
        for (var i = 0; i < count; i++)
        {
            scope.LogRecords.Add(new LogRecord
            {
                TimeUnixNano = 1_796_299_200_000_000_000UL + (ulong)i,
                ObservedTimeUnixNano = 1_796_299_200_000_000_000UL + (ulong)i,
                SeverityNumber = SeverityNumber.Info,
                SeverityText = "Information",
                Body = Text($"HTTP GET /api/orders/{i} responded 200 in {random.Next(1000) / 10.0} ms"),
                TraceId = Id(random, 16),
                SpanId = Id(random, 8),
                Attributes =
                {
                    Kv(OtlpLogNormalizer.OriginalFormatAttribute, Text("HTTP {Method} {Path} responded {StatusCode} in {Elapsed:0.0000} ms")),
                    Kv("Method", Text("GET")),
                    Kv("Path", Text($"/api/orders/{i}")),
                    Kv("StatusCode", Int(200)),
                    Kv("Elapsed", new AnyValue { DoubleValue = random.Next(1000) / 10.0 }),
                    Kv("RequestId", Text(Guid.NewGuid().ToString("N"))),
                },
            });
        }

        return new() { ResourceLogs = { new ResourceLogs { Resource = ServiceResource(), ScopeLogs = { scope } } } };
    }

    private static ExportTraceServiceRequest SpansWithEvents(int count)
    {
        var random = new Random(2);
        var scope = new ScopeSpans { Scope = new InstrumentationScope { Name = "Shop.Api" } };
        for (var i = 0; i < count; i++)
        {
            var span = new Span
            {
                TraceId = Id(random, 16),
                SpanId = Id(random, 8),
                ParentSpanId = Id(random, 8),
                Name = "GET /api/orders/{id}",
                Kind = Span.Types.SpanKind.Server,
                StartTimeUnixNano = 1,
                EndTimeUnixNano = 2,
                Attributes = { Kv("http.request.method", Text("GET")), Kv("http.route", Text("/api/orders/{id}")), Kv("http.response.status_code", Int(200)) },
            };
            for (var e = 0; e < 5; e++)
            {
                span.Events.Add(new Span.Types.Event { Name = "cache.miss", TimeUnixNano = 1, Attributes = { Kv("k", Text("v")), Kv("n", Int(e)) } });
            }

            span.Links.Add(new Span.Types.Link { TraceId = Id(random, 16), SpanId = Id(random, 8) });
            scope.Spans.Add(span);
        }

        return new() { ResourceSpans = { new ResourceSpans { Resource = ServiceResource(), ScopeSpans = { scope } } } };
    }

    private static ExportMetricsServiceRequest Gauges(int count)
    {
        var scope = new ScopeMetrics();
        for (var m = 0; m < Math.Max(1, count / 50); m++)
        {
            var gauge = new Gauge();
            for (var p = 0; p < 50; p++)
            {
                gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = 1, AsInt = p, Attributes = { Kv("cpu", Int(p % 8)), Kv("state", Text("idle")) } });
            }

            scope.Metrics.Add(new Metric { Name = "system.cpu.time", Unit = "s", Gauge = gauge });
        }

        return new() { ResourceMetrics = { new ResourceMetrics { Resource = ServiceResource(), ScopeMetrics = { scope } } } };
    }

    // Exponential histograms of 160 buckets (the SDKs' default most) with counts under 100: a byte each on the wire, 8
    // parsed, in an array that grows to 256.
    private static ExportMetricsServiceRequest ExponentialHistograms(int count)
    {
        var random = new Random(5);
        var scope = new ScopeMetrics();
        for (var m = 0; m < count; m++)
        {
            var point = new ExponentialHistogramDataPoint
            {
                TimeUnixNano = 1,
                StartTimeUnixNano = 1,
                Count = 100,
                Sum = 12.5,
                Scale = 3,
                ZeroCount = 1,
                Positive = new() { Offset = 2 },
                Attributes = { Kv("http.route", Text("/api/orders")), Kv("http.response.status_code", Int(200)) },
            };
            for (var b = 0; b < 160; b++)
            {
                point.Positive.BucketCounts.Add((ulong)random.Next(100));
            }

            var histogram = new ExponentialHistogram { AggregationTemporality = AggregationTemporality.Delta, DataPoints = { point } };
            scope.Metrics.Add(new Metric { Name = "http.server.request.duration", Unit = "s", ExponentialHistogram = histogram });
        }

        return new() { ResourceMetrics = { new ResourceMetrics { Resource = ServiceResource(), ScopeMetrics = { scope } } } };
    }

    // The most a real record takes for its size: many attributes of one-letter keys and small integers.
    private static ExportLogsServiceRequest ShortAttributes(int count)
    {
        var scope = new ScopeLogs();
        for (var i = 0; i < count; i++)
        {
            var record = new LogRecord { TimeUnixNano = 1, Body = Text("x") };
            for (var a = 0; a < 20; a++)
            {
                record.Attributes.Add(Kv(((char)('a' + a)).ToString(), Int(a)));
            }

            scope.LogRecords.Add(record);
        }

        return new() { ResourceLogs = { new ResourceLogs { ScopeLogs = { scope } } } };
    }

    private static ExportProfilesServiceRequest Profile(int count)
    {
        var random = new Random(4);
        var dictionary = new ProfilesDictionary { StringTable = { "" } };
        for (var f = 0; f < count; f++)
        {
            dictionary.StringTable.Add($"Namespace.Class{f % 500}.Method{f}");
            dictionary.FunctionTable.Add(new Function { NameStrindex = f + 1 });
            dictionary.LocationTable.Add(new Location { Address = (ulong)f, Lines = { new Line { FunctionIndex = f, Line_ = 10 } } });
        }

        var profile = new OpenTelemetry.Proto.Profiles.V1Development.Profile { TimeUnixNano = 1, DurationNano = 1 };
        for (var s = 0; s < count; s++)
        {
            var stack = new Stack();
            for (var d = 0; d < 30; d++)
            {
                stack.LocationIndices.Add(random.Next(count));
            }

            dictionary.StackTable.Add(stack);
            profile.Samples.Add(new Sample { StackIndex = s, Values = { random.Next(1, 100) }, TimestampsUnixNano = { 1 } });
        }

        return new()
        {
            Dictionary = dictionary,
            ResourceProfiles = { new ResourceProfiles { ScopeProfiles = { new ScopeProfiles { Profiles = { profile } } } } },
        };
    }

    /// <summary>A request of <c>n</c> tiny values, as protobuf and (where it reads the same) OTLP/JSON, and its type's parse.</summary>
    private sealed record Shape(
        string Name,
        Func<int, byte[]> Protobuf,
        Func<int, string>? Json,
        Func<byte[], OtlpEncoding, long> Cost,
        Func<byte[], OtlpEncoding, int, object> Parse,
        Func<ReadOnlySequence<byte>, int, object> ParseGrpc,
        bool DenseProtobuf)
    {
        public static Shape Of<T>(string name, Func<int, byte[]> protobuf, Func<int, string>? json, bool denseProtobuf = false)
            where T : IMessage<T>, new() => new(
            name,
            protobuf,
            json,
            (body, encoding) => OtlpPayload.Cost<T>(body, encoding),
            (body, encoding, expansion) => OtlpPayload.Parse<T>(body, encoding, int.MaxValue, expansion),
            (body, expansion) => OtlpPayload.ParseProtobuf<T>(body, int.MaxValue, expansion),
            denseProtobuf);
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
