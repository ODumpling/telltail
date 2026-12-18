using System.Globalization;
using System.Text;

namespace TellTail.Query.Rollups;

/// <summary>
/// What a rollup stores: for each bucket of <see cref="Interval"/> (fixed width, from the Unix epoch, as
/// <c>time()</c> buckets) and each combination of its <see cref="Keys"/> among the events its <see cref="Where"/>
/// selects, the partial aggregates (<see cref="States"/>) a query can add up again exactly: counts, sums, numeric counts,
/// minimums and maximums. Parsed from a definition's <c>select</c> query (<see cref="Parse"/>).
/// </summary>
/// <remarks>
/// A row holds its text and JSON keys in a list (<see cref="TextKeys"/>), its number keys in another
/// (<see cref="NumberKeys"/>) and its states in a third, each in the order this shape gives them; as SQL columns they
/// are <c>t0</c>.., <c>n0</c>.. and <c>v0</c>.. (<see cref="Columns"/>). The order follows from the definition's text
/// alone: stored rows are read back by it, so it never changes for a definition (<see cref="Signature"/> names it, and a
/// store whose rows were written in another layout rebuilds them).
/// </remarks>
public sealed class RollupShape
{
    /// <summary>The most group keys a rollup has: one fewer than a query, so a query can add <c>time()</c>.</summary>
    public const int MaxKeys = TqlParser.MaxGroupKeys - 1;

    /// <summary>The shortest interval: buckets of a minute.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    /// <summary>The longest interval: buckets of a day.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(1);

    private RollupShape(AggregateQuery query, TimeSpan interval, List<RollupKey> keys, List<RollupState> states)
    {
        Query = query;
        Interval = interval;
        Keys = keys;
        States = states;
        TextKeys = keys.Count(k => !k.Number);
        NumberKeys = keys.Count(k => k.Number);
        Signature = BuildSignature();
    }

    /// <summary>The definition as parsed.</summary>
    public AggregateQuery Query { get; }

    /// <summary>The bucket width: a whole number of minutes from <see cref="MinInterval"/> to <see cref="MaxInterval"/>.</summary>
    public TimeSpan Interval { get; }

    /// <summary>The events rolled up; null for every event.</summary>
    public Predicate? Where => Query.Where;

    /// <summary>The group keys, in the definition's order, each with where a row holds it.</summary>
    public IReadOnlyList<RollupKey> Keys { get; }

    /// <summary>The partial aggregates a row holds, in order: always <c>count(*)</c> first.</summary>
    public IReadOnlyList<RollupState> States { get; }

    /// <summary>How many keys a row holds as text (text and JSON keys).</summary>
    public int TextKeys { get; }

    /// <summary>How many keys a row holds as numbers.</summary>
    public int NumberKeys { get; }

    /// <summary>
    /// The layout of the rows this shape writes: its interval, filter, keys and states as text. Rows written under another
    /// signature can't be read with this shape.
    /// </summary>
    public string Signature { get; }

    /// <summary>
    /// The columns a row is read as: <c>bucket</c>, then the text keys <c>t0</c>.., the number keys <c>n0</c>.. and the
    /// states <c>v0</c>.., in that order.
    /// </summary>
    public IEnumerable<string> Columns =>
    [
        "bucket",
        .. Enumerable.Range(0, TextKeys).Select(i => TextColumn(i)),
        .. Enumerable.Range(0, NumberKeys).Select(i => NumberColumn(i)),
        .. Enumerable.Range(0, States.Count).Select(i => StateColumn(i)),
    ];

    /// <summary>
    /// The columns of stored rows from their lists (<paramref name="texts"/>, <paramref name="numbers"/>,
    /// <paramref name="values"/>; indexed from 1, as both stores index lists): <c>bucket, texts[1] AS t0, ...</c>.
    /// </summary>
    public string StoredColumns(string bucket, string texts, string numbers, string values)
    {
        var columns = new StringBuilder(bucket).Append(" AS bucket");
        for (var i = 0; i < TextKeys; i++)
        {
            columns.Append(CultureInfo.InvariantCulture, $", {texts}[{i + 1}] AS {TextColumn(i)}");
        }

        for (var i = 0; i < NumberKeys; i++)
        {
            columns.Append(CultureInfo.InvariantCulture, $", {numbers}[{i + 1}] AS {NumberColumn(i)}");
        }

        for (var i = 0; i < States.Count; i++)
        {
            columns.Append(CultureInfo.InvariantCulture, $", {values}[{i + 1}] AS {StateColumn(i)}");
        }

        return columns.ToString();
    }

