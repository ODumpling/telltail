using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;

namespace TellTail.Ingest;

/// <summary>Normalizes incoming JSON events (generic JSON or CLEF) into <see cref="LogEvent"/>s.</summary>
public static partial class EventNormalizer
{
    /// <summary>
    /// Generic JSON (<c>POST /api/ingest/json</c>). Recognized fields (case-insensitive): <c>timestamp</c>, <c>level</c>,
    /// <c>message</c>, <c>messageTemplate</c>, <c>exception</c>, <c>service</c>, <c>environment</c>, <c>traceId</c>,
    /// <c>spanId</c>, <c>properties</c> (object) and <c>resource</c> (object of strings). Any other field becomes an attribute.
    /// </summary>
    public static LogEvent NormalizeJson(JsonElement json, DateTimeOffset ingestedAt) =>
        Normalize(json, ingestedAt, JsonField, name => name, timestampField: null);

    /// <summary>
    /// One CLEF event. Recognized fields (case-sensitive): <c>@t</c> (required), <c>@m</c>, <c>@mt</c>, <c>@l</c>, <c>@x</c>,
    /// <c>@i</c> (event type), <c>@r</c> (client renderings of formatted tokens), <c>@tr</c>, <c>@sp</c>.
    /// Any other field becomes an attribute; a leading <c>@@</c> is unescaped to <c>@</c>.
    /// </summary>
    public static LogEvent NormalizeClef(JsonElement json, DateTimeOffset ingestedAt) =>
        Normalize(json, ingestedAt, ClefField, name => name.StartsWith("@@", StringComparison.Ordinal) ? name[1..] : name, timestampField: "@t");

    private enum Field
    {
        Attribute,
        Timestamp,
        Level,
        Message,
        Template,
        Exception,
        Service,
        Environment,
        TraceId,
        SpanId,
        Properties,
        Resource,
        Renderings,
        EventType,
    }

    private static Field JsonField(string name) => name.ToLowerInvariant() switch
    {
        "timestamp" => Field.Timestamp,
        "level" => Field.Level,
        "message" => Field.Message,
        "messagetemplate" => Field.Template,
        "exception" => Field.Exception,
        "service" => Field.Service,
        "environment" => Field.Environment,
        "traceid" => Field.TraceId,
        "spanid" => Field.SpanId,
        "properties" => Field.Properties,
        "resource" => Field.Resource,
        _ => Field.Attribute,
    };

    private static Field ClefField(string name) => name switch
    {
        "@t" => Field.Timestamp,
        "@l" => Field.Level,
        "@m" => Field.Message,
        "@mt" => Field.Template,
        "@x" => Field.Exception,
        "@tr" => Field.TraceId,
        "@sp" => Field.SpanId,
        "@r" => Field.Renderings,
        "@i" => Field.EventType,
        _ => Field.Attribute,
    };

