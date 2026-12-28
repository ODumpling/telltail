using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;

namespace TellTail.Server;

/// <summary>The metrics explorer's lists: metric names and their attributes. Metric queries run on <c>POST /api/query</c>.</summary>
public static class MetricEndpoints
{
    public static RouteGroupBuilder MapMetricEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/metrics", List).WithName("ListMetrics").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Series);
        api.MapGet("/metrics/attributes", Attributes).WithName("ListMetricAttributes")
            .RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Series);
        return api;
    }

    /// <summary>
    /// The metrics with a data point in the optional <c>from</c> (inclusive) / <c>to</c> (exclusive) range, by name then
    /// type: unit, description, temporality and whether monotonic (as of the newest point), data points and when last
    /// seen; <c>truncated</c> when more than <c>limit</c> matched.
    /// </summary>
    private static async Task<IResult> List(
        IMetricQuery metrics, DateTimeOffset? from, DateTimeOffset? to, int? limit, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

        // One past the limit tells whether more matched.
        var rows = Math.Clamp(limits.Value.CapRows(limit ?? MetricListQuery.DefaultLimit), 1, MetricListQuery.MaxLimit);
        var found = await metrics.ListMetricsAsync(new MetricListQuery { From = from, To = to, Limit = rows + 1 }, cancellationToken);
        var truncated = found.Count > rows;
        return TypedResults.Ok(new MetricListDto(truncated ? [.. found.Take(rows)] : found, truncated));
    }

    public sealed record MetricListDto(IReadOnlyList<MetricInfo> Metrics, bool Truncated);

    /// <summary>
    /// The attribute and resource attribute names on the newest data points of metric <c>name</c> in the range (a sample
    /// of <see cref="MetricAttributes.SampleSize"/>), for filters and group by.
    /// </summary>
    private static async Task<IResult> Attributes(
        IMetricQuery metrics, string? name, DateTimeOffset? from, DateTimeOffset? to, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(name))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["Enter a metric name."] });
        }

        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

        return TypedResults.Ok(await metrics.ListMetricAttributesAsync(new MetricAttributeQuery(name, from, to), cancellationToken));
    }
}
