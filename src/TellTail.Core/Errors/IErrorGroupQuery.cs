using TellTail.Query;

namespace TellTail.Core.Errors;

/// <summary>
/// Error groups as storage has them: the events and spans with an error group (<c>LogEvent.ErrorGroup</c>,
/// <c>Span.ErrorGroup</c>) over a time range, summarized per group in one scan of each.
/// </summary>
public interface IErrorGroupQuery
{
    /// <summary>
    /// The groups with occurrences in the range (and matching its service and environment), most recently seen first
    /// (ties by fingerprint); at most <see cref="ErrorGroupSearch.Limit"/>, and <see cref="ErrorGroupList.Truncated"/> if
    /// more matched. A span stored twice (a client retry) counts twice.
    /// </summary>
    Task<ErrorGroupList> ListErrorGroupsAsync(ErrorGroupSearch search, CancellationToken cancellationToken = default);

    /// <summary>
    /// Occurrences of <see cref="ErrorGroupTrendQuery.Fingerprints"/> per bucket of <see cref="ErrorGroupTrendQuery.Bucket"/>
    /// from <see cref="ErrorGroupTrendQuery.From"/>; buckets without occurrences are left out.
    /// </summary>
    Task<IReadOnlyList<ErrorGroupBucket>> ErrorGroupTrendAsync(ErrorGroupTrendQuery query, CancellationToken cancellationToken = default);
}

/// <summary>Parameters for <see cref="IErrorGroupQuery.ListErrorGroupsAsync"/>.</summary>
public sealed record ErrorGroupSearch
{
    public const int DefaultLimit = 1000;
    public const int MaxLimit = 10_000;

    /// <summary>Only occurrences at or after this time.</summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>Only occurrences before this time.</summary>
    public required DateTimeOffset To { get; init; }

    /// <summary>Only occurrences from this service.</summary>
    public string? Service { get; init; }

    /// <summary>Only occurrences from this environment.</summary>
    public string? Environment { get; init; }

    /// <summary>Only these groups (any when null).</summary>
    public IReadOnlyList<string>? Fingerprints { get; init; }

    /// <summary>Only the events this matches (a caller's access scope); every event when null.</summary>
    public Predicate? EventScope { get; init; }

    /// <summary>Only the spans this matches (a caller's access scope); every span when null.</summary>
    public Predicate? SpanScope { get; init; }

    /// <summary>Most groups to return, clamped to [1, <see cref="MaxLimit"/>].</summary>
    public int Limit
    {
        get;
        init => field = Math.Clamp(value, 1, MaxLimit);
    } = DefaultLimit;
}

/// <summary>Groups found by <see cref="IErrorGroupQuery.ListErrorGroupsAsync"/>.</summary>
/// <param name="Truncated">More groups matched than the limit; these are the most recently seen.</param>
public sealed record ErrorGroupList(IReadOnlyList<ErrorGroupStats> Groups, bool Truncated);

/// <summary>One group's occurrences in the range.</summary>
/// <param name="Count">Events and spans.</param>
/// <param name="Events">Of them, events.</param>
/// <param name="Services">The distinct services of the occurrences, in ordinal order (missing services left out).</param>
/// <param name="SampleEventId">The most recent event, if any.</param>
/// <param name="SampleTraceId">The trace of the most recent occurrence with a trace id, if any.</param>
/// <param name="SampleSpanId">That occurrence's span id.</param>
public sealed record ErrorGroupStats(
    string Fingerprint,
    long Count,
    long Events,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    IReadOnlyList<string> Services,
    Guid? SampleEventId,
    string? SampleTraceId,
    string? SampleSpanId);

/// <summary>Parameters for <see cref="IErrorGroupQuery.ErrorGroupTrendAsync"/>.</summary>
public sealed record ErrorGroupTrendQuery
{
    /// <summary>Most groups one query takes.</summary>
    public const int MaxFingerprints = 1000;

    /// <summary>Most buckets one query takes.</summary>
    public const int MaxBuckets = 1000;

    public required IReadOnlyList<string> Fingerprints { get; init; }

    /// <summary>The first bucket's start.</summary>
    public required DateTimeOffset From { get; init; }

    /// <summary>Only occurrences before this time.</summary>
    public required DateTimeOffset To { get; init; }

    /// <summary>Bucket width, at least a second.</summary>
    public required TimeSpan Bucket { get; init; }

    public string? Service { get; init; }

    public string? Environment { get; init; }

    /// <summary>Only the events this matches (a caller's access scope); every event when null.</summary>
    public Predicate? EventScope { get; init; }

    /// <summary>Only the spans this matches (a caller's access scope); every span when null.</summary>
    public Predicate? SpanScope { get; init; }

    /// <summary>The buckets the range holds (the last one may be partial).</summary>
    public int Buckets => (int)Math.Ceiling((To - From) / Bucket);
}

/// <summary>Occurrences of one group in one bucket (<paramref name="Index"/> buckets after the query's start).</summary>
public sealed record ErrorGroupBucket(string Fingerprint, int Index, long Count);
