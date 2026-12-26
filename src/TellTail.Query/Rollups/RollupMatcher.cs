namespace TellTail.Query.Rollups;

/// <summary>
/// Whether a <c>select</c> query can be answered from a rollup's rows (<see cref="Match"/>), and how: which of its
/// conditions the rollup already applied, which it still applies to the rows (on the rollup's keys), and which stored
/// partial aggregates each of its aggregates adds up.
/// </summary>
/// <remarks>
/// A query matches when, as written: it is a <c>select</c> naming no computed field, or a piped query that asks the same
/// of the events (<see cref="Selected"/>); every condition of the
/// rollup's <c>where</c> is one of its <c>and</c>-ed conditions (compared as text), and each of its other conditions reads
/// only the rollup's built-in and resource attribute keys (no attribute, <c>@Timestamp</c> or <c>now()</c>), so it holds
/// for a whole row or for none of it; each of its group keys is one of the rollup's, or <c>time()</c> of a whole number
/// of the rollup's intervals; and each of its aggregates (in <c>select</c>, <c>having</c> and <c>order by</c>) is
/// <c>count(*)</c>, a <c>count(p)</c> the rollup has, or a <c>sum</c>, <c>avg</c>, <c>min</c> or <c>max</c> of a value the
/// rollup has one of these of. Anything else is answered from the events. Conditions are compared as written:
/// <c>@Level = 'Error'</c> doesn't match a rollup of <c>'Error' = @Level</c> or of <c>@Level in ['Error']</c>.
/// </remarks>
public static class RollupMatcher
{
    /// <summary>How <paramref name="query"/> reads <paramref name="shape"/>'s rows, or null when it can't.</summary>
    public static RollupMatch? Match(AggregateQuery query, RollupShape shape)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(shape);
        if (query.Pipeline is not null)
        {
            if (Selected(query) is not { } selected)
            {
                return null;
            }

            query = selected;
        }

        if (RollupShape.Find<ComputedProperty>(query) is not null)
        {
            return null;
        }

