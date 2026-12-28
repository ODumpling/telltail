using System.Globalization;
using System.Text.Json.Serialization;

namespace TellTail.Query;

/// <summary>A range of the query text, in UTF-16 code units (the same offsets as a JavaScript string).</summary>
public readonly record struct TextSpan(int Start, int Length)
{
    public int End => Start + Length;

    public static TextSpan Between(TextSpan first, TextSpan last) => new(first.Start, last.End - first.Start);
}

/// <summary>
/// A node of the typed TQL syntax tree. <see cref="object.ToString"/> prints it back as fully parenthesized TQL (result
/// column names are this text, and alert groups are keyed by them, so it doesn't change);
/// <see cref="OperandExtensions.ToQueryText(TqlNode)"/> prints it to parse again (with only the parentheses it needs).
/// </summary>
public abstract record TqlNode(TextSpan Span);

/// <summary>A node that is true or false for an event; the root of every filter.</summary>
public abstract record Predicate(TextSpan Span) : TqlNode(Span);

public sealed record AndPredicate(Predicate Left, Predicate Right, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => QueryText.Active ? QueryText.Run(this, and: true) : $"({Left} and {Right})";
}

public sealed record OrPredicate(Predicate Left, Predicate Right, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => QueryText.Active ? QueryText.Run(this, and: false) : $"({Left} or {Right})";
}

/// <summary>
/// A comparison on a dashboard variable set to All (see <see cref="QueryVariables"/>): no filter. The parser leaves it out
/// of the query where it can, and keeps one only where it can't (the condition of an <c>if</c> that stays), where it is
/// always true (<c>true</c> in SQL). It prints as written, with the variable (<c>(@Service = {{service}})</c>), so
/// result columns and messages name it as the query does, and a query printed with one doesn't parse again without the
/// variables (so it isn't offered to open elsewhere).
/// </summary>
/// <param name="Text">The comparison as printed, with the variable (and the and, or or not of such comparisons).</param>
/// <param name="Shape">The comparison as it is with a value, to check it (in <c>having</c>, of aggregates only).</param>
public sealed record AllVariableCondition(string Text, Predicate Shape, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => Text;
}

/// <summary>
/// In the condition of an <c>if</c>: an and or or of conditions, one side only comparisons on a dashboard variable set to
/// All (an <see cref="AllVariableCondition"/>). It is the other side, <see cref="Rest"/> (All is no filter, and
/// <c>x or All</c> is <c>x</c>, see <see cref="QueryVariables"/>), but prints as written, with the variable
/// (<c>((@Service = {{service}}) and (@Level = 'Error'))</c>), so <c>if</c>s that differ only in the variables they test
/// are different result columns, and an <c>order by</c> key written as a group key matches it. Printed to parse again
/// (<see cref="OperandExtensions.ToQueryText"/>) it is <see cref="Rest"/>, as it runs.
/// </summary>
/// <param name="Left">The left side, as written.</param>
/// <param name="And">Joined with and (else or).</param>
/// <param name="Right">The right side, as written.</param>
/// <param name="Rest">The side that isn't left out: <paramref name="Left"/> or <paramref name="Right"/>.</param>
public sealed record AllVariablePart(Predicate Left, bool And, Predicate Right, Predicate Rest, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => QueryText.Active ? QueryText.AsItself(this, Rest) : $"({Left} {(And ? "and" : "or")} {Right})";
}

public sealed record NotPredicate(Predicate Operand, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => QueryText.Active
        ? QueryText.Wrap(this, QueryText.Not, "not " + QueryText.In(Operand, QueryText.Not))
        : $"(not {Operand})";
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
    public override string ToString() => QueryText.Active
        ? QueryText.Wrap(this, QueryText.Comparison, $"{Property} {Operator.Symbol()} {QueryText.In(Value, QueryText.Additive)}")
        : $"({Property} {Operator.Symbol()} {Value})";
}

/// <summary>
/// <c>property like 'pattern'</c>, <c>property ci_contains 'text'</c>, <c>property matches 'regex'</c> or
/// <c>property search 'words'</c>: text matching on a text built-in or a string attribute (false for a missing or
/// non-string value, like <see cref="Comparison"/>). Bare quoted text (<c>'timeout'</c>) is parsed as
/// <c>@Message ci_contains 'timeout'</c>.
/// </summary>
/// <remarks>
/// <c>like</c> is case-sensitive and matches the whole value; in its pattern <c>%</c> matches any run of
/// characters (including none) and every other character, <c>_</c> and <c>\</c> included, matches itself.
/// <c>ci_contains</c> is a case-insensitive substring match with no wildcards.
/// <c>matches</c> is true when the regular expression matches anywhere in the value (anchor it with <c>^</c> and
/// <c>$</c>); the parser only accepts patterns <see cref="TqlRegex"/> supports.
/// <c>search</c> is a word search: every term of its text (words, phrases, prefixes, fuzzy words) matches whole words
/// of the value, ignoring case; the parser only accepts text <see cref="SearchQuery.Parse"/> does.
/// </remarks>
public sealed record TextMatch(Property Property, TextMatchOperator Operator, StringLiteral Pattern, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => QueryText.Active
        ? QueryText.Wrap(this, QueryText.Comparison, $"{Property} {Operator.Keyword()} {Pattern}")
        : $"({Property} {Operator.Keyword()} {Pattern})";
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

    public override string ToString() => QueryText.Active
        ? QueryText.Wrap(this, QueryText.Comparison, $"{Property} {(Negated ? "not in" : "in")} [{string.Join(", ", Values)}]")
        : $"({Property} {(Negated ? "not in" : "in")} [{string.Join(", ", Values)}])";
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
        : Left.Types() & Right.Types() & (Operator.IsOrdering() ? ValueTypes.Any & ~ValueTypes.Boolean : ValueTypes.Any);

    public override string ToString() => QueryText.Active
        ? QueryText.Wrap(this, QueryText.Comparison, $"{QueryText.In(Left, QueryText.Additive)} {Operator.Symbol()} {QueryText.In(Right, QueryText.Additive)}")
        : $"({Left} {Operator.Symbol()} {Right})";
}

