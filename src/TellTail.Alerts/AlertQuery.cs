using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// A rule's query, reduced to one number: a <c>select</c> with exactly one aggregate and no <c>group by</c>
/// (e.g. <c>select avg(Elapsed) where @Service = 'api'</c>), or a filter, which counts the matching events
/// (<c>@Level = 'Error'</c> is <c>select count(*) where @Level = 'Error'</c>; empty counts every event).
/// </summary>
public static class AlertQuery
{
    /// <exception cref="TqlException">The query is invalid or returns more than one number.</exception>
    public static AggregateQuery Parse(string text)
    {
        if (!TqlParser.IsAggregate(text))
        {
            var span = new TextSpan(0, text.Length);
            Predicate? filter = string.IsNullOrWhiteSpace(text) ? null : TqlParser.Parse(text);
            return new AggregateQuery([new Aggregate(AggregateFunction.Count, null, null, span)], filter, [], span);
        }

        var query = TqlParser.ParseAggregate(text);
        if (query.GroupBy.Count > 0)
        {
            var first = query.GroupBy[0].Span;
            throw new TqlException("Alert queries return one number; remove group by.", TextSpan.Between(first, query.GroupBy[^1].Span));
        }

        if (query.Aggregates.Count > 1)
        {
            throw new TqlException("Alert queries return one number; select one aggregate.", query.Aggregates[1].Span);
        }

        if (query.Aggregates[0] is { Function: AggregateFunction.First or AggregateFunction.Last } value)
        {
            throw new TqlException($"Alert queries take count, sum, avg, min, max or percentile; {value.Function.ToString().ToLowerInvariant()}() isn't supported.", value.Span);
        }

        // The one row is the value; having could leave none, and order by and limit change nothing.
        if (query.Having is not null)
        {
            throw new TqlException("Alert queries return one number; remove having (the rule's threshold tests the value).", query.Having.Span);
        }

        if (query.OrderBy.Count > 0 || query.Limit is not null)
        {
            throw new TqlException("Alert queries return one number; remove order by and limit.", query.OrderBy.Count > 0 ? query.OrderBy[0].Span : query.LimitSpan ?? query.Span);
        }

        return query;
    }
}
