using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using TellTail.Core.Traces;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;
using OtlpStatusCode = OpenTelemetry.Proto.Trace.V1.Status.Types.StatusCode;
using SpanKind = OpenTelemetry.Proto.Trace.V1.Span.Types.SpanKind;

namespace TellTail.Ingest.Otlp;

/// <summary>Result of normalizing an OTLP traces request: the valid spans, how many were rejected and why (first error).</summary>
public sealed record OtlpSpanBatch(IReadOnlyList<Span> Spans, int Rejected, string? Error);

/// <summary>Maps OTLP spans to <see cref="Span"/>s. Shared by every OTLP transport.</summary>
/// <remarks>
/// Ids → lowercase hex (a trace id must be 16 bytes and a span id 8, not all zero; an all-zero or empty parent means root);
/// start/end → start + duration (0 when end precedes start; a missing start falls back to ingest time); kind and status
/// code → canonical names; attributes, events and links keep their attributes as JSON; resource attributes → resource,
/// with <c>service.name</c> → service and <c>deployment.environment(.name)</c> → environment. Scope name/version are kept
/// as <c>otel.scope.name</c>/<c>otel.scope.version</c> attributes. Spans that can't be stored are rejected and counted;
/// a span repeated within the request (same trace and span id) keeps its first copy only.
/// </remarks>
public static class OtlpSpanNormalizer
{
    /// <param name="request">The request.</param>
    /// <param name="ingestedAt">When it was received.</param>
    /// <param name="maxRows">Most spans the request may build (the ingest queue's capacity): past it the whole request is refused.</param>
    /// <exception cref="TooManyRowsException">The request builds more than <paramref name="maxRows"/> spans (repeats not counted).</exception>
    public static OtlpSpanBatch Normalize(ExportTraceServiceRequest request, DateTimeOffset ingestedAt, int maxRows = int.MaxValue)
    {
        var spans = new List<Span>();
        var seen = new HashSet<(string TraceId, string SpanId)>();
        var rejected = 0;
        string? error = null;

        foreach (var resourceSpans in request.ResourceSpans)
        {
            Dictionary<string, string> resource = [];
            string? service = null, environment = null, resourceError = null;
            try
            {
                resource = OtlpValues.ToResource(resourceSpans.Resource);
                service = resource.GetValueOrDefault("service.name");
                environment = OtlpValues.Environment(resource);
            }
            catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
            {
                resourceError = ex.Message;
            }

            foreach (var scopeSpans in resourceSpans.ScopeSpans)
            {
                foreach (var span in scopeSpans.Spans)
                {
                    try
                    {
                        if (resourceError is not null)
                        {
                            throw new InvalidEventException(resourceError);
                        }

                        var normalized = Normalize(span, scopeSpans.Scope, resource, service, environment, ingestedAt);
                        var key = (normalized.TraceId, normalized.SpanId);
                        if (spans.Count >= maxRows && !seen.Contains(key))
                        {
                            throw new TooManyRowsException("spans", maxRows); // one past the cap; a repeat isn't a row
                        }

                        if (seen.Add(key))
                        {
                            spans.Add(normalized); // a span sent twice in one request is stored once, as first sent
                        }
                    }
                    catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
                    {
                        rejected++;
                        error ??= ex.Message;
                    }
                }
            }
        }

        return new OtlpSpanBatch(spans, rejected, error);
    }

    private static Span Normalize(
        OtlpSpan span,
        InstrumentationScope? scope,
        IReadOnlyDictionary<string, string> resource,
        string? service,
        string? environment,
        DateTimeOffset ingestedAt)
    {
        var attributes = OtlpValues.ToDictionary(span.Attributes);
        OtlpValues.AddIfAbsent(attributes, "otel.scope.name", scope?.Name);
        OtlpValues.AddIfAbsent(attributes, "otel.scope.version", scope?.Version);

        var start = span.StartTimeUnixNano != 0 ? OtlpValues.RecordTime(span.StartTimeUnixNano, "start_time_unix_nano") : ingestedAt.ToUniversalTime();
        var duration = span.StartTimeUnixNano != 0 && span.EndTimeUnixNano > span.StartTimeUnixNano
            ? (long)Math.Min(span.EndTimeUnixNano - span.StartTimeUnixNano, long.MaxValue)
            : 0;

        return new Span
        {
            TraceId = OtlpValues.Id(span.TraceId, OtlpValues.TraceIdBytes, "trace_id") ?? throw new InvalidEventException("'trace_id' is required."),
            SpanId = OtlpValues.Id(span.SpanId, OtlpValues.SpanIdBytes, "span_id") ?? throw new InvalidEventException("'span_id' is required."),
            ParentSpanId = OtlpValues.Id(span.ParentSpanId, OtlpValues.SpanIdBytes, "parent_span_id"),
            Name = OtlpValues.NoNul(span.Name, "name"),
            Kind = Kind(span.Kind),
            Start = start,
            DurationNs = duration,
            Status = Status(span.Status?.Code),
            StatusMessage = span.Status is { Message.Length: > 0 } status ? OtlpValues.NoNul(status.Message, "status.message") : null,
            IngestedAt = ingestedAt.ToUniversalTime(),
            Service = service,
            Environment = environment,
            Attributes = attributes,
            Events = [.. span.Events.Select(e => new SpanEvent(
                e.Name,
                e.TimeUnixNano != 0 ? OtlpValues.FromUnixNanos(e.TimeUnixNano) : start,
                OtlpValues.ToDictionary(e.Attributes)))],
            Links = [.. span.Links.Select(l => new SpanLink(
                OtlpValues.Id(l.TraceId, OtlpValues.TraceIdBytes, "links.trace_id") ?? "",
                OtlpValues.Id(l.SpanId, OtlpValues.SpanIdBytes, "links.span_id") ?? "",
                OtlpValues.ToDictionary(l.Attributes)))],
            Resource = resource,
        };
    }

    public static string Kind(SpanKind kind) => kind switch
    {
        SpanKind.Internal => SpanKinds.Internal,
        SpanKind.Server => SpanKinds.Server,
        SpanKind.Client => SpanKinds.Client,
        SpanKind.Producer => SpanKinds.Producer,
        SpanKind.Consumer => SpanKinds.Consumer,
        _ => SpanKinds.Unspecified,
    };

    private static string Status(OtlpStatusCode? code) => code switch
    {
        OtlpStatusCode.Ok => SpanStatuses.Ok,
        OtlpStatusCode.Error => SpanStatuses.Error,
        _ => SpanStatuses.Unset,
    };
}
