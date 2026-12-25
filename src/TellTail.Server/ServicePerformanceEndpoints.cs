using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Traces;

namespace TellTail.Server;

/// <summary>
/// Service performance (<see cref="IServicePerformanceQuery"/>): request rate, errors and latency per service and
/// operation, compared with the previous period of the same length.
/// </summary>
/// <remarks>
/// Every endpoint reads requests starting in <c>from</c> (inclusive) to <c>to</c> (exclusive), and in the period as long
/// just before <c>from</c>. <c>to</c> defaults to now and <c>from</c> to <see cref="ServicePerformanceQuery.DefaultRange"/>
/// (or <c>Query:MaxRange</c> when shorter) before it; 400 unless <c>from</c> is before <c>to</c>, or
/// (<c>range_too_large</c>) when the range (not counting the previous period) is past <c>Query:MaxRange</c>. A
/// <c>{service}</c> with a <c>/</c> in its name is sent with it escaped (<c>%2F</c>). A caller whose access policies filter
/// rows counts only the requests they may read.
/// </remarks>
public static class ServicePerformanceEndpoints
{
    /// <summary>Most points a series has: its step is the shortest of <see cref="Steps"/> that fits.</summary>
    public const int MaxPoints = 60;

    private static readonly TimeSpan[] Steps =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3), TimeSpan.FromHours(6),
        TimeSpan.FromHours(12), TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(7),
    ];

    public static RouteGroupBuilder MapServicePerformanceEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/traces/services", ListServices).WithName("ListServicePerformance").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/traces/services/{service}/operations", ListOperations).WithName("ListServiceOperations").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/traces/services/{service}/latency", GetLatency).WithName("GetServiceLatency").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/traces/services/{service}/series", GetSeries).WithName("GetServiceSeries").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        return api;
    }

    /// <summary>
    /// Per service: requests, rate, errors, error rate and p50 / p95 / p99 latency in the range and the previous period,
    /// in <c>sort</c> order (<c>requests</c>, <c>errors</c>, <c>errorRate</c>, <c>p50</c>, <c>p95</c>, <c>p99</c>; the
    /// greatest first); at most <c>limit</c> (default and max <see cref="ServicePerformanceQuery.DefaultLimit"/>, and
    /// <c>Query:MaxRows</c>), <c>truncated</c> when there are more.
    /// </summary>
    private static async Task<IResult> ListServices(
        IServicePerformanceQuery store, DateTimeOffset? from, DateTimeOffset? to, string? sort, int? limit,
        IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var (query, problem) = Prepare(from, to, sort, limit, limits.Value, time);
        if (query is null)
        {
            return problem!;
        }

        var rows = await store.GetServicesAsync(query with { Limit = query.Limit + 1 }, cancellationToken);
        return TypedResults.Ok(new ServicesDto(query.From, query.To, query.PreviousFrom, Rows(rows, query), rows.Count > query.Limit));
    }

    /// <summary>
    /// As <see cref="ListServices"/>, per operation (span name) of <c>service</c>, plus the service's <c>total</c> and,
    /// given an <c>operation</c>, that operation's numbers as <c>selected</c> (listed or not; null when it has no requests
    /// in either period), from the same pass.
    /// </summary>
    private static async Task<IResult> ListOperations(
        string service, string? operation, IServicePerformanceQuery store, DateTimeOffset? from, DateTimeOffset? to, string? sort, int? limit,
        IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var (query, problem) = Prepare(from, to, sort, limit, limits.Value, time);
        if (query is null)
        {
            return problem!;
        }

        query = query with { Service = Unescape(service), Operation = Blank(operation) };
        var stats = await store.GetOperationsAsync(query with { Limit = query.Limit + 1 }, cancellationToken);
        return TypedResults.Ok(new OperationsDto(
            query.From, query.To, query.PreviousFrom, query.Service, Row(stats.Total, query),
            stats.Selected is { } selected ? Row(selected, query) : null, Rows(stats.Operations, query), stats.Operations.Count > query.Limit));
    }

    /// <summary>
    /// The latency histogram of <c>service</c> (or of its <c>operation</c>): requests per <see cref="LatencyBuckets"/>
    /// bucket, in the range and the previous period, from the fastest bucket to the slowest with a request.
    /// </summary>
    private static async Task<IResult> GetLatency(
        string service, string? operation, IServicePerformanceQuery store, DateTimeOffset? from, DateTimeOffset? to,
        IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var (query, problem) = Prepare(from, to, null, null, limits.Value, time);
        if (query is null)
        {
            return problem!;
        }

        query = query with { Service = Unescape(service), Operation = Blank(operation) };
        var buckets = await store.GetLatencyHistogramAsync(query, cancellationToken);
        return TypedResults.Ok(new LatencyDto(query.From, query.To, query.PreviousFrom, query.Service, query.Operation, buckets));
    }

    /// <summary>
    /// Requests of <c>service</c> (or of its <c>operation</c>) in the range per step (the shortest of 1 s to 7 days giving
    /// at most <see cref="MaxPoints"/> steps): only steps with requests, oldest first.
    /// </summary>
    private static async Task<IResult> GetSeries(
        string service, string? operation, IServicePerformanceQuery store, DateTimeOffset? from, DateTimeOffset? to,
        IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var (query, problem) = Prepare(from, to, null, null, limits.Value, time);
        if (query is null)
        {
            return problem!;
        }

        query = query with { Service = Unescape(service), Operation = Blank(operation) };
        var step = StepFor(query.To - query.From);
        var points = await store.GetRequestSeriesAsync(query, step, cancellationToken);
        return TypedResults.Ok(new SeriesDto(
            query.From, query.To, (long)step.TotalSeconds, query.Service, query.Operation,
            [.. points.Select(p => new SeriesPointDto(p.Start, Stats(p.Stats, Min(step, query.To - p.Start))))]));
    }

    /// <summary>The shortest step that splits <paramref name="range"/> into at most <see cref="MaxPoints"/>; whole days past a week's.</summary>
    public static TimeSpan StepFor(TimeSpan range)
    {
        foreach (var step in Steps)
        {
            if (range.Ticks <= step.Ticks * MaxPoints)
            {
                return step;
            }
        }

        return TimeSpan.FromDays(Math.Ceiling(range.TotalDays / MaxPoints));
    }

    // The query for the request, or why it is refused.
    private static (ServicePerformanceQuery? Query, IResult? Problem) Prepare(
        DateTimeOffset? from, DateTimeOffset? to, string? sort, int? limit, QueryLimitOptions limits, TimeProvider time)
    {
        // Now in whole milliseconds, as the range is sent back (ISO 8601 from the panels' JavaScript dates): the panels
        // then read exactly the window the list did.
        var end = to ?? TruncateToMilliseconds(time.GetUtcNow());
        var length = limits.MaxRange is { } max && max < ServicePerformanceQuery.DefaultRange ? max : ServicePerformanceQuery.DefaultRange;
        var start = from ?? (end - DateTimeOffset.MinValue > length ? end - length : DateTimeOffset.MinValue);
        if (start >= end)
        {
            return (null, TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["from"] = ["From must be before to."] }));
        }

        if (limits.CheckRange(start, end, time) is { } tooWide)
        {
            return (null, tooWide);
        }

        RequestSort? order = (string.IsNullOrWhiteSpace(sort) ? null : sort.Trim().ToLowerInvariant()) switch
        {
            null or "requests" => RequestSort.Requests,
            "errors" => RequestSort.Errors,
            "errorrate" => RequestSort.ErrorRate,
            "p50" => RequestSort.P50,
            "p95" => RequestSort.P95,
            "p99" => RequestSort.P99,
            _ => null,
        };
        if (order is null)
        {
            return (null, TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["sort"] = ["Sort by requests, errors, errorRate, p50, p95 or p99."] }));
        }

        var rows = limits.CapRows(Math.Clamp(limit ?? ServicePerformanceQuery.DefaultLimit, 1, ServicePerformanceQuery.DefaultLimit));
        return (new ServicePerformanceQuery { From = start, To = end, Sort = order.Value, Limit = rows }, null);
    }

    // The router leaves an escaped '/' (%2F) escaped in a route value.
    private static string Unescape(string service) => service.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

    // A blank ?operation= is every operation.
    private static string? Blank(string? operation) => string.IsNullOrEmpty(operation) ? null : operation;

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset time) =>
        time.AddTicks(-(time.UtcTicks % TimeSpan.TicksPerMillisecond));

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static List<PerformanceRowDto> Rows(IReadOnlyList<RequestStatsRow> rows, ServicePerformanceQuery query) =>
        [.. rows.Take(query.Limit).Select(r => Row(r, query))];

    private static PerformanceRowDto Row(RequestStatsRow row, ServicePerformanceQuery query) =>
        new(row.Name, Stats(row.Current, query.To - query.From), Stats(row.Previous, query.To - query.From));

    private static StatsDto Stats(RequestStats stats, TimeSpan length) => new(
        stats.Requests,
        length > TimeSpan.Zero ? stats.Requests / length.TotalSeconds : 0,
        stats.Errors,
        stats.Requests > 0 ? (double)stats.Errors / stats.Requests : null,
        stats.P50Ns,
        stats.P95Ns,
        stats.P99Ns);

    /// <summary>
    /// Requests in a period: <paramref name="Rate"/> per second, <paramref name="ErrorRate"/> the failed fraction (null
    /// without requests), percentiles in nanoseconds (null without requests).
    /// </summary>
    public sealed record StatsDto(long Requests, double Rate, long Errors, double? ErrorRate, double? P50Ns, double? P95Ns, double? P99Ns);

    /// <summary>A service or operation: the range's numbers and the previous period's.</summary>
    public sealed record PerformanceRowDto(string? Name, StatsDto Current, StatsDto Previous);

    public sealed record ServicesDto(
        DateTimeOffset From, DateTimeOffset To, DateTimeOffset PreviousFrom, IReadOnlyList<PerformanceRowDto> Services, bool Truncated);

    /// <summary>
    /// A service's operations, its own numbers (<paramref name="Total"/>) and the operation asked for's
    /// (<paramref name="Selected"/>, listed or not; null when none was asked for or it has no requests in either period).
    /// </summary>
    public sealed record OperationsDto(
        DateTimeOffset From, DateTimeOffset To, DateTimeOffset PreviousFrom, string Service, PerformanceRowDto Total,
        PerformanceRowDto? Selected, IReadOnlyList<PerformanceRowDto> Operations, bool Truncated);

    public sealed record LatencyDto(
        DateTimeOffset From, DateTimeOffset To, DateTimeOffset PreviousFrom, string Service, string? Operation, IReadOnlyList<LatencyBucket> Buckets);

    /// <summary>The requests of one step from <paramref name="Start"/> (the rate over the part of it in the range).</summary>
    public sealed record SeriesPointDto(DateTimeOffset Start, StatsDto Stats);

    public sealed record SeriesDto(
        DateTimeOffset From, DateTimeOffset To, long StepSeconds, string Service, string? Operation, IReadOnlyList<SeriesPointDto> Points);
}