    /// <summary>The text key columns as a list: <c>[t0, t1]</c> (<c>[]</c> with none).</summary>
    public string TextList => "[" + string.Join(", ", Enumerable.Range(0, TextKeys).Select(TextColumn)) + "]";

    /// <summary>The number key columns as a list: <c>[n0]</c> (<c>[]</c> with none).</summary>
    public string NumberList => "[" + string.Join(", ", Enumerable.Range(0, NumberKeys).Select(NumberColumn)) + "]";

    /// <summary>The state columns as a list: <c>[v0, v1, ...]</c>.</summary>
    public string StateList => "[" + string.Join(", ", Enumerable.Range(0, States.Count).Select(StateColumn)) + "]";

    internal static string TextColumn(int index) => "t" + index.ToString(CultureInfo.InvariantCulture);

    internal static string NumberColumn(int index) => "n" + index.ToString(CultureInfo.InvariantCulture);

    internal static string StateColumn(int index) => "v" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Why <paramref name="interval"/> can't be a rollup's, or null when it can: a whole number of minutes from
    /// <see cref="MinInterval"/> to <see cref="MaxInterval"/>.
    /// </summary>
    public static string? IntervalProblem(TimeSpan interval) =>
        interval < MinInterval || interval > MaxInterval || interval.Ticks % TimeSpan.TicksPerMinute != 0
            ? "The interval is a whole number of minutes, from 1m to 1d."
            : null;

    /// <summary>
    /// Parses a rollup's definition: a <c>select</c> of <c>count(*)</c>, <c>count(p)</c>, <c>sum</c>, <c>avg</c>,
    /// <c>min</c> and <c>max</c>, with an optional <c>where</c> (no <c>now()</c>) and up to <see cref="MaxKeys"/>
    /// <c>group by</c> keys (no <c>time()</c>: the interval is the rollup's bucket), and nothing else. Computed fields and
    /// dashboard variables can't be named (a <c>$name</c> or <c>{{name}}</c> is an error).
    /// </summary>
    /// <exception cref="TqlException">The query can't define a rollup; the exception says why and where.</exception>
    /// <exception cref="ArgumentException">The interval can't be a rollup's (<see cref="IntervalProblem"/>).</exception>
    public static RollupShape Parse(string text, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (IntervalProblem(interval) is { } problem)
        {
            throw new ArgumentException(problem, nameof(interval));
        }

        var whole = new TextSpan(0, text.Length);
        if (TqlParser.IsMetric(text) || !TqlParser.IsAggregate(text))
        {
            throw new TqlException("A rollup is defined by a select query: select count(*), ... [where ...] [group by ...].", whole);
        }

        var query = TqlParser.ParseAggregate(text);
        if (query.Pipeline is not null)
        {
            throw new TqlException("A rollup is defined by a select query, not a piped one.", whole);
        }

        if (query.Having is not null)
        {
            throw new TqlException("A rollup's query has no having: filter the rows when you query it.", query.Having.Span);
        }

        if (query.OrderBy.Count > 0)
        {
            throw new TqlException("A rollup's query has no order by: order the rows when you query it.", query.OrderBy[0].Span);
        }

        if (query.Limit is not null)
        {
            throw new TqlException("A rollup's query has no limit.", query.LimitSpan ?? whole);
        }

        if (query.Where is { } where && Find<NowLiteral>(where) is { } now)
        {
            throw new TqlException("A rollup's filter can't use now(): it would change as time passes.", now.Span);
        }

        var keys = new List<RollupKey>();
        int texts = 0, numbers = 0;
        foreach (var key in query.GroupBy)
        {
            if (key is TimeBucket)
            {
                throw new TqlException("Leave time() out: the rollup's interval is its time bucket, and queries group it by time() as they need.", key.Span);
            }

            if (key is PropertyGroup { Property: BuiltInProperty { Field: BuiltIn.Timestamp or BuiltIn.Id } })
            {
                throw new TqlException($"A rollup can't group by {key}: each event has its own, so it would keep a row per event.", key.Span);
            }

            if (keys.Count == MaxKeys)
            {
                throw new TqlException($"A rollup has at most {MaxKeys} group keys, so that queries can add time().", key.Span);
            }

            var number = key.Type == ColumnType.Number;
            keys.Add(new RollupKey(key, number, number ? numbers++ : texts++));
        }

        var states = new List<RollupState> { new(RollupStateKind.Count, null) };
        foreach (var aggregate in query.Aggregates)
        {
            switch (aggregate.Function)
            {
                case AggregateFunction.Count when aggregate.Argument is null:
                    break;
                case AggregateFunction.Count:
                    AddOnce(states, new RollupState(RollupStateKind.Count, aggregate.Argument));
                    break;
                case AggregateFunction.Sum or AggregateFunction.Avg or AggregateFunction.Min or AggregateFunction.Max:
                    foreach (var kind in NumberKinds)
                    {
                        AddOnce(states, new RollupState(kind, aggregate.Argument));
                    }

                    break;
                default:
                    throw new TqlException(
                        $"{aggregate} can't be rolled up: a rollup keeps counts, sums, minimums and maximums, which add up again exactly; "
                        + "count(distinct ...), percentile(), first() and last() don't.",
                        aggregate.Span);
            }
        }

        return new RollupShape(query, interval, keys, states);
    }

