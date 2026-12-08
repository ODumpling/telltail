using System.Text.Json.Serialization;

namespace TellTail.Query;

/// <summary>
/// How a result row opens what it counts (a dashboard panel's bar, point or row; <see cref="Of(AggregateQuery, ComputedFields?)"/>):
/// the events of its group, as a filter that is <see cref="Where"/> and, for each group key the row has a value for,
/// <c>key = value</c> (<see cref="Keys"/>, the value a TQL literal: <c>'text'</c> with <c>'</c> doubled, a number,
/// <c>true</c>/<c>false</c>, or <c>null</c> for no value), over the row's time bucket (<see cref="Bucket"/> from its
/// time, end exclusive) or else the query's range. A metric query's row opens the metric explorer instead, with the
/// query narrowed the same way (<see cref="Metric"/>).
/// </summary>
/// <remarks>
/// A key is compared as the group is formed: the group of no value (missing, null, or no value of the expression's type)
/// is exactly <c>key = null</c>, and a value of one JSON type matches only that type (200 and '200' are two groups and
/// two filters). A key that can't be written as a comparison (<see cref="Keys"/> null) and a value no literal holds (an
/// object or array) are left out, so the filter is wider than the group.
/// </remarks>
public sealed record Drilldown
{
    /// <summary>
    /// The query's <c>where</c> as run (dashboard variables and ad-hoc filters written in), printed to parse again as a
    /// filter (without enclosing parentheses where <c>and</c> can follow it as is); null when the query has none.
    /// </summary>
    public string? Where { get; init; }

    /// <summary>
    /// For each result column: for a group key, the TQL that its value is compared with (<c>@Service</c>,
    /// <c>Http.Route</c>, <c>(Bytes / 1024)</c>, <c>lower(Name)</c>); null for the time bucket, the aggregates and a key
    /// that can't be compared (a comparison on it wouldn't parse, or wouldn't read as that key).
    /// </summary>
    public required IReadOnlyList<string?> Keys { get; init; }

    /// <summary>The time bucket's width in milliseconds, when the query groups by <c>time()</c>; else null.</summary>
    public long? Bucket { get; init; }

    /// <summary>
    /// A metric query's function and metric (<c>metric rate(http.server.requests)</c>): the row opens
    /// <c>{Metric} where {conditions} group by {GroupBy}</c> in the metric explorer. Null for an event query.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Metric { get; init; }

    /// <summary>A metric query's group keys as written after <c>group by</c>; null without any (and for an event query).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupBy { get; init; }

    /// <summary>
    /// The drilldown of an event aggregate query as run, or null when its <c>where</c> can't be written out as a filter
    /// (an <c>if</c> kept on a dashboard variable set to All prints with the variable, see <see cref="AllVariableCondition"/>):
    /// opening a row with less than its <c>where</c> would show events it doesn't count.
    /// </summary>
    /// <param name="computed">The computed fields the query was parsed with.</param>
    public static Drilldown? Of(AggregateQuery query, ComputedFields? computed = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!TryWhere(query.Where, text => TqlParser.Parse(text, TqlTarget.Events, computed), out var where))
        {
            return null;
        }

        return new Drilldown
        {
            Where = where,
            Keys = [.. query.GroupBy.Select(g => Key(g, TqlTarget.Events, computed)), .. query.Aggregates.Select(_ => (string?)null)],
            Bucket = Milliseconds(query.TimeBucket),
        };
    }

    /// <summary>The drilldown of a metric query as run, or null when its <c>where</c> or group keys don't print to parse again.</summary>
    public static Drilldown? Of(MetricQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var metric = "metric " + query.AggregateName;
        var groupBy = query.GroupBy.Count == 0 ? null : string.Join(", ", query.GroupBy.Select(g => g.ToQueryText()));
        var tail = groupBy is null ? "" : " group by " + groupBy;
        if (!TryWhere(query.Where, text => TqlParser.ParseMetric($"{metric} where {text}{tail}"), out var where)
            || !Parses(() => TqlParser.ParseMetric(metric + tail)))
        {
            return null;
        }

        return new Drilldown
        {
            Where = where,
            Keys = [.. query.GroupBy.Select(g => Key(g, TqlTarget.Metrics, null)), null],
            Bucket = Milliseconds(query.GroupBy.OfType<TimeBucket>().FirstOrDefault()),
            Metric = metric,
            GroupBy = groupBy,
        };
    }

    private static long? Milliseconds(TimeBucket? bucket) => bucket is null ? null : (long)bucket.Width.TotalMilliseconds;

    // The where printed to parse again: flat, and without the pair around an and run or a single comparison (or the
    // like), which an appended "and x = 1" can follow as is; an or or a not keeps its pair, so the and can't split it.
    private static bool TryWhere(Predicate? predicate, Action<string> parse, out string? where)
    {
        where = null;
        if (predicate is null)
        {
            return true;
        }

        var text = predicate.ToQueryText();
        var root = predicate;
        while (root is AllVariablePart or ArrayMatch)
        {
            root = root is AllVariablePart part ? part.Rest : ((ArrayMatch)root).Condition;
        }

        if (root is AndPredicate or Comparison or ValueComparison or TextMatch or InList && text is ['(', .., ')'])
        {
            text = text[1..^1];
        }

        if (text.Length > TqlParser.MaxLength || !Parses(() => parse(text)))
        {
            return false;
        }

        where = text;
        return true;
    }

    // The key as TQL to compare with a value, when "key = null" parses back to a comparison on that same key (so
    // "key = value" does too, for any value the group can have: the parser types a literal for the key as it would in
    // a filter, and every key value is one of its types).
    private static string? Key(GroupKey key, TqlTarget target, ComputedFields? computed)
    {
        var operand = key switch
        {
            PropertyGroup p => p.Property,
            ExpressionGroup e => (Operand)e.Expression,
            _ => null,
        };
        if (operand is null)
        {
            return null;
        }

        var text = operand.ToQueryText();
        Predicate parsed;
        try
        {
            parsed = TqlParser.Parse(text + " = null", target, computed);
        }
        catch (TqlException)
        {
            return null;
        }

        var left = parsed switch
        {
            Comparison { Operator: ComparisonOperator.Equal, Value: NullLiteral } c => (Operand)c.Property,
            ValueComparison { Operator: ComparisonOperator.Equal, Right: NullLiteral } v => v.Left,
            _ => null,
        };
        return left is not null && left.ToString() == operand.ToString() ? text : null;
    }

    private static bool Parses(Action parse)
    {
        try
        {
            parse();
            return true;
        }
        catch (TqlException)
        {
            return false;
        }
    }
}
