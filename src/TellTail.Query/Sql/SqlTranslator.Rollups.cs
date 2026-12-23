using System.Text;
using TellTail.Query.Rollups;

namespace TellTail.Query.Sql;

/// <summary>Events to aggregate into a rollup's partial aggregates: a relation with the logical event schema and conditions on it.</summary>
/// <param name="Source">The relation (a table name or a subquery).</param>
/// <param name="Conditions">SQL conditions ANDed with the rollup's <c>where</c> (e.g. the time range); their parameters are the caller's.</param>
/// <param name="Columns">Typed columns <paramref name="Source"/> has for attribute values (see <see cref="SqlTranslator.Translate"/>).</param>
public sealed record RollupEvents(string Source, IReadOnlyList<string> Conditions, AttributeColumns? Columns = null);

public static partial class SqlTranslator
{
    /// <summary>
    /// The partial aggregates of <paramref name="shape"/> over <paramref name="events"/>: a <c>SELECT</c> of
    /// <see cref="RollupShape.Columns"/> (<c>bucket</c>, the keys, the states), one row per bucket and group, in no order.
    /// What a rollup stores, and what a query over a rollup reads from events its rows don't cover.
    /// </summary>
    /// <param name="parameterPrefix">Parameter names are this plus a counter; pick one other parameters of the query don't use.</param>
    public static SqlStatement TranslateRollupStates(RollupShape shape, ISqlDialect dialect, RollupEvents events, string parameterPrefix = "tql")
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(dialect);
        ArgumentNullException.ThrowIfNull(events);

