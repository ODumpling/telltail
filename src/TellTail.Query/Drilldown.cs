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
/// is <c>key = null</c> (or, for a number expression, which also has no value when it overflows, <see cref="Nulls"/>),
/// and a value of one JSON type matches only that type (200 and '200' are two groups and two filters). A key that can't
/// be written as a comparison (<see cref="Keys"/> null) and a value no literal holds (an object or array) are left out,
/// so the filter is wider than the group. <c>now()</c> in the <see cref="Where"/> and the <see cref="Keys"/> is written
/// as the instant the query ran (<see cref="Now"/>; see <see cref="Of(AggregateQuery, ComputedFields?, DateTimeOffset?, Predicate?)"/>),
/// so a row opened later still means the events it counted. A computed field defined with <c>now()</c> prints as
/// <c>$name</c>, which would read <c>now()</c> again when opened: as a key it is left out, and in the where there is no
/// drilldown.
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

    /// <summary>
    /// For each result column, the filter for its group of no value where that isn't <c>key = null</c>; null when it is
    /// (and the whole list null, left out of the JSON, when it is for every column). A number expression's group of no
    /// value also holds the events where it overflows to infinity (results hold none), which <c>key = null</c> doesn't
    /// match: <c>(key = null or key &gt; 1.7976931348623157E+308 or key &lt; -1.7976931348623157E+308)</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string?>? Nulls { get; init; }

    /// <summary>
    /// For each result column, whether it is a group key left out of <see cref="Keys"/> because it has a computed field
    /// defined with <c>now()</c>, which, printed as <c>$name</c>, would read <c>now()</c> again when opened (rather than
    /// because no comparison stands for it); null (left out of the JSON) when no column is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<bool>? ReadsNow { get; init; }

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
    /// The instant the query ran at (its <c>now()</c>, <see cref="Instant"/>): the end of a range that has none (all
    /// time, or only a start; see <see cref="To"/>), so a row opened later doesn't take in events newer than it counted.
    /// Null when not given.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(UtcInstantConverter))]
    public DateTimeOffset? Now { get; init; }

    /// <summary>The start of the range the result ran over (inclusive); null for none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(UtcInstantConverter))]
    public DateTimeOffset? From { get; init; }

    /// <summary>
    /// The end of the range the result ran over (exclusive): the one given, else <see cref="Now"/> (a query without an
    /// end runs up to the instant it ran, so events stamped later aren't counted, and its rows open over what they
    /// counted), or its start when that is later (an empty range, never a reversed one). Null when the range was left
    /// open (the request's <c>openEnd</c>): it took in events stamped after now too.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(UtcInstantConverter))]
    public DateTimeOffset? To { get; init; }

    /// <summary>
    /// The instant a query runs at, from the clock: in UTC, rounded up to the millisecond, so a browser (which keeps
    /// milliseconds) ends a range at it exactly, and drops no event in its last fraction of a millisecond.
    /// </summary>
    public static DateTimeOffset Instant(DateTimeOffset clock)
    {
        var ticks = clock.UtcTicks;
        var past = ticks % TimeSpan.TicksPerMillisecond;
        return new DateTimeOffset(past == 0 ? ticks : ticks - past + TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    /// <summary>
    /// Whether the selected signals are written into <see cref="Where"/> (as they ran, a signal's <c>now()</c> as
    /// <see cref="Now"/>), so a row opens without them; otherwise (false, left out of the JSON) it opens with the same
    /// signals, which hold the same events whenever they are read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SignalsInWhere { get; init; }

    /// <summary>
    /// The drilldown of an event aggregate query as run, or null when its <c>where</c> can't be written out as a filter
    /// (an <c>if</c> kept on a dashboard variable set to All prints with the variable, see <see cref="AllVariableCondition"/>;
    /// a computed field defined with <c>now()</c>, which would be read again): opening a row with other than its
    /// <c>where</c> would show events it doesn't count.
    /// </summary>
    /// <param name="computed">The computed fields the query was parsed with.</param>
    /// <param name="now">The instant the query ran at (its <c>now()</c>), written into the where and keys in place of <c>now()</c>.</param>
    /// <param name="signals">
    /// The selected signals' filter, ANDed with the query's where when it ran. One that uses <c>now()</c> (directly or in
    /// a computed field) means other events when read again later, so it is written into the where as it ran
    /// (<see cref="SignalsInWhere"/>); otherwise the row opens with the signals as they are.
    /// </param>
    public static Drilldown? Of(AggregateQuery query, ComputedFields? computed = null, DateTimeOffset? now = null, Predicate? signals = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        var signalsInWhere = signals is not null && UsesNow(signals);
        var filter = !signalsInWhere ? query.Where : query.Where is null ? signals : new AndPredicate(signals!, query.Where, query.Where.Span);
        if ((filter is not null && ComputedUsesNow(filter))
            || !TryWhere(filter, now, text => TqlParser.Parse(text, TqlTarget.Events, computed), out var where))
        {
            return null;
        }

        var (keys, nulls, readsNow) = GroupKeys(query.GroupBy, query.Aggregates.Count, TqlTarget.Events, computed, now);
        return new Drilldown
        {
            Where = where,
            Keys = keys,
            Nulls = nulls,
            ReadsNow = readsNow,
            Bucket = Milliseconds(query.TimeBucket),
            Now = now,
            SignalsInWhere = signalsInWhere,
        };
    }

    /// <summary>The drilldown of a metric query as run, or null when its <c>where</c> or group keys don't print to parse again.</summary>
    /// <param name="query">The query.</param>
    /// <param name="now">The instant the query ran at (its <c>now()</c>), written into the where in place of <c>now()</c>.</param>
    public static Drilldown? Of(MetricQuery query, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        var metric = "metric " + query.AggregateName;
        var groupBy = query.GroupBy.Count == 0 ? null : string.Join(", ", query.GroupBy.Select(g => Print(g, now)));
        var tail = groupBy is null ? "" : " group by " + groupBy;
        if (!TryWhere(query.Where, now, text => TqlParser.ParseMetric($"{metric} where {text}{tail}"), out var where)
            || !Parses(() => TqlParser.ParseMetric(metric + tail)))
        {
            return null;
        }

        // One value column after the keys; no computed fields (they are events').
        var (keys, nulls, _) = GroupKeys(query.GroupBy, 1, TqlTarget.Metrics, null, now);
        return new Drilldown
        {
            Where = where,
            Keys = keys,
            Nulls = nulls,
            Bucket = Milliseconds(query.GroupBy.OfType<TimeBucket>().FirstOrDefault()),
            Metric = metric,
            GroupBy = groupBy,
            Now = now,
        };
    }

    // Keys, Nulls and ReadsNow for the group columns, then `values` value columns (none: null for Nulls and ReadsNow).
    private static (string?[] Keys, string?[]? Nulls, bool[]? ReadsNow) GroupKeys(
        IReadOnlyList<GroupKey> groups, int values, TqlTarget target, ComputedFields? computed, DateTimeOffset? now)
    {
        var keys = new string?[groups.Count + values];
        var nulls = new string?[keys.Length];
        var readsNow = new bool[keys.Length];
        for (var i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            var key = Key(group, target, computed, now);
            readsNow[i] = KeyOperand(group) is { } operand && ComputedUsesNow(operand);
            var nullFilter = key is not null && Overflows(group) ? $"({key} = null or {key} > {MaxDouble} or {key} < -{MaxDouble})" : null;

            // (It always parses where key = null does; if it didn't, the key would be left out rather than miss events.)
            keys[i] = nullFilter is null || Parses(() => TqlParser.Parse(nullFilter, target, computed)) ? key : null;
            nulls[i] = keys[i] is null ? null : nullFilter;
        }

        return (keys, nulls.Any(n => n is not null) ? nulls : null, readsNow.Contains(true) ? readsNow : null);
    }

    private static long? Milliseconds(TimeBucket? bucket) => bucket is null ? null : (long)bucket.Width.TotalMilliseconds;

    // A node as TQL, with now() written as the instant the query ran when there is one.
    private static string Print(TqlNode node, DateTimeOffset? now) => now is { } at ? node.ToQueryText(at) : node.ToQueryText();

    // The where printed to parse again: flat, and without the pair around an and run or a single comparison (or the
    // like), which an appended "and x = 1" can follow as is; an or or a not keeps its pair, so the and can't split it.
    private static bool TryWhere(Predicate? predicate, DateTimeOffset? now, Action<string> parse, out string? where)
    {
        where = null;
        if (predicate is null)
        {
            return true;
        }

        var text = Print(predicate, now);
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

    // The key as TQL to compare with a value (now() written as the instant the query ran), when "key = null" parses
    // back to a comparison on that same key (so "key = value" does too, for any value the group can have: the parser
    // types a literal for the key as it would in a filter, and every key value is one of its types). Not a key with a
    // computed field defined with now(): $name would read now() again when opened.
    private static string? Key(GroupKey key, TqlTarget target, ComputedFields? computed, DateTimeOffset? now)
    {
        var operand = KeyOperand(key);
        if (operand is null || ComputedUsesNow(operand))
        {
            return null;
        }

        var text = Print(operand, now);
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
        return left is not null && Print(left, now) == text ? text : null;
    }

    private static Operand? KeyOperand(GroupKey key) => key switch
    {
        PropertyGroup p => p.Property,
        ExpressionGroup e => e.Expression,
        _ => null,
    };

    // Whether the node uses now(), directly or in a computed field's definition.
    private static bool UsesNow(TqlNode node) => Nodes(node).Any(n => n is NowLiteral);

    // Whether the node has a computed field defined with now(): printed as $name, it reads now() again when opened.
    private static bool ComputedUsesNow(TqlNode node) =>
        Nodes(node).Any(n => n is ComputedProperty c && UsesNow(c.Value));

    // The node and every node under it, each once (a computed field's definition is one object wherever it is used,
    // so a walk that didn't skip what it has seen could visit it once per path to it).
    private static IEnumerable<TqlNode> Nodes(TqlNode root)
    {
        var seen = new HashSet<TqlNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<TqlNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (!seen.Add(node))
            {
                continue;
            }

            yield return node;
            foreach (var child in Children(node))
            {
                pending.Push(child);
            }
        }
    }

    // The nodes a filter or expression is made of, as it runs: an if's condition partly on an All variable is its
    // Rest (one of its sides, so walking both as well would visit each level twice, 2^n nodes for a run of n).
    private static IEnumerable<TqlNode> Children(TqlNode node) => node switch
    {
        AndPredicate a => [a.Left, a.Right],
        OrPredicate o => [o.Left, o.Right],
        NotPredicate n => [n.Operand],
        AllVariableCondition => [],
        AllVariablePart p => [p.Rest],
        Comparison c => [c.Property, c.Value],
        TextMatch m => [m.Property],
        InList l => [l.Property, .. l.Values],
        ValueComparison v => [v.Left, v.Right],
        HasPredicate h => [h.Property],
        ArrayMatch m => [m.Array, m.Condition],
        TextTest t => [t.Text, t.Affix],
        ElementProperty e => [e.Array],
        ComputedProperty c => [c.Value],
        Arithmetic a => [a.Left, a.Right],
        Negation n => [n.Operand],
        Conditional c => [c.Condition, c.Then, c.Else],
        FunctionCall f => f.Arguments,
        _ => [],
    };

    // The largest finite double: a number expression past it (either way) is infinite, a group of no value.
    private static readonly string MaxDouble = double.MaxValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    // Whether the key is a number expression (or a computed field defined as one) that can overflow: its group of no
    // value holds its NaN and ±infinity too (results hold neither), where "key = null" holds for NaN but not infinity.
    private static bool Overflows(GroupKey group) => group switch
    {
        ExpressionGroup e => e.Expression.Types() == ValueTypes.Number && MayOverflow(e.Expression),
        PropertyGroup { Property: ComputedProperty { Alias: null } c } => c.Value.Types() == ValueTypes.Number && MayOverflow(c.Value),
        _ => false,
    };

    // Arithmetic can overflow (attributes, columns, literals and functions are finite). Narrower than SqlTranslator's
    // MayBeInfinite on purpose: that one guards reads of any number, while a stored number is always finite (ingest
    // clamps 1e400 and the like), so only arithmetic on finite numbers can reach infinity here.
    private static bool MayOverflow(Operand operand) => operand switch
    {
        Arithmetic => true,
        Negation n => MayOverflow(n.Operand),
        Conditional c => MayOverflow(c.Then) || MayOverflow(c.Else),
        ComputedProperty c => MayOverflow(c.Value),
        _ => false,
    };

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

    // An instant as ISO 8601 in UTC (2026-12-03T10:00:00.124Z), as the browser writes one.
    private sealed class UtcInstantConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
            reader.GetDateTimeOffset();

        public override void Write(System.Text.Json.Utf8JsonWriter writer, DateTimeOffset value, System.Text.Json.JsonSerializerOptions options) =>
            writer.WriteStringValue(value.UtcDateTime);
    }
}
