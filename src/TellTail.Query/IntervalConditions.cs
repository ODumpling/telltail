namespace TellTail.Query;

/// <summary>
/// How a filter on metric data points reads the time, for testing it over a point's whole interval
/// (<see cref="WholeInterval"/>, #433). The filter's <b>atoms</b> are the conditions under its <c>and</c>, <c>or</c> and
/// <c>not</c>. Each reads the time in one way at most (<see cref="Classify"/>):
/// <list type="bullet">
/// <item><see cref="TimeRead.Instant"/>: <c>@Timestamp</c> compared with a time literal, or <c>in</c> a list of them.</item>
/// <item><see cref="TimeRead.Hourly"/> / <see cref="TimeRead.Daily"/>: the time only through <c>hour_of_day(@Timestamp)</c>
/// (and <c>day_of_week</c>) / only through <c>day_of_week(@Timestamp)</c>, anywhere in the atom.</item>
/// </list>
/// </summary>
/// <remarks>
/// Over an interval <c>[s, e]</c>, with every <c>not</c> pushed down to the atoms (De Morgan, which holds in SQL's
/// three-valued logic too), a filter holds at every instant when: both sides of an <c>and</c> do (exact); either side of an
/// <c>or</c> does (sound: it may leave out an interval the two cover between them); a time-free atom holds (it reads only
/// what is fixed for the point); an instant atom whose set of times is convex (<c>=</c>, <c>&lt;</c>, <c>&lt;=</c>,
/// <c>&gt;</c>, <c>&gt;=</c>) holds at <c>s</c> and at <c>e</c> (exact); <c>t != L</c> is <c>e &lt; L or s &gt; L</c> (exact), an
/// <c>in</c> list the <c>or</c> of its <c>=</c>, a <c>not in</c> list the <c>and</c> of its <c>!=</c>; a calendar atom holds at
/// <c>s</c> and at <c>e</c> and <c>e - s</c> is at most an hour (a day, reading only <c>day_of_week</c>). That is exact:
/// <c>hour_of_day</c> and <c>day_of_week</c> are UTC, constant on each UTC hour <c>[k, k+1)</c>, and an interval no longer
/// than an hour that starts in hour <c>k</c> ends before <c>k+2</c>, so meets only the hours of <c>s</c> and <c>e</c>; the atom
/// is a function of those and of what is fixed, so takes only its values at <c>s</c> and <c>e</c>. Days alike.
/// By induction, that is never true unless the filter holds at every instant of <c>[s, e]</c>.
/// With every instant and calendar atom replaced by <c>false</c> instead, the same form is monotone in its atoms, so true
/// only when the filter holds whatever the time.
/// <para>Times are those stored, which the stores floor to the microsecond: a delta's stored <c>[s, e]</c> may stand for one
/// ending up to a microsecond after <c>e</c> (and starting up to one after <c>s</c>). With the filter's times to the
/// microsecond (<see cref="Precision"/>), each test above holds for the whole microsecond after a stored end, which stays in
/// the same UTC hour and day, but <c>e &lt;= L</c>, so that is tested as <c>e &lt; L</c>; <c>e = L</c> never holds with
/// <c>s &lt; e</c>. A gauge is an instant, taken at its stored time as an event is.</para>
/// </remarks>
public static class IntervalConditions
{
    /// <summary>What a filter reading the time in any other way is told.</summary>
    public const string Refused =
        "A metric filter can read the time only by comparing @Timestamp with a time (@Timestamp >= '2026-06-01T00:00:00Z'), or through hour_of_day(@Timestamp) and day_of_week(@Timestamp): then each data point is tested over its whole interval.";

    /// <summary>What a filter comparing @Timestamp with a time finer than the microsecond, or outside what the stores can
    /// compare with, is told: stores keep times to the microsecond, so the comparison couldn't be made exactly, and
    /// ClickHouse's times (nanoseconds) run from 1900 to 2262.</summary>
    public const string Precision =
        "A metric filter's times can be to the microsecond at most, from 1900 to 2261, as data points' times are stored.";