public enum TextMatchOperator
{
    Like,
    CiContains,
    Matches,
    Search,
}

public static class TextMatchOperatorExtensions
{
    /// <summary>The operator as written in TQL.</summary>
    public static string Keyword(this TextMatchOperator op) => op switch
    {
        TextMatchOperator.Like => "like",
        TextMatchOperator.CiContains => "ci_contains",
        TextMatchOperator.Matches => "matches",
        TextMatchOperator.Search => "search",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };
}

/// <summary><c>has(property)</c>: the property is present and not null; exactly <c>property != null</c>.</summary>
public sealed record HasPredicate(Property Property, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"has({Property})";
}

/// <summary>
/// None of the top-level attribute keys <see cref="Keys"/> is on the row, whatever its value: false for a row with one of
/// them (a JSON null or a value of any type), true for a row with none. Exactly <see cref="Expanded"/>,
/// <c>not has(key) and typeof(key) = null</c> for each key, but tested once per row on the set of its keys
/// (<see cref="Sql.ISqlDialect.JsonHasNoKey"/>) rather than with two reads per key (#431). Never parsed: an access
/// scope's hidden attributes build it, for the series they leave out (<c>AccessScope.HiddenSeries</c>). Keys compare
/// ordinally, as attribute names do.
/// </summary>
public sealed record AttributesAbsent : Predicate
{
    /// <exception cref="ArgumentException">No keys (no test: leave the predicate out instead), or a null key.</exception>
    public AttributesAbsent(IReadOnlyList<string> keys, TextSpan span)
        : base(span)
    {
        ArgumentNullException.ThrowIfNull(keys);
        // A copy, so what runs (Keys) and what is checked and printed (KeyProperties) can't come apart.
        Keys = Array.AsReadOnly(keys.ToArray());
        if (Keys.Count == 0)
        {
            throw new ArgumentException("Absent keys need at least one key.", nameof(keys));
        }

        // A null key would bind SQL NULL, which a list test skips (DuckDB keeps every row): never a key.
        if (Keys.Any(k => k is null))
        {
            throw new ArgumentException("An absent key can't be null.", nameof(keys));
        }

        KeyProperties = [.. Keys.Select(k => new AttributeProperty([k], span))];
    }

    /// <summary>The keys, each a whole top-level name (dots and all), never a path.</summary>
    public IReadOnlyList<string> Keys { get; }

    /// <summary>Each key as the attribute it reads: what the predicate reads (<see cref="TqlTree.Properties"/>).</summary>
    public IReadOnlyList<AttributeProperty> KeyProperties { get; }

    /// <summary>The same condition written with <c>has()</c> and <c>typeof()</c>.</summary>
    public Predicate Expanded() => Expanded(0, KeyProperties.Count);

    // The keys from start (count of them), and-ed as a balanced tree: as deep as the log of the keys, so a policy's many
    // keys print within the parser's nesting limit.
    private Predicate Expanded(int start, int count)
    {
        if (count == 1)
        {
            var property = KeyProperties[start];
            return new AndPredicate(
                new NotPredicate(new HasPredicate(property, Span), Span),
                new ValueComparison(new FunctionCall(TqlFunction.TypeOf, [property], Span), ComparisonOperator.Equal, new NullLiteral(Span), Span),
                Span);
        }

        var left = count / 2;
        return new AndPredicate(Expanded(start, left), Expanded(start + left, count - left), Span);
    }

