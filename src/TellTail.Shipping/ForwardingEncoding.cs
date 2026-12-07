using System.Buffers;
using System.Text.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Core.Events;
using TellTail.Ingest.Otlp;
using TellTail.Ingest.Text;

namespace TellTail.Shipping;

/// <summary>
/// Request bodies for forwarding outputs and the agent (<see cref="ShippingKind"/>), and the form events take in a
/// <see cref="ForwardingQueue"/>.
/// </summary>
/// <remarks>
/// <para><b>clef</b>: newline-delimited CLEF as <see cref="EventExportWriter"/> writes it (and CLEF ingest reads it back).</para>
/// <para>
/// <b>otlp</b>: an <c>ExportLogsServiceRequest</c> with one <c>ResourceLogs</c> per resource (plus <c>service.name</c> and
/// <c>deployment.environment.name</c> from the event's service and environment when the resource lacks them). Each event is a
/// log record: timestamp → <c>time_unix_nano</c>, ingest time → <c>observed_time_unix_nano</c>, level → severity number
/// and text, message → string body, properties → attributes (whole numbers as ints, objects as key/value lists), the
/// template (when it differs from the message, or is one alone: <see cref="EventPatterns.IsTemplateAlone"/>) → the <c>{OriginalFormat}</c> attribute, the exception →
/// <c>exception.stacktrace</c>, trace and span ids → bytes. OTLP ingest maps these back, except that whole numbers beyond
/// 64 bits become doubles and the resource keeps the added <c>service.name</c>.
/// </para>
/// <para>Neither format carries the event's id or ingest time: a receiver can't recognize an event sent twice.</para>
/// </remarks>
public static class ForwardingEncoding
{
    public const string ClefContentType = "application/vnd.serilog.clef";
    public const string OtlpContentType = "application/x-protobuf";

    // Room for any attribute nesting ingest accepts (OTLP values: 256), plus the event's own levels.
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 512 };

    /// <summary>An event as queued.</summary>
    public static byte[] Serialize(LogEvent e) => JsonSerializer.SerializeToUtf8Bytes(e, Json);

    /// <summary>An event from the queue.</summary>
    /// <exception cref="JsonException">It isn't a queued event.</exception>
    public static LogEvent Deserialize(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<LogEvent>(payload, Json) ?? throw new JsonException("A queued event is null.");

    public static string ContentType(ShippingKind kind) => kind == ShippingKind.Otlp ? OtlpContentType : ClefContentType;

    public static byte[] Encode(ShippingKind kind, IReadOnlyList<LogEvent> events) =>
        kind == ShippingKind.Otlp ? ToOtlp(events).ToByteArray() : ToClef(events);

    public static byte[] ToClef(IReadOnlyList<LogEvent> events)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new EventExportWriter(ExportFormat.Clef, buffer);
        foreach (var e in events)
        {
            writer.Write(e);
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static ExportLogsServiceRequest ToOtlp(IReadOnlyList<LogEvent> events)
    {
        var request = new ExportLogsServiceRequest();
        var byResource = new Dictionary<string, ScopeLogs>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            var resource = Resource(e);
            var key = string.Join('\0', resource.Attributes.Select(a => $"{a.Key}\0{a.Value.StringValue}"));
            if (!byResource.TryGetValue(key, out var scope))
            {
                scope = new ScopeLogs();
                request.ResourceLogs.Add(new ResourceLogs { Resource = resource, ScopeLogs = { scope } });
                byResource[key] = scope;
            }

            scope.LogRecords.Add(Record(e));
        }

        return request;
    }

    private static Resource Resource(LogEvent e)
    {
        var attributes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in e.Resource)
        {
            attributes[name] = value;
        }

        if (e.Service is not null)
        {
            attributes.TryAdd("service.name", e.Service);
        }

        if (e.Environment is not null && !attributes.ContainsKey("deployment.environment"))
        {
            attributes.TryAdd("deployment.environment.name", e.Environment);
        }

        var resource = new Resource();
        foreach (var (name, value) in attributes)
        {
            resource.Attributes.Add(new KeyValue { Key = name, Value = new AnyValue { StringValue = value } });
        }

        return resource;
    }

    private static LogRecord Record(LogEvent e)
    {
        var record = new LogRecord
        {
            TimeUnixNano = UnixNanos(e.Timestamp),
            ObservedTimeUnixNano = UnixNanos(e.IngestedAt),
            SeverityNumber = Severity(e.Level),
            SeverityText = e.Level,
            Body = new AnyValue { StringValue = e.Message },
        };

        foreach (var (name, value) in e.Attributes)
        {
            record.Attributes.Add(new KeyValue { Key = name, Value = ToAnyValue(value) });
        }

        if ((e.MessageTemplate != e.Message || EventPatterns.IsTemplateAlone(e)) && !e.Attributes.ContainsKey(OtlpLogNormalizer.OriginalFormatAttribute))
        {
            record.Attributes.Add(new KeyValue { Key = OtlpLogNormalizer.OriginalFormatAttribute, Value = new AnyValue { StringValue = e.MessageTemplate } });
        }

        if (e.Exception is not null && !e.Attributes.ContainsKey("exception.stacktrace"))
        {
            record.Attributes.Add(new KeyValue { Key = "exception.stacktrace", Value = new AnyValue { StringValue = e.Exception } });
        }

        if (Id(e.TraceId, 16) is { } traceId)
        {
            record.TraceId = traceId;
        }

        if (Id(e.SpanId, 8) is { } spanId)
        {
            record.SpanId = spanId;
        }

        return record;
    }

    private static ulong UnixNanos(DateTimeOffset time)
    {
        var ticks = time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        return ticks <= 0 ? 0 : (ulong)ticks * 100;
    }

    /// <summary>The lowest severity number of each level's range (TRACE, DEBUG, INFO, WARN, ERROR, FATAL).</summary>
    private static SeverityNumber Severity(string level) => level switch
    {
        LogLevels.Verbose => SeverityNumber.Trace,
        LogLevels.Debug => SeverityNumber.Debug,
        LogLevels.Information => SeverityNumber.Info,
        LogLevels.Warning => SeverityNumber.Warn,
        LogLevels.Error => SeverityNumber.Error,
        LogLevels.Fatal => SeverityNumber.Fatal,
        _ => SeverityNumber.Unspecified,
    };

    private static ByteString? Id(string? hex, int bytes)
    {
        if (hex is null || hex.Length != bytes * 2)
        {
            return null;
        }

        try
        {
            return ByteString.CopyFrom(Convert.FromHexString(hex));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static AnyValue ToAnyValue(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return new AnyValue { StringValue = value.GetString() };
            case JsonValueKind.Number:
                // Beyond 64 bits (or with a fraction) a double: a very large whole number loses precision.
                return value.TryGetInt64(out var integer) ? new AnyValue { IntValue = integer } : new AnyValue { DoubleValue = value.GetDouble() };
            case JsonValueKind.True:
                return new AnyValue { BoolValue = true };
            case JsonValueKind.False:
                return new AnyValue { BoolValue = false };
            case JsonValueKind.Array:
                var array = new ArrayValue();
                foreach (var item in value.EnumerateArray())
                {
                    array.Values.Add(ToAnyValue(item));
                }

                return new AnyValue { ArrayValue = array };
            case JsonValueKind.Object:
                var list = new KeyValueList();
                foreach (var property in value.EnumerateObject())
                {
                    list.Values.Add(new KeyValue { Key = property.Name, Value = ToAnyValue(property.Value) });
                }

                return new AnyValue { KvlistValue = list };
            default:
                return new AnyValue();
        }
    }
}
