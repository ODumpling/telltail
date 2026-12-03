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
    /// <summary>Most spans <see cref="GetTraceAsync"/> returns for one trace.</summary>
    public const int MaxSpans = 10_000;

    /// <summary>
    /// The spans of one trace (lowercase hex id), ordered by start time, each span id once; at most
    /// <paramref name="limit"/> (the earliest). Empty when the trace is unknown.
    /// </summary>
    Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = MaxSpans, CancellationToken cancellationToken = default);
}