    /// <param name="timestampField">When set, the timestamp is required under this name; otherwise it defaults to <paramref name="ingestedAt"/>.</param>
    private static LogEvent Normalize(
        JsonElement json,
        DateTimeOffset ingestedAt,
        Func<string, Field> classify,
        Func<string, string> attributeName,
        string? timestampField)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidEventException($"Expected a JSON object but got {json.ValueKind}.");
        }

        EnsureValidUnicode(json);

        DateTimeOffset? timestamp = null;
        string? level = null, message = null, template = null, exception = null;
        string? service = null, environment = null, traceId = null, spanId = null;
        uint? eventType = null;
        List<string>? renderings = null;
        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var resource = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var field in json.EnumerateObject())
        {
            switch (classify(field.Name))
            {
                case Field.Timestamp:
                    timestamp = ParseTimestamp(field);
                    break;
                case Field.Level:
                    level = GetString(field);
                    break;
                case Field.Message:
                    message = GetString(field);
                    break;
                case Field.Template:
                    template = GetString(field);
                    break;
                case Field.Exception:
                    exception = GetString(field);
                    break;
                case Field.Service:
                    service = GetString(field);
                    break;
                case Field.Environment:
                    environment = GetString(field);
                    break;
                case Field.TraceId:
                    traceId = GetString(field);
                    break;
                case Field.SpanId:
                    spanId = GetString(field);
                    break;
                case Field.Renderings:
                    renderings = GetRenderings(field);
                    break;
                case Field.EventType:
                    eventType = ParseEventType(field);
                    break;
                case Field.Properties:
                    foreach (var property in GetObject(field).EnumerateObject())
                    {
                        attributes[property.Name] = property.Value.Clone();
                    }

                    break;
                case Field.Resource:
                    foreach (var property in GetObject(field).EnumerateObject())
                    {
                        resource[NoNul(property.Name, field.Name)] = property.Value.ValueKind == JsonValueKind.String
                            ? NoNul(property.Value.GetString()!, field.Name)
                            : property.Value.GetRawText();
                    }

                    break;
                default:
                    attributes[attributeName(field.Name)] = field.Value.Clone();
                    break;
            }
        }

        if (message is null && template is null)
        {
            throw new InvalidEventException("An event needs a message or a message template.");
        }

        if (timestamp is null && timestampField is not null)
        {
            throw new InvalidEventException($"'{timestampField}' is required.");
        }

        foreach (var name in attributes.Keys.ToArray())
        {
            if (HasNumberToRewrite(attributes[name]))
            {
                attributes[name] = RewriteNumbers(attributes[name]);
            }
        }

        // A template sent with its rendered message may be plain text sent twice (an export, the agent's CLEF): only one
        // sent alone is surely a template.
        var explicitTemplate = template is not null && message is null;
        template ??= message!;
        message ??= NoNul(MessageTemplates.Render(template, attributes, renderings), "message");
        var at = (timestamp ?? ingestedAt).ToUniversalTime();

        return new LogEvent
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = ingestedAt.ToUniversalTime(),
            Level = LogLevels.Normalize(level),
            MessageTemplate = template,
            Message = message,
            ExplicitTemplate = explicitTemplate,
            TemplateHash = eventType ?? MessageTemplates.Hash(template),
            Exception = exception,
            Service = service,
            Environment = environment,
            TraceId = traceId,
            SpanId = spanId,
            Attributes = attributes,
            Resource = resource,
        };
    }

    /// <summary>
    /// Parses an ISO 8601 date (<c>2026-12-03</c>) or date/time in extended format: <c>T</c> (or a space) then
    /// <c>hh:mm</c>, optional seconds and fraction, and an optional <c>Z</c> or <c>±hh[:mm]</c> offset (none means UTC).
    /// Anything else fails, such as time-only values (<c>"10:30"</c>) or trailing text (<c>"2026-12-03 Thursday"</c>).
    /// </summary>
    internal static bool TryParseIsoDateTime(string value, out DateTimeOffset parsed)
    {
        parsed = default;
        return IsoDateTime().IsMatch(value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed);
    }

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}(?:[Tt ][0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]+)?)?(?:[Zz]|[+-][0-9]{2}(?::?[0-9]{2})?)?)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDateTime();

    /// <summary>
    /// The latest time an event or span can have (2149-06-06, to the last 100 ns): the last day ClickHouse can partition
    /// by (its <c>Date</c> type), well inside its nanosecond timestamps (to 2262).
    /// </summary>
    public static readonly DateTimeOffset MaxTimestamp = new DateTimeOffset(2149, 6, 7, 0, 0, 0, TimeSpan.Zero).AddTicks(-1);

    private static DateTimeOffset ParseTimestamp(JsonProperty field)
    {
        if (field.Value.ValueKind == JsonValueKind.String
            && TryParseIsoDateTime(field.Value.GetString()!, out var parsed)
            && parsed >= DateTimeOffset.UnixEpoch && parsed <= MaxTimestamp)
        {
            return parsed;
        }

        throw new InvalidEventException($"'{field.Name}' must be an ISO 8601 date/time string from 1970 up to 2149-06-06.");
    }

    // Event type: a uint, or a hex string as emitted by common CLEF formatters; other strings are hashed.
    private static uint ParseEventType(JsonProperty field) => field.Value.ValueKind switch
    {
        JsonValueKind.Number when field.Value.TryGetUInt32(out var number) => number,
        JsonValueKind.String when uint.TryParse(field.Value.GetString(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) => hex,
        JsonValueKind.String => MessageTemplates.Hash(field.Value.GetString()!),
        _ => throw new InvalidEventException($"'{field.Name}' must be a 32-bit unsigned number or a string."),
    };

    private static List<string> GetRenderings(JsonProperty field)
    {
        if (field.Value.ValueKind == JsonValueKind.Array)
        {
            var renderings = new List<string>(field.Value.GetArrayLength());
            foreach (var item in field.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    break;
                }

                renderings.Add(item.GetString()!);
            }

            if (renderings.Count == field.Value.GetArrayLength())
            {
                return renderings;
            }
        }

        throw new InvalidEventException($"'{field.Name}' must be an array of strings.");
    }

    private static string? GetString(JsonProperty field) => field.Value.ValueKind switch
    {
        JsonValueKind.String => NoNul(field.Value.GetString()!, field.Name),
        JsonValueKind.Null => null,
        _ => throw new InvalidEventException($"'{field.Name}' must be a string."),
    };

    // Stored string columns end at a NUL character, so reject rather than silently truncate.
    private static string NoNul(string value, string fieldName) => value.Contains('\0')
        ? throw new InvalidEventException($"'{fieldName}' must not contain NUL characters.")
        : value;

    private static JsonElement GetObject(JsonProperty field) => field.Value.ValueKind == JsonValueKind.Object
        ? field.Value
        : throw new InvalidEventException($"'{field.Name}' must be an object.");

    // Numbers every storage backend must read alike (queries compare numbers as doubles):
    // - beyond the double range (such as 1e400): the largest finite double of its sign. JSON has no infinity, and
    //   ClickHouse can't read one.
    // - a whole double of 2^53 or more in size, inside the 64-bit integer range, written as a double (1.2e17,
    //   9223372036854775808.0): its exact integer, which is that double's value. ClickHouse re-serializes such a
    //   double with trailing zeros (123456789012345660), a different integer than the embedded store reads.
    internal static bool HasNumberToRewrite(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => Rewritten(value) is not null,
        JsonValueKind.Object => value.EnumerateObject().Any(p => HasNumberToRewrite(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(HasNumberToRewrite),
        _ => false,
    };

    private const double TwoTo53 = 9007199254740992d;
    private const double TwoTo63 = 9223372036854775808d;
    private const double TwoTo64 = 18446744073709551616d;

    /// <summary>What to store for this number instead (a double, or a whole one as an integer), or null to keep it.</summary>
    private static double? Rewritten(JsonElement number)
    {
        if (!number.TryGetDouble(out var value) || !double.IsFinite(value))
        {
            return number.GetRawText().StartsWith('-') ? double.MinValue : double.MaxValue;
        }

        // Integer text is kept as written, in range or not.
        return IsLargeWhole(value) && number.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0 ? value : null;
    }

    // Every double of 2^53 or more in size is a whole number; one inside the 64-bit integer range is written as that
    // integer, which ClickHouse and the embedded store read alike.
    private static bool IsLargeWhole(double value) => Math.Abs(value) >= TwoTo53 && value >= -TwoTo63 && value < TwoTo64;

    /// <summary>Writes a finite double, a large whole one as its exact integer (see <see cref="HasNumberToRewrite"/>).</summary>
    internal static void WriteNumber(Utf8JsonWriter writer, double value)
    {
        if (!IsLargeWhole(value))
        {
            writer.WriteNumberValue(value);
        }
        else if (value < 0)
        {
            writer.WriteNumberValue((long)value);
        }
        else
        {
            writer.WriteNumberValue((ulong)value);
        }
    }

    internal static JsonElement RewriteNumbers(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            Write(writer, value);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();

        static void Write(Utf8JsonWriter writer, JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Number when Rewritten(value) is { } rewritten:
                    WriteNumber(writer, rewritten);
                    break;
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in value.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        Write(writer, property.Value);
                    }

                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in value.EnumerateArray())
                    {
                        Write(writer, item);
                    }

                    writer.WriteEndArray();
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }
    }

    // Escaped lone surrogates (e.g. "\ud800") parse as JSON but cannot be read or re-serialized as text.
    internal static void EnsureValidUnicode(JsonElement json)
    {
        try
        {
            Walk(json);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidEventException("Strings and property names must be valid Unicode (no lone surrogates).");
        }

        static void Walk(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    _ = value.GetString();
                    break;
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        _ = property.Name;
                        Walk(property.Value);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                    {
                        Walk(item);
                    }

                    break;
            }
        }
    }
}
