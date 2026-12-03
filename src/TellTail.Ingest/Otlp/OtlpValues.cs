using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;

namespace TellTail.Ingest.Otlp;

/// <summary>OTLP value conversions shared by the log and span normalizers.</summary>
internal static class OtlpValues
{
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Resource attributes as text (non-string values as JSON).</summary>
    public static Dictionary<string, string> ToResource(OpenTelemetry.Proto.Resource.V1.Resource? resource)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in resource?.Attributes ?? [])
        {
            var value = attribute.Value?.ValueCase == AnyValue.ValueOneofCase.StringValue
                ? attribute.Value.StringValue
                : ToJsonText(attribute.Value);
            result[NoNul(attribute.Key, "resource")] = NoNul(value, "resource");
        }

        return result;
    }

    /// <summary><c>deployment.environment.name</c>, else the older <c>deployment.environment</c>.</summary>
    public static string? Environment(IReadOnlyDictionary<string, string> resource) =>
        resource.GetValueOrDefault("deployment.environment.name") ?? resource.GetValueOrDefault("deployment.environment");

    /// <summary>Unix nanoseconds to UTC time (100 ns precision).</summary>
    public static DateTimeOffset FromUnixNanos(ulong nanos) => DateTimeOffset.UnixEpoch.AddTicks((long)(nanos / 100));

    /// <summary>
    /// <see cref="FromUnixNanos"/> for a record's own (stored, partitioned) time: after
    /// <see cref="EventNormalizer.MaxTimestamp"/> is rejected.
    /// </summary>
    public static DateTimeOffset RecordTime(ulong nanos, string field) => FromUnixNanos(nanos) is var time && time <= EventNormalizer.MaxTimestamp
        ? time
        : throw new InvalidEventException($"'{field}' must be before 2149-06-07.");

    public static void AddIfAbsent(Dictionary<string, JsonElement> attributes, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value) && !attributes.ContainsKey(name))
        {
            attributes[name] = JsonSerializer.SerializeToElement(value);
        }
    }

    public const int TraceIdBytes = 16;
    public const int SpanIdBytes = 8;

    /// <summary>
    /// A trace or span id as lowercase hex, or null when empty or all zero ("not set"); any other length than
    /// <paramref name="bytes"/> is rejected, zeros included.
    /// </summary>
    public static string? Id(ByteString id, int bytes, string field) =>
        id.IsEmpty ? null
        : id.Length != bytes ? throw new InvalidEventException($"'{field}' must be {bytes} bytes.")
        : id.Span.IndexOfAnyExcept((byte)0) < 0 ? null
        : Convert.ToHexStringLower(id.Span);

    public static string NoNul(string value, string field) => value.Contains('\0')
        ? throw new InvalidEventException($"'{field}' must not contain NUL characters.")
        : value;

    public static Dictionary<string, JsonElement> ToDictionary(IEnumerable<KeyValue> attributes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            foreach (var attribute in attributes)
            {
                writer.WritePropertyName(attribute.Key);
                Write(writer, attribute.Value);
            }

            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = 256 });
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.Clone().EnumerateObject())
        {
            result[property.Name] = property.Value; // duplicate keys: last wins
        }

        return result;
    }

    public static string ToJsonText(AnyValue? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            Write(writer, value);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static void Write(Utf8JsonWriter writer, AnyValue? value)
    {
        switch (value?.ValueCase)
        {
            case AnyValue.ValueOneofCase.StringValue:
                writer.WriteStringValue(value.StringValue);
                break;
            case AnyValue.ValueOneofCase.BoolValue:
                writer.WriteBooleanValue(value.BoolValue);
                break;
            case AnyValue.ValueOneofCase.IntValue:
                writer.WriteNumberValue(value.IntValue);
                break;
            case AnyValue.ValueOneofCase.DoubleValue when double.IsFinite(value.DoubleValue):
                EventNormalizer.WriteNumber(writer, value.DoubleValue);
                break;
            case AnyValue.ValueOneofCase.DoubleValue:
                writer.WriteStringValue(value.DoubleValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;
            case AnyValue.ValueOneofCase.BytesValue:
                writer.WriteBase64StringValue(value.BytesValue.Span);
                break;
            case AnyValue.ValueOneofCase.ArrayValue:
                writer.WriteStartArray();
                foreach (var item in value.ArrayValue.Values)
                {
                    Write(writer, item);
                }

                writer.WriteEndArray();
                break;
            case AnyValue.ValueOneofCase.KvlistValue:
                writer.WriteStartObject();
                foreach (var item in value.KvlistValue.Values)
                {
                    writer.WritePropertyName(item.Key);
                    Write(writer, item.Value);
                }

                writer.WriteEndObject();
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}
