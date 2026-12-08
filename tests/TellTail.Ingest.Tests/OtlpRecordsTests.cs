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

    // Every kind of metric data the protos define counts its data points, read from the schema rather than listed: a
    // kind added by a proto update fails here until OtlpRecords.DataPoints names it.
    [Fact]
    public void Every_metric_kind_in_the_protos_counts_its_data_points()
    {
        var kinds = Metric.Descriptor.Oneofs.Single(o => o.Name == "data").Fields;
        Assert.NotEmpty(kinds);
        foreach (var kind in kinds)
        {
            var data = (IMessage)Activator.CreateInstance(kind.MessageType.ClrType)!;
            var points = kind.MessageType.FindFieldByName("data_points");
            Assert.True(points is { IsRepeated: true, FieldType: Google.Protobuf.Reflection.FieldType.Message }, $"{kind.Name} has no repeated data_points");
            var list = (System.Collections.IList)points.Accessor.GetValue(data);
            list.Add(Activator.CreateInstance(points.MessageType.ClrType));
            list.Add(Activator.CreateInstance(points.MessageType.ClrType));
            var metric = new Metric { Name = kind.Name };
            kind.Accessor.SetValue(metric, data);
            var request = new ExportMetricsServiceRequest
            {
                ResourceMetrics = { new ResourceMetrics { ScopeMetrics = { new ScopeMetrics { Metrics = { metric } } } } },
            };

            var protobuf = request.ToByteArray();
            Assert.Equal(2, OtlpRecords.DataPoints.Count(new ReadOnlySequence<byte>(protobuf)));
            Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(protobuf, OtlpEncoding.Protobuf, 1));
            var json = Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(request));
            Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(json, OtlpEncoding.Json, 1));
        }
    }

    // Encode writes what Parse reads: OTLP/JSON ids as hex, where proto3 JSON would write base64 that parsing refuses.
    [Fact]
    public void Encode_writes_OTLP_JSON_that_parses_back()
    {
        var traceId = ByteString.CopyFrom(Convert.FromHexString("5b8efff798038103d269b633813fc60c"));
        var spanId = ByteString.CopyFrom(Convert.FromHexString("eee19b7ec3c1b174"));
        var logs = new ExportLogsServiceRequest
        {
            ResourceLogs =
            {
                new ResourceLogs
                {
                    ScopeLogs =
                    {
                        new ScopeLogs
                        {
                            LogRecords =
                            {
                                new LogRecord { TraceId = traceId, SpanId = spanId, Body = new AnyValue { StringValue = "héllo \"x\"" } },
                                new LogRecord { Body = new AnyValue { BytesValue = ByteString.CopyFromUtf8("not an id") } },
                            },
                        },
                    },
                },
            },
        };
        var spans = new ExportTraceServiceRequest
        {
            ResourceSpans =
            {
                new OpenTelemetry.Proto.Trace.V1.ResourceSpans
                {
                    ScopeSpans =
                    {
                        new OpenTelemetry.Proto.Trace.V1.ScopeSpans
                        {
                            Spans = { new OpenTelemetry.Proto.Trace.V1.Span { TraceId = traceId, SpanId = spanId, ParentSpanId = spanId, Name = "s" } },
                        },
                    },
                },
            },
        };

        var json = OtlpPayload.Encode(logs, OtlpEncoding.Json);
        Assert.Contains("\"traceId\":\"5b8efff798038103d269b633813fc60c\"", Encoding.UTF8.GetString(json));
        Assert.Equal(logs, OtlpPayload.Parse<ExportLogsServiceRequest>(json, OtlpEncoding.Json, maxExpansion: 20));
        var spansJson = OtlpPayload.Encode(spans, OtlpEncoding.Json);
        Assert.Contains("\"parentSpanId\":\"eee19b7ec3c1b174\"", Encoding.UTF8.GetString(spansJson));
        Assert.Equal(spans, OtlpPayload.Parse<ExportTraceServiceRequest>(spansJson, OtlpEncoding.Json));

        // Profile ids too, as the Collector sends them.
        var profiles = new OpenTelemetry.Proto.Collector.Profiles.V1Development.ExportProfilesServiceRequest
        {
            ResourceProfiles =
            {
                new OpenTelemetry.Proto.Profiles.V1Development.ResourceProfiles
                {
                    ScopeProfiles =
                    {
                        new OpenTelemetry.Proto.Profiles.V1Development.ScopeProfiles
                        {
                            Profiles = { new OpenTelemetry.Proto.Profiles.V1Development.Profile { ProfileId = traceId } },
                        },
                    },
                },
            },
        };
        var profilesJson = OtlpPayload.Encode(profiles, OtlpEncoding.Json);
        Assert.Contains("\"profileId\":\"5b8efff798038103d269b633813fc60c\"", Encoding.UTF8.GetString(profilesJson));
        Assert.Equal(profiles, OtlpPayload.Parse<OpenTelemetry.Proto.Collector.Profiles.V1Development.ExportProfilesServiceRequest>(profilesJson, OtlpEncoding.Json));
    }

    // OtlpWire's assumptions about the protos: no maps or groups (it leaves map entries to parsing and has no group
    // fields), and small field numbers (its tables are indexed by them). A proto update that breaks one fails here.
    [Fact]
    public void The_protos_have_no_maps_groups_or_large_field_numbers()
    {
        var seen = new HashSet<Google.Protobuf.Reflection.MessageDescriptor>();
        var pending = new Stack<Google.Protobuf.Reflection.MessageDescriptor>(
        [
            ExportLogsServiceRequest.Descriptor,
            ExportTraceServiceRequest.Descriptor,
            ExportMetricsServiceRequest.Descriptor,
            OpenTelemetry.Proto.Collector.Profiles.V1Development.ExportProfilesServiceRequest.Descriptor,
        ]);
        while (pending.TryPop(out var message))
        {
            if (!seen.Add(message))
            {
                continue;
            }

            foreach (var field in message.Fields.InFieldNumberOrder())
            {
                Assert.False(field.IsMap, $"{message.FullName}.{field.Name} is a map");
                Assert.NotEqual(Google.Protobuf.Reflection.FieldType.Group, field.FieldType);
                Assert.True(field.FieldNumber <= 1000, $"{message.FullName}.{field.Name} has field number {field.FieldNumber}");
                if (field.FieldType == Google.Protobuf.Reflection.FieldType.Message)
                {
                    pending.Push(field.MessageType);
                }
            }
        }

        Assert.True(seen.Count > 40, $"only {seen.Count} message types reached");
    }

    // A message whose length runs past what holds it doesn't parse: refused as malformed on the bytes, whatever the cap.
    [Fact]
    public void A_length_past_the_end_is_malformed()
    {
        var records = Repeat(Len(2, []), Sent);
        var body = (byte[])[0x0A, 0xFF, 0xFF, 0xFF, 0x7F, .. Len(2, records)]; // resource_logs claiming 256 MB
        var inner = Len(1, [0x12, 0xFF, 0xFF, 0x3F, .. Repeat(Len(2, []), Cap + 1)]); // scope_logs claiming 1 MB in a short resource_logs

        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, Cap));
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf));
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(inner, OtlpEncoding.Protobuf, Cap));
        var (_, allocated) = Measure(() => Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, Cap)));
        Assert.True(allocated < Bounded, $"Refusing allocated {allocated / 1024} KB.");
    }

    // Wire types 6 and 7 don't exist. Parsing, dropping unknown fields, skips one as if it were empty; kept, it failed. So
    // one is refused on the bytes as malformed, before parsing and whatever the cap, wherever it is: otherwise one ahead of
    // the records would stop the count short and the request would be parsed whole.
    [Theory]
    [InlineData("top level", 0x16)] // field 2, wire type 6
    [InlineData("top level", 0x1F)] // field 3, wire type 7
    [InlineData("in a resource", 0x16)]
    [InlineData("in a scope", 0x0E)]
    [InlineData("in a group", 0x2E)]
    [InlineData("in the first record", 0x0E)]
    public void A_field_of_wire_type_6_or_7_is_malformed(string where, byte tag)
    {
        Check<ExportLogsServiceRequest>([1, 2, 2]);
        Check<ExportTraceServiceRequest>([1, 2, 2]);
        Check<ExportMetricsServiceRequest>([1, 2, 2, Metric.GaugeFieldNumber, 1]);

        // `path`: the field numbers from the request to the records.
        void Check<T>(int[] path)
            where T : IMessage<T>, new()
        {
            var body = Prefixed(where, tag, path);

            Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<T>(body, OtlpEncoding.Protobuf, Cap)); // warm-up
            var (exception, allocated) = Measure(() => Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<T>(body, OtlpEncoding.Protobuf, Cap)));

            Assert.StartsWith("Malformed OTLP protobuf payload: ", exception.Message);
            Assert.True(allocated < Bounded, $"{typeof(T).Name}, {where}: refusing allocated {allocated / 1024} KB.");
            Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<T>(body, OtlpEncoding.Protobuf)); // no cap (Kafka, object storage, ...)
            Assert.Throws<InvalidEventException>(() => OtlpPayload.ParseProtobuf<T>(Segments(body, 5), Cap)); // gRPC
        }
    }

    // A request with `tag` where `where` says, ahead of a million empty records.
    private static byte[] Prefixed(string where, byte tag, int[] path)
    {
        var level = where switch { "top level" => 0, "in a resource" => 1, "in a scope" => 2, _ => -1 };
        var records = Repeat(Len(path[^1], []), Sent);
        var contents = where switch
        {
            "in a group" => (byte[])[.. Group(5, [tag]), .. records],
            "in the first record" => [.. Len(path[^1], [tag]), .. records],
            _ => records,
        };

        // From what holds the records out to the request.
        for (var k = path.Length - 1; ; k--)
        {
            contents = k == level ? [tag, .. contents] : contents;
            if (k == 0)
            {
                return contents;
            }

            contents = Len(path[k - 1], contents);
        }
    }

    // Nesting as deep as parsing takes is read, one level deeper is malformed: messages 100 deep (here attribute values in
    // a log record), unknown groups 99 deep at the top level (one fewer than parsing took when unknown fields were kept).
    [Fact]
    public void Nesting_is_refused_where_parsing_refuses_it()
    {
        byte[] Messages(int depth)
        {
            // request → resource_logs → scope_logs → log_records → attributes → value (an AnyValue, 5 deep), then its
            // array_value and that one's values in turn, a level each, to the deepest message.
            var value = (byte[])[];
            for (var level = depth; level > 5; level--)
            {
                value = Len(level % 2 == 0 ? 5 : 1, value);
            }

            return Len(1, Len(2, Len(2, Len(6, Len(2, value)))));
        }

        byte[] Groups(int depth)
        {
            var groups = (byte[])[];
            for (var i = 0; i < depth; i++)
            {
                groups = Group(5, groups);
            }

            return groups;
        }

        foreach (var (body, parses) in new[] { (Messages(100), true), (Messages(101), false), (Groups(99), true), (Groups(100), false) })
        {
            var parser = new MessageParser<ExportLogsServiceRequest>(() => new()).WithDiscardUnknownFields(true);
            Assert.Equal(parses, Record.Exception(() => parser.ParseFrom(body)) is null);
            Assert.Equal(parses, Record.Exception(() => OtlpRecords.Logs.Count(new ReadOnlySequence<byte>(body))) is null);
            Assert.Equal(parses, Record.Exception(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Protobuf, Cap)) is null);
        }
    }

    // A repeated number's values can come packed, in one length-delimited field: parsing takes a negative length there as
    // none, so the bytes after it still read.
    [Fact]
    public void A_packed_field_with_a_negative_length_is_empty_as_parsing_reads_it()
    {
        // A histogram data point's bucket_counts (field 6, packed fixed64) with length -1, then flags = 7.
        var point = (byte[])[0x32, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F, .. Varint(10, 7)];
        var body = Len(1, Len(2, Len(2, Len(Metric.HistogramFieldNumber, Len(1, point)))));

        var parsed = OtlpPayload.Parse<ExportMetricsServiceRequest>(body, OtlpEncoding.Protobuf, Cap);

        var histogram = parsed.ResourceMetrics[0].ScopeMetrics[0].Metrics[0].Histogram.DataPoints.Single();
        Assert.Equal((7u, 0), (histogram.Flags, histogram.BucketCounts.Count));
    }

    // OTLP/JSON takes the proto field names too, and escapes in names; records under other fields don't count.
    [Theory]
    [InlineData("""{"resource_logs":[{"scope_logs":[{"log_records":[{},{},{}]}]}]}""", 3)]
    [InlineData("""{"resourceLogs":[{"scope_logs":[{"logRecords":[{},{}]}]}]}""", 2)]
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

    // A field name written with JSON escapes (resource, a backslash, u004cogs is resourceLogs) is the same field, and its records count.
    [Fact]
    public void Json_records_under_escaped_names_count()
    {
        // ~ stands for a backslash, so the escapes reach the JSON as written.
        var json = """{"resource~u004cogs":[{"scope_~u006cogs":[{"log~u0052ecords":[{},{}]}]}]}""".Replace('~', (char)92);
        Assert.Contains((char)92, json);
        var body = Encoding.UTF8.GetBytes(json);

        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, 1));
        var parsed = OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, 2);
        Assert.Equal(2, parsed.ResourceLogs.Single().ScopeLogs.Single().LogRecords.Count);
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

        var exception = Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(body, OtlpEncoding.Json, Cap));
        Assert.Equal("Malformed OTLP JSON payload: text that is not valid UTF-8.", exception.Message);
    }

    // A key repeated in one object: a repeated field gets the values of every occurrence, all of them counted; another
    // field takes the last value; a oneof set twice is malformed.
    [Fact]
    public void Json_keys_repeated_in_an_object_are_read()
    {
        var twice = Encoding.UTF8.GetBytes("""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{}],"logRecords":[{},{}]}]}]}""");
        var scalar = Encoding.UTF8.GetBytes("""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"severityText":"a","severityText":"b"}]}]}]}""");
        var oneof = Encoding.UTF8.GetBytes(
            """{"resourceMetrics":[{"scopeMetrics":[{"metrics":[{"name":"q","gauge":{"dataPoints":[{}]},"sum":{"dataPoints":[{}]}}]}]}]}""");

        Assert.Throws<TooManyRowsException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(twice, OtlpEncoding.Json, 2));
        Assert.Equal(3, OtlpPayload.Parse<ExportLogsServiceRequest>(twice, OtlpEncoding.Json, 3).ResourceLogs[0].ScopeLogs[0].LogRecords.Count);
        Assert.Equal("b", OtlpPayload.Parse<ExportLogsServiceRequest>(scalar, OtlpEncoding.Json, Cap).ResourceLogs[0].ScopeLogs[0].LogRecords[0].SeverityText);
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportMetricsServiceRequest>(oneof, OtlpEncoding.Json, Cap));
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
