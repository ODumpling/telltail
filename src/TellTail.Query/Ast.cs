using System.Globalization;
using System.Text.Json.Serialization;

namespace TellTail.Query;

/// <summary>A range of the query text, in UTF-16 code units (the same offsets as a JavaScript string).</summary>
public readonly record struct TextSpan(int Start, int Length)
{
    public int End => Start + Length;

    public static TextSpan Between(TextSpan first, TextSpan last) => new(first.Start, last.End - first.Start);
}

/// <summary>A node of the typed TQL syntax tree. <see cref="object.ToString"/> prints it back as fully parenthesized TQL.</summary>
public abstract record TqlNode(TextSpan Span);

/// <summary>A node that is true or false for an event; the root of every filter.</summary>
public abstract record Predicate(TextSpan Span) : TqlNode(Span);

public sealed record AndPredicate(Predicate Left, Predicate Right, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"({Left} and {Right})";
}

public sealed record OrPredicate(Predicate Left, Predicate Right, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"({Left} or {Right})";
}

public sealed record NotPredicate(Predicate Operand, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"(not {Operand})";
}

/// <summary>
/// <c>property op value</c>. The parser puts the property on the left (flipping <c>500 &lt; Elapsed</c>)
/// and only builds comparisons whose value type suits the property.
/// </summary>
/// <remarks>
/// Semantics shared by every backend: a comparison is false (never unknown) when the property is missing
/// or holds a value of another type than the literal, e.g. <c>Elapsed &gt; 500</c> only matches numeric
/// <c>Elapsed</c> values and <c>Elapsed = '500'</c> only string ones. Numbers compare as 64-bit floating point,
/// so integers beyond 2^53 are approximate. <c>!=</c> is exactly <c>not (... = ...)</c>,
/// so it also matches events without the property. <c>= null</c> matches a missing or null property.
/// <c>@Level</c> orders by severity (Verbose &lt; Debug &lt; Information &lt; Warning &lt; Error &lt; Fatal), so
/// <c>@Level &gt;= 'Warning'</c> is warnings and worse. The value must be one of those names; a stored level outside
/// that scale never satisfies an ordering.
/// </remarks>
public sealed record Comparison(Property Property, ComparisonOperator Operator, Literal Value, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"({Property} {Operator.Symbol()} {Value})";
}

/// <summary>
/// <c>property like 'pattern'</c>, <c>property ci_contains 'text'</c> or <c>property matches 'regex'</c>: text
/// matching on a text built-in or a string attribute (false for a missing or non-string value, like
/// <see cref="Comparison"/>). Bare quoted text (<c>'timeout'</c>) is parsed as <c>@Message ci_contains 'timeout'</c>.
/// </summary>
/// <remarks>
/// <c>like</c> is case-sensitive and matches the whole value; in its pattern <c>%</c> matches any run of
/// characters (including none) and every other character, <c>_</c> and <c>\</c> included, matches itself.
/// <c>ci_contains</c> is a case-insensitive substring match with no wildcards.
/// <c>matches</c> is true when the regular expression matches anywhere in the value (anchor it with <c>^</c> and
/// <c>$</c>); the parser only accepts patterns <see cref="TqlRegex"/> supports.
/// </remarks>
public sealed record TextMatch(Property Property, TextMatchOperator Operator, StringLiteral Pattern, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"({Property} {Operator.Keyword()} {Pattern})";
}

/// <summary>
/// <c>property in [value, ...]</c> or <c>property not in [value, ...]</c>: exactly
/// <c>property = value or property = ...</c>, negated for <c>not in</c>, so each value follows <see cref="Comparison"/>'s
/// rules for <c>=</c> (a missing or differently typed value never equals one; <c>null</c> matches a missing or null
/// property). The parser types each value for the property as it would for <c>=</c> and allows at most
/// <see cref="TqlParser.MaxListLength"/> of them.
/// </summary>
public sealed record InList(Property Property, IReadOnlyList<Literal> Values, bool Negated, TextSpan Span) : Predicate(Span)
{
    /// <summary>The equality each value stands for; the list is true when any of them is (false when <see cref="Negated"/>).</summary>
    public IEnumerable<Comparison> Comparisons => Values.Select(v => new Comparison(Property, ComparisonOperator.Equal, v, v.Span));

    public override string ToString() => $"({Property} {(Negated ? "not in" : "in")} [{string.Join(", ", Values)}])";
}

public enum TextMatchOperator
{
    Like,
    CiContains,
    Matches,
}

public static class TextMatchOperatorExtensions
{
    /// <summary>The operator as written in TQL.</summary>
    public static string Keyword(this TextMatchOperator op) => op switch
    {
        TextMatchOperator.Like => "like",
        TextMatchOperator.CiContains => "ci_contains",
        TextMatchOperator.Matches => "matches",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };
}