    // A numeric aggregate's states, in order: avg reads the sum and the numeric count.
    private static readonly RollupStateKind[] NumberKinds =
        [RollupStateKind.Sum, RollupStateKind.NumericCount, RollupStateKind.Min, RollupStateKind.Max];

    private static void AddOnce(List<RollupState> states, RollupState state)
    {
        if (!states.Any(s => s.Key == state.Key))
        {
            states.Add(state);
        }
    }

    /// <summary>The first node of type <typeparamref name="T"/> in <paramref name="node"/>, as it runs.</summary>
    internal static T? Find<T>(TqlNode node) where T : TqlNode
    {
        var pending = new Stack<TqlNode>([node]);
        while (pending.TryPop(out var next))
        {
            if (next is T found)
            {
                return found;
            }

            foreach (var child in TqlTree.Children(next))
            {
                pending.Push(child);
            }
        }

        return null;
    }

    private string BuildSignature()
    {
        var signature = new StringBuilder("v1;")
            .Append(((long)Interval.TotalSeconds).ToString(CultureInfo.InvariantCulture)).Append(';')
            .Append(Where?.ToString() ?? "").Append(';');
        foreach (var key in Keys)
        {
            signature.Append(key.Number ? "n:" : "t:").Append(key.Key).Append(';');
        }

        foreach (var state in States)
        {
            signature.Append(state.Key).Append(';');
        }

        return signature.ToString();
    }
}

/// <summary>A rollup's group key and where its rows hold it: number key <see cref="Index"/>, or text key <see cref="Index"/>.</summary>
public sealed record RollupKey(GroupKey Key, bool Number, int Index)
{
    /// <summary>The key's column in rows as read (<c>t0</c>, <c>n1</c>, ...).</summary>
    public string Column => Number ? RollupShape.NumberColumn(Index) : RollupShape.TextColumn(Index);
}

/// <summary>What a partial aggregate holds per bucket and group.</summary>
public enum RollupStateKind
{
    /// <summary><c>count(*)</c>, or <c>count(p)</c> of the argument.</summary>
    Count,

    /// <summary>The sum of the argument's numeric values; null when there are none.</summary>
    Sum,

    /// <summary>How many numeric values the argument has (what <c>avg</c> divides by).</summary>
    NumericCount,

    /// <summary>The smallest numeric value; null when there are none.</summary>
    Min,

    /// <summary>The largest numeric value; null when there are none.</summary>
    Max,
}

/// <summary>A partial aggregate a rollup stores: <see cref="Kind"/> of <see cref="Argument"/> (null: of every event).</summary>
public sealed record RollupState(RollupStateKind Kind, Operand? Argument)
{
    /// <summary>The state as text, to match it: <c>count(*)</c>, <c>count(Elapsed)</c>, <c>sum(Bytes / 1024)</c>, <c>ncount(Elapsed)</c>, ...</summary>
    public string Key => Kind switch
    {
        RollupStateKind.Count => new Aggregate(AggregateFunction.Count, Argument, null, default).ToString(),
        RollupStateKind.Sum => $"sum({Argument!.ToColumnText()})",
        RollupStateKind.NumericCount => $"ncount({Argument!.ToColumnText()})",
        RollupStateKind.Min => $"min({Argument!.ToColumnText()})",
        _ => $"max({Argument!.ToColumnText()})",
    };
}
