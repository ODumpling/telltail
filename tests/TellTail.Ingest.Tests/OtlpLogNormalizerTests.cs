using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;

namespace TellTail.Ingest.Tests;

public sealed class OtlpLogNormalizerTests
{
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(SeverityNumber.Trace, "", LogLevels.Verbose)]
    [InlineData(SeverityNumber.Trace4, "", LogLevels.Verbose)]
    [InlineData(SeverityNumber.Debug, "", LogLevels.Debug)]
    [InlineData(SeverityNumber.Info, "Warning", LogLevels.Information)]
    [InlineData(SeverityNumber.Info4, "", LogLevels.Information)]
    [InlineData(SeverityNumber.Warn2, "", LogLevels.Warning)]
    [InlineData(SeverityNumber.Error, "", LogLevels.Error)]
    [InlineData(SeverityNumber.Error4, "", LogLevels.Error)]
    [InlineData(SeverityNumber.Fatal, "", LogLevels.Fatal)]
    [InlineData(SeverityNumber.Fatal4, "", LogLevels.Fatal)]
    [InlineData(SeverityNumber.Unspecified, "WARN", LogLevels.Warning)]
    [InlineData(SeverityNumber.Unspecified, "", LogLevels.Information)]
    [InlineData((SeverityNumber)99, "crit", LogLevels.Fatal)]
    public void Severity_number_maps_to_levels_and_falls_back_to_the_text(SeverityNumber number, string text, string level)
    {
        var record = new LogRecord { SeverityNumber = number, SeverityText = text, Body = Str("x") };

        Assert.Equal(level, Single(Request(record)).Level);
    }

    [Fact]
    public void Record_maps_resource_attributes_body_and_ids()
    {
        var record = new LogRecord
        {
            TimeUnixNano = 1_796_299_200_123_456_700, // 2026-12-03T12:00:00.1234567Z
            SeverityNumber = SeverityNumber.Error,
            Body = Str("Order 1042 failed"),
            TraceId = ByteString.CopyFrom(Convert.FromHexString("4BF92F3577B34DA6A3CE929D0E0E4736")),
            SpanId = ByteString.CopyFrom(Convert.FromHexString("00F067AA0BA902B7")),
            EventName = "order.failed",
            Attributes =
            {
                Kv("OrderId", new AnyValue { IntValue = 1042 }),
                Kv("Paid", new AnyValue { BoolValue = true }),
                Kv("Amount", new AnyValue { DoubleValue = 12.5 }),
                Kv("Ratio", new AnyValue { DoubleValue = double.NaN }),
                Kv("Large", new AnyValue { DoubleValue = 1.2345678901234567e17 }),
                Kv("Blob", new AnyValue { BytesValue = ByteString.CopyFrom(1, 2, 3) }),
                Kv("Tags", new AnyValue { ArrayValue = new ArrayValue { Values = { Str("a"), new AnyValue { IntValue = 2 } } } }),
                Kv("Order", new AnyValue { KvlistValue = new KeyValueList { Values = { Kv("Id", new AnyValue { IntValue = 7 }), Kv("Note", new AnyValue()) } } }),
                Kv("exception.type", Str("System.InvalidOperationException")),
                Kv("exception.message", Str("boom")),
                Kv("exception.stacktrace", Str("System.InvalidOperationException: boom\n   at Main()")),
            },
        };
        var request = Request(record);
        request.ResourceLogs[0].Resource = new Resource
        {
            Attributes =
            {
                Kv("service.name", Str("checkout")),
                Kv("deployment.environment.name", Str("prod")),
                Kv("deployment.environment", Str("ignored")),
                Kv("host.cpus", new AnyValue { IntValue = 8 }),
            },
        };
        request.ResourceLogs[0].ScopeLogs[0].Scope = new InstrumentationScope { Name = "Shop.Checkout", Version = "1.2" };

        var e = Single(request);

        Assert.Equal(DateTimeOffset.Parse("2026-12-03T12:00:00.1234567Z"), e.Timestamp);
        Assert.Equal(IngestedAt, e.IngestedAt);
        Assert.Equal(LogLevels.Error, e.Level);
        Assert.Equal("Order 1042 failed", e.Message);
        Assert.Equal("Order 1042 failed", e.MessageTemplate);
        Assert.Equal("checkout", e.Service);
        Assert.Equal("prod", e.Environment);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", e.TraceId);
        Assert.Equal("00f067aa0ba902b7", e.SpanId);
        Assert.Equal("System.InvalidOperationException: boom\n   at Main()", e.Exception);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["service.name"] = "checkout",
                ["deployment.environment.name"] = "prod",
                ["deployment.environment"] = "ignored",
                ["host.cpus"] = "8",
            },
            e.Resource);
        Assert.Equal(1042, e.Attributes["OrderId"].GetInt64());
        Assert.True(e.Attributes["Paid"].GetBoolean());
        Assert.Equal(12.5, e.Attributes["Amount"].GetDouble());
        Assert.Equal("NaN", e.Attributes["Ratio"].GetString());
        Assert.Equal("123456789012345664", e.Attributes["Large"].GetRawText()); // a large whole double as its exact integer
        Assert.Equal("AQID", e.Attributes["Blob"].GetString());
        Assert.Equal("""["a",2]""", e.Attributes["Tags"].GetRawText());
        Assert.Equal("""{"Id":7,"Note":null}""", e.Attributes["Order"].GetRawText());
        Assert.Equal("boom", e.Attributes["exception.message"].GetString());
        Assert.False(e.Attributes.ContainsKey("exception.stacktrace"));
        Assert.Equal("Shop.Checkout", e.Attributes["otel.scope.name"].GetString());
        Assert.Equal("1.2", e.Attributes["otel.scope.version"].GetString());
        Assert.Equal("order.failed", e.Attributes["event.name"].GetString());
    }

    [Fact]
    public void Template_from_original_format_or_string_body_is_rendered_with_the_attributes()
    {
        var unformatted = new LogRecord { Body = Str("Paid {Amount} for {OrderId}"), Attributes = { Kv("Amount", new AnyValue { DoubleValue = 12.5 }), Kv("OrderId", new AnyValue { IntValue = 7 }) } };
        var formatted = new LogRecord
        {
            Body = Str("Paid 12.50 for 7"),
            Attributes = { Kv("{OriginalFormat}", Str("Paid {Amount:0.00} for {OrderId}")), Kv("Amount", new AnyValue { DoubleValue = 12.5 }) },
        };
        var templateOnly = new LogRecord { Attributes = { Kv("{OriginalFormat}", Str("Paid {Amount:0.00}")), Kv("Amount", new AnyValue { DoubleValue = 12.5 }) } };

        var events = OtlpLogNormalizer.Normalize(Request(unformatted, formatted, templateOnly), IngestedAt).Events;

        Assert.Equal(["Paid 12.5 for 7", "Paid 12.50 for 7", "Paid 12.50"], events.Select(e => e.Message));
        Assert.Equal(["Paid {Amount} for {OrderId}", "Paid {Amount:0.00} for {OrderId}", "Paid {Amount:0.00}"], events.Select(e => e.MessageTemplate));
        Assert.All(events, e => Assert.False(e.Attributes.ContainsKey("{OriginalFormat}")));
        Assert.Equal(MessageTemplates.Hash("Paid {Amount} for {OrderId}"), events[0].TemplateHash);
    }

    [Theory]
    [InlineData(OtlpEncoding.Protobuf)]
    [InlineData(OtlpEncoding.Json)]
    public void Serilog_sink_template_attribute_is_the_template_and_the_body_the_message(OtlpEncoding encoding)
    {
        // Shaped like the Serilog OTLP sink's output: rendered body, template and its metadata as attributes.
        var request = Request(new LogRecord
        {
            Body = Str("Paid 12.50 for 7"),
            Attributes =
            {
                Kv("Amount", new AnyValue { DoubleValue = 12.5 }),
                Kv("OrderId", new AnyValue { IntValue = 7 }),
                Kv("message_template.text", Str("Paid {Amount:0.00} for {OrderId}")),
                Kv("message_template.hash.md5", Str("6d0f1b5e0b3c1a6f9d2b2c8e4a7f3e11")),
                Kv("message_template.renderings", new AnyValue { ArrayValue = new ArrayValue { Values = { Str("12.50") } } }),
            },
        });
        var payload = encoding == OtlpEncoding.Json ? Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(request)) : request.ToByteArray();

        var e = Single(OtlpPayload.Parse<ExportLogsServiceRequest>(payload, encoding));

        Assert.Equal("Paid {Amount:0.00} for {OrderId}", e.MessageTemplate);
        Assert.Equal("Paid 12.50 for 7", e.Message);
        Assert.Equal(MessageTemplates.Hash("Paid {Amount:0.00} for {OrderId}"), e.TemplateHash);
        Assert.Equal(["Amount", "OrderId"], e.Attributes.Keys.Order());
    }

    [Fact]
    public void Template_attribute_that_is_not_a_string_is_kept_as_an_attribute()
    {
        var e = Single(Request(new LogRecord { Body = Str("hi"), Attributes = { Kv("message_template.text", new AnyValue { IntValue = 1 }) } }));

        Assert.Equal(("hi", "hi"), (e.MessageTemplate, e.Message));
        Assert.Equal(1, e.Attributes["message_template.text"].GetInt64());
    }

    [Fact]
    public void Structured_or_missing_body_becomes_json_or_the_event_name()
    {
        var nested = new AnyValue { KvlistValue = new KeyValueList { Values = { Kv("id", new AnyValue { IntValue = 1 }) } } };
        var structured = new LogRecord { Body = new AnyValue { KvlistValue = new KeyValueList { Values = { Kv("user", Str("zoë")), Kv("session", nested) } } } };
        var named = new LogRecord { EventName = "session.start" };
        var empty = new LogRecord();

        var events = OtlpLogNormalizer.Normalize(Request(structured, named, empty), IngestedAt).Events;

        Assert.Equal(["""{"user":"zoë","session":{"id":1}}""", "session.start", ""], events.Select(e => e.Message));
    }

    [Fact]
    public void Records_with_ids_of_the_wrong_length_are_rejected()
    {
        var shortTrace = new LogRecord { Body = Str("a"), TraceId = ByteString.CopyFrom(1, 2, 3, 4, 5, 6, 7, 8) };
        var longSpan = new LogRecord { Body = Str("b"), SpanId = ByteString.CopyFrom(new byte[16] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }) };
        var zeroByte = new LogRecord { Body = Str("d"), SpanId = ByteString.CopyFrom(0) };
        var ok = new LogRecord { Body = Str("c"), TraceId = ByteString.CopyFrom(new byte[16] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }) };

        var batch = OtlpLogNormalizer.Normalize(Request(shortTrace, longSpan, zeroByte, ok), IngestedAt);

        Assert.Equal(["c"], batch.Events.Select(e => e.Message));
        Assert.Equal(3, batch.Rejected);
        Assert.Equal("'trace_id' must be 16 bytes.", batch.Error);
    }

    [Fact]
    public void Records_after_2149_06_06_are_rejected()
    {
        var last = (ulong)(EventNormalizer.MaxTimestamp - DateTimeOffset.UnixEpoch).Ticks * 100;
        var late = new LogRecord { Body = Str("late"), TimeUnixNano = last + 100 };
        var lateObserved = new LogRecord { Body = Str("late observed"), ObservedTimeUnixNano = ulong.MaxValue };
        var ok = new LogRecord { Body = Str("ok"), TimeUnixNano = last };

        var batch = OtlpLogNormalizer.Normalize(Request(late, lateObserved, ok), IngestedAt);

        Assert.Equal([EventNormalizer.MaxTimestamp], batch.Events.Select(e => e.Timestamp));
        Assert.Equal(2, batch.Rejected);
        Assert.Equal("'time_unix_nano' must be before 2149-06-07.", batch.Error);
    }

    [Fact]
    public void Time_falls_back_to_observed_time_then_ingest_time_and_zero_ids_are_unset()
    {
        var observed = new LogRecord { ObservedTimeUnixNano = 1_000_000_000, Body = Str("a"), TraceId = ByteString.CopyFrom(new byte[16]) };
        var none = new LogRecord { Body = Str("b") };

        var events = OtlpLogNormalizer.Normalize(Request(observed, none), IngestedAt).Events;

        Assert.Equal([DateTimeOffset.UnixEpoch.AddSeconds(1), IngestedAt], events.Select(e => e.Timestamp));
        Assert.All(events, e => Assert.Null(e.TraceId));
        Assert.Equal("Information", events[0].Level);
        Assert.Null(events[0].Service);
    }

    [Fact]
    public void Environment_falls_back_to_the_deprecated_attribute()
    {
        var request = Request(new LogRecord { Body = Str("x") });
        request.ResourceLogs[0].Resource = new Resource { Attributes = { Kv("deployment.environment", Str("staging")) } };

        Assert.Equal("staging", Single(request).Environment);
    }

    [Fact]
    public void Records_that_cannot_be_stored_are_counted_and_the_rest_kept()
    {
        var request = Request(new LogRecord { Body = Str("ok") }, new LogRecord { Body = Str("nul \0 here") });
        request.ResourceLogs.Add(new ResourceLogs
        {
            Resource = new Resource { Attributes = { Kv("service.name", Str("bad\0")) } },
            ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { Body = Str("1") }, new LogRecord { Body = Str("2") } } } },
        });

        var batch = OtlpLogNormalizer.Normalize(request, IngestedAt);

        Assert.Equal(["ok"], batch.Events.Select(e => e.Message));
        Assert.Equal(3, batch.Rejected);
        Assert.Equal("'body' must not contain NUL characters.", batch.Error);
    }

    [Fact]
    public void Json_payload_uses_hex_ids_integer_enums_and_ignores_unknown_fields()
    {
        var json = """
            {"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"api"}}]},
              "scopeLogs":[{"scope":{"name":"s"},"logRecords":[{
                "timeUnixNano":"1796299200000000000","severityNumber":17,"severityText":"Error","futureField":{"traceId":"external-id"},
                "body":{"stringValue":"failed"},"traceId":"4bf92f3577b34da6a3ce929d0e0e4736","spanId":"00f067aa0ba902b7",
                "attributes":[{"key":"n","value":{"intValue":"5"}}]}]}]}]}
            """;

        var e = Single(OtlpPayload.Parse<ExportLogsServiceRequest>(Encoding.UTF8.GetBytes(json), OtlpEncoding.Json));

        Assert.Equal(("api", "failed", LogLevels.Error), (e.Service, e.Message, e.Level));
        Assert.Equal(("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7"), (e.TraceId, e.SpanId));
        Assert.Equal(5, e.Attributes["n"].GetInt64());
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T12:00:00Z"), e.Timestamp);
    }

    [Theory]
    [InlineData(OtlpEncoding.Json, "not json")]
    [InlineData(OtlpEncoding.Json, "[]")]
    [InlineData(OtlpEncoding.Json, """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"traceId":"xyz"}]}]}]}""")]
    [InlineData(OtlpEncoding.Json, """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"traceId":"S/kvNXezTaajzpKdDg5HNg=="}]}]}]}""")]
    [InlineData(OtlpEncoding.Json, """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"spanId":"APBnqgupArc="}]}]}]}""")]
    [InlineData(OtlpEncoding.Json, """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"\ud800"}}]}]}]}""")]
    [InlineData(OtlpEncoding.Protobuf, "\u000aÿ")]
    public void Malformed_payloads_throw_invalid_event(OtlpEncoding encoding, string body)
    {
        Assert.Throws<InvalidEventException>(() => OtlpPayload.Parse<ExportLogsServiceRequest>(Encoding.Latin1.GetBytes(body), encoding));
    }

    [Theory]
    [InlineData("application/x-protobuf", OtlpEncoding.Protobuf)]
    [InlineData("Application/JSON; charset=utf-8", OtlpEncoding.Json)]
    [InlineData("text/plain", null)]
    [InlineData(null, null)]
    public void Content_type_selects_the_encoding(string? contentType, OtlpEncoding? expected)
    {
        Assert.Equal(expected, OtlpPayload.FromContentType(contentType));
    }

    private static LogEvent Single(ExportLogsServiceRequest request)
    {
        var batch = OtlpLogNormalizer.Normalize(request, IngestedAt);
        Assert.Equal(0, batch.Rejected);
        return Assert.Single(batch.Events);
    }

    private static ExportLogsServiceRequest Request(params LogRecord[] records) => new()
    {
        ResourceLogs = { new ResourceLogs { ScopeLogs = { new ScopeLogs { LogRecords = { records } } } } },
    };

    private static AnyValue Str(string value) => new() { StringValue = value };

    private static KeyValue Kv(string key, AnyValue value) => new() { Key = key, Value = value };
}
