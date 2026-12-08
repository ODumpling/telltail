using System.Buffers;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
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
        Shape.Of<ExportProfilesServiceRequest>("stack location indices", n => Len(2, Len(7, Len(1, new byte[n]))), null, denseProtobuf: true),
    ];

    public static TheoryData<string> ShapeNames => [.. Shapes.Select(s => s.Name)];

    public static TheoryData<string> RefusedShapeNames => [.. Shapes.Where(s => !s.DenseProtobuf).Select(s => s.Name)];

    public static TheoryData<string> JsonShapeNames => [.. Shapes.Where(s => s.Json is not null).Select(s => s.Name)];

    public static TheoryData<string> RealShapeNames => [.. RealShapes.Select(s => s.Name)];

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
        Assert.StartsWith("The request would take more than 152 MiB once parsed", exception.Message);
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

    // Real telemetry takes 4 to 17 times its size as protobuf and less as OTLP/JSON: well within the default of 20.
    [Theory]
    [MemberData(nameof(RealShapeNames))]
    public void Real_telemetry_is_well_within_the_budget(string name)
    {
        var request = RealShapes.Single(s => s.Name == name).Request(4_000_000);
        var protobuf = request.ToByteArray();
        var json = Encoding.UTF8.GetBytes(HexIds(JsonFormatter.Default.Format(request)));

        var (protobufCost, jsonCost) = request switch
        {
            ExportLogsServiceRequest => (Cost<ExportLogsServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportLogsServiceRequest>(json, OtlpEncoding.Json)),
            ExportTraceServiceRequest => (Cost<ExportTraceServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportTraceServiceRequest>(json, OtlpEncoding.Json)),
            ExportMetricsServiceRequest => (Cost<ExportMetricsServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportMetricsServiceRequest>(json, OtlpEncoding.Json)),
            _ => (Cost<ExportProfilesServiceRequest>(protobuf, OtlpEncoding.Protobuf), Cost<ExportProfilesServiceRequest>(json, OtlpEncoding.Json)),
        };

        Assert.True(protobuf.Length > 3_000_000, $"{name}: {protobuf.Length} bytes");
        Assert.True(protobufCost < 17 * protobuf.Length, $"{name}: protobuf takes {(double)protobufCost / protobuf.Length:F1} times its size.");
        Assert.True(jsonCost < 10 * json.Length, $"{name}: OTLP/JSON takes {(double)jsonCost / json.Length:F1} times its size.");
    }

    // Large requests of real telemetry, past the size at which the budget grows with the body, parse.
    [Fact]
    public void Large_real_requests_parse()
    {
        var logs = SdkLogs(25_000);
        var protobuf = logs.ToByteArray();
        var json = Encoding.UTF8.GetBytes(HexIds(JsonFormatter.Default.Format(logs)));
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

    // OTLP/JSON's ids are hex, where the proto3 JSON formatter writes base64.
    private static string HexIds(string json) => System.Text.RegularExpressions.Regex.Replace(
        json,
        "\"(traceId|spanId|parentSpanId)\": \"([^\"]*)\"",
        m => $"\"{m.Groups[1].Value}\": \"{Convert.ToHexString(Convert.FromBase64String(m.Groups[2].Value))}\"");

    private static byte[] Logs(byte[] record) => Len(1, Len(2, Len(2, record)));

    private static byte[] Traces(byte[] span) => Len(1, Len(2, Len(2, span)));

    private static byte[] Metrics(byte[] metric) => Len(1, Len(2, Len(2, metric)));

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
