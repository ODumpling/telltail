using TellTail.Query;

namespace TellTail.Core.Traces;

/// <summary>
/// Request rate, errors and latency per service and per operation (span name), from stored spans, each compared with
/// the period of the same length just before (see <see cref="ServicePerformanceQuery"/>).
/// </summary>
/// <remarks>
/// <para>
/// A <em>request</em> is a <see cref="SpanKinds.Server"/> or <see cref="SpanKinds.Consumer"/> span, or a root span of any
/// kind (no parent, or one naming itself as its parent). Its operation is its name (such as <c>GET /orders/{id}</c>), its
/// latency its duration, and it failed when its status is <see cref="SpanStatuses.Error"/>. A service that sends no span
/// kinds (every span <see cref="SpanKinds.Unspecified"/> or <see cref="SpanKinds.Internal"/>) counts its root spans only:
/// telling whether another span's parent is in another service takes a join over the trace, which these one-pass
/// queries don't make. Spans without a service are grouped as a service named null.
/// </para>
/// <para>
/// A request stored more than once (a retried export) counts once, as its first stored copy (the copy the waterfall
/// shows) among the copies that are requests starting in the two periods. Percentiles are exact, interpolated linearly
/// between the closest ranks, as the service map's.
/// </para>
/// </remarks>
public interface IServicePerformanceQuery
{
    /// <summary>
    /// Per service: requests in the range and in the previous period (rows with requests in either), in
    /// <see cref="ServicePerformanceQuery.Sort"/> order; at most <see cref="ServicePerformanceQuery.Limit"/>. Only
    /// <see cref="ServicePerformanceQuery.Service"/> (and <see cref="ServicePerformanceQuery.Operation"/>) when set.
    /// </summary>
    Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Per operation of <see cref="ServicePerformanceQuery.Service"/>: as <see cref="GetServicesAsync"/>, the rows named
    /// by span name (at most <see cref="ServicePerformanceQuery.Limit"/>); with the service's own numbers and, when
    /// <see cref="ServicePerformanceQuery.Operation"/> is set, that operation's (listed or not), all from one pass.
    /// </summary>
    Task<ServiceOperationStats> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// How many requests of <see cref="ServicePerformanceQuery.Service"/> (and <see cref="ServicePerformanceQuery.Operation"/>
    /// when set) fall in each <see cref="LatencyBuckets"/> bucket, in the range and in the previous period: the buckets from
    /// the fastest to the slowest that has a request in either period, empty when neither has one.
    /// </summary>
    Task<IReadOnlyList<LatencyBucket>> GetLatencyHistogramAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// The requests of <see cref="ServicePerformanceQuery.Service"/> (and <see cref="ServicePerformanceQuery.Operation"/>
    /// when set) in the range only, per <paramref name="step"/> from <see cref="ServicePerformanceQuery.From"/>: only the
    /// steps that have requests, oldest first.
    /// </summary>
    Task<IReadOnlyList<RequestStatsPoint>> GetRequestSeriesAsync(
        ServicePerformanceQuery query, TimeSpan step, CancellationToken cancellationToken = default);
}

/// <summary>
/// Parameters for <see cref="IServicePerformanceQuery"/>: requests starting in [<see cref="From"/>, <see cref="To"/>),
/// and in the previous period [<see cref="PreviousFrom"/>, <see cref="From"/>).
/// </summary>
public sealed record ServicePerformanceQuery
{
    /// <summary>Most rows a list returns (the API takes at most <c>Query:MaxRows</c>).</summary>
    public const int DefaultLimit = 1000;

    /// <summary>The range the API reads when the request gives no <c>from</c>: this long before <c>to</c>.</summary>
    public static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);

    public required DateTimeOffset From { get; init; }

    public required DateTimeOffset To { get; init; }

    /// <summary>The service whose operations, histogram or series are read (required for those); a filter on the services listed.</summary>
    public string? Service { get; init; }

    /// <summary>
    /// Only this operation (span name) of the service, for the services listed, the histogram and the series; for the
    /// operations, the one whose numbers come alongside (<see cref="ServiceOperationStats.Selected"/>).
    /// </summary>
    public string? Operation { get; init; }

    /// <summary>Most rows of a list.</summary>
    public int Limit { get; init; } = DefaultLimit;

    /// <summary>
    /// A TQL filter parsed for <see cref="TqlTarget.Spans"/> (a caller's access policy) that every request read must
    /// match, before its copies are told apart: a request outside it isn't counted, and of a request stored more than once,
    /// the first copy within it counts. Null for every span.
    /// </summary>
    public Predicate? Scope { get; init; }

    public RequestSort Sort { get; init; } = RequestSort.Requests;

    /// <summary>Start of the previous period: as long before <see cref="From"/> as the range is (within the representable times).</summary>
    public DateTimeOffset PreviousFrom => From - DateTimeOffset.MinValue > To - From ? From - (To - From) : DateTimeOffset.MinValue;
}