/// <summary><c>has(property)</c>: the property is present and not null; exactly <c>property != null</c>.</summary>
public sealed record HasPredicate(Property Property, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"has({Property})";
}

public enum ComparisonOperator
{
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual,
}

public static class ComparisonOperatorExtensions
{
    public static string Symbol(this ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "=",
        ComparisonOperator.NotEqual => "!=",
        ComparisonOperator.LessThan => "<",
        ComparisonOperator.LessThanOrEqual => "<=",
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.GreaterThanOrEqual => ">=",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    /// <summary>The operator that keeps the meaning when its operands swap sides (<c>a &lt; b</c> ⇔ <c>b &gt; a</c>).</summary>
    public static ComparisonOperator Flip(this ComparisonOperator op) => op switch
    {
        ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
        ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
        ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
        ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
        _ => op,
    };

    public static bool IsOrdering(this ComparisonOperator op) => op is not (ComparisonOperator.Equal or ComparisonOperator.NotEqual);
}

/// <summary>Something compared: a property or a literal.</summary>
public abstract record Operand(TextSpan Span) : TqlNode(Span);

/// <summary>
/// An event field: a built-in (<c>@Level</c>), an attribute (<c>Elapsed</c>, <c>Http.Request.Path</c>,
/// <c>`http.method`</c>) or a resource attribute (<c>@Resource.service.version</c>).
/// </summary>
public abstract record Property(TextSpan Span) : Operand(Span);

public sealed record BuiltInProperty(BuiltIn Field, TextSpan Span) : Property(Span)
{
    public override string ToString() => "@" + Field;
}

/// <summary>
/// An attribute addressed by its key path: <c>a.b.c</c> is key <c>c</c> of object <c>b</c> of attribute <c>a</c>;
/// <c>`a.b`.c</c> is key <c>c</c> of attribute <c>a.b</c>.
/// </summary>
public sealed record AttributeProperty(IReadOnlyList<string> Path, TextSpan Span) : Property(Span)
{
    public override string ToString() => string.Join('.', Path.Select((key, i) => TqlNames.Quote(key, first: i == 0)));
}

/// <summary>
/// <c>@Resource.key</c>: a resource attribute (e.g. OTLP <c>service.version</c>; the text after <c>@Resource.</c>, dots
/// included, is the key). Resource values are always text, so only string comparisons and text matches can be true.
/// </summary>
public sealed record ResourceProperty(string Key, TextSpan Span) : Property(Span)
{
    public override string ToString() =>
        "@Resource." + (Key.Split('.') is var keys && keys.All(k => TqlNames.Quote(k, first: false) == k) ? Key : TqlNames.Quote(Key));
}

/// <summary>How property names are written in TQL.</summary>
public static class TqlNames
{
    private static readonly string[] Keywords = ["and", "or", "not", "true", "false", "null"];

    /// <summary>
    /// A path segment as TQL: bare when it is a plain name (letters, digits, <c>_</c>, not starting with a digit, and,
    /// as the <paramref name="first"/> segment, not a keyword), else backtick-quoted.
    /// </summary>
    public static string Quote(string key, bool first = true)
    {
        ArgumentNullException.ThrowIfNull(key);
        var plain = key.Length > 0 && (key[0] == '_' || char.IsLetter(key[0])) && key.All(c => c == '_' || char.IsLetterOrDigit(c))
            && !(first && Keywords.Contains(key, StringComparer.OrdinalIgnoreCase));
        return plain ? key : "`" + key.Replace("`", "``", StringComparison.Ordinal) + "`";
    }
}

/// <summary>Built-in event fields, mapped to columns rather than attributes. Names are case-insensitive in queries.</summary>
public enum BuiltIn
{
    /// <summary>Canonical level name (text; ordering compares severity).</summary>
    Level,

    /// <summary>Rendered message (text).</summary>
    Message,

    /// <summary>Message template before rendering (text).</summary>
    MessageTemplate,

    /// <summary>When the event happened; compared with an ISO 8601 date/time string.</summary>
    Timestamp,

    /// <summary>Exception text (text, may be missing).</summary>
    Exception,

    /// <summary>Trace id (text, may be missing).</summary>
    TraceId,

    /// <summary>Span id (text, may be missing).</summary>
    SpanId,

    /// <summary>Emitting service (text, may be missing).</summary>
    Service,

    /// <summary>Deployment environment (text, may be missing).</summary>
    Environment,

    /// <summary>Event type: the 32-bit hash of the message template, compared with a number.</summary>
    EventType,

