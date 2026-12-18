using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// A rule's query, reduced to one number: a <c>select</c> with exactly one aggregate (e.g.
/// <c>select avg(Elapsed) where @Service = 'api'</c>), or a filter, which counts the matching events
/// (<c>@Level = 'Error'</c> is <c>select count(*) where @Level = 'Error'</c>; empty counts every event). A <c>select</c>
/// may group by one or more properties (<c>select count(*) where @Level = 'Error' group by @Service</c>): then it is one
/// number per group, and each group is evaluated on its own.
/// A metric query (<c>metric rate(http.server.requests) where http.route = '/api'</c>; <see cref="ParseMetric"/>) is one
/// number too, or one per group of attributes.
/// </summary>
public static class AlertQuery
{
    /// <param name="text">The rule's query.</param>
    /// <param name="computed">The computed fields it may use (none if null).</param>
    /// <exception cref="TqlException">The query is invalid or returns more than one number (per group).</exception>
    public static AggregateQuery Parse(string text, ComputedFields? computed = null)
    {
        if (!TqlParser.IsAggregate(text))
        {
            var span = new TextSpan(0, text.Length);
            Predicate? filter = string.IsNullOrWhiteSpace(text) ? null : TqlParser.Parse(text, computed: computed ?? ComputedFields.Empty);
            return new AggregateQuery([new Aggregate(AggregateFunction.Count, null, null, span)], filter, [], span);
        }

        if (TqlParser.IsPipeline(text))
        {
            throw new TqlException("Alert rules take a filter or a select query; piped queries can't be alerted on.", new TextSpan(0, text.Length));
        }

        var query = TqlParser.ParseAggregate(text, computed ?? ComputedFields.Empty);
        foreach (var key in query.GroupBy)
        {
            if (key is TimeBucket)
            {
                throw new TqlException("Alert queries can't group by time(); the rule's window is the time range.", key.Span);
            }

            if (key is not PropertyGroup)
            {
                throw new TqlException("Alert queries group by properties only (such as group by @Service).", key.Span);
            }
        }

        if (query.Aggregates.Count > 1)
        {
            throw new TqlException(
                query.GroupBy.Count > 0 ? "Alert queries return one number per group; select one aggregate." : "Alert queries return one number; select one aggregate.",
                query.Aggregates[1].Span);
        }

        if (query.Aggregates[0] is { Function: AggregateFunction.First or AggregateFunction.Last } value)
        {
            throw new TqlException($"Alert queries take count, sum, avg, min, max or percentile; {value.Function.ToString().ToLowerInvariant()}() isn't supported.", value.Span);
        }

        // Each row is a value; having could leave none, and the evaluation sets the order and limit itself.
        if (query.Having is not null)
        {
            throw new TqlException(
                query.GroupBy.Count > 0
                    ? "Alert queries can't use having; the rule's threshold tests each group's value."
                    : "Alert queries return one number; remove having (the rule's threshold tests the value).",
                query.Having.Span);
        }

        if (query.OrderBy.Count > 0 || query.Limit is not null)
        {
            throw new TqlException(
                query.GroupBy.Count > 0
                    ? "Alert queries can't use order by or limit; groups are evaluated furthest past the threshold first, up to Alerts:MaxGroupsPerRule."
                    : "Alert queries return one number; remove order by and limit.",
                query.OrderBy.Count > 0 ? query.OrderBy[0].Span : query.LimitSpan ?? query.Span);
        }

        return query;
    }

    /// <summary>Why a metric rule can't have signals.</summary>
    public const string MetricSignalsError = "Signals filter events; a metric query can't use them.";

    /// <summary>Whether <paramref name="text"/> is a metric query (<c>metric rate(http.server.requests)</c>; see <see cref="ParseMetric"/>).</summary>
    public static bool IsMetric(string text) => TqlParser.IsMetric(text);

    /// <summary>
    /// A metric query for a rule: one number (per group, when it groups by attributes). Like an event query's, its groups
    /// are properties only (the rule's window is the time range).
    /// </summary>
    /// <exception cref="TqlException">The query is invalid or groups by time().</exception>
    public static MetricQuery ParseMetric(string text)
    {
        var query = TqlParser.ParseMetric(text);
        foreach (var key in query.GroupBy)
        {
            if (key is TimeBucket)
            {
                throw new TqlException("Alert queries can't group by time(); the rule's window is the time range.", key.Span);
            }

            if (key is not PropertyGroup)
            {
                throw new TqlException("Alert queries group by properties only (such as group by @Service).", key.Span);
            }
        }

        return query;
    }

    /// <summary>Checks a rule's query, an event query (<see cref="Parse"/>) or a metric query (<see cref="ParseMetric"/>).</summary>
    /// <exception cref="TqlException">The query is invalid.</exception>
    public static void Validate(string text, ComputedFields? computed = null)
    {
        if (IsMetric(text))
        {
            ParseMetric(text);
        }
        else
        {
            Parse(text, computed);
        }
    }

    /// <summary>Whether a valid query groups (and so the rule is evaluated per group); false if it is invalid.</summary>
    public static bool IsGrouped(string text, ComputedFields? computed = null)
    {
        try
        {
            return (IsMetric(text) ? ParseMetric(text).GroupBy : Parse(text, computed).GroupBy).Count > 0;
        }
        catch (TqlException)
        {
            return false;
        }
    }

    /// <summary>
    /// The query a grouped evaluation runs: the groups furthest past the threshold first (highest values for <c>&gt;</c>
    /// and <c>&gt;=</c>, lowest for <c>&lt;</c> and <c>&lt;=</c>; no value last; ties by the group keys), so a cap on the
    /// rows keeps the groups that matter most.
    /// </summary>
    public static AggregateQuery ForGroups(AggregateQuery query, AlertOperator op)
    {
        var aggregate = query.Aggregates[0];
        var descending = op is AlertOperator.GreaterThan or AlertOperator.GreaterThanOrEqual;
        return query with { OrderBy = [new OrderKey(aggregate, descending, aggregate.Span)] };
    }

    /// <summary>
    /// The value of a group with no events in the window (missing from the results): 0 for counts, else no value.
    /// </summary>
    public static double? NoEventsValue(AggregateQuery query) =>
        query.Aggregates[0].Function is AggregateFunction.Count or AggregateFunction.CountDistinct ? 0 : null;

    /// <summary>
    /// The value of a metric query's group with no data points in the window: 0 for counts, else no value (a series that
    /// stopped reporting has no rate, nor a latest value).
    /// </summary>
    public static double? NoDataValue(MetricQuery query) => query.Function == MetricFunction.Count ? 0 : null;
}
