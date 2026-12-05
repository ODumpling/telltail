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

/// <summary>
/// <c>left op right</c> where at least one side is more than a property compared with a value: two properties
/// (<c>Retries &gt; MaxRetries</c>), arithmetic (<c>Bytes / 1024 &gt; 10</c>) or an <see cref="Conditional"/>.
/// (A property and a literal are always a <see cref="Comparison"/>.)
/// </summary>
/// <remarks>
/// True when both sides hold a value of the same type and the comparison holds for it: numbers as 64-bit floating
/// point, text by code point, booleans only with <c>=</c> and <c>!=</c>. A missing or null value, values of different
/// types and a non-number arithmetic result are false, as in <see cref="Comparison"/>; <c>!=</c> is exactly
/// <c>not (... = ...)</c>. <c>expression = null</c> is true when the expression has no value of its type.
/// <see cref="Types"/> are the types both sides can hold; the parser only builds comparisons that have one.
/// </remarks>
public sealed record ValueComparison(Operand Left, ComparisonOperator Operator, Operand Right, TextSpan Span) : Predicate(Span)
{
    /// <summary>The value types to compare the sides as; <see cref="ValueTypes.None"/> when one side is <c>null</c>.</summary>
    public ValueTypes Types =>
        Left is NullLiteral || Right is NullLiteral ? ValueTypes.None
        : Left.Types() & Right.Types() & (Operator.IsOrdering() ? ~ValueTypes.Boolean : ValueTypes.Any);

    public override string ToString() => $"({Left} {Operator.Symbol()} {Right})";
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

/// <summary>A value: a property, a literal, arithmetic or an <c>if</c>.</summary>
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
    // A bare if followed by - would start a conditional (if -1 > 0 then ...), so the attribute if is always quoted.
    public override string ToString() => Path is [var key] && key.Equals("if", StringComparison.OrdinalIgnoreCase)
        ? "`" + key + "`"
        : string.Join('.', Path.Select((key, i) => TqlNames.Quote(key, first: i == 0)));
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

/// <summary>
/// <c>left op right</c> on numbers (<c>+ - * / %</c>) as 64-bit floating point: null when either side is not a
/// number (missing, null or another type), when dividing by zero (<c>/</c> and <c>%</c>), and when the result is not
/// a number (<c>inf - inf</c>). <c>a % b</c> is <c>a - b * trunc(a / b)</c>, the remainder of truncated division
/// (its sign is the left side's), computed in that order on every backend.
/// </summary>
public sealed record Arithmetic(Operand Left, ArithmeticOperator Operator, Operand Right, TextSpan Span) : Operand(Span)
{
    public override string ToString() => $"({Left} {Operator.Symbol()} {Right})";
}

/// <summary><c>-operand</c> on a number (null when the operand is not one). <c>-5</c> is a <see cref="NumberLiteral"/>.</summary>
public sealed record Negation(Operand Operand, TextSpan Span) : Operand(Span)
{
    public override string ToString() => $"(-{Operand})";
}

/// <summary>
/// <c>if condition then a else b</c>: <c>a</c> for an event the condition matches, else <c>b</c>. Its type is that of
/// the branches that have a fixed type (literals other than <c>null</c>, arithmetic, built-ins); an attribute branch
/// is read as that type (<c>if c then Elapsed else 0</c> is null for a string <c>Elapsed</c>). With no such branch,
/// the type comes from where it is used (a number in arithmetic and numeric aggregates, the other side's type in a
/// comparison); <see cref="OperandExtensions.Types"/> is then <see cref="ValueTypes.Any"/>.
/// </summary>
public sealed record Conditional(Predicate Condition, Operand Then, Operand Else, TextSpan Span) : Operand(Span)
{
    public override string ToString() => $"(if {Condition} then {Then} else {Else})";
}

public enum ArithmeticOperator
{
    Add,
    Subtract,
    Multiply,
    Divide,
    Modulo,
}

public static class ArithmeticOperatorExtensions
{
    public static string Symbol(this ArithmeticOperator op) => op switch
    {
        ArithmeticOperator.Add => "+",
        ArithmeticOperator.Subtract => "-",
        ArithmeticOperator.Multiply => "*",
        ArithmeticOperator.Divide => "/",
        ArithmeticOperator.Modulo => "%",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    /// <summary>The operation on doubles; null for a zero divisor or a result that is not a number (stores compute the same steps).</summary>
    public static double? Apply(this ArithmeticOperator op, double left, double right)
    {
        var result = op switch
        {
            ArithmeticOperator.Add => left + right,
            ArithmeticOperator.Subtract => left - right,
            ArithmeticOperator.Multiply => left * right,
            ArithmeticOperator.Divide => right != 0 ? left / right : double.NaN,

            // Not fmod (.NET's %): ClickHouse has none, and this is the same steps everywhere. A zero divisor gives NaN.
            ArithmeticOperator.Modulo => left - (right * Math.Truncate(left / right)),
            _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
        };
        return double.IsNaN(result) ? null : result;
    }
}

/// <summary>The types of value an operand can hold.</summary>
[Flags]
public enum ValueTypes
{
    None = 0,
    String = 1,
    Number = 2,
    Boolean = 4,
    Timestamp = 8,
    Uuid = 16,

