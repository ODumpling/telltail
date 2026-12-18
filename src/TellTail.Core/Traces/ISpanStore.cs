using TellTail.Query;

namespace TellTail.Core.Traces;

/// <summary>Write side of a span storage backend.</summary>
public interface ISpanStore
{
    /// <summary>Durably appends a batch of spans; returns once they are committed.</summary>
    Task AppendAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default);
}

/// <summary>Read side of a span storage backend.</summary>
public interface ITraceQuery
{
    /// <summary>Most spans <see cref="GetTraceAsync(string, int, CancellationToken)"/> returns for one trace.</summary>
    public const int MaxSpans = 10_000;

    /// <summary>
    /// The spans of one trace (lowercase hex id), ordered by start time, each span id once; at most
    /// <paramref name="limit"/> (the earliest). Empty when the trace is unknown.
    /// </summary>
    Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = MaxSpans, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="GetTraceAsync(string, int, CancellationToken)"/>, only the spans matching <paramref name="filter"/> (a filter
    /// parsed for <see cref="TqlTarget.Spans"/>: a caller's access policy); every span when null.
    /// </summary>
    Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit, Predicate? filter, CancellationToken cancellationToken);

    /// <summary>
    /// Traces with at least one span that starts in the range and matches the filter, summarized over all their spans
    /// (those within <see cref="TraceSearch.Scope"/>), in <see cref="TraceSearch.Sort"/> order; at most <see cref="TraceSearch.Limit"/>.
    /// </summary>
    Task<IReadOnlyList<TraceSummary>> ListTracesAsync(TraceSearch search, CancellationToken cancellationToken = default);

    /// <summary>
    /// The services with spans starting in the range and the calls between them (see <see cref="ServiceMapQuery"/>): at
    /// most <see cref="ServiceMapQuery.Limit"/> nodes with calls and as many edges, the busiest first, plus a node for
    /// every other end of those edges; truncated when there are more (<see cref="ServiceMap.Create"/>).
    /// </summary>
    Task<ServiceMap> GetServiceMapAsync(ServiceMapQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Trace list order.</summary>
public enum TraceSort
{
    /// <summary>Newest first (by the trace's earliest span start).</summary>
    Start,

    /// <summary>Longest first.</summary>
    Duration,
}

/// <summary>Parameters for <see cref="ITraceQuery.ListTracesAsync"/>.</summary>
public sealed record TraceSearch
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 1000;

    /// <summary>Most traces to return (the API takes 1 to <see cref="MaxLimit"/>).</summary>
    public int Limit { get; init; } = DefaultLimit;

    /// <summary>Only traces with a matching span starting at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only traces with a matching span starting before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>A TQL filter parsed for <see cref="TqlTarget.Spans"/>; a trace matches if any of its spans does.</summary>
    public Predicate? Filter { get; init; }

    /// <summary>
    /// A TQL filter parsed for <see cref="TqlTarget.Spans"/> (a caller's access policy) that every span the list reads must
    /// match, for finding traces and for summarizing them alike: a span outside it is never matched or counted, and never
    /// the root. Null for every span.
    /// </summary>
    public Predicate? Scope { get; init; }

    /// <summary>The time <c>now()</c> in the filter stands for; the current time when null.</summary>
    public DateTimeOffset? Now { get; init; }

    public TraceSort Sort { get; init; } = TraceSort.Start;
}

/// <summary>
/// One trace in the list. The root is the span without a parent (the earliest span when none is stored yet).
/// <paramref name="DurationNs"/> runs from the earliest span start to the latest span end.
/// </summary>
public sealed record TraceSummary(
    string TraceId,
    DateTimeOffset Start,
    long DurationNs,
    string RootName,
    string? RootService,
    int SpanCount,
    int ErrorCount,
    bool HasRoot);
