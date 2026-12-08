using System.Text.Json;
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
/// the .NET <c>{OriginalFormat}</c> attribute, else a string <c>message_template.text</c> attribute (sent by the Serilog OTLP sink,
/// which also drops its <c>message_template.hash.md5</c> and <c>message_template.renderings</c>), when present, is the template); attributes → attributes; resource
/// attributes → resource, with <c>service.name</c> → service and <c>deployment.environment(.name)</c> → environment;
/// trace/span ids → lowercase hex; <c>exception.stacktrace</c> → exception. Scope name/version and the event name are kept
/// as <c>otel.scope.name</c>, <c>otel.scope.version</c> and <c>event.name</c> attributes. Time falls back to observed time,
/// then to ingest time. Records that can't be stored (NUL characters in stored text, ids of the wrong length) are rejected
/// and counted.
/// </remarks>
public static class OtlpLogNormalizer
{
    public const string OriginalFormatAttribute = "{OriginalFormat}";
    public const string MessageTemplateTextAttribute = "message_template.text";

    /// <param name="request">The request.</param>
    /// <param name="ingestedAt">When it was received.</param>
    /// <param name="maxRows">Most events the request may build (the ingest queue's capacity): past it the whole request is refused.</param>
    /// <exception cref="TooManyRowsException">The request builds more than <paramref name="maxRows"/> events.</exception>
    public static OtlpLogBatch Normalize(ExportLogsServiceRequest request, DateTimeOffset ingestedAt, int maxRows = int.MaxValue)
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
                resource = OtlpValues.ToResource(resourceLogs.Resource);
                service = resource.GetValueOrDefault("service.name");
                environment = OtlpValues.Environment(resource);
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

                        var normalized = Normalize(record, scopeLogs.Scope, resource, service, environment, ingestedAt);
                        TooManyRowsException.ThrowIfFull(events.Count, maxRows, "events");
                        events.Add(normalized);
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

    private static LogEvent Normalize(
        LogRecord record,
        InstrumentationScope? scope,
        IReadOnlyDictionary<string, string> resource,
        string? service,
        string? environment,
        DateTimeOffset ingestedAt)
    {
        var attributes = OtlpValues.ToDictionary(record.Attributes);
        OtlpValues.AddIfAbsent(attributes, "otel.scope.name", scope?.Name);
        OtlpValues.AddIfAbsent(attributes, "otel.scope.version", scope?.Version);
        OtlpValues.AddIfAbsent(attributes, "event.name", record.EventName);

        string? template = null;
        if (attributes.Remove(OriginalFormatAttribute, out var originalFormat) && originalFormat.ValueKind == JsonValueKind.String)
        {
            template = originalFormat.GetString();
        }
        else if (attributes.TryGetValue(MessageTemplateTextAttribute, out var templateText) && templateText.ValueKind == JsonValueKind.String)
        {
            // Template metadata goes with it: TellTail hashes the template itself, and renderings would outlive redaction.
            template = templateText.GetString();
            attributes.Remove(MessageTemplateTextAttribute);
            attributes.Remove("message_template.hash.md5");
            attributes.Remove("message_template.renderings");
        }

        var body = record.Body;
        var bodyText = body is null || body.ValueCase == AnyValue.ValueOneofCase.None ? null
            : body.ValueCase == AnyValue.ValueOneofCase.StringValue ? body.StringValue
            : OtlpValues.ToJsonText(body);
        var explicitTemplate = template is not null;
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
        var at = nanos == 0 ? ingestedAt.ToUniversalTime()
            : OtlpValues.RecordTime(nanos, record.TimeUnixNano != 0 ? "time_unix_nano" : "observed_time_unix_nano");

        return new LogEvent
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = ingestedAt.ToUniversalTime(),
            Level = OtlpValues.NoNul(Level(record), "severity_text"),
            MessageTemplate = OtlpValues.NoNul(template, "body"),
            Message = OtlpValues.NoNul(message, "body"),
            ExplicitTemplate = explicitTemplate,
            TemplateHash = MessageTemplates.Hash(template),
            Exception = exception is null ? null : OtlpValues.NoNul(exception, "exception"),
            Service = service,
            Environment = environment,
            TraceId = OtlpValues.Id(record.TraceId, OtlpValues.TraceIdBytes, "trace_id"),
            SpanId = OtlpValues.Id(record.SpanId, OtlpValues.SpanIdBytes, "span_id"),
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
}