    /// <summary>Any JSON value an attribute holds (objects and arrays never compare).</summary>
    Any = String | Number | Boolean,
}

public static class OperandExtensions
{
    /// <summary>
    /// The types of value <paramref name="operand"/> can hold: one for literals, built-ins, resource attributes and
    /// arithmetic; <see cref="ValueTypes.Any"/> for attributes; <see cref="ValueTypes.None"/> for <c>null</c>.
    /// </summary>
    public static ValueTypes Types(this Operand operand) => operand switch
    {
        NullLiteral => ValueTypes.None,
        StringLiteral => ValueTypes.String,
        NumberLiteral or Arithmetic or Negation => ValueTypes.Number,
        BooleanLiteral => ValueTypes.Boolean,
        TimestampLiteral => ValueTypes.Timestamp,
        UuidLiteral => ValueTypes.Uuid,
        AttributeProperty => ValueTypes.Any,
        ResourceProperty => ValueTypes.String,
        BuiltInProperty b => b.Field switch
        {
            BuiltIn.EventType or BuiltIn.Duration => ValueTypes.Number,
            BuiltIn.Timestamp => ValueTypes.Timestamp,
            BuiltIn.Id => ValueTypes.Uuid,
            _ => ValueTypes.String,
        },
        Conditional c => (c.Then.Types(), c.Else.Types()) switch
        {
            (ValueTypes.None or ValueTypes.Any, ValueTypes.None or ValueTypes.Any) => ValueTypes.Any,
            (ValueTypes.None or ValueTypes.Any, var type) => type,
            (var type, _) => type,
        },
        _ => throw new NotSupportedException($"Unsupported operand {operand.GetType().Name}."),
    };

    /// <summary>
    /// The operand as written in a result column's name: without the outer parentheses <see cref="object.ToString"/>
    /// puts around arithmetic and <c>if</c> (<c>Bytes / 1024</c>, not <c>(Bytes / 1024)</c>).
    /// </summary>
    public static string ToColumnText(this Operand operand)
    {
        var text = operand.ToString()!;
        return operand is Arithmetic or Negation or Conditional ? text[1..^1] : text;
    }
}

public abstract record Literal(TextSpan Span) : Operand(Span);

public sealed record StringLiteral(string Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => $"'{Value.Replace("'", "''", StringComparison.Ordinal)}'";
}

/// <param name="Value">The number as a 64-bit double (how TQL compares numbers in general).</param>
public sealed record NumberLiteral(double Value, TextSpan Span) : Literal(Span)
{
    /// <summary>The smallest integer of the 64-bit integer range (signed).</summary>
    public static readonly Int128 MinInteger = long.MinValue;

    /// <summary>The largest integer of the 64-bit integer range (unsigned).</summary>
    public static readonly Int128 MaxInteger = ulong.MaxValue;

    /// <summary>
    /// The exact value when the number as written is a whole number in the 64-bit integer range (from -2^63 to 2^64 - 1:
    /// <c>9007199254740993</c>, <c>1e3</c>, <c>5.0</c>); else null. <see cref="Value"/> rounds an integer beyond 2^53.
    /// </summary>
    public Int128? Integer { get; init; }

    /// <summary>
    /// Whether <see cref="Integer"/> needs comparing exactly: from 2^53 in size a double can't hold every integer, so
    /// <see cref="Value"/> may differ from it. A smaller integer compares exactly as a double with any stored integer.
    /// </summary>
    public bool IsBeyondDouble => Integer is { } i && Int128.Abs(i) >= 9007199254740992;