    /// <summary>Event id: a UUID, compared with a UUID string.</summary>
    Id,

    /// <summary>Span name (text; spans only).</summary>
    Name,

    /// <summary>Span kind, a <c>SpanKinds</c> name (text; spans only).</summary>
    Kind,

    /// <summary>Span status: Unset, Ok or Error (text; spans only).</summary>
    Status,

    /// <summary>Span duration in milliseconds, compared with a number (spans only).</summary>
    Duration,
}

/// <summary>What a filter runs against: each target has its own built-ins (see <see cref="BuiltInExtensions.AppliesTo"/>).</summary>
public enum TqlTarget
{
    Events,
    Spans,
}

public static class BuiltInExtensions
{
    /// <summary>Canonical level names, lowest severity first; ordering comparisons on <c>@Level</c> follow this order.</summary>
    public static IReadOnlyList<string> LevelsBySeverity => Levels;

    private static readonly string[] Levels = ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];

    /// <summary>Position of a canonical level name in <see cref="LevelsBySeverity"/> (Verbose = 0); -1 for any other value.</summary>
    public static int Severity(string level) => Array.IndexOf(Levels, level);

    /// <summary>Whether the built-in holds text, so <c>like</c>, <c>ci_contains</c> and <c>matches</c> apply to it.</summary>
    public static bool IsText(this BuiltIn field) => field is not (BuiltIn.Timestamp or BuiltIn.EventType or BuiltIn.Id or BuiltIn.Duration);

    /// <summary>
    /// Whether a filter on <paramref name="target"/> can name the built-in. Both: <c>@Timestamp</c> (a span's start),
    /// <c>@TraceId</c>, <c>@SpanId</c>, <c>@Service</c>, <c>@Environment</c>.
    /// </summary>
    public static bool AppliesTo(this BuiltIn field, TqlTarget target) => field switch
    {
        BuiltIn.Timestamp or BuiltIn.TraceId or BuiltIn.SpanId or BuiltIn.Service or BuiltIn.Environment => true,
        BuiltIn.Name or BuiltIn.Kind or BuiltIn.Status or BuiltIn.Duration => target == TqlTarget.Spans,
        _ => target == TqlTarget.Events,
    };

    /// <summary>Canonical span status names, for <c>@Status</c> comparisons and autocomplete.</summary>
    public static IReadOnlyList<string> SpanStatuses { get; } = ["Unset", "Ok", "Error"];

    /// <summary>Canonical span kind names, for <c>@Kind</c> comparisons and autocomplete.</summary>
    public static IReadOnlyList<string> SpanKinds { get; } = ["Unspecified", "Internal", "Server", "Client", "Producer", "Consumer"];
}

public abstract record Literal(TextSpan Span) : Operand(Span);

public sealed record StringLiteral(string Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => $"'{Value.Replace("'", "''", StringComparison.Ordinal)}'";
}

public sealed record NumberLiteral(double Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => Value.ToString("R", CultureInfo.InvariantCulture);
}

public sealed record BooleanLiteral(bool Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => Value ? "true" : "false";
}

public sealed record NullLiteral(TextSpan Span) : Literal(Span)
{
    public override string ToString() => "null";
}

/// <summary>A string literal compared with <c>@Id</c>, parsed as a UUID.</summary>
public sealed record UuidLiteral(Guid Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => $"'{Value:D}'";
}

/// <summary>A string literal compared with <c>@Timestamp</c>, parsed as an ISO 8601 date/time (UTC unless it has an offset).</summary>
public sealed record TimestampLiteral(DateTimeOffset Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => $"'{Value.UtcDateTime:O}'";
}

/// <summary>
/// <c>select aggregate, ... [where filter] [group by key, ...]</c>: one row per group with one column per group key
/// (in order) then one per aggregate (in order). Without <c>group by</c> there is exactly one row.
/// </summary>
public sealed record AggregateQuery(
    IReadOnlyList<Aggregate> Aggregates, Predicate? Where, IReadOnlyList<GroupKey> GroupBy, TextSpan Span) : TqlNode(Span)
{
    /// <summary>The time bucket key, if the query groups by <c>time(...)</c>.</summary>
    public TimeBucket? TimeBucket => GroupBy.OfType<TimeBucket>().FirstOrDefault();

    /// <summary>The result columns: group keys then aggregates, named by their TQL text.</summary>
    public IReadOnlyList<ResultColumn> Columns =>
    [
        .. GroupBy.Select(g => new ResultColumn(g.ToString()!, g.Type, ColumnKind.Group)),
        .. Aggregates.Select(a => new ResultColumn(a.ToString(), ColumnType.Number, ColumnKind.Aggregate)),
    ];

    public override string ToString() =>
        "select " + string.Join(", ", Aggregates)
        + (Where is null ? "" : $" where {Where}")
        + (GroupBy.Count == 0 ? "" : " group by " + string.Join(", ", GroupBy));
}