        // The rollup's conditions must all be the query's; the query's others must read only the rollup's keys.
        var conditions = Conditions(query.Where);
        foreach (var required in Conditions(shape.Where).Select(c => c.ToString()).Distinct(StringComparer.Ordinal))
        {
            if (conditions.RemoveAll(c => c.ToString() == required) == 0)
            {
                return null;
            }
        }

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in shape.Keys)
        {
            if (key.Key is PropertyGroup { Property: BuiltInProperty or ResourceProperty } group)
            {
                properties[group.Property.ToString()!] = key.Column;
            }
        }

        if (conditions.Any(c => !OnKeys(c, properties)))
        {
            return null;
        }

        var groups = new List<string?>(query.GroupBy.Count);
        foreach (var key in query.GroupBy)
        {
            if (key is TimeBucket bucket)
            {
                if (bucket.Width < shape.Interval || bucket.Width.Ticks % shape.Interval.Ticks != 0)
                {
                    return null;
                }

                groups.Add(null);
                continue;
            }

            var text = key.ToString();
            if (shape.Keys.FirstOrDefault(k => k.Key.ToString() == text) is not { } stored)
            {
                return null;
            }

            groups.Add(stored.Column);
        }

        var aggregates = new Dictionary<string, RollupReading>(StringComparer.Ordinal);
        foreach (var aggregate in Aggregates(query))
        {
            var text = aggregate.ToString();
            if (aggregates.ContainsKey(text))
            {
                continue;
            }

            if (Reading(aggregate, shape) is not { } reading)
            {
                return null;
            }

            aggregates[text] = reading;
        }

        var residual = conditions.Count == 0 ? null
            : conditions.Skip(1).Aggregate(conditions[0], (all, next) => new AndPredicate(all, next, all.Span));
        return new RollupMatch(shape, residual, groups, aggregates, properties);
    }

    /// <summary>
    /// The <c>select</c> query a piped one asks of the events, when it asks what one does: its filter and <c>where</c>
    /// stages, then its one <c>stats</c> stage (no <c>eval</c>, <c>parse</c> or <c>lookup</c> before it), whose aggregates
    /// and keys, in order, are the select's (<c>@Level = 'Error' | where @Service = 'api' | stats count(*) by @Level</c>:
    /// <c>select count(*) where @Level = 'Error' and @Service = 'api' group by @Level</c>). Its stats stage's rows are
    /// then that select's rows: the stages after it read only them (their columns, by any name), so they give the same
    /// result over either. Null for any other query (one of more than one <c>stats</c>, or with a <c>join</c>, too).
    /// </summary>
    public static AggregateQuery? Selected(AggregateQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        // (A later stats groups the first's rows: read from a rollup only as the events are, for now.)
        // A join reads events of its own (never from a rollup), wherever it is.
        if (query.Pipeline is not { Stats: { } stats } pipeline || pipeline.StatsStages.Count > 1 || pipeline.Joins.Any())
        {
            return null;
        }

        var at = pipeline.Stages.ToList().IndexOf(stats);
        if (pipeline.Stages.Take(at).Any(s => s is not WhereStage))
        {
            return null;
        }

        // After stats only its columns can be named (TqlParser): checked again here, as the rows read from a rollup have
        // nothing else.
        var seen = new HashSet<TqlNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<TqlNode>([.. pipeline.RowConditions, .. pipeline.Order, .. pipeline.Columns.Select(c => c.Value)]);
        while (pending.TryPop(out var next))
        {
            if (!seen.Add(next))
            {
                continue;
            }

            switch (next)
            {
                case ComputedProperty { Local: null }:
                case Property and not ComputedProperty:
                case Aggregate or AggregateValue or LookupColumn:
                    return null;
            }

            foreach (var child in TqlTree.Children(next))
            {
                pending.Push(child);
            }
        }

        return new AggregateQuery(stats.Aggregates, query.EventCondition, stats.Keys, query.Span);
    }

    // The and-ed conditions of a filter, as written (an All variable's comparison is no condition).
    private static List<Predicate> Conditions(Predicate? where)
    {
        var conditions = new List<Predicate>();
        if (where is null)
        {
            return conditions;
        }

        var pending = new Stack<Predicate>([where]);
        while (pending.TryPop(out var next))
        {
            switch (next)
            {
                case AndPredicate and:
                    pending.Push(and.Right);
                    pending.Push(and.Left);
                    break;
                case AllVariablePart part:
                    pending.Push(part.Rest);
                    break;
                case AllVariableCondition:
                    break;
                default:
                    conditions.Add(next);
                    break;
            }
        }

        return conditions;
    }

    // Whether a condition reads only the rollup's built-in and resource keys (and no time), so it is the same for every
    // event of a row.
    private static bool OnKeys(Predicate condition, IReadOnlyDictionary<string, string> keys)
    {
        var pending = new Stack<TqlNode>([condition]);
        while (pending.TryPop(out var next))
        {
            switch (next)
            {
                case BuiltInProperty or ResourceProperty when !keys.ContainsKey(next.ToString()!):
                case AttributeProperty or ElementProperty or ComputedProperty or ArrayMatch:
                case NowLiteral or DurationLiteral or AggregateValue:
                    return false;
                case Property and not (BuiltInProperty or ResourceProperty):
                    // A piped query's columns and fields: never in a select query's where.
                    return false;
            }

            foreach (var child in TqlTree.Children(next))
            {
                pending.Push(child);
            }
        }

        return true;
    }

    // Every aggregate the query computes: selected, and in having and order by.
    private static IEnumerable<Aggregate> Aggregates(AggregateQuery query)
    {
        var pending = new Stack<TqlNode>([.. query.Aggregates, .. query.OrderBy, .. (query.Having is null ? [] : new TqlNode[] { query.Having })]);
        while (pending.TryPop(out var next))
        {
            if (next is Aggregate aggregate)
            {
                yield return aggregate;
                continue;
            }

            foreach (var child in TqlTree.Children(next))
            {
                pending.Push(child);
            }
        }
    }

    private static RollupReading? Reading(Aggregate aggregate, RollupShape shape)
    {
        int? Index(RollupStateKind kind)
        {
            var key = new RollupState(kind, aggregate.Argument).Key;
            for (var i = 0; i < shape.States.Count; i++)
            {
                if (shape.States[i].Key == key)
                {
                    return i;
                }
            }

            return null;
        }

        return aggregate.Function switch
        {
            AggregateFunction.Count => Index(RollupStateKind.Count) is { } count ? new RollupReading(AggregateFunction.Count, count) : null,
            AggregateFunction.Sum => Index(RollupStateKind.Sum) is { } sum ? new RollupReading(AggregateFunction.Sum, sum) : null,
            AggregateFunction.Min => Index(RollupStateKind.Min) is { } min ? new RollupReading(AggregateFunction.Min, min) : null,
            AggregateFunction.Max => Index(RollupStateKind.Max) is { } max ? new RollupReading(AggregateFunction.Max, max) : null,
            AggregateFunction.Avg => (Index(RollupStateKind.Sum), Index(RollupStateKind.NumericCount)) is ({ } s, { } c)
                ? new RollupReading(AggregateFunction.Avg, s, c)
                : null,
            _ => null,
        };
    }
}

/// <summary>
/// How a query reads a rollup's rows (see <see cref="RollupMatcher"/>): <see cref="Query"/> is the query to run over
/// them, its <c>where</c> what is left once the rollup's own conditions are taken out.
/// </summary>
public sealed class RollupMatch
{
    internal RollupMatch(
        RollupShape shape, Predicate? residual, IReadOnlyList<string?> groups, IReadOnlyDictionary<string, RollupReading> aggregates,
        IReadOnlyDictionary<string, string> properties)
    {
        Shape = shape;
        Residual = residual;
        Groups = groups;
        Aggregates = aggregates;
        Properties = properties;
    }

    /// <summary>The rollup's shape.</summary>
    public RollupShape Shape { get; }

    /// <summary>The query's conditions the rollup doesn't apply itself: on its keys, applied to its rows; null for none.</summary>
    public Predicate? Residual { get; }

    // Per group key of the query, in order: the column holding it, or null for its time() bucket.
    internal IReadOnlyList<string?> Groups { get; }

    // Per aggregate the query computes (by its text): the states that answer it.
    internal IReadOnlyDictionary<string, RollupReading> Aggregates { get; }

    // Per built-in and resource key (by its text): the column holding it, for the residual conditions.
    internal IReadOnlyDictionary<string, string> Properties { get; }
}

/// <summary>An aggregate as stored states add up: <paramref name="Function"/> of state <paramref name="State"/> (avg: divided by state <paramref name="Count"/>).</summary>
internal sealed record RollupReading(AggregateFunction Function, int State, int? Count = null);
