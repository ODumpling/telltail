using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;

namespace TellTail.Server;

/// <summary>The metrics explorer's lists: metric names and their attributes. Metric queries run on <c>POST /api/query</c>.</summary>
public static class MetricEndpoints
{
    public static RouteGroupBuilder MapMetricEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/metrics", List).WithName("ListMetrics").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        api.MapGet("/metrics/attributes", Attributes).WithName("ListMetricAttributes")
            .RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        return api;
    }

    /// <summary>
    /// The metrics with a data point in the optional <c>from</c> (inclusive) / <c>to</c> (exclusive) range, by name then
    /// type: unit, description, temporality, whether monotonic, data points and when last seen.
    /// </summary>
    private static async Task<IResult> List(
        IMetricQuery metrics, DateTimeOffset? from, DateTimeOffset? to, int? limit, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

        var query = new MetricListQuery { From = from, To = to, Limit = limits.Value.CapRows(limit ?? MetricListQuery.DefaultLimit) };
        return TypedResults.Ok(await metrics.ListMetricsAsync(query, cancellationToken));
    }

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

        return TypedResults.Ok(await metrics.ListMetricAttributesAsync(name, from, to, cancellationToken));
    }
}