public enum AggregateFunction
{
    /// <summary><c>count(*)</c>: events; <c>count(p)</c>: events where <c>p</c> is present and not null.</summary>
    Count,

    /// <summary><c>count(distinct p)</c>: distinct non-null values of <c>p</c>.</summary>
    CountDistinct,

    Sum,
    Avg,
    Min,
    Max,

    /// <summary><c>percentile(p, n)</c>: the n-th percentile (0-100), interpolated between values.</summary>
    Percentile,
}

/// <summary>
/// An aggregate over the matching events of a group. Numeric aggregates (sum, avg, min, max, percentile) only see
/// numeric values of their attribute (strings and other types are skipped, as in <see cref="Comparison"/>) and are
/// null when there are none. <see cref="object.ToString"/> is the result column's name.
/// </summary>
/// <param name="Argument">The property; null for <c>count(*)</c>.</param>
/// <param name="Percentile">For <see cref="AggregateFunction.Percentile"/>: 0-100.</param>
public sealed record Aggregate(AggregateFunction Function, Property? Argument, double? Percentile, TextSpan Span) : TqlNode(Span)
{
    public override string ToString() => Function switch
    {
        AggregateFunction.Count => $"count({(Argument is null ? "*" : Argument.ToString())})",
        AggregateFunction.CountDistinct => $"count(distinct {Argument})",
        AggregateFunction.Percentile => $"percentile({Argument}, {Percentile!.Value.ToString("R", CultureInfo.InvariantCulture)})",
        _ => $"{Function.ToString().ToLowerInvariant()}({Argument})",
    };
}

/// <summary>A <c>group by</c> key. <see cref="object.ToString"/> is the result column's name.</summary>
public abstract record GroupKey(TextSpan Span) : TqlNode(Span)
{
    public abstract ColumnType Type { get; }
}

/// <summary>A column of an aggregate result.</summary>
public sealed record ResultColumn(string Name, ColumnType Type, ColumnKind Kind);

/// <summary>Whether a result column is a group key or an aggregate. Serialized as lower-case text.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ColumnKind>))]
public enum ColumnKind
{
    [JsonStringEnumMemberName("group")]
    Group,

    [JsonStringEnumMemberName("aggregate")]
    Aggregate,
}

/// <summary>What a result column holds. Serialized as lower-case text.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ColumnType>))]
public enum ColumnType
{
    /// <summary>A time bucket's start, UTC.</summary>
    [JsonStringEnumMemberName("time")]
    Time,

    /// <summary>Text (a text built-in); null when missing.</summary>
    [JsonStringEnumMemberName("string")]
    String,

    /// <summary>A number; null when there is nothing to aggregate.</summary>
    [JsonStringEnumMemberName("number")]
    Number,

    /// <summary>An attribute's JSON value (string, number, boolean, object or array); null when missing or null.</summary>
    [JsonStringEnumMemberName("json")]
    Json,
}

/// <summary>
/// <c>time(5m)</c>: fixed-width buckets of <c>@Timestamp</c>; the column holds each bucket's start (UTC).
/// Units: ms, s, m, h, d.
/// </summary>
public sealed record TimeBucket(TimeSpan Width, TextSpan Span) : GroupKey(Span)
{
    public override ColumnType Type => ColumnType.Time;

    public override string ToString() => $"time({FormatWidth(Width)})";

    private static string FormatWidth(TimeSpan width)
    {
        foreach (var (unit, size) in new[] { ("d", TimeSpan.FromDays(1)), ("h", TimeSpan.FromHours(1)), ("m", TimeSpan.FromMinutes(1)), ("s", TimeSpan.FromSeconds(1)) })
        {
            if (width.Ticks % size.Ticks == 0)
            {
                return (width.Ticks / size.Ticks).ToString(CultureInfo.InvariantCulture) + unit;
            }
        }

        return width.ToString("c", CultureInfo.InvariantCulture);
    }
}

/// <summary>Groups by a property's value; events without it form one group whose key is null.</summary>
public sealed record PropertyGroup(Property Property, TextSpan Span) : GroupKey(Span)
{
    public override ColumnType Type => Property switch
    {
        BuiltInProperty { Field: BuiltIn.EventType } => ColumnType.Number,
        BuiltInProperty or ResourceProperty => ColumnType.String,
        _ => ColumnType.Json,
    };

    public override string ToString() => Property.ToString()!;
}