    // Equal for the same keys in the same order (the lists compared by content, not by reference).
    public bool Equals(AttributesAbsent? other) =>
        other is not null && base.Equals(other) && Keys.SequenceEqual(other.Keys, StringComparer.Ordinal);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(base.GetHashCode());
        foreach (var key in Keys)
        {
            hash.Add(key, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    // As what it stands for, so text printed from it reads as the same filter (and parses as it, within the parser's length
    // limit: a policy's many keys can print longer).
    public override string ToString() => Expanded().ToString()!;
}

/// <summary>
/// A metric data point (<see cref="TqlTarget.Metrics"/>) whose value is made only of instants <see cref="Condition"/>
/// allows, a filter that reads the time (<see cref="IntervalConditions"/>): a gauge where it holds at the point's time; a
/// delta sum or histogram with a known start where it holds at every instant from its start time to its time
/// (<see cref="IntervalConditions"/> says how that is decided); any point, a cumulative one too, where it holds whatever the
/// time. Never parsed or printed to be parsed: an access scope's metric filter builds it (<c>AccessScope.SeriesFilter</c>,
/// #433), and only the SQL translator runs it.
/// </summary>
public sealed record WholeInterval(Predicate Condition, TextSpan Span) : Predicate(Span)
{
    public override string ToString() => $"whole_interval({Condition})";
}

/// <summary>
/// A sum's or histogram's data point (<see cref="TqlTarget.Metrics"/>) that isn't a delta: cumulative, or of unspecified
/// temporality, which a <see cref="WholeInterval"/> lets through only as it does a cumulative one. Never parsed: an access
/// scope's check of whether such points are why a query found none builds it (#433), and only the SQL translator runs it.
/// </summary>
public sealed record CumulativePoint(TextSpan Span) : Predicate(Span)
{
    public override string ToString() => "cumulative_point()";
}

/// <summary>
/// A condition on the elements of an array: true when <see cref="Condition"/> holds for any element
/// (<see cref="Quantifier.Any"/>, <c>Tags[?] = 'beta'</c>) or for every element (<see cref="Quantifier.Every"/>,
/// <c>Items[*].Qty &gt; 0</c>), where the condition's <see cref="ElementProperty"/> is that element. The parser builds
/// one around each condition (a comparison, <c>in</c>, a text match, <c>has()</c>, <c>starts_with()</c>, ...) that
/// names an element, one per <c>[?]</c> or <c>[*]</c> of its path, outermost first.
/// </summary>
/// <remarks>
/// False when <see cref="Array"/> isn't an array (missing, or another type), so <c>not Tags[?] = 'beta'</c> also matches
/// events without <c>Tags</c>. Every element of an empty array holds any condition, so <c>[*]</c> is true for one.
/// </remarks>
public sealed record ArrayMatch(Property Array, Quantifier Quantifier, Predicate Condition, TextSpan Span) : Predicate(Span)
{
    // The condition prints its element's path, [?] or [*] included.
    public override string ToString() => QueryText.Active ? QueryText.AsItself(this, Condition) : Condition.ToString()!;
}

/// <summary>How many elements of an array an <see cref="ArrayMatch"/> needs to hold its condition.</summary>
public enum Quantifier
{
    /// <summary><c>[?]</c>: at least one.</summary>
    Any,

    /// <summary><c>[*]</c>: all of them.</summary>
    Every,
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
    public override string ToString() => Path is [var key]
        ? TqlNames.Name(key)
        : string.Join('.', Path.Select((key, i) => TqlNames.Quote(key, first: i == 0)));
}

/// <summary>
/// The element of an array that the enclosing <see cref="ArrayMatch"/> tests, or the value at <see cref="Path"/> inside
/// it: <c>Tags[?]</c> (any element of <c>Tags</c>), <c>Items[*].Qty</c> (key <c>Qty</c> of every element of <c>Items</c>).
/// It always reads the element of the innermost enclosing <see cref="ArrayMatch"/>; <see cref="Array"/> and
/// <see cref="Quantifier"/> are what the query wrote, and are that match's.
/// </summary>
public sealed record ElementProperty(Property Array, Quantifier Quantifier, IReadOnlyList<string> Path, TextSpan Span) : Property(Span)
{
    // A bare in followed by [ is the in operator and a list, so the attribute in is quoted here.
    public override string ToString() =>
        (Array is AttributeProperty { Path: [var name] } && name.Equals("in", StringComparison.OrdinalIgnoreCase) ? "`" + name + "`" : Array.ToString())
        + (Quantifier == Quantifier.Any ? "[?]" : "[*]")
        + string.Concat(Path.Select(key => "." + TqlNames.Quote(key, first: false)));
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

/// <summary>
/// <c>$name</c>: a computed field (see <see cref="ComputedFields"/>), standing for <see cref="Value"/>, its definition
/// parsed from the field's own text. It is a property, so it goes wherever one does (comparisons, <c>in</c>, text matches,
/// <c>has()</c>, aggregates, <c>group by</c>); its type is its definition's. Over the event, it holds exactly what its
/// definition holds: a comparison with it is <see cref="ValueComparison"/>'s (or, when the definition is a property,
/// <see cref="Alias"/>, that property's own).
/// </summary>
/// <param name="Name">The field's name as defined (a query may spell it in another case).</param>
/// <param name="Value">The definition: a property, or a number or text expression of the event's properties.</param>
public sealed record ComputedProperty(string Name, Operand Value, TextSpan Span) : Property(Span)
{
    /// <summary>
    /// The property the field stands for when its definition is just one (<c>Http.Request.Path</c>), through a piped
    /// query's fields of fields (<c>eval b = a</c>, <c>a</c> a field of <c>Http.Request.Path</c>); else null (also for a
    /// field of a field that is an expression).
    /// </summary>
    public Property? Alias
    {
        get
        {
            var value = Value;
            while (value is ComputedProperty inner)
            {
                value = inner.Value;
            }

            return value as Property;
        }
    }

    /// <summary>
    /// For a field of a piped query (an <c>eval</c>, <c>parse</c> or <c>lookup</c> field, a <c>stats</c> or <c>fields</c>
    /// column; see <see cref="Pipeline"/>): the text that names it there (<c>kb</c>, <c>count(*)</c>); null for a
    /// computed field (<c>$name</c>).
    /// </summary>
    public string? Local { get; init; }

    // A piped query's field: the nodes and nesting its definition takes as written out (TqlTree.Size, the parser's
    // Depth), recorded when it was defined, so a field of fields is counted from these, not walked again.
    internal int Nodes { get; init; }

    internal int Nesting { get; init; }

    // The attribute reads its definition makes as written out (TqlTree.Reads), recorded with Nodes.
    internal int Reads { get; init; }

    // A piped query's stats column named by its text (an aggregate or key without as): what that text is of. Printed to
    // parse again (ToQueryText), the name is that, printed as its stage prints it (QueryText.Exactly), so it parses back
    // to the same tree, and the same name, as the column's own; or the as name the column is printed with (QueryText.Aliases).
    internal TqlNode? Written { get; init; }

    public override string ToString() =>
        QueryText.Active && Value is StatsColumn column && QueryText.Aliases?.Columns.GetValueOrDefault(column.Index) is { } alias ? TqlNames.Name(alias)
        : QueryText.Active && Written is { } written ? QueryText.Exactly(written)
        : Local ?? "$" + Name;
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

    /// <summary>
    /// A name of one key as TQL (an attribute <c>a</c>, a piped query's field or column): as <see cref="Quote"/>, and
    /// <c>if</c> quoted too (a bare if followed by - would start a conditional, if -1 > 0 then ...).
    /// </summary>
    public static string Name(string key) =>
        key.Equals("if", StringComparison.OrdinalIgnoreCase) ? "`" + key + "`" : Quote(key);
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

    /// <summary>Span name, or a data point's metric name (text; spans and metrics).</summary>
    Name,

    /// <summary>Span kind, a <c>SpanKinds</c> name (text; spans only).</summary>
    Kind,

    /// <summary>Span status: Unset, Ok or Error (text; spans only).</summary>
    Status,

    /// <summary>Span duration in milliseconds, compared with a number (spans only).</summary>
    Duration,

    /// <summary>
    /// Error group: the fingerprint (16 lowercase hex digits) of an event's exception or a span's error, set at ingest (text, may
    /// be missing).
    /// </summary>
    ErrorGroup,

    /// <summary>
    /// Log pattern: 16 lowercase hex digits naming what the event says, its message template or its message with what
    /// varies masked; set at ingest (text, missing for events stored before patterns; events only).
    /// </summary>
    Pattern,
}

/// <summary>What a filter runs against: each target has its own built-ins (see <see cref="BuiltInExtensions.AppliesTo"/>).</summary>
public enum TqlTarget
{
    Events,
    Spans,

    /// <summary>Metric data points (a <see cref="MetricQuery"/>'s <c>where</c>): their attributes, resource and a few built-ins.</summary>
    Metrics,
}

public static class BuiltInExtensions
{
    /// <summary>Canonical level names, lowest severity first; ordering comparisons on <c>@Level</c> follow this order.</summary>
    public static IReadOnlyList<string> LevelsBySeverity => Levels;

    private static readonly string[] Levels = ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];

    /// <summary>Position of a canonical level name in <see cref="LevelsBySeverity"/> (Verbose = 0); -1 for any other value.</summary>
    public static int Severity(string level) => Array.IndexOf(Levels, level);

    /// <summary>Whether the built-in holds text, so <c>like</c>, <c>ci_contains</c>, <c>matches</c> and <c>search</c> apply to it.</summary>
    public static bool IsText(this BuiltIn field) => field is not (BuiltIn.Timestamp or BuiltIn.EventType or BuiltIn.Id or BuiltIn.Duration);

    /// <summary>
    /// Whether a filter on <paramref name="target"/> can name the built-in. Every target: <c>@Timestamp</c> (a span's
    /// start, a data point's time), <c>@Service</c>, <c>@Environment</c>. Events and spans: <c>@TraceId</c>,
    /// <c>@SpanId</c>, <c>@ErrorGroup</c>. Spans and metrics: <c>@Name</c> (the span's, or the data point's metric).
    /// </summary>
    public static bool AppliesTo(this BuiltIn field, TqlTarget target) => field switch
    {
        BuiltIn.Timestamp or BuiltIn.Service or BuiltIn.Environment => true,
        BuiltIn.TraceId or BuiltIn.SpanId or BuiltIn.ErrorGroup => target != TqlTarget.Metrics,
        BuiltIn.Name => target is TqlTarget.Spans or TqlTarget.Metrics,
        BuiltIn.Kind or BuiltIn.Status or BuiltIn.Duration => target == TqlTarget.Spans,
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
    public override string ToString()
    {
        if (!QueryText.Active)
        {
            return $"({Left} {Operator.Symbol()} {Right})";
        }

        var strength = Operator is ArithmeticOperator.Add or ArithmeticOperator.Subtract ? QueryText.Additive : QueryText.Multiplicative;
        var right = QueryText.In(Right, strength + 1, followed: QueryText.Trails(this, strength));
        return QueryText.Wrap(this, strength, $"{QueryText.In(Left, strength, followed: true)} {Operator.Symbol()} {right}");
    }
}

/// <summary><c>-operand</c> on a number (null when the operand is not one). <c>-5</c> is a <see cref="NumberLiteral"/>.</summary>
public sealed record Negation(Operand Operand, TextSpan Span) : Operand(Span)
{
    public override string ToString() => QueryText.Active ? QueryText.Wrap(this, QueryText.Prefix, Negated()) : $"(-{Operand})";

    // Two minus signs apart (- -a), never read as one token.
    private string Negated() =>
        QueryText.In(Operand, QueryText.Prefix, followed: QueryText.Trails(this, QueryText.Prefix)) is var operand && operand.StartsWith('-')
            ? "- " + operand
            : "-" + operand;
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
    // Printed to parse again, its parts end at then, else and whatever ends the if.
    public override string ToString() => QueryText.Active ? QueryText.If(this) : $"(if {Condition} then {Then} else {Else})";
}

/// <summary>
/// <c>function(argument, ...)</c>: a function of the event's values (see <see cref="TqlFunction"/>). Text functions
/// work on code points and are null when a text argument has no text (missing, null or another type); the parser only
/// builds calls whose arguments suit the function.
/// </summary>
public sealed record FunctionCall(TqlFunction Function, IReadOnlyList<Operand> Arguments, TextSpan Span) : Operand(Span)
{
    public override string ToString() =>
        $"{Function.Name()}({string.Join(", ", Arguments.Select(a => a.ToColumnText()))})";
}

/// <summary>
/// <c>starts_with(text, prefix)</c> or <c>ends_with(text, suffix)</c>: true when both are text and the first starts
/// (ends) with the second, comparing code points exactly (case-sensitive); false otherwise, like <see cref="Comparison"/>.
/// </summary>
public sealed record TextTest(Operand Text, TextTestOperator Operator, Operand Affix, TextSpan Span) : Predicate(Span)
{
    public override string ToString() =>
        $"{Operator.Name()}({Text.ToColumnText()}, {Affix.ToColumnText()})";
}

public enum TextTestOperator
{
    StartsWith,
    EndsWith,
}

/// <summary>TQL functions of a value (aggregates are <see cref="AggregateFunction"/>; <c>now()</c> is a <see cref="NowLiteral"/>).</summary>
public enum TqlFunction
{
    /// <summary><c>lower(text)</c>: lower-cased one code point at a time, as the store does (simple case mapping).</summary>
    Lower,

    /// <summary><c>upper(text)</c>: upper-cased one code point at a time, as the store does.</summary>
    Upper,

    /// <summary><c>length(text)</c>: the number of code points; of an attribute that is an array, its number of elements.</summary>
    Length,

    /// <summary>
    /// <c>substring(text, start[, length])</c>: the code points from <c>start</c> (0 is the first), at most
    /// <c>length</c> of them (all the rest without it); empty past the end. Start and length are whole-number literals.
    /// </summary>
    Substring,

    /// <summary><c>index_of(text, search)</c>: where <c>search</c> first starts in <c>text</c>, in code points from 0; -1 when it doesn't.</summary>
    IndexOf,

    /// <summary><c>hour_of_day(@Timestamp)</c>: the hour, 0 to 23, in UTC.</summary>
    HourOfDay,

    /// <summary><c>day_of_week(@Timestamp)</c>: the day, 0 (Sunday) to 6 (Saturday), in UTC.</summary>
    DayOfWeek,

    /// <summary>
    /// <c>typeof(attribute)</c>: the JSON type of the attribute's value, <c>'string'</c>, <c>'number'</c>,
    /// <c>'boolean'</c>, <c>'null'</c>, <c>'object'</c> or <c>'array'</c>; null when it is missing.
    /// </summary>
    TypeOf,

    /// <summary>
    /// <c>extract(text, 'regex')</c>: of the first match of the regular expression (a <see cref="TqlRegex"/> pattern, a
    /// string literal) in the text, its first capturing group, or the whole match when it has none; null when it doesn't
    /// match (or the text has none). A group that didn't take part in the match is empty text.
    /// </summary>
    /// <remarks>
    /// A piped query's <c>parse</c> stage gives each field the call with a third argument, the number of the group it
    /// takes (a <see cref="NumberLiteral"/>, 1 for the first); TQL itself takes two.
    /// </remarks>
    Extract,

    /// <summary>
    /// <c>to_number(text)</c>: the number the text writes (digits with an optional <c>-</c>, fraction and exponent, such as
    /// <c>42</c>, <c>-0.5</c> or <c>1e3</c>, the whole text); null for other text, or a number past a double's range.
    /// </summary>
    ToNumber,

    /// <summary>
    /// <c>to_text(value)</c>: the value as text, written the same on every store and in live tail (see <see cref="TqlText"/>):
    /// text as it is, <c>true</c> or <c>false</c>, a JSON integer of the 64-bit range by its digits, any other number by its
    /// double (a whole one as an integer, else to at most 6 decimals, never with an exponent); null for a missing value,
    /// null, an object, an array, or a number that isn't finite or is a whole one past the 64-bit range. Its argument is an
    /// attribute, a number, text or a piped query's stats column (never a literal, a time or a condition).
    /// </summary>
    ToText,
}

public static class TqlFunctionExtensions
{
    /// <summary>The function as written in TQL.</summary>
    public static string Name(this TqlFunction function) => function switch
    {
        TqlFunction.Lower => "lower",
        TqlFunction.Upper => "upper",
        TqlFunction.Length => "length",
        TqlFunction.Substring => "substring",
        TqlFunction.IndexOf => "index_of",
        TqlFunction.HourOfDay => "hour_of_day",
        TqlFunction.DayOfWeek => "day_of_week",
        TqlFunction.TypeOf => "typeof",
        TqlFunction.Extract => "extract",
        TqlFunction.ToNumber => "to_number",
        TqlFunction.ToText => "to_text",
        _ => throw new ArgumentOutOfRangeException(nameof(function), function, null),
    };

    public static string Name(this TextTestOperator op) => op switch
    {
        TextTestOperator.StartsWith => "starts_with",
        TextTestOperator.EndsWith => "ends_with",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    /// <summary>The type of value the function gives.</summary>
    public static ValueTypes Result(this TqlFunction function) => function switch
    {
        TqlFunction.Lower or TqlFunction.Upper or TqlFunction.Substring or TqlFunction.TypeOf or TqlFunction.Extract or TqlFunction.ToText
            => ValueTypes.String,
        _ => ValueTypes.Number,
    };

    /// <summary>Whether the function changes case (<c>lower</c>, <c>upper</c>), and so needs the store's case mapping.</summary>
    public static bool ChangesCase(this TqlFunction function) => function is TqlFunction.Lower or TqlFunction.Upper;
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
    /// arithmetic; <see cref="ValueTypes.Any"/> for attributes; <see cref="ValueTypes.None"/> for <c>null</c>; a computed
    /// field's definition's.
    /// </summary>
    public static ValueTypes Types(this Operand operand) => operand switch
    {
        ComputedProperty c => c.Value.Types(),
        NullLiteral => ValueTypes.None,
        StringLiteral => ValueTypes.String,
        AggregateValue { Aggregate.Function: AggregateFunction.First or AggregateFunction.Last } a => a.Aggregate.Argument?.Types() ?? ValueTypes.Any,
        NumberLiteral or Arithmetic or Negation or AggregateValue => ValueTypes.Number,
        BooleanLiteral => ValueTypes.Boolean,
        TimestampLiteral or NowLiteral => ValueTypes.Timestamp,
        DurationLiteral => ValueTypes.None,
        FunctionCall f => f.Function.Result(),
        UuidLiteral => ValueTypes.Uuid,
        TableColumn s => s.Type switch
        {
            ColumnType.Number => ValueTypes.Number,
            ColumnType.String => ValueTypes.String,
            ColumnType.Time => ValueTypes.Timestamp,
            _ => ValueTypes.Any,
        },
        LookupColumn => ValueTypes.String,
        AttributeProperty or ElementProperty => ValueTypes.Any,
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
    /// The type of a result column holding the operand's value, as a group key or <c>first</c>/<c>last</c>: an
    /// attribute's JSON value, a number (<c>@EventType</c>, a number expression) or text.
    /// </summary>
    public static ColumnType KeyType(this Operand operand) => operand switch
    {
        ComputedProperty c => c.Value.KeyType(),
        TableColumn s => s.Type,
        BuiltInProperty { Field: BuiltIn.EventType or BuiltIn.Duration } => ColumnType.Number,
        BuiltInProperty or ResourceProperty => ColumnType.String,
        Property => ColumnType.Json,
        _ => operand.Types() == ValueTypes.Number ? ColumnType.Number : ColumnType.String,
    };

    /// <summary>
    /// The operand as written in a result column's name: without the outer parentheses <see cref="object.ToString"/>
    /// puts around arithmetic and <c>if</c> (<c>Bytes / 1024</c>, not <c>(Bytes / 1024)</c>).
    /// </summary>
    public static string ToColumnText(this Operand operand)
    {
        // Printed to parse again, where a column's text goes nothing else follows it (a comma, a closing parenthesis, as).
        if (QueryText.Active)
        {
            return QueryText.In(operand, QueryText.Anywhere);
        }

        var text = operand.ToString()!;
        return operand is Arithmetic or Negation or Conditional || (operand is NowLiteral now && now.Offset != TimeSpan.Zero) ? text[1..^1] : text;
    }

    /// <summary>
    /// The node (a query, a condition) printed to be parsed again: with only the parentheses precedence and
    /// associativity need, so it nests no deeper than the query it was parsed from (within <see cref="TqlParser.MaxDepth"/>),
    /// but for a dashboard variable's values: written in as a balanced run of or, which what names a column prints as it
    /// is (a level more for each doubling of the values).
    /// A filter (a <c>where</c>) prints each run of and (or of or) flat, <c>a and b and c</c>, one level however it
    /// associates (or however ad-hoc filters were joined to it); what names a result column (and the clauses that name
    /// one) prints as the parser reads it, so it parses back to the same tree, and the same name. An
    /// <see cref="AllVariablePart"/> prints as the side that runs; a piped query's column named by its text that it is in
    /// (which would print as another name) is named with a unique <c>as</c> name (<c>column_1</c>), and its uses by that.
    /// Not for result column names, which are <see cref="object.ToString"/>'s. An <see cref="AllVariableCondition"/>
    /// (the condition of an <c>if</c> kept under All) still prints as written, with the variable: such a query doesn't
    /// parse again without the variables.
    /// </summary>
    public static string ToQueryText(this TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return QueryText.Print(node, QueryText.Anywhere);
    }

    /// <summary>
    /// As <see cref="ToQueryText(TqlNode)"/>, with each <c>now()</c> (<c>now() - 1h</c>) written as the instant it was at
    /// <paramref name="now"/>, the time the node ran: opened later, it means what it meant then.
    /// </summary>
    public static string ToQueryText(this TqlNode node, DateTimeOffset now)
    {
        var outer = NowLiteral.PrintingAt;
        NowLiteral.PrintingAt = now;
        try
        {
            return node.ToQueryText();
        }
        finally
        {
            NowLiteral.PrintingAt = outer;
        }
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
    /// The exact value when the number is written as an integer, digits only (<c>9007199254740993</c>, negated with
    /// <c>-</c>, not <c>9.007199254740993e15</c> or <c>9007199254740993.0</c>), of at most 20 digits after leading zeros;
    /// else null. <see cref="Value"/> rounds an integer beyond 2^53.
    /// </summary>
    public Int128? Integer { get; init; }

    /// <summary>
    /// Whether <see cref="Integer"/> needs comparing exactly: it is at least 2^53 in size, where a double can't hold every
    /// integer, so <see cref="Value"/> may differ from it. A smaller integer compares exactly as a double with any stored
    /// integer. Only a stored integer in the 64-bit range (<see cref="MinInteger"/> to <see cref="MaxInteger"/>) is read
    /// exactly; other stored numbers compare as doubles.
    /// </summary>
    public bool IsBeyondDouble => Integer is { } i && Int128.Abs(i) >= 9007199254740992;

    /// <summary>The number -x, keeping <see cref="Integer"/>.</summary>
    public NumberLiteral Negate(TextSpan span) => new(-Value, span) { Integer = -Integer };

    /// <summary>
    /// TQL for the number that parses back to the same comparison: the integer as written, or the double, written with
    /// a decimal point when it would otherwise read as an integer.
    /// </summary>
    public override string ToString()
    {
        if (Integer is { } i)
        {
            return i.ToString(CultureInfo.InvariantCulture);
        }

        // A double of 2^53 or more in size written as digits would read back as an exact integer.
        var text = Value.ToString("R", CultureInfo.InvariantCulture);
        return Math.Abs(Value) >= 9007199254740992 && !text.AsSpan().TrimStart('-').ContainsAnyExcept("0123456789") ? text + ".0" : text;
    }

    /// <summary>
    /// The exact value of a number written as TQL digits (no sign, decimal point or exponent) of at most 20 digits after
    /// any leading zeros (2^64 has 20); else null.
    /// </summary>
    public static Int128? ParseInteger(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || text.ContainsAnyExcept("0123456789"))
        {
            return null;
        }

        var digits = text.TrimStart('0');
        return digits.Length <= 20 ? (digits.IsEmpty ? 0 : Int128.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture)) : null;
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
    /// <summary>Whether the string had a nonzero digit past the 100 ns <see cref="Value"/> holds, so Value is rounded.</summary>
    public bool Rounded { get; init; }


    public override string ToString() => $"'{Value.UtcDateTime:O}'";
}

/// <summary>
/// <c>now()</c>, or <c>now() - 1h</c> (<see cref="Offset"/> added): the time the query runs, compared with
/// <c>@Timestamp</c>. A stored query reads the clock once, when it is translated; live tail reads it for each event.
/// </summary>
public sealed record NowLiteral(TimeSpan Offset, TextSpan Span) : Literal(Span)
{
    /// <summary>The largest offset from now() (100 years either way).</summary>
    public static readonly TimeSpan MaxOffset = TimeSpan.FromDays(36525);

    // Set while printing with OperandExtensions.ToQueryText(node, now): the instant now() was.
    [ThreadStatic]
    internal static DateTimeOffset? PrintingAt;

    public override string ToString() => PrintingAt is { } at
        ? new TimestampLiteral(at + Offset, Span).ToString()
        : Offset == TimeSpan.Zero
            ? "now()"
            : QueryText.Active
                ? QueryText.Wrap(this, QueryText.Additive, $"now() {(Offset < TimeSpan.Zero ? "-" : "+")} {DurationLiteral.Format(Offset.Duration())}")
                : $"(now() {(Offset < TimeSpan.Zero ? "-" : "+")} {DurationLiteral.Format(Offset.Duration())})";
}

/// <summary>
/// A duration (<c>30s</c>, <c>5m</c>, <c>1h</c>, <c>7d</c>) while parsing: added to or subtracted from <c>now()</c>, it
/// becomes part of a <see cref="NowLiteral"/>; the parser lets it stand nowhere else.
/// </summary>
public sealed record DurationLiteral(TimeSpan Value, TextSpan Span) : Literal(Span)
{
    public override string ToString() => Format(Value);

    /// <summary>A whole number of seconds in the largest unit that divides it.</summary>
    internal static string Format(TimeSpan value) =>
        value.Ticks % TimeSpan.TicksPerDay == 0 ? $"{value.Ticks / TimeSpan.TicksPerDay}d"
        : value.Ticks % TimeSpan.TicksPerHour == 0 ? $"{value.Ticks / TimeSpan.TicksPerHour}h"
        : value.Ticks % TimeSpan.TicksPerMinute == 0 ? $"{value.Ticks / TimeSpan.TicksPerMinute}m"
        : $"{value.Ticks / TimeSpan.TicksPerSecond}s";
}

/// <summary>
/// <c>select aggregate, ... [where filter] [group by key, ...] [having condition] [order by key [asc|desc], ...] [limit n]</c>:
/// one row per group with one column per group key (in order) then one per aggregate (in order). Without
/// <c>group by</c> there is exactly one row (none when <c>having</c> rules it out).
/// </summary>
/// <remarks>
/// A piped query (<c>filter | stage | ...</c>, see <see cref="Pipeline"/>) parses to one too: <see cref="Where"/> is its
/// filter (the text before the first <c>|</c>), <see cref="Aggregates"/> and <see cref="GroupBy"/> its first <c>stats</c>
/// stage's (none without one; a later one's are its own), <see cref="Limit"/> the fewest rows a <c>limit</c> stage of the
/// result keeps (after the last <c>stats</c>, with one), and
/// <see cref="Pipeline"/> the stages, which decide the rest (its <see cref="Having"/> and <see cref="OrderBy"/> are
/// unused).
/// </remarks>
public sealed record AggregateQuery(
    IReadOnlyList<Aggregate> Aggregates, Predicate? Where, IReadOnlyList<GroupKey> GroupBy, TextSpan Span) : TqlNode(Span)
{
    /// <summary>
    /// <c>having</c>: a condition on aggregates (<see cref="AggregateValue"/>; no properties outside them) that keeps the
    /// groups it holds for.
    /// </summary>
    public Predicate? Having { get; init; }

    /// <summary><c>order by</c>: the row order, before the default one (which breaks ties).</summary>
    public IReadOnlyList<OrderKey> OrderBy { get; init; } = [];

    /// <summary><c>limit n</c>: most rows, 1 to <c>TqlParser.MaxLimit</c>.</summary>
    public int? Limit { get; init; }

    /// <summary>Where <c>limit n</c> is in the query, if it has one.</summary>
    public TextSpan? LimitSpan { get; init; }

    /// <summary>The time bucket key, if the query groups by <c>time(...)</c>.</summary>
    public TimeBucket? TimeBucket => GroupBy.OfType<TimeBucket>().FirstOrDefault();

    /// <summary>A piped query's stages; null for a <c>select</c> query.</summary>
    public Pipeline? Pipeline { get; init; }

    /// <summary>
    /// The condition every event the query aggregates (or lists) meets: <see cref="Where"/> and, piped, the <c>where</c>
    /// stages before <c>stats</c> (<see cref="Query.Pipeline.EventConditions"/>), ANDed as the query's SQL ANDs them; null
    /// without any. A stage's condition on a field (of <c>eval</c>, <c>parse</c> or <c>lookup</c>) names the field (a
    /// <see cref="ComputedProperty"/>), never what it is made of, so it says nothing about a built-in such as
    /// <c>@Message</c>; a field can't rebind a built-in's name.
    /// </summary>
    public Predicate? EventCondition => (Pipeline?.EventConditions ?? []).Aggregate(
        Where, (filter, condition) => filter is null ? condition : new AndPredicate(filter, condition, TextSpan.Between(filter.Span, condition.Span)));

    /// <summary>
    /// The query with <paramref name="filter"/> applied to each filter on the events it reads: its <see cref="Where"/>
    /// and each joined query's (<see cref="JoinStage.Query"/>), so what narrows the events it reads (an access policy, a
    /// signal, an ad-hoc filter) narrows those a join reads too.
    /// </summary>
    public AggregateQuery WithEventFilter(Func<Predicate?, Predicate?> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = this with { Where = filter(Where) };
        if (Pipeline is not { } pipeline || !pipeline.Joins.Any())
        {
            return query;
        }

        // A joined query has no join of its own (TqlParser), so this goes one level down.
        return query with
        {
            Pipeline = pipeline with
            {
                Stages = [.. pipeline.Stages.Select(s => s is JoinStage join ? join with { Query = join.Query.WithEventFilter(filter) } : s)],
            },
        };
    }

    /// <summary>
    /// <see cref="WithEventFilter"/> with <paramref name="filter"/> ANDed after each filter on the events (before it,
    /// <paramref name="first"/>), or as it where there's none.
    /// </summary>
    public AggregateQuery AndEvents(Predicate? filter, bool first = false) => filter is null ? this : WithEventFilter(where =>
        where is null ? filter : first ? new AndPredicate(filter, where, where.Span) : new AndPredicate(where, filter, where.Span));

    /// <summary>
    /// The result columns: group keys then aggregates, named by their TQL text; a piped query's
    /// <see cref="Query.Pipeline.Columns"/>.
    /// </summary>
    public IReadOnlyList<ResultColumn> Columns => Pipeline is { } pipeline
        ? [.. pipeline.Columns.Select(c => new ResultColumn(c.Name, c.Type, c.Kind) { Of = c.Of })]
        :
        [
            .. GroupBy.Select(g => new ResultColumn(g.ToString()!, g.Type, ColumnKind.Group)),
            .. Aggregates.Select(a => new ResultColumn(a.ToString(), a.Type, ColumnKind.Aggregate)),
        ];

    // Printed to parse again, the aggregates and keys name the columns, and having and order by name them as those do.
    public override string ToString() => Pipeline is { } pipeline
        ? (Where is null ? "" : QueryText.Filter(Where) + " ") + "| " + pipeline
        : "select " + string.Join(", ", Aggregates.Select(a => QueryText.Exactly(a)))
        + (Where is null ? "" : $" where {QueryText.Filter(Where)}")
        + (GroupBy.Count == 0 ? "" : " group by " + string.Join(", ", GroupBy.Select(g => QueryText.Exactly(g))))
        + (Having is null ? "" : $" having {QueryText.Exactly(Having)}")
        + (OrderBy.Count == 0 ? "" : " order by " + string.Join(", ", OrderBy.Select(k => QueryText.Exactly(k))))
        + (Limit is { } limit ? " limit " + limit.ToString(CultureInfo.InvariantCulture) : "");
}

/// <summary>
/// An <c>order by</c> key: one of the query's group keys (<see cref="GroupKey"/>), one of its aggregates
/// (<see cref="Aggregate"/>), or a number expression of aggregates (<see cref="Operand"/>, such as
/// <c>sum(Bytes) / count(*)</c>). Nulls come last either way.
/// </summary>
public sealed record OrderKey(TqlNode Key, bool Descending, TextSpan Span) : TqlNode(Span)
{
    public override string ToString() =>
        (Key is Operand operand ? operand.ToColumnText() : Key.ToString()!) + (Descending ? " desc" : "");
}

/// <summary>
/// An aggregate as a value in <c>having</c> and <c>order by</c> (<c>having count(*) &gt; 10</c>): its number for the
/// group.
/// </summary>
public sealed record AggregateValue(Aggregate Aggregate, TextSpan Span) : Operand(Span)
{
    public override string ToString() => Aggregate.ToString();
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

    /// <summary><c>first(p)</c>: <c>p</c> of the earliest event (by <c>@Timestamp</c>, then <c>@Id</c>) where it is present and not null.</summary>
    First,

    /// <summary><c>last(p)</c>: <c>p</c> of the latest event (by <c>@Timestamp</c>, then <c>@Id</c>) where it is present and not null.</summary>
    Last,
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
    /// <summary>The result column's type: a number, but for <c>first</c> and <c>last</c> their argument's, as a group key's.</summary>
    public ColumnType Type => Function is AggregateFunction.First or AggregateFunction.Last ? Argument!.KeyType() : ColumnType.Number;

    public override string ToString() => Function switch
    {
        AggregateFunction.Count => $"count({(Argument is null ? "*" : CountArgument(Argument))})",
        AggregateFunction.CountDistinct => $"count(distinct {Argument!.ToColumnText()})",
        AggregateFunction.Percentile => $"percentile({Argument!.ToColumnText()}, {Percentile!.Value.ToString("R", CultureInfo.InvariantCulture)})",
        _ => $"{Function.ToString().ToLowerInvariant()}({Argument!.ToColumnText()})",
    };

    // count(distinct + 1) would read as count(distinct ...): quote an attribute, or a piped query's field (Neon r4), called
    // distinct that starts an expression.
    private static string CountArgument(Operand argument)
    {
        var text = argument.ToColumnText();
        var first = argument;
        while (first is Arithmetic arithmetic)
        {
            first = arithmetic.Left;
        }

        var key = first switch
        {
            AttributeProperty { Path: [var name] } => name,
            ComputedProperty { Local: { } name } => name,
            _ => null,
        };

        // (distinct + 1) * 2 starts with a parenthesis, where distinct is a name already.
        return first != argument && key is not null && key.Equals("distinct", StringComparison.OrdinalIgnoreCase)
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
public sealed record ResultColumn(string Name, ColumnType Type, ColumnKind Kind)
{
    /// <summary>
    /// A piped query's column of a stats key or aggregate named otherwise (<c>count(*) as n</c>): the key's or
    /// aggregate's TQL text (<c>count(*)</c>), so charts still read it as what it is. Not written when null.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Of { get; init; }
}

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
    /// <summary>
    /// In a piped query's later <c>stats</c>: the time column of the <c>stats</c> before it, whose buckets this one buckets
    /// again (<see cref="Width"/> a whole number of theirs); null for buckets of <c>@Timestamp</c>.
    /// </summary>
    public StatsColumn? Column { get; init; }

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
    public override ColumnType Type => Property.KeyType();

    public override string ToString() => Property.ToString()!;
}

/// <summary>
/// Groups by the value of a number or text expression (<c>group by Bytes / 1024</c>,
/// <c>group by if Code &gt;= 500 then 'error' else 'ok'</c>); events where it has no value form one group whose key is null.
/// </summary>
public sealed record ExpressionGroup(Operand Expression, TextSpan Span) : GroupKey(Span)
{
    public override ColumnType Type => Expression.KeyType();

    public override string ToString() => Expression.ToColumnText();
}
