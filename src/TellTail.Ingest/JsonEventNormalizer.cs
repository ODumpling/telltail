using System.Globalization;
using System.Text.Json;
using TellTail.Core.Events;

namespace TellTail.Ingest;

/// <summary>
/// Normalizes generic JSON events (<c>POST /api/ingest/json</c>) into <see cref="LogEvent"/>s.
/// </summary>
/// <remarks>
/// Recognized fields (case-insensitive): <c>timestamp</c>, <c>level</c>, <c>message</c>, <c>messageTemplate</c>,
/// <c>exception</c>, <c>service</c>, <c>environment</c>, <c>traceId</c>, <c>spanId</c>, <c>properties</c> (object)
/// and <c>resource</c> (object of strings). Any other top-level field becomes an attribute.
/// </remarks>
public static class JsonEventNormalizer
{
    public static LogEvent Normalize(JsonElement json, DateTimeOffset ingestedAt)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidEventException($"Expected a JSON object but got {json.ValueKind}.");
        }

        DateTimeOffset? timestamp = null;
        string? level = null, message = null, template = null, exception = null;
        string? service = null, environment = null, traceId = null, spanId = null;
        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var resource = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var field in json.EnumerateObject())
        {
            switch (field.Name.ToLowerInvariant())
            {
                case "timestamp":
                    timestamp = ParseTimestamp(field.Value);
                    break;
                case "level":
                    level = GetString(field);
                    break;
                case "message":
                    message = GetString(field);
                    break;
                case "messagetemplate":
                    template = GetString(field);
                    break;
                case "exception":
                    exception = GetString(field);
                    break;
                case "service":
                    service = GetString(field);
                    break;
                case "environment":
                    environment = GetString(field);
                    break;
                case "traceid":
                    traceId = GetString(field);
                    break;
                case "spanid":
                    spanId = GetString(field);
                    break;
                case "properties":
                    foreach (var property in GetObject(field).EnumerateObject())
                    {
                        attributes[property.Name] = property.Value.Clone();
                    }

                    break;
                case "resource":
                    foreach (var property in GetObject(field).EnumerateObject())
                    {
                        resource[NoNul(property.Name, field.Name)] = property.Value.ValueKind == JsonValueKind.String
                            ? NoNul(property.Value.GetString()!, field.Name)
                            : property.Value.GetRawText();
                    }

                    break;
                default:
                    attributes[field.Name] = field.Value.Clone();
                    break;
            }
        }

        if (message is null && template is null)
        {
            throw new InvalidEventException("An event needs a 'message' or 'messageTemplate'.");
        }

        template ??= message!;
        message ??= NoNul(MessageTemplates.Render(template, attributes), "message");
        var at = (timestamp ?? ingestedAt).ToUniversalTime();

        return new LogEvent
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = ingestedAt.ToUniversalTime(),
            Level = LogLevels.Normalize(level),
            MessageTemplate = template,
            Message = message,
            TemplateHash = MessageTemplates.Hash(template),
            Exception = exception,
            Service = service,
            Environment = environment,
            TraceId = traceId,
            SpanId = spanId,
            Attributes = attributes,
            Resource = resource,
        };
    }

    private static DateTimeOffset ParseTimestamp(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            && parsed >= DateTimeOffset.UnixEpoch)
        {
            return parsed;
        }

        throw new InvalidEventException("'timestamp' must be an ISO 8601 date/time string from 1970 onwards.");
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
}