        // A rollup's filter has no now() (RollupShape.Parse).
        var context = new Context(dialect, parameterPrefix, TqlTarget.Events, events.Columns, DateTimeOffset.UnixEpoch);
        return new SqlStatement(context.RollupStates(shape, events), context.Parameters);
    }

    /// <summary>
    /// <paramref name="query"/> (a <c>select</c> query <paramref name="match"/> was made for, or a piped one: its
    /// <c>stats</c> stage's rows made so, then the stages after it) over a rollup's rows instead
    /// of events: <paramref name="stored"/>, its stored rows (the caller's <c>SELECT</c> of
    /// <see cref="RollupShape.Columns"/>, see <see cref="RollupShape.StoredColumns"/>), plus, when given,
    /// <paramref name="events"/> aggregated into rows as the rollup does (<see cref="TranslateRollupStates"/>), for the
    /// times its rows don't cover. The query's group keys are read from the rows' keys and its <c>time()</c> buckets from
    /// theirs, its aggregates add up their partial aggregates, and the conditions the rollup doesn't apply itself
    /// (<see cref="RollupMatch.Residual"/>) are applied to the rows. Returns the columns, order and limit
    /// <see cref="TranslateAggregate"/> does: the same rows, as the query over the events would.
    /// </summary>
    public static SqlStatement TranslateRollupAggregate(
        AggregateQuery query, RollupMatch match, ISqlDialect dialect, string stored, RollupEvents? events, string limit,
        string parameterPrefix = "tql", DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(dialect);
        ArgumentNullException.ThrowIfNull(stored);
        var context = new Context(dialect, parameterPrefix, TqlTarget.Events, events?.Columns, now ?? DateTimeOffset.UtcNow);
        var rows = events is null ? stored : $"{stored} UNION ALL {context.RollupStates(match.Shape, events)}";
        context.ReadRollup(match, events);
        return query.Pipeline is { } pipeline
            ? context.RollupPipeline(query, pipeline, $"({rows}) AS r", match.Residual, limit)
            : new SqlStatement(context.Select(query with { Where = match.Residual }, $"({rows}) AS r", [], limit), context.Parameters);
    }

    private sealed partial class Context
    {
        // Set while writing a query over a rollup's rows: its keys, buckets and partial aggregates are read from them; and
        // the events its other rows come from, when any.
        private RollupMatch? _rollup;
        private RollupEvents? _rollupEvents;

        public void ReadRollup(RollupMatch match, RollupEvents? events) => (_rollup, _rollupEvents) = (match, events);

        public string RollupStates(RollupShape shape, RollupEvents events)
        {
            var select = new List<string>
            {
                $"{dialect.TimeBucket(Column(BuiltIn.Timestamp).Column, Bind((long)shape.Interval.TotalMilliseconds, SqlType.Integer))} AS bucket",
            };

            // Text keys, then number keys (as doubles), each in the order the shape stores them.
            select.AddRange(shape.Keys.Where(k => !k.Number).OrderBy(k => k.Index).Select(k => $"{GroupKey(k.Key)} AS {k.Column}"));
            select.AddRange(shape.Keys.Where(k => k.Number).OrderBy(k => k.Index).Select(k => $"{dialect.Double(GroupKey(k.Key))} AS {k.Column}"));
            for (var i = 0; i < shape.States.Count; i++)
            {
                select.Add($"{dialect.Double(State(shape.States[i]))} AS {RollupShape.StateColumn(i)}");
            }

            var where = new List<string>(events.Conditions);
            if (shape.Where is { } filter)
            {
                where.Add(Condition(filter).ToString());
            }

            var sql = new StringBuilder("SELECT ").AppendJoin(", ", select).Append(" FROM ").Append(events.Source);
            if (where.Count > 0)
            {
                sql.Append(" WHERE ").AppendJoin(" AND ", where);
            }

            sql.Append(" GROUP BY bucket");
            foreach (var key in shape.Keys.Where(k => !k.Number).OrderBy(k => k.Index).Concat(shape.Keys.Where(k => k.Number).OrderBy(k => k.Index)))
            {
                sql.Append(", ").Append(key.Column);
            }

            return sql.ToString();
        }

        // A partial aggregate over the events, as the aggregate it stands for computes it there.
        private SqlFragment State(RollupState state) => state.Kind switch
        {
            RollupStateKind.Count => Aggregate(new Aggregate(AggregateFunction.Count, state.Argument, null, default)),
            RollupStateKind.Sum => Aggregate(new Aggregate(AggregateFunction.Sum, state.Argument, null, default)),
            RollupStateKind.Min => Aggregate(new Aggregate(AggregateFunction.Min, state.Argument, null, default)),
            RollupStateKind.Max => Aggregate(new Aggregate(AggregateFunction.Max, state.Argument, null, default)),
            _ => $"count({Number(state.Argument!)})",
        };

        // A group key of the query over the rows: a time() bucket of theirs, or the key's column.
        private SqlFragment RollupGroupKey(GroupKey key)
        {
            if (key is TimeBucket bucket)
            {
                return dialect.TimeBucket("bucket", Bind((long)bucket.Width.TotalMilliseconds, SqlType.Integer));
            }

            var index = _query!.GroupBy.ToList().IndexOf(key);
            return _rollup!.Groups[index] ?? throw new NotSupportedException($"No column for {key}.");
        }

        // An aggregate of the query over the rows: their partial aggregates added up (a count of no rows is 0, as of no
        // events; a sum, minimum or maximum of none is NULL), an average as their sum over their numeric count. A query
        // of one row (no group keys) over no rows gives what the events give for none, where that may not be NULL.
        private SqlFragment RollupAggregate(Aggregate aggregate)
        {
            var reading = _rollup!.Aggregates[aggregate.ToString()];
            var state = RollupShape.StateColumn(reading.State);
            SqlFragment merged = reading.Function switch
            {
                AggregateFunction.Count => $"coalesce(sum({state}), 0)",
                AggregateFunction.Sum => $"sum({state})",
                AggregateFunction.Min => $"min({state})",
                AggregateFunction.Max => $"max({state})",
                AggregateFunction.Avg => $"(sum({state}) / {dialect.NullIfZero($"sum({RollupShape.StateColumn(reading.Count!.Value)})")})",
                _ => throw new NotSupportedException($"{aggregate} isn't read from a rollup."),
            };
            if (dialect.AggregatesOfNoRowsAreNull || reading.Function == AggregateFunction.Count || _query!.GroupBy.Count > 0
                || _rollupEvents is not { } events)
            {
                return merged;
            }

            var rollup = _rollup;
            _rollup = null;
            try
            {
                return $"CASE WHEN count(*) = 0 THEN (SELECT {Aggregate(aggregate)} FROM {events.Source} WHERE false) ELSE {merged} END";
            }
            finally
            {
                _rollup = rollup;
            }
        }
    }
}
