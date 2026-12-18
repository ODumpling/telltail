using TellTail.Query;

namespace TellTail.Core.Storage;

/// <summary>
/// Time-based retention: how long each signal is kept, measured from the event's own timestamp.
/// <c>null</c> keeps that signal forever. Backend-neutral: the embedded store deletes whole expired
/// segments, a column store would map it to a TTL.
/// </summary>
/// <remarks>
/// <see cref="EventRules"/> refine <see cref="Events"/>: an event matching a rule's filter is kept for that rule's age
/// (the first matching rule wins, so a rule can keep errors longer or debug events shorter); events matching none use
/// <see cref="Events"/>. Applied by the embedded store only, by rewriting segments.
/// </remarks>
public sealed record RetentionPolicy(TimeSpan? Events, TimeSpan? Spans)
{
    public static readonly RetentionPolicy KeepForever = new(null, null);

    /// <summary>How long metric data points are kept; <c>null</c> keeps them forever.</summary>
    public TimeSpan? Metrics { get; init; }

    /// <summary>How long profile samples are kept (by the profile's start); <c>null</c> keeps them forever.</summary>
    public TimeSpan? Profiles { get; init; }

    /// <summary>Per-filter event ages, in priority order.</summary>
    public IReadOnlyList<RetentionRule> EventRules { get; init; } = [];

    /// <summary>The longest any event is kept, or <c>null</c> when some events are kept forever.</summary>
    public TimeSpan? LongestEventAge =>
        Events is { } age ? EventRules.Select(r => r.Age).Append(age).Max() : null;
}

/// <summary>Events matching <paramref name="Filter"/> (a TQL filter) are kept for <paramref name="Age"/>.</summary>
public sealed record RetentionRule(Predicate Filter, TimeSpan Age);

/// <summary>What one retention pass removed (event, span, metric and profile segments together).</summary>
/// <param name="EventsCutoff">Events older than this were eligible; <c>null</c> when events are kept forever.</param>
/// <param name="RowsDeleted">Events, spans, metric data points and profile samples; <see cref="SpansDeleted"/>, <see cref="MetricPointsDeleted"/> and <see cref="ProfileSamplesDeleted"/> say how many were spans, points and samples.</param>
/// <param name="SpansCutoff">Spans older than this were eligible; <c>null</c> when spans are kept forever.</param>
/// <param name="SegmentsRewritten">Segments rewritten without their expired rows (per-filter rules).</param>
public sealed record RetentionResult(
    DateTimeOffset? EventsCutoff, int SegmentsDeleted, long RowsDeleted, long BytesDeleted, DateTimeOffset? SpansCutoff = null,
    int SegmentsRewritten = 0)
{
    public static readonly RetentionResult Nothing = new(null, 0, 0, 0);

    /// <summary>Nothing deleted: retention is paused (an embedded store while a ClickHouse cutover runs).</summary>
    public static readonly RetentionResult PausedResult = new(null, 0, 0, 0) { Paused = true };

    /// <summary>Spans among <see cref="RowsDeleted"/>.</summary>
    public long SpansDeleted { get; init; }

    /// <summary>Metric data points among <see cref="RowsDeleted"/>.</summary>
    public long MetricPointsDeleted { get; init; }

    /// <summary>Metric data points older than this were eligible; <c>null</c> when they are kept forever.</summary>
    public DateTimeOffset? MetricsCutoff { get; init; }

    /// <summary>Profile samples among <see cref="RowsDeleted"/>.</summary>
    public long ProfileSamplesDeleted { get; init; }

    /// <summary>Profiles started before this were eligible; <c>null</c> when they are kept forever.</summary>
    public DateTimeOffset? ProfilesCutoff { get; init; }

    /// <summary>
    /// The pass was skipped (<see cref="PausedResult"/>), or stopped part-way: a pause came while per-filter rules worked
    /// through archived segments. What it removed before then is counted; the next pass picks up the rest.
    /// </summary>
    public bool Paused { get; init; }

    /// <summary>Events among <see cref="RowsDeleted"/>.</summary>
    public long EventsDeleted => RowsDeleted - SpansDeleted - MetricPointsDeleted - ProfileSamplesDeleted;
}

/// <summary>
/// A retention pass that failed part-way (<see cref="Exception.InnerException"/>: its first failure, whose message it
/// has) after the events' policy was in force: nothing deletes events by an earlier policy any more (such as a
/// ClickHouse TTL), though another table's step failed.
/// </summary>
public sealed class RetentionIncompleteException(Exception failure) : Exception(failure.Message, failure);