/// <summary>
/// List order: by the range's numbers, the greatest first; rows with no requests in the range (only in the previous
/// period) last, by their previous requests; then by name (null first).
/// </summary>
public enum RequestSort
{
    Requests,
    Errors,
    ErrorRate,
    P50,
    P95,
    P99,
}

/// <summary>
/// Requests in a period: how many, how many failed, and the 50th, 95th and 99th percentile durations in nanoseconds
/// (null without requests).
/// </summary>
public sealed record RequestStats(long Requests, long Errors, double? P50Ns, double? P95Ns, double? P99Ns)
{
    public static readonly RequestStats None = new(0, 0, null, null, null);
}

/// <summary>A service or operation (<paramref name="Name"/>) in the range and in the previous period.</summary>
public sealed record RequestStatsRow(string? Name, RequestStats Current, RequestStats Previous);

/// <summary>
/// A service's operations in <see cref="ServicePerformanceQuery.Sort"/> order, the service's own numbers
/// (<paramref name="Total"/>, named by the service; no requests when it has none) and the selected operation's
/// (<paramref name="Selected"/>: null when none was asked for, or when it has no requests in either period).
/// </summary>
public sealed record ServiceOperationStats(IReadOnlyList<RequestStatsRow> Operations, RequestStatsRow Total, RequestStatsRow? Selected);

/// <summary>Requests starting in [<paramref name="Start"/>, <paramref name="Start"/> + step).</summary>
public sealed record RequestStatsPoint(DateTimeOffset Start, RequestStats Stats);

/// <summary>
/// Requests with a duration in [<paramref name="MinNs"/>, <paramref name="MaxNs"/>) nanoseconds (no upper bound when
/// null), in the range and in the previous period.
/// </summary>
public sealed record LatencyBucket(long MinNs, long? MaxNs, long Current, long Previous);

/// <summary>
/// The latency histogram's buckets: log scale, 1-2-5 per decade from 1 µs to 1000 s, plus one below 1 µs and one from
/// 1000 s up. Bounds are whole nanoseconds, so a bucket is exactly <c>@Duration &gt;= min and @Duration &lt; max</c> in
/// milliseconds.
/// </summary>
public static class LatencyBuckets
{
    /// <summary>Upper bounds (exclusive) of every bucket but the last, in nanoseconds.</summary>
    public static IReadOnlyList<long> Bounds { get; } = CreateBounds();

    /// <summary>The bucket a duration falls in: 0 below <c>Bounds[0]</c>, <c>Bounds.Count</c> from the last bound up.</summary>
    public static int Index(long durationNs)
    {
        var i = 0;
        while (i < Bounds.Count && durationNs >= Bounds[i])
        {
            i++;
        }

        return i;
    }

    /// <summary>The bucket's lower bound (0 for the first) and upper bound (null for the last).</summary>
    public static (long MinNs, long? MaxNs) Range(int index) =>
        (index == 0 ? 0 : Bounds[index - 1], index < Bounds.Count ? Bounds[index] : null);

    /// <summary>
    /// SQL for the bucket of <paramref name="column"/> (a duration in nanoseconds), as <see cref="Index"/>: a
    /// <c>CASE</c> both stores run, over constants only.
    /// </summary>
    public static string Sql(string column) =>
        "CASE " + string.Join(" ", Bounds.Select((bound, i) => $"WHEN {column} < {bound} THEN {i}")) + $" ELSE {Bounds.Count} END";

    /// <summary>
    /// The buckets from the first to the last with a count in either period, from (index, current, previous) counts;
    /// empty when there are none.
    /// </summary>
    public static IReadOnlyList<LatencyBucket> Fill(IEnumerable<(int Index, long Current, long Previous)> counts)
    {
        var byIndex = counts.Where(c => c.Current > 0 || c.Previous > 0).ToDictionary(c => c.Index);
        if (byIndex.Count == 0)
        {
            return [];
        }

        var buckets = new List<LatencyBucket>();
        for (var i = byIndex.Keys.Min(); i <= byIndex.Keys.Max(); i++)
        {
            var (min, max) = Range(i);
            var (_, current, previous) = byIndex.GetValueOrDefault(i);
            buckets.Add(new LatencyBucket(min, max, current, previous));
        }

        return buckets;
    }

    private static long[] CreateBounds()
    {
        var bounds = new List<long>();
        for (var decade = 1_000L; decade <= 100_000_000_000L; decade *= 10)
        {
            bounds.AddRange([decade, decade * 2, decade * 5]);
        }

        bounds.Add(1_000_000_000_000L);
        return [.. bounds];
    }
}
