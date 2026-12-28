namespace TellTail.Query.Sql;

public static partial class SqlTranslator
{
    private sealed partial class Context
    {
        // While set, the time column a condition reads (@Timestamp, hour_of_day, day_of_week): a data point's start time,
        // for a WholeInterval's condition read at the start of the point's interval.
        private string? _time;

        // A WholeInterval (#433, see IntervalConditions): a gauge where the condition holds at its time; a delta sum or
        // histogram with a known start (after the epoch, before its time: ingest stores an unknown one as the epoch) where it
        // holds over [start_time, timestamp]; any point where it holds whatever the time. Nothing else: a cumulative point
        // holds everything since its series started (from before its stated start, with the unknown-start convention), so
        // only the last branch, true or false for its whole series, lets one through.
        private SqlFragment WholeInterval(WholeInterval whole)
        {
            if (target != TqlTarget.Metrics)
            {
                throw new NotSupportedException("A whole interval is a metric data point's.");
            }

            var condition = whole.Condition;
            var gauge = Bind(nameof(MetricType.Gauge), SqlType.String);
            var delta = $"type <> {Bind(nameof(MetricType.Gauge), SqlType.String)} AND temporality = {Bind("Delta", SqlType.String)} "
                + $"AND start_time > {Bind(DateTimeOffset.UnixEpoch, SqlType.Timestamp)} AND start_time < timestamp";
            return $"((type = {gauge} AND {Condition(condition)}) OR ({delta} AND {Normal(condition, Over)}) OR {Normal(condition, Always)})";
        }

        // The condition over [start_time, timestamp]: never true unless it holds at every instant of it (IntervalConditions).
        private SqlFragment Over(Predicate atom, bool negated)
        {
            switch (IntervalConditions.Classify(atom))
            {
                case TimeRead.None:
                    return Negated(atom, negated);
                case TimeRead.Hourly or TimeRead.Daily:
                    {
                        // A function of the hour and the day (and of what is fixed): within an hour (a day), only the hours
                        // (days) of the two ends.
                        var length = IntervalConditions.Classify(atom) == TimeRead.Hourly ? IntervalConditions.Hour : IntervalConditions.Day;
                        return $"({Negated(atom, negated)} AND {AtStart(() => Negated(atom, negated))} AND {dialect.IntervalAtMost("start_time", "timestamp", length)})";
                    }

                case TimeRead.Instant when atom is Comparison c:
                    {
                        var op = negated ? Complement(c.Operator) : c.Operator;
                        return Instant(c with { Operator = op });
                    }

                case TimeRead.Instant when atom is InList list:
                    {
                        // = each value (one of them), or != each (all of them).
                        var parts = list.Values.Select(v => Instant(new Comparison(
                            list.Property, list.Negated != negated ? ComparisonOperator.NotEqual : ComparisonOperator.Equal, v, list.Span)));
                        return $"({SqlFragment.Join(list.Negated != negated ? " AND " : " OR ", parts)})";
                    }

                default:
                    throw new NotSupportedException($"Unsupported time condition {atom.GetType().Name}.");
            }
        }

        // @Timestamp compared with a time over [start_time, timestamp]: a convex set of times (=, <, <=, >, >=) holds all
        // through when it holds at both ends; != L when the interval ends before L or starts after it. Stored times are
        // floored to the microsecond, so the interval may end up to a microsecond after timestamp: <= L at its end is
        // timestamp < L (L is to the microsecond, IntervalConditions.Precision). Each other test of a stored end holds for
        // any time within the microsecond after it too, but = L, which a delta (start_time < timestamp) never meets.
        private SqlFragment Instant(Comparison c) => c.Operator switch
        {
            ComparisonOperator.NotEqual =>
                $"({Comparison(c with { Operator = ComparisonOperator.LessThan })} OR {AtStart(() => Comparison(c with { Operator = ComparisonOperator.GreaterThan }))})",
            ComparisonOperator.LessThanOrEqual =>
                $"({Comparison(c with { Operator = ComparisonOperator.LessThan })} AND {AtStart(() => Comparison(c))})",
            _ => $"({Comparison(c)} AND {AtStart(() => Comparison(c))})",
        };

        // The condition whatever the time: every atom that reads it is false.
        private SqlFragment Always(Predicate atom, bool negated) =>
            IntervalConditions.Classify(atom) == TimeRead.None ? Negated(atom, negated) : "false";

        private SqlFragment Negated(Predicate atom, bool negated) => negated ? $"(NOT {Condition(atom)})" : Condition(atom);

        // The condition written with every not pushed down to its atoms (De Morgan), each atom (and whether a not is on it)
        // written by atom. A run of one operator is written flat, as Binary does.
        private SqlFragment Normal(Predicate predicate, Func<Predicate, bool, SqlFragment> atom)
        {
            var (node, negated) = Unwrap(predicate, false);
            if (node is not (AndPredicate or OrPredicate))
            {
                return atom(node, negated);
            }

            var and = node is AndPredicate != negated;
            var operands = new List<SqlFragment>();
            var pending = new Stack<(Predicate Node, bool Negated)>();
            Push(node, negated);
            while (pending.TryPop(out var next))
            {
                var (inner, innerNegated) = Unwrap(next.Node, next.Negated);
                if (inner is AndPredicate or OrPredicate && inner is AndPredicate != innerNegated == and)
                {
                    Push(inner, innerNegated);
                }
                else
                {
                    operands.Add(inner is AndPredicate or OrPredicate ? Normal(innerNegated ? new NotPredicate(inner, inner.Span) : inner, atom) : atom(inner, innerNegated));
                }
            }

            return $"({SqlFragment.Join(and ? " AND " : " OR ", operands)})";

            void Push(Predicate parent, bool parentNegated)
            {
                var (left, right) = parent switch
                {
                    AndPredicate a => (a.Left, a.Right),
                    OrPredicate o => (o.Left, o.Right),
                    _ => throw new InvalidOperationException(),
                };
                pending.Push((right, parentNegated));
                pending.Push((left, parentNegated));
            }
        }

        // Through nots (each flips whether the rest is negated) and an All-variable part (the side that runs).
        private static (Predicate Node, bool Negated) Unwrap(Predicate predicate, bool negated)
        {
            while (true)
            {
                switch (predicate)
                {
                    case NotPredicate not:
                        (predicate, negated) = (not.Operand, !negated);
                        break;
                    case AllVariablePart part:
                        predicate = part.Rest;
                        break;
                    default:
                        return (predicate, negated);
                }
            }
        }

        // What write gives with the time read at the data point's start.
        private SqlFragment AtStart(Func<SqlFragment> write)
        {
            var outer = _time;
            _time = "start_time";
            try
            {
                return write();
            }
            finally
            {
                _time = outer;
            }
        }

        // The operator that holds exactly where op doesn't (on values that are never null, as times aren't).
        private static ComparisonOperator Complement(ComparisonOperator op) => op switch
        {
            ComparisonOperator.Equal => ComparisonOperator.NotEqual,
            ComparisonOperator.NotEqual => ComparisonOperator.Equal,
            ComparisonOperator.LessThan => ComparisonOperator.GreaterThanOrEqual,
            ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThan,
            ComparisonOperator.GreaterThan => ComparisonOperator.LessThanOrEqual,
            ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThan,
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };
    }
}
