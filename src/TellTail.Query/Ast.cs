using System.Globalization;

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
/// </remarks>
public sealed record Comparison(Property Property, ComparisonOperator Operator, Literal Value, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"({Property} {Operator.Symbol()} {Value})";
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

/// <summary>An event field: a built-in (<c>@Level</c>) or an attribute (<c>Elapsed</c>, <c>Http.Request.Path</c>).</summary>
public abstract record Property(TextSpan Span) : Operand(Span);

public sealed record BuiltInProperty(BuiltIn Field, TextSpan Span) : Property(Span)
{
    public override string ToString() => "@" + Field;
}

/// <summary>An attribute addressed by its key path: <c>a.b.c</c> is key <c>c</c> of object <c>b</c> of attribute <c>a</c>.</summary>
public sealed record AttributeProperty(IReadOnlyList<string> Path, TextSpan Span) : Property(Span)
{
    public override string ToString() => string.Join('.', Path);
}

/// <summary>Built-in event fields, mapped to columns rather than attributes.</summary>
public enum BuiltIn
{
    Level,
    Message,
    Timestamp,
    Exception,
    TraceId,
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

/// <summary>A string literal compared with <c>@Timestamp</c>, parsed as an ISO 8601 date/time (UTC unless it has an offset).</summary>
public sealed record TimestampLiteral(DateTimeOffset Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => $"'{Value.UtcDateTime:O}'";
}