    // The times a metric filter may compare with (Precision): within ClickHouse's DateTime64(9), whole years.
    private static readonly DateTimeOffset s_first = new(1900, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset s_end = new(2262, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>How long an interval a <see cref="TimeRead.Hourly"/> atom is tested over by its ends.</summary>
    public static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>How long an interval a <see cref="TimeRead.Daily"/> atom is tested over by its ends.</summary>
    public static readonly TimeSpan Day = TimeSpan.FromDays(1);

    /// <summary>Whether <paramref name="filter"/> reads the time.</summary>
    /// <exception cref="TqlException">It reads the time in a way other than <see cref="TimeRead"/>'s, at that read.</exception>
    public static bool ReadsTime(Predicate filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var reads = false;
        foreach (var atom in Atoms(filter))
        {
            reads |= Classify(atom) != TimeRead.None;
        }

        return reads;
    }

    /// <summary>The filter's atoms: what is under its <c>and</c>, <c>or</c> and <c>not</c>.</summary>
    public static IEnumerable<Predicate> Atoms(Predicate filter)
    {
        var pending = new Stack<Predicate>();
        pending.Push(filter);
        while (pending.TryPop(out var next))
        {
            switch (next)
            {
                case AndPredicate a:
                    pending.Push(a.Right);
                    pending.Push(a.Left);
                    break;
                case OrPredicate o:
                    pending.Push(o.Right);
                    pending.Push(o.Left);
                    break;
                case NotPredicate n:
                    pending.Push(n.Operand);
                    break;
                case AllVariablePart p:
                    pending.Push(p.Rest);
                    break;
                default:
                    yield return next;
                    break;
            }
        }
    }

    /// <summary>How an atom (not an <c>and</c>, <c>or</c> or <c>not</c>) reads the time.</summary>
    /// <exception cref="TqlException">Any other way, at the read of <c>@Timestamp</c>.</exception>
    public static TimeRead Classify(Predicate atom)
    {
        ArgumentNullException.ThrowIfNull(atom);
        switch (atom)
        {
            case Comparison { Property: BuiltInProperty { Field: BuiltIn.Timestamp } property } c:
                return c.Value is TimestampLiteral time ? Exact(time) : throw new TqlException(Refused, property.Span);
            case InList { Property: BuiltInProperty { Field: BuiltIn.Timestamp } property } l:
                if (l.Values.Count == 0 || !l.Values.All(v => v is TimestampLiteral))
                {
                    throw new TqlException(Refused, property.Span);
                }

                foreach (var value in l.Values)
                {
                    Exact((TimestampLiteral)value);
                }

                return TimeRead.Instant;
        }

        var (hour, day) = (false, false);
        var pending = new Stack<TqlNode>();
        pending.Push(atom);
        while (pending.TryPop(out var next))
        {
            switch (next)
            {
                case FunctionCall { Function: TqlFunction.HourOfDay }:
                    // Its argument is @Timestamp (the parser sees to it), and the SQL reads the time column whatever it is.
                    hour = true;
                    continue;
                case FunctionCall { Function: TqlFunction.DayOfWeek }:
                    day = true;
                    continue;
                case BuiltInProperty { Field: BuiltIn.Timestamp } property:
                    throw new TqlException(Refused, property.Span);
                case NowLiteral now:
                    // Never in a policy's filter (it can't change with time); not a time to test an interval against either.
                    throw new TqlException(Refused, now.Span);
            }

            foreach (var child in TqlTree.Children(next))
            {
                pending.Push(child);
            }
        }

        return hour ? TimeRead.Hourly : day ? TimeRead.Daily : TimeRead.None;
    }

    // A time the stores can compare with exactly: they keep times to the microsecond (checked as written: past the 100 ns a
    // DateTimeOffset holds, the parser rounds), within the range both hold.
    private static TimeRead Exact(TimestampLiteral time) =>
        !time.Rounded && time.Value.UtcTicks % TimeSpan.TicksPerMicrosecond == 0 && time.Value >= s_first && time.Value < s_end
        ? TimeRead.Instant
        : throw new TqlException(Precision, time.Span);
}

/// <summary>How an atom of a metric filter reads the time (<see cref="IntervalConditions.Classify"/>).</summary>
public enum TimeRead
{
    /// <summary>Not at all: it holds or not for a whole point.</summary>
    None,

    /// <summary><c>@Timestamp</c> compared with time literals.</summary>
    Instant,

    /// <summary>Through <c>hour_of_day(@Timestamp)</c> (and maybe <c>day_of_week</c>): constant over each UTC hour.</summary>
    Hourly,

    /// <summary>Only through <c>day_of_week(@Timestamp)</c>: constant over each UTC day.</summary>
    Daily,
}
