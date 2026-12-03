using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using TellTail.Core.Events;

namespace TellTail.Ingest.Otlp;

/// <summary>Result of normalizing an OTLP logs request: the valid events, how many records were rejected and why (first error).</summary>
public sealed record OtlpLogBatch(IReadOnlyList<LogEvent> Events, int Rejected, string? Error);

/// <summary>Maps OTLP log records to <see cref="LogEvent"/>s.</summary>
/// <remarks>
/// Severity number (else text) → level; body → message (a string body is also the template, rendered with the attributes;
/// the .NET <c>{OriginalFormat}</c> attribute, when present, is the template); attributes → attributes; resource
/// attributes → resource, with <c>service.name</c> → service and <c>deployment.environment(.name)</c> → environment;
/// trace/span ids → lowercase hex; <c>exception.stacktrace</c> → exception. Scope name/version and the event name are kept
/// as <c>otel.scope.name</c>, <c>otel.scope.version</c> and <c>event.name</c> attributes. Time falls back to observed time,
/// then to ingest time. Records that can't be stored (NUL characters in stored text) are rejected and counted.
/// </remarks>
public static class OtlpLogNormalizer
{
    public const string OriginalFormatAttribute = "{OriginalFormat}";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static OtlpLogBatch Normalize(ExportLogsServiceRequest request, DateTimeOffset ingestedAt)
    {
        var events = new List<LogEvent>();
        var rejected = 0;
        string? error = null;

        foreach (var resourceLogs in request.ResourceLogs)
        {
            Dictionary<string, string> resource = [];
            string? service = null, environment = null, resourceError = null;
            try
            {
                resource = ToResource(resourceLogs.Resource);
                service = resource.GetValueOrDefault("service.name");
                environment = resource.GetValueOrDefault("deployment.environment.name") ?? resource.GetValueOrDefault("deployment.environment");
            }
            catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
            {
                resourceError = ex.Message;
            }

            foreach (var scopeLogs in resourceLogs.ScopeLogs)
            {
                foreach (var record in scopeLogs.LogRecords)
                {
                    try
                    {
                        if (resourceError is not null)
                        {
                            throw new InvalidEventException(resourceError);
                        }

                        events.Add(Normalize(record, scopeLogs.Scope, resource, service, environment, ingestedAt));
                    }
                    catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
                    {
                        rejected++;
                        error ??= ex.Message;
                    }
                }
            }
        }

        return new OtlpLogBatch(events, rejected, error);
    }

    private static Dictionary<string, string> ToResource(OpenTelemetry.Proto.Resource.V1.Resource? resource)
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

    private static LogEvent Normalize(
        LogRecord record,
        InstrumentationScope? scope,
        IReadOnlyDictionary<string, string> resource,
        string? service,
        string? environment,
        DateTimeOffset ingestedAt)
    {
        var attributes = ToDictionary(record.Attributes);
        AddIfAbsent(attributes, "otel.scope.name", scope?.Name);
        AddIfAbsent(attributes, "otel.scope.version", scope?.Version);
        AddIfAbsent(attributes, "event.name", record.EventName);

        string? template = null;
        if (attributes.Remove(OriginalFormatAttribute, out var originalFormat) && originalFormat.ValueKind == JsonValueKind.String)
        {
            template = originalFormat.GetString();
        }

        var body = record.Body;
        var bodyText = body is null || body.ValueCase == AnyValue.ValueOneofCase.None ? null
            : body.ValueCase == AnyValue.ValueOneofCase.StringValue ? body.StringValue
            : ToJsonText(body);
        template ??= bodyText ?? (record.EventName.Length > 0 ? record.EventName : "");
        var message = bodyText is not null && (bodyText != template || body!.ValueCase != AnyValue.ValueOneofCase.StringValue)
            ? bodyText
            : MessageTemplates.Render(template, attributes);

        string? exception = null;
        if (attributes.Remove("exception.stacktrace", out var stackTrace) && stackTrace.ValueKind == JsonValueKind.String)
        {
            exception = stackTrace.GetString();
        }
        else if (attributes.TryGetValue("exception.type", out var type) | attributes.TryGetValue("exception.message", out var text))
        {
            exception = string.Join(": ", new[] { type, text }.Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()));
            exception = exception.Length > 0 ? exception : null;
        }

        var nanos = record.TimeUnixNano != 0 ? record.TimeUnixNano : record.ObservedTimeUnixNano;
        var at = nanos != 0 ? DateTimeOffset.UnixEpoch.AddTicks((long)(nanos / 100)) : ingestedAt.ToUniversalTime();

        return new LogEvent
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = ingestedAt.ToUniversalTime(),
            Level = NoNul(Level(record), "severity_text"),
            MessageTemplate = NoNul(template, "body"),
            Message = NoNul(message, "body"),
            TemplateHash = MessageTemplates.Hash(template),
            Exception = exception is null ? null : NoNul(exception, "exception"),
            Service = service,
            Environment = environment,
            TraceId = Hex(record.TraceId),
            SpanId = Hex(record.SpanId),
            Attributes = attributes,
            Resource = resource,
        };
    }

    /// <summary>Severity number ranges (TRACE..FATAL, 4 each) to levels; unspecified or out of range falls back to the text.</summary>
    public static string Level(LogRecord record) => (int)record.SeverityNumber switch
    {
        >= 1 and <= 4 => LogLevels.Verbose,
        >= 5 and <= 8 => LogLevels.Debug,
        >= 9 and <= 12 => LogLevels.Information,
        >= 13 and <= 16 => LogLevels.Warning,
        >= 17 and <= 20 => LogLevels.Error,
        >= 21 and <= 24 => LogLevels.Fatal,
        _ => LogLevels.Normalize(record.SeverityText),
    };

    private static void AddIfAbsent(Dictionary<string, JsonElement> attributes, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value) && !attributes.ContainsKey(name))
        {
            attributes[name] = JsonSerializer.SerializeToElement(value);
        }
    }

    // Empty or all-zero ids mean "not set".
    private static string? Hex(ByteString id) =>
        id.Span.IndexOfAnyExcept((byte)0) < 0 ? null : Convert.ToHexStringLower(id.Span);

    private static string NoNul(string value, string field) => value.Contains('\0')
        ? throw new InvalidEventException($"'{field}' must not contain NUL characters.")
        : value;

    private static Dictionary<string, JsonElement> ToDictionary(IEnumerable<KeyValue> attributes)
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

    private static string ToJsonText(AnyValue? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            Write(writer, value);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void Write(Utf8JsonWriter writer, AnyValue? value)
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
                writer.WriteNumberValue(value.DoubleValue);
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
