using System.Globalization;
using System.Text.Json;
using TellTail.Core.Events;

namespace TellTail.Ingest;

/// <summary>Normalizes incoming JSON events (generic JSON or CLEF) into <see cref="LogEvent"/>s.</summary>
public static class EventNormalizer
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
    /// Parses an ISO 8601 date or date/time (no offset means UTC). Values without a date part, such as <c>"10:30"</c>, fail.
    /// </summary>
    internal static bool TryParseIsoDateTime(string value, out DateTimeOffset parsed)
    {
        parsed = default;
        return value.Length >= 10
            && char.IsAsciiDigit(value[0]) && char.IsAsciiDigit(value[1]) && char.IsAsciiDigit(value[2]) && char.IsAsciiDigit(value[3])
            && value[4] == '-' && char.IsAsciiDigit(value[5]) && char.IsAsciiDigit(value[6])
            && value[7] == '-' && char.IsAsciiDigit(value[8]) && char.IsAsciiDigit(value[9])
            && (value.Length == 10 || value[10] is 'T' or 't' or ' ')
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed);
    }

    private static DateTimeOffset ParseTimestamp(JsonProperty field)
    {
        if (field.Value.ValueKind == JsonValueKind.String
            && TryParseIsoDateTime(field.Value.GetString()!, out var parsed)
            && parsed >= DateTimeOffset.UnixEpoch)
        {
            return parsed;
        }

        throw new InvalidEventException($"'{field.Name}' must be an ISO 8601 date/time string from 1970 onwards.");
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

    // Escaped lone surrogates (e.g. "\ud800") parse as JSON but cannot be read or re-serialized as text.
    private static void EnsureValidUnicode(JsonElement json)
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
