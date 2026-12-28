using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.Core.Metrics;

/// <summary>Runs a <see cref="MetricQuery"/> (from <c>POST /api/query</c>, a dashboard panel or an alert rule).</summary>
public static class MetricQueries
{
    /// <summary>
    /// Resolves the metric's type from its data points in the range (the most recently seen one, should a name have
    /// been sent with several), then runs the query. A metric without data points in the range has an empty result, or is
    /// refused when cumulative points a caller's time condition can't narrow are why (#433). <paramref name="explainNone"/>
    /// false skips that check, for a reader to whom no data there is the answer either way (an anomaly rule's history).
    /// </summary>
    /// <exception cref="TqlException">The query's function doesn't apply to the metric's type.</exception>
    public static async Task<AggregateResult> RunAsync(
        this IMetricQuery store, MetricQuery query, DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset now, int limit,
        CancellationToken cancellationToken = default, bool explainNone = true)
    {
        // Refused before the metric's type is looked up, not by an empty result or a type error (council r1).
        await store.CheckAsync(query, cancellationToken);

        var metrics = await store.ListMetricsAsync(new MetricListQuery { Name = query.Metric, From = from, To = to }, cancellationToken);
        if (metrics.Count == 0)
        {
            if (!explainNone)
            {
                return new AggregateResult(query.Columns, [], false);
            }

            // Cumulative points a caller's time condition can't narrow are refused as such, not shown as no data (#433).
            await store.ExplainNoneAsync(query, from, to, cancellationToken);
            return new AggregateResult(query.Columns, [], false);
        }

        var type = metrics.MaxBy(m => m.LastSeen)!.Type;
        if (!query.Supports(type))
        {
            throw new TqlException(Unsupported(query, type), query.Span);
        }

        return await store.QueryMetricAsync(
            new MetricAggregation { Query = query, Type = type, From = from, To = to, Now = now, Limit = limit },
            cancellationToken);
    }

    /// <summary>Why <paramref name="query"/>'s function doesn't apply to a metric of <paramref name="type"/>, and which do.</summary>
    public static string Unsupported(MetricQuery query, MetricType type)
    {
        var supported = Enum.GetValues<MetricFunction>()
            .Where(f => (query with { Function = f, Percentile = f == MetricFunction.Percentile ? 50 : null }).Supports(type))
            .Select(f => f.ToString().ToLowerInvariant());
        return $"{query.Function.ToString().ToLowerInvariant()}() doesn't apply to {query.MetricText}, a {type.ToString().ToLowerInvariant()}; "
            + $"use {string.Join(", ", supported)}.";
    }
}