    /// <summary>The number -x, keeping <see cref="Integer"/> when -x is in the range.</summary>
    public NumberLiteral Negate(TextSpan span) =>
        new(-Value, span) { Integer = Integer is { } i && -i >= MinInteger && -i <= MaxInteger ? -i : null };

    public override string ToString() =>
        Integer is { } i ? i.ToString(CultureInfo.InvariantCulture) : Value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// The exact value of a number written as TQL digits (<c>12</c>, <c>1.50</c>, <c>1e3</c>, <c>.5</c>, no sign) when it is a
    /// whole number no greater than <see cref="MaxInteger"/>; else null.
    /// </summary>
    public static Int128? ParseInteger(ReadOnlySpan<char> text)
    {
        var e = text.IndexOfAny('e', 'E');
        var mantissa = e < 0 ? text : text[..e];
        long exponent = 0;
        if (e >= 0 && !long.TryParse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return null; // an exponent this large is never a whole number in the range (or a zero, read as a double below)
        }

        var dot = mantissa.IndexOf('.');
        var whole = dot < 0 ? mantissa : mantissa[..dot];
        var fraction = dot < 0 ? [] : mantissa[(dot + 1)..];
        var digits = (string.Concat(whole, fraction)).TrimStart('0');
        var scale = exponent - fraction.Length;
        if (digits.Length == 0)
        {
            return 0;
        }

        var trimmed = digits.TrimEnd('0');
        scale += digits.Length - trimmed.Length;
        if (scale < 0 || trimmed.Length + scale > 20)
        {
            return null; // fractional, or more than 20 digits (2^64 has 20)
        }

        var value = Int128.Parse(trimmed, CultureInfo.InvariantCulture);
        for (var i = 0; i < scale; i++)
        {
            value *= 10;
        }

        return value <= MaxInteger ? value : null;
    }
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
/// <param name="Argument">
/// The property or expression; null for <c>count(*)</c>. Numeric aggregates take an attribute or a number expression
/// (<c>sum(Bytes / 1024)</c>, <c>sum(if @Level = 'Error' then 1 else 0)</c>); <c>count</c> a property or a number or
/// text expression.
/// </param>
/// <param name="Percentile">For <see cref="AggregateFunction.Percentile"/>: 0-100.</param>
public sealed record Aggregate(AggregateFunction Function, Operand? Argument, double? Percentile, TextSpan Span) : TqlNode(Span)
{
    public override string ToString() => Function switch
    {
        AggregateFunction.Count => $"count({(Argument is null ? "*" : CountArgument(Argument))})",
        AggregateFunction.CountDistinct => $"count(distinct {Argument!.ToColumnText()})",
        AggregateFunction.Percentile => $"percentile({Argument!.ToColumnText()}, {Percentile!.Value.ToString("R", CultureInfo.InvariantCulture)})",
        _ => $"{Function.ToString().ToLowerInvariant()}({Argument!.ToColumnText()})",
    };

    // count(distinct + 1) would read as count(distinct ...): quote an attribute called distinct that starts an expression.
    private static string CountArgument(Operand argument)
    {
        var text = argument.ToColumnText();
        var first = argument;
        while (first is Arithmetic arithmetic)
        {
            first = arithmetic.Left;
        }

        // (distinct + 1) * 2 starts with a parenthesis, where distinct is a name already.
        return first != argument && first is AttributeProperty { Path: [var key] } && key.Equals("distinct", StringComparison.OrdinalIgnoreCase)
            && text.StartsWith(key, StringComparison.Ordinal)
            ? "`" + key + "`" + text[key.Length..]
            : text;
    }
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

/// <summary>
/// Groups by the value of a number or text expression (<c>group by Bytes / 1024</c>,
/// <c>group by if Code &gt;= 500 then 'error' else 'ok'</c>); events where it has no value form one group whose key is null.
/// </summary>
public sealed record ExpressionGroup(Operand Expression, TextSpan Span) : GroupKey(Span)
{
    public override ColumnType Type => Expression.Types() == ValueTypes.Number ? ColumnType.Number : ColumnType.String;

    public override string ToString() => Expression.ToColumnText();
}
