using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.Core.Metrics;

/// <summary>Write side of a metric storage backend.</summary>
public interface IMetricStore
{
    /// <summary>Durably appends a batch of data points; returns once they are committed.</summary>
    Task AppendAsync(IReadOnlyList<MetricPoint> points, CancellationToken cancellationToken = default);
}

/// <summary>Read side of a metric storage backend. Queries stop when cancelled.</summary>
public interface IMetricQuery
{
    /// <summary>The metrics with a data point in the range, by name then type; at most <see cref="MetricListQuery.Limit"/>.</summary>
    Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// The attribute and resource attribute names of a sample of one metric's newest data points in the range (at most
    /// <see cref="MetricAttributes.SampleSize"/>), sorted.
    /// </summary>
    Task<MetricAttributes> ListMetricAttributesAsync(MetricAttributeQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a metric query over the data points of <see cref="MetricAggregation.Type"/> in a time range: the group
    /// columns and the aggregate, one row per group, ordered by time bucket then the other keys.
    /// </summary>
    /// <exception cref="ArgumentException">The query's function doesn't apply to the type.</exception>
    Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Refuses <paramref name="query"/> as <see cref="QueryMetricAsync"/> would, before anything about its metric is
    /// looked up (<see cref="MetricQueries.RunAsync"/>): nothing to refuse but for a caller an access policy restricts.
    /// </summary>
    Task CheckAsync(MetricQuery query, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>
    /// Refuses <paramref name="query"/>, which found no data point in the range, when that is because of what the caller
    /// may read rather than because there are none (<see cref="MetricQueries.RunAsync"/>): nothing to refuse but for a
    /// caller an access policy restricts. <paramref name="listFirst"/>: whether the caller's own list of the metric in the
    /// range is yet to be read (a query that found no rows, not that its metric has no point the caller may read): if it
    /// has one, nothing is refused.
    /// </summary>
    Task ExplainNoneAsync(
        MetricQuery query, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken = default, bool listFirst = false) =>
        Task.CompletedTask;
}

/// <summary>One metric: its name and type, and what its newest points say about it.</summary>
/// <param name="Temporality">The newest point's, should the metric's points disagree.</param>
/// <param name="Monotonic">The newest point's.</param>
/// <param name="Points">Data points in the range.</param>
public sealed record MetricInfo(
    string Name, MetricType Type, string? Unit, string? Description, string Temporality, bool Monotonic, long Points, DateTimeOffset LastSeen);

/// <summary>Parameters for <see cref="IMetricQuery.ListMetricsAsync"/>.</summary>
public sealed record MetricListQuery
{
    public const int DefaultLimit = 1000;
    public const int MaxLimit = 10_000;

    /// <summary>Most metrics to return, clamped to [1, <see cref="MaxLimit"/> + 1] (one past the API's cap, to tell whether more matched).</summary>
    public int Limit
    {
        get;
        init => field = Math.Clamp(value, 1, MaxLimit + 1);
    } = DefaultLimit;

    /// <summary>Only data points at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only data points before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Only the metric of this exact name.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// Only data points this matches (a filter on <see cref="TqlTarget.Metrics"/>: a caller's access scope,
    /// <c>AccessScope.RestrictMetrics</c>), so what is listed of a metric is of those points only.
    /// </summary>
    public Predicate? Scope { get; init; }
}

/// <summary>Parameters for <see cref="IMetricQuery.ListMetricAttributesAsync"/>.</summary>
/// <param name="Name">The metric's exact name.</param>
/// <param name="Scope">Only data points this matches (as <see cref="MetricListQuery.Scope"/>).</param>
public sealed record MetricAttributeQuery(string Name, DateTimeOffset? From = null, DateTimeOffset? To = null, Predicate? Scope = null);

/// <summary>Names a metric's data points carry: point attributes and resource attributes.</summary>
public sealed record MetricAttributes(IReadOnlyList<string> Attributes, IReadOnlyList<string> Resource)
{
    /// <summary>How many of the newest data points are sampled.</summary>
    public const int SampleSize = 1000;

    public static MetricAttributes From(IEnumerable<IEnumerable<string>> attributes, IEnumerable<IEnumerable<string>> resource) =>
        new([.. attributes.SelectMany(k => k).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            [.. resource.SelectMany(k => k).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
}

/// <summary>Parameters for <see cref="IMetricQuery.QueryMetricAsync"/>.</summary>
public sealed record MetricAggregation
{
    public const int DefaultLimit = EventAggregation.DefaultLimit;
    public const int MaxLimit = EventAggregation.MaxLimit;

    public required MetricQuery Query { get; init; }

    /// <summary>The metric's type: only its points of this type are read (see <see cref="MetricQuery.Supports"/>).</summary>
    public required MetricType Type { get; init; }

    /// <summary>Most rows to return, clamped to [1, <see cref="MaxLimit"/>]; more set <see cref="AggregateResult.Truncated"/>.</summary>
    public int Limit
    {
        get;
        init => field = Math.Clamp(value, 1, MaxLimit);
    } = DefaultLimit;

    /// <summary>Only data points at or after this time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Only data points before this time.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>The time <c>now()</c> in the filter stands for; the current time when null.</summary>
    public DateTimeOffset? Now { get; init; }

    /// <summary>
    /// How far before <see cref="From"/> a query of increases (<see cref="MetricQuery.UsesIncreases"/>) reads a
    /// cumulative series' last point: the baseline its first increase in the range is taken from. A series with no point
    /// in the lookback counts its first point in the range in full when its start time is known, in the lookback or the
    /// range, and before that point's time (it grew from zero since); otherwise (it exports less often than this, or its
    /// start is unknown or before the lookback, or the point is zero-width: start time = time) that point only sets the
    /// baseline. Ingest stores a start time after the point's time as unknown.
    /// </summary>
    public static readonly TimeSpan BaselineLookback = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Where a store starts reading: <see cref="BaselineLookback"/> before <see cref="From"/> for a query of increases,
    /// else <see cref="From"/>. Every point read before <see cref="From"/> is only a baseline: the translator takes each
    /// point's previous one, then keeps only the points in the range (<c>m_in</c>, from
    /// <see cref="TellTail.Query.Sql.MetricRangeStart.Condition"/>), so the lookback's delta points (and any other
    /// non-cumulative point, such as a gauge's) are read but filtered out, never counted.
    /// </summary>
    public DateTimeOffset? ReadFrom =>
        From is { } from && Query.UsesIncreases(Type) && from - DateTimeOffset.MinValue > BaselineLookback ? from - BaselineLookback : From;

    /// <summary>Rows a store reads: one past <see cref="Limit"/> (to tell whether more matched), and room for histogram rows a merge joins.</summary>
    public int RowsToRead => Limit + 1;
}
