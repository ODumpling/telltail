using System.Globalization;
using System.Text.Json;
using TellTail.Query;

namespace TellTail.Core.Events;

/// <summary>
/// Compiles a TQL filter into an in-memory test on <see cref="LogEvent"/>s (live tail). It matches exactly the events
/// the stored query (<c>SqlTranslator</c>) matches; <c>StorageConformanceTests</c> runs both on the same events.
/// </summary>
/// <remarks>
/// What the store does, and so this does: timestamps compare at microsecond precision; text orders by code point
/// (UTF-8 byte order); <c>ci_contains</c>, <c>lower()</c> and <c>upper()</c> change case one code point at a time with the
/// store's own mapping (<see cref="IEventQuery.CaseMappingAsync"/>: simple case mapping, U+0130 to <c>i</c>); text
/// functions count code points; <c>now()</c> is the time each event is tested; <c>matches</c> runs <see cref="TqlRegex"/>'s
/// .NET translation of the RE2 pattern (time-limited per value, see <see cref="TqlRegex.Matcher"/>), as does
/// <c>extract()</c>; a computed field (<c>$name</c>) is its definition, evaluated for each event; attribute paths
/// follow JSON Pointer rules (the first of duplicate keys; array elements by a canonical index); numbers compare as
/// doubles, so a JSON number too large for one is ±infinity.
/// </remarks>
public sealed partial class EventPredicate
{
    private readonly CaseMapping _caseMapping;
    private readonly TimeProvider _time;
    private readonly bool _strict;

    private EventPredicate(CaseMapping caseMapping, TimeProvider time, bool strict = false) =>
        (_caseMapping, _time, _strict) = (caseMapping, time, strict);

    /// <summary>
    /// Builds the test once; it is then cheap to run per event and safe to share across threads.
    /// <paramref name="caseMapping"/> is the store's (<see cref="IEventQuery.CaseMappingAsync"/>; the embedded store's when
    /// null); <paramref name="time"/> gives <c>now()</c> (the system clock when null).
    /// </summary>
    public static Func<LogEvent, bool> Compile(Predicate filter, CaseMapping? caseMapping = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var test = new EventPredicate(caseMapping ?? CaseMapping.Embedded, time ?? TimeProvider.System).Build(filter);
        return e => test(new Scope(e, null));
    }

    /// <summary>
    /// <see cref="Compile"/> for a test that must not let through what it couldn't judge (an access policy's): an event a
    /// regular expression can't be decided on in time (<see cref="TqlRegex.Matcher.Decide"/>) fails it, whatever is around
    /// that match (<c>not</c> too).
    /// </summary>
    public static Func<LogEvent, bool> CompileStrict(Predicate filter, CaseMapping? caseMapping = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var test = new EventPredicate(caseMapping ?? CaseMapping.Embedded, time ?? TimeProvider.System, strict: true).Build(filter);
        return e =>
        {
            try
            {
                return test(new Scope(e, null));
            }
            catch (UndecidedException)
            {
                return false;
            }
        };
    }

    // A strict test's regular expression that couldn't be decided on (CompileStrict).
    private sealed class UndecidedException : Exception;

    /// <summary>
    /// Builds a function giving <paramref name="value"/>'s value for an event (a computed field's, for event details), as
    /// the store reads it: an attribute's JSON value (a clone), a number as a double, or text; null when it has none (a
    /// number that isn't finite has none, as results hold no infinity). <paramref name="caseMapping"/> and
    /// <paramref name="time"/> as for <see cref="Compile"/>.
    /// </summary>
    public static Func<LogEvent, object?> CompileValue(Operand value, CaseMapping? caseMapping = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        var predicate = new EventPredicate(caseMapping ?? CaseMapping.Embedded, time ?? TimeProvider.System);
        var resolved = value is ComputedProperty { Alias: { } alias } ? alias : value;
        if (resolved is AttributeProperty attribute)
        {
            var json = Json(attribute);
            return e => json(new Scope(e, null)) is { ValueKind: not JsonValueKind.Null } v ? v.Clone() : null;
        }

        if (resolved.Types() == ValueTypes.Number)
        {
            var number = predicate.Number(resolved);
            return e => number(new Scope(e, null)) is { } n && double.IsFinite(n) ? n : null;
        }

        var text = predicate.Text(resolved);
        return e => text(new Scope(e, null));
    }

    /// <summary>What a test reads: the event, and the array element the innermost <see cref="ArrayMatch"/> is testing.</summary>
    private readonly record struct Scope(LogEvent Event, JsonElement? Element);

    /// <summary>
    /// Whether the filter changes the case of text (<c>ci_contains</c>, <c>search</c>, <c>lower()</c>, <c>upper()</c>), and so needs the
    /// store's case mapping.
    /// </summary>
    public static bool ChangesCase(Predicate filter) => filter switch
    {
        AndPredicate both => ChangesCase(both.Left) || ChangesCase(both.Right),
        OrPredicate either => ChangesCase(either.Left) || ChangesCase(either.Right),
        NotPredicate negated => ChangesCase(negated.Operand),
        TextMatch m => m.Operator is TextMatchOperator.CiContains or TextMatchOperator.Search || ChangesCase(m.Property),
        Comparison c => ChangesCase(c.Property),
        InList l => ChangesCase(l.Property),
        HasPredicate h => ChangesCase(h.Property),
        ValueComparison c => ChangesCase(c.Left) || ChangesCase(c.Right),
        TextTest t => ChangesCase(t.Text) || ChangesCase(t.Affix),
        ArrayMatch m => ChangesCase(m.Condition),
        // A metric filter that reads the time, tested over each point's interval (#433): its condition all the same.
        WholeInterval w => ChangesCase(w.Condition),
        _ => false,
    };

    /// <summary>Whether <paramref name="operand"/> changes the case of text (<c>lower()</c>, <c>upper()</c>), as <see cref="ChangesCase(Predicate)"/>.</summary>
    public static bool ChangesCase(Operand operand) => operand switch
    {
        Arithmetic a => ChangesCase(a.Left) || ChangesCase(a.Right),
        Negation n => ChangesCase(n.Operand),
        Conditional c => ChangesCase(c.Condition) || ChangesCase(c.Then) || ChangesCase(c.Else),
        FunctionCall f => f.Function.ChangesCase() || f.Arguments.Any(ChangesCase),
        ComputedProperty c => ChangesCase(c.Value),
        _ => false,
    };

    private Func<Scope, bool> Build(Predicate predicate)
    {
        switch (predicate)
        {
            case AndPredicate and:
                {
                    var (left, right) = (Build(and.Left), Build(and.Right));
                    return e => left(e) && right(e);
                }

            case OrPredicate or:
                {
                    var (left, right) = (Build(or.Left), Build(or.Right));
                    return e => left(e) || right(e);
                }

            case NotPredicate not:
                {
                    var operand = Build(not.Operand);
                    return e => !operand(e);
                }

            case Comparison { Operator: ComparisonOperator.NotEqual } c:
                {
                    // != is exactly not(=), so it also matches a missing or differently typed value.
                    var equal = Comparison(c with { Operator = ComparisonOperator.Equal });
                    return e => !equal(e);
                }

            case Comparison c:
                return Comparison(c);
            case HasPredicate has:
                {
                    var isNull = IsNull(has.Property);
                    return e => !isNull(e);
                }

            case AttributesAbsent absent:
                {
                    // A key that is there, whatever its value (a JSON null too), makes it false.
                    var keys = absent.Keys.ToArray();
                    return e =>
                    {
                        var attributes = e.Event.Attributes;
                        foreach (var key in keys)
                        {
                            if (attributes.ContainsKey(key))
                            {
                                return false;
                            }
                        }

                        return true;
                    };
                }

            case TextMatch m:
                return TextMatch(m);
            case ValueComparison { Operator: ComparisonOperator.NotEqual } c:
                {
                    var equal = ValueComparison(c with { Operator = ComparisonOperator.Equal });
                    return e => !equal(e);
                }

            case ValueComparison c:
                return ValueComparison(c);
            case TextTest test:
                {
                    var (text, affix) = (Text(test.Text), Text(test.Affix));
                    return test.Operator == TextTestOperator.StartsWith
                        ? e => text(e) is { } t && affix(e) is { } a && t.StartsWith(a, StringComparison.Ordinal)
                        : e => text(e) is { } t && affix(e) is { } a && t.EndsWith(a, StringComparison.Ordinal);
                }

            case InList list:
                {
                    // Exactly the OR of property = value for each value.
                    var tests = list.Comparisons.Select(Comparison).ToArray();
                    var negated = list.Negated;
                    return e => Array.Exists(tests, test => test(e)) != negated;
                }

            case ArrayMatch match:
                {
                    var (array, condition, any) = (Json(match.Array), Build(match.Condition), match.Quantifier == Quantifier.Any);
                    return e =>
                    {
                        if (array(e) is not { ValueKind: JsonValueKind.Array } elements)
                        {
                            return false;
                        }

                        // Any: true at the first element that holds; every: false at the first that doesn't.
                        foreach (var element in elements.EnumerateArray())
                        {
                            if (condition(e with { Element = element }) == any)
                            {
                                return any;
                            }
                        }

                        return !any;
                    };
                }

            default:
                throw new NotSupportedException($"Unsupported predicate {predicate.GetType().Name}.");
        }
    }

    private Func<Scope, bool> Comparison(Comparison c)
    {
        if (c.Property is ComputedProperty computed)
        {
            // Its property's comparison, or its expression compared as a value (as SqlTranslator).
            return computed.Alias is { } alias
                ? Build(c with { Property = alias })
                : Build(new ValueComparison(computed.Value, c.Operator, c.Value, c.Span));
        }

        var op = c.Operator;
        if (c.Value is NullLiteral)
        {
            return IsNull(c.Property);
        }

        switch (c.Property)
        {
            case BuiltInProperty { Field: BuiltIn.Level } when op.IsOrdering():
                {
                    // Severity, not alphabetical; a level outside the scale has no rank, so it never matches.
                    var rank = BuiltInExtensions.Severity(((StringLiteral)c.Value).Value);
                    return e => BuiltInExtensions.Severity(e.Event.Level) is var r && r >= 0 && Holds(r.CompareTo(rank), op);
                }

            case BuiltInProperty { Field: BuiltIn.Timestamp } when c.Value is NowLiteral { Offset: var offset }:
                {
                    var time = _time;
                    return e => Holds(Microseconds(e.Event.Timestamp).CompareTo(Microseconds(time.GetUtcNow() + offset)), op);
                }

            case BuiltInProperty { Field: BuiltIn.Timestamp }:
                {
                    var value = Microseconds(((TimestampLiteral)c.Value).Value);
                    return e => Holds(Microseconds(e.Event.Timestamp).CompareTo(value), op);
                }

            case BuiltInProperty { Field: BuiltIn.EventType }:
                {
                    var value = ((NumberLiteral)c.Value).Value;
                    return e => Holds(((double)e.Event.TemplateHash).CompareTo(value), op);
                }

            case BuiltInProperty { Field: BuiltIn.Id }:
                {
                    var value = ((UuidLiteral)c.Value).Value;
                    return e => Holds(CompareUuids(e.Event.Id, value), op);
                }

            case BuiltInProperty builtIn:
                {
                    var text = Text(builtIn.Field);
                    var value = ((StringLiteral)c.Value).Value;
                    return e => text(e) is { } s && Holds(CompareCodePoints(s, value), op);
                }

            case ResourceProperty resource:
                {
                    // Resource values are always text.
                    if (c.Value is not StringLiteral { Value: var value })
                    {
                        return _ => false;
                    }

                    var key = resource.Key;
                    return e => e.Event.Resource.TryGetValue(key, out var s) && s is not null && Holds(CompareCodePoints(s, value), op);
                }

            case AttributeProperty or ElementProperty:
                return AttributeComparison(Json(c.Property), op, c.Value);
            default:
                throw Unsupported(c.Property);
        }
    }

    // Both sides as each type they can share: true when one of them compares true (see SqlTranslator).
    private Func<Scope, bool> ValueComparison(ValueComparison c)
    {
        var op = c.Operator;
        if (c.Left is NullLiteral || c.Right is NullLiteral)
        {
            var other = c.Left is NullLiteral ? c.Right : c.Left;
            switch (other.Types())
            {
                case ValueTypes.Number:
                    var number = Number(other);
                    return e => number(e) is null;
                case ValueTypes.String:
                    var text = Text(other);
                    return e => text(e) is null;
                case ValueTypes.Boolean:
                    var boolean = Boolean(other);
                    return e => boolean(e) is null;
                default:
                    return _ => true;
            }
        }

        var tests = new List<Func<Scope, bool>>();
        if ((c.Types & ValueTypes.String) != 0)
        {
            var (left, right) = (Text(c.Left), Text(c.Right));
            tests.Add(e => left(e) is { } l && right(e) is { } r && Holds(CompareCodePoints(l, r), op));
        }

        if ((c.Types & ValueTypes.Number) != 0)
        {
            var (left, right) = (Number(c.Left), Number(c.Right));
            tests.Add(e => left(e) is { } l && right(e) is { } r && Holds(l.CompareTo(r), op));
        }

        if ((c.Types & ValueTypes.Boolean) != 0)
        {
            var (left, right) = (Boolean(c.Left), Boolean(c.Right));
            tests.Add(e => left(e) is { } l && right(e) is { } r && Holds(l.CompareTo(r), op));
        }

        if (tests.Count == 1)
        {
            return tests[0];
        }

        var all = tests.ToArray();
        return e =>
        {
            foreach (var test in all)
            {
                if (test(e))
                {
                    return true;
                }
            }

            return false;
        };
    }

    /// <summary>The operand's number; null when it has none (missing, null, another type, a zero divisor, NaN).</summary>
    private Func<Scope, double?> Number(Operand operand)
    {
        switch (operand)
        {
            case ComputedProperty c:
                return Number(c.Value);
            case NumberLiteral { Value: var value }:
                return _ => value;
            case AttributeProperty or ElementProperty:
                {
                    var json = Json((Property)operand);
                    return e => json(e) is { ValueKind: JsonValueKind.Number } n ? Number(n) : null;
                }

            case BuiltInProperty { Field: BuiltIn.EventType }:
                return e => e.Event.TemplateHash;
            case Arithmetic x:
                {
                    var (left, right, op) = (Number(x.Left), Number(x.Right), x.Operator);
                    return e => left(e) is { } l && right(e) is { } r ? op.Apply(l, r) : null;
                }

            case Negation x:
                {
                    var inner = Number(x.Operand);
                    return e => -inner(e);
                }

            case Conditional c when (c.Types() & ValueTypes.Number) != 0:
                {
                    var (condition, then, otherwise) = (Build(c.Condition), Number(c.Then), Number(c.Else));
                    return e => condition(e) ? then(e) : otherwise(e);
                }

            case FunctionCall { Function: TqlFunction.Length, Arguments: [AttributeProperty or ElementProperty or ComputedProperty { Alias: AttributeProperty or ElementProperty }] } f:
                {
                    // An array's elements, else text's code points.
                    var json = Json(Resolve((Property)f.Arguments[0]));
                    return e => json(e) switch
                    {
                        { ValueKind: JsonValueKind.Array } a => a.GetArrayLength(),
                        { ValueKind: JsonValueKind.String } s => s.GetString() is var t ? CodePoints(t!, t!.Length) : null,
                        _ => null,
                    };
                }

            case FunctionCall { Function: TqlFunction.Length } f:
                {
                    var text = Text(f.Arguments[0]);
                    return e => text(e) is { } t ? CodePoints(t, t.Length) : null;
                }

            case FunctionCall { Function: TqlFunction.IndexOf } f:
                {
                    var (text, search) = (Text(f.Arguments[0]), Text(f.Arguments[1]));
                    return e => text(e) is { } t && search(e) is { } s
                        ? t.IndexOf(s, StringComparison.Ordinal) is var at && at < 0 ? -1 : CodePoints(t, at)
                        : null;
                }

            case FunctionCall { Function: TqlFunction.ToNumber } f:
                {
                    var text = Text(f.Arguments[0]);
                    return e => text(e) is { } t ? TqlNumber.Parse(t) : null;
                }

            case FunctionCall { Function: TqlFunction.HourOfDay }:
                return e => e.Event.Timestamp.UtcDateTime.Hour;
            case FunctionCall { Function: TqlFunction.DayOfWeek }:
                return e => (int)e.Event.Timestamp.UtcDateTime.DayOfWeek;
            default:
                return _ => null;
        }
    }

    /// <summary>The operand's text; null when it has none.</summary>
    private Func<Scope, string?> Text(Operand operand)
    {
        switch (operand)
        {
            case ComputedProperty c:
                return Text(c.Value);
            case FunctionCall { Function: TqlFunction.Extract } f:
                {
                    // A piped query's parse field names its group (see TqlFunction.Extract).
                    var (text, regex) = (Text(f.Arguments[0]), TqlRegex.CompileExtract(((StringLiteral)f.Arguments[1]).Value));
                    var group = f.Arguments.Count > 2 ? (int)((NumberLiteral)f.Arguments[2]).Value : 1;
                    return _strict
                        ? e => text(e) is { } t ? regex.TryExtract(t, group, out var extracted) ? extracted : throw new UndecidedException() : null
                        : e => text(e) is { } t ? regex.Extract(t, group) : null;
                }

            case StringLiteral { Value: var value }:
                return _ => value;
            case AttributeProperty or ElementProperty:
                {
                    var json = Json((Property)operand);
                    return e => json(e) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
                }

            case BuiltInProperty b when b.Field.IsText():
                return Text(b.Field);
            case ResourceProperty { Key: var key }:
                return e => e.Event.Resource.TryGetValue(key, out var s) ? s : null;
            case Conditional c when (c.Types() & ValueTypes.String) != 0:
                {
                    var (condition, then, otherwise) = (Build(c.Condition), Text(c.Then), Text(c.Else));
                    return e => condition(e) ? then(e) : otherwise(e);
                }

            case FunctionCall { Function: TqlFunction.Lower } f:
                {
                    var (text, mapping) = (Text(f.Arguments[0]), _caseMapping);
                    return e => text(e) is { } t ? mapping.ToLower(t) : null;
                }

            case FunctionCall { Function: TqlFunction.Upper } f:
                {
                    var (text, mapping) = (Text(f.Arguments[0]), _caseMapping);
                    return e => text(e) is { } t ? mapping.ToUpper(t) : null;
                }

            case FunctionCall { Function: TqlFunction.Substring } f:
                {
                    var text = Text(f.Arguments[0]);
                    var start = (int)((NumberLiteral)f.Arguments[1]).Value;
                    var length = f.Arguments.Count > 2 ? (int)((NumberLiteral)f.Arguments[2]).Value : int.MaxValue;
                    return e => text(e) is { } t ? Substring(t, start, length) : null;
                }

            case FunctionCall { Function: TqlFunction.ToText } f:
                return ToText(f.Arguments[0]);
            case FunctionCall { Function: TqlFunction.TypeOf, Arguments: [Property property] }:
                {
                    var json = Json(Resolve(property));
                    return e => json(e)?.ValueKind switch
                    {
                        JsonValueKind.String => "string",
                        JsonValueKind.Number => "number",
                        JsonValueKind.True or JsonValueKind.False => "boolean",
                        JsonValueKind.Null => "null",
                        JsonValueKind.Object => "object",
                        JsonValueKind.Array => "array",
                        _ => null,
                    };
                }

            default:
                return _ => null;
        }
    }

    /// <summary>
    /// <c>to_text</c> of the operand (see <see cref="TqlFunction.ToText"/>), as <c>SqlTranslator</c> writes it: an attribute's
    /// JSON value by its type (a JSON integer of the 64-bit range by its exact digits), an if by its branches', anything
    /// else as text, a number or a boolean, whichever it holds.
    /// </summary>
    private Func<Scope, string?> ToText(Operand operand)
    {
        var value = operand;
        while (value is ComputedProperty c)
        {
            value = c.Value;
        }

        switch (value)
        {
            case AttributeProperty or ElementProperty:
                {
                    var json = Json((Property)value);
                    return e => json(e) is { } v ? JsonText(v) : null;
                }

            case Conditional c:
                {
                    var (condition, then, otherwise) = (Build(c.Condition), ToText(c.Then), ToText(c.Else));
                    return e => condition(e) ? then(e) : otherwise(e);
                }

            default:
                {
                    var (text, number, boolean) = (Text(value), Number(value), Boolean(value));
                    return e => text(e) ?? (number(e) is { } n ? TqlText.Number(n) : null) ?? (boolean(e) is { } b ? (b ? "true" : "false") : null);
                }
        }
    }

    // A JSON value as to_text writes it: text, a boolean, a number (an integer of the 64-bit range exactly); else null.
    private static string? JsonText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => Integer(value) is { } integer ? TqlText.Integer(integer) : TqlText.Number(Number(value)),
        _ => null,
    };

    /// <summary>The operand's boolean; null when it has none.</summary>
    private Func<Scope, bool?> Boolean(Operand operand)
    {
        switch (operand)
        {
            case ComputedProperty c:
                return Boolean(c.Value);
            case BooleanLiteral { Value: var value }:
                return _ => value;
            case AttributeProperty or ElementProperty:
                {
                    var json = Json((Property)operand);
                    return e => json(e) switch
                    {
                        { ValueKind: JsonValueKind.True } => true,
                        { ValueKind: JsonValueKind.False } => false,
                        _ => null,
                    };
                }

            case Conditional c when (c.Types() & ValueTypes.Boolean) != 0:
                {
                    var (condition, then, otherwise) = (Build(c.Condition), Boolean(c.Then), Boolean(c.Else));
                    return e => condition(e) ? then(e) : otherwise(e);
                }

            default:
                return _ => null;
        }
    }

    private static Func<Scope, bool> AttributeComparison(Func<Scope, JsonElement?> json, ComparisonOperator op, Literal literal)
    {
        switch (literal)
        {
            case StringLiteral { Value: var value }:
                return e => json(e) is { ValueKind: JsonValueKind.String } s && Holds(CompareCodePoints(s.GetString()!, value), op);
            case NumberLiteral { IsBeyondDouble: true, Integer: { } integer, Value: var value }:
                // As SqlTranslator: an integer a double may round compares exactly with a stored integer.
                return e => json(e) is { ValueKind: JsonValueKind.Number } n
                    && (Integer(n) is { } stored ? Holds(stored.CompareTo(integer), op) : Holds(Number(n).CompareTo(value), op));
            case NumberLiteral { Value: var value }:
                return e => json(e) is { ValueKind: JsonValueKind.Number } n && Holds(Number(n).CompareTo(value), op);
            case BooleanLiteral { Value: var value }:
                return e => json(e) is { ValueKind: JsonValueKind.True or JsonValueKind.False } b
                    && Holds((b.ValueKind == JsonValueKind.True).CompareTo(value), op);
            default:
                throw new NotSupportedException($"Attributes are never compared with {literal.GetType().Name}.");
        }
    }

    private Func<Scope, bool> TextMatch(TextMatch m)
    {
        var value = TextMatchValue(m.Property);

        if (m.Operator == TextMatchOperator.Matches)
        {
            var regex = TqlRegex.Compile(m.Pattern.Value);
            return _strict
                ? e => value(e) is { } s && (regex.Decide(s) ?? throw new UndecidedException())
                : e => value(e) is { } s && regex.IsMatch(s);
        }

        if (m.Operator == TextMatchOperator.Search)
        {
            var search = Search(m.Pattern.Value);
            return e => value(e) is { } s && search(s);
        }

        if (m.Operator == TextMatchOperator.CiContains)
        {
            var needle = Lower(m.Pattern.Value);
            return e => value(e) is { } s && Lower(s).Contains(needle, StringComparison.Ordinal);
        }

        var like = Like(m.Pattern.Value);
        return e => value(e) is { } s && like(s);
    }

    // The text a text match reads: null for a missing or non-string value.
    private Func<Scope, string?> TextMatchValue(Property property) => Resolve(property) switch
    {
        ComputedProperty c => Text(c.Value),
        BuiltInProperty b => Text(b.Field),
        AttributeProperty or ElementProperty => Text(property),
        ResourceProperty r => e => e.Event.Resource.TryGetValue(r.Key, out var s) ? s : null,
        var other => throw Unsupported(other),
    };

    // A word search, as SqlTranslator writes it: the value's words (lower-cased, separators made single spaces) hold each
    // term's words in a row, the last whole or (a prefix) starting one; a fuzzy term, a word near enough.
    private Func<string, bool> Search(string text)
    {
        var terms = SearchQuery.Parse(text).Select(t => (Term: t, Words: SearchQuery.Words(Lower(t.Text)).Trim(' '))).ToList();
        return value =>
        {
            var words = SearchQuery.Words(Lower(value));
            foreach (var (term, termWords) in terms)
            {
                if (!SearchMatches(words, term, termWords))
                {
                    return false;
                }
            }

            return true;
        };
    }

    /// <summary>
    /// Whether <paramref name="words"/> (a value's <see cref="SearchQuery.Words"/>) hold <paramref name="term"/>, whose
    /// own words are <paramref name="termWords"/> (made the same way, without a space first or last).
    /// </summary>
    internal static bool SearchMatches(string words, SearchTerm term, string termWords)
    {
        if (termWords.Length == 0)
        {
            return false;
        }

        if (term.Fuzzy)
        {
            foreach (var word in words.Split(' '))
            {
                if (word.Length > 0 && SearchQuery.EditDistance(word, termWords, term.Distance) <= term.Distance)
                {
                    return true;
                }
            }

            return false;
        }

        return (" " + words + " ").Contains(" " + termWords + (term.Prefix ? "" : " "), StringComparison.Ordinal);
    }

    // Missing or null: a nullable built-in without a value, a missing resource key, an attribute that is absent or JSON null;
    // a computed field's property, or its expression without a value of its type.
    private Func<Scope, bool> IsNull(Property property)
    {
        switch (property)
        {
            case ComputedProperty { Alias: { } alias }:
                return IsNull(alias);
            case ComputedProperty c:
                return Build(new ValueComparison(c.Value, ComparisonOperator.Equal, new NullLiteral(c.Span), c.Span));
            case BuiltInProperty b when b.Field.IsText():
                var text = Text(b.Field);
                return e => text(e) is null;
            case BuiltInProperty:
                return _ => false;
            case ResourceProperty r:
                return e => !e.Event.Resource.TryGetValue(r.Key, out var s) || s is null;
            case AttributeProperty or ElementProperty:
                {
                    var json = Json(property);
                    return e => json(e) is not { ValueKind: not JsonValueKind.Null };
                }

            default:
                throw Unsupported(property);
        }
    }

    private static Func<Scope, string?> Text(BuiltIn field) => field switch
    {
        BuiltIn.Level => e => e.Event.Level,
        BuiltIn.Message => e => e.Event.Message,
        BuiltIn.MessageTemplate => e => e.Event.MessageTemplate,
        BuiltIn.Exception => e => e.Event.Exception,
        BuiltIn.TraceId => e => e.Event.TraceId,
        BuiltIn.SpanId => e => e.Event.SpanId,
        BuiltIn.Service => e => e.Event.Service,
        BuiltIn.Environment => e => e.Event.Environment,
        BuiltIn.ErrorGroup => e => e.Event.ErrorGroup,
        BuiltIn.Pattern => e => e.Event.Pattern,
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
    };

    private static bool Holds(int comparison, ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => comparison == 0,
        ComparisonOperator.LessThan => comparison < 0,
        ComparisonOperator.LessThanOrEqual => comparison <= 0,
        ComparisonOperator.GreaterThan => comparison > 0,
        ComparisonOperator.GreaterThanOrEqual => comparison >= 0,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    /// <summary>
    /// The JSON value of an attribute, or of the element the innermost <see cref="ArrayMatch"/> is testing (or a value
    /// inside it); null when missing.
    /// </summary>
    private static Func<Scope, JsonElement?> Json(Property property) => property switch
    {
        AttributeProperty { Path: var path } => e => e.Event.Attributes.TryGetValue(path[0], out var value) ? Resolve(value, path, 1) : null,
        ElementProperty { Path: var path } => e => Resolve(e.Element!.Value, path, 0),
        _ => throw Unsupported(property),
    };

    /// <summary>The value at a JSON Pointer-style path (its keys from <paramref name="from"/>) in a value; null when any step is missing.</summary>
    private static JsonElement? Resolve(JsonElement current, IReadOnlyList<string> path, int from)
    {
        for (var i = from; i < path.Count; i++)
        {
            if (Child(current, path[i]) is not { } next)
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    private static JsonElement? Child(JsonElement element, string key)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                // The first of duplicate keys, as the store reads them.
                foreach (var property in element.EnumerateObject())
                {
                    if (property.NameEquals(key))
                    {
                        return property.Value;
                    }
                }

                return null;
            case JsonValueKind.Array when IsArrayIndex(key, out var index):
                return index < element.GetArrayLength() ? element[index] : null;
            default:
                return null;
        }
    }

    // A JSON Pointer array index: digits, no leading zero.
    private static bool IsArrayIndex(string key, out int index)
    {
        index = 0;
        return key.Length > 0 && (key.Length == 1 || key[0] != '0') && key.All(char.IsAsciiDigit)
            && int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    // A JSON integer (no fraction or exponent) in the 64-bit range, signed or unsigned, as the stores read one; else null.
    private static Int128? Integer(JsonElement number)
    {
        var text = number.GetRawText();
        return text.AsSpan().IndexOfAny('.', 'e', 'E') < 0
            && Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            && value >= NumberLiteral.MinInteger && value <= NumberLiteral.MaxInteger
                ? value
                : null;
    }

    // A JSON number as a double; one too large for a double is ±infinity, as the store casts it.
    private static double Number(JsonElement number) =>
        number.TryGetDouble(out var value) ? value : double.Parse(number.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture);

    // The store keeps timestamps to the microsecond.
    private static long Microseconds(DateTimeOffset time) => time.UtcTicks / 10;

    // UUIDs order by their bytes, as their text does.
    private static int CompareUuids(Guid a, Guid b)
    {
        Span<byte> x = stackalloc byte[16];
        Span<byte> y = stackalloc byte[16];
        a.TryWriteBytes(x, bigEndian: true, out _);
        b.TryWriteBytes(y, bigEndian: true, out _);
        return x.SequenceCompareTo(y);
    }

    // Code point (UTF-8 byte) order; plain UTF-16 order differs once surrogate pairs are involved.
    private static int CompareCodePoints(string a, string b)
    {
        var length = Math.Min(a.Length, b.Length);
        for (var i = 0; i < length; i++)
        {
            var (x, y) = (a[i], b[i]);
            if (x != y)
            {
                return Weight(x).CompareTo(Weight(y));
            }
        }

        return a.Length.CompareTo(b.Length);

        // Surrogates (U+10000 and up) sort after the rest of the BMP.
        static int Weight(char c) => char.IsSurrogate(c) ? c + 0x10000 : c;
    }

    // The number of code points in text[..end] (a surrogate pair is one).
    private static int CodePoints(string text, int end)
    {
        var count = end;
        for (var i = 0; i < end - 1; i++)
        {
            if (char.IsHighSurrogate(text[i]) && char.IsLowSurrogate(text[i + 1]))
            {
                count--;
                i++;
            }
        }

        return count;
    }

    // At most length code points from code point start; empty past the end.
    private static string Substring(string text, int start, int length)
    {
        var (from, codePoint) = (0, 0);
        for (; from < text.Length && codePoint < start; codePoint++)
        {
            from += IsPair(text, from) ? 2 : 1;
        }

        var to = from;
        for (var taken = 0; to < text.Length && taken < length; taken++)
        {
            to += IsPair(text, to) ? 2 : 1;
        }

        return text[from..to];

        static bool IsPair(string text, int i) => char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
    }

    // Lower-cases one code point at a time (simple case mapping), as the store does.
    private string Lower(string text) => _caseMapping.ToLower(text);

    // like: case-sensitive, whole value, % the only wildcard.
    private static Func<string, bool> Like(string pattern)
    {
        var parts = pattern.Split('%');
        if (parts.Length == 1)
        {
            return s => s.Equals(pattern, StringComparison.Ordinal);
        }

        var (first, last) = (parts[0], parts[^1]);
        var middle = parts[1..^1].Where(p => p.Length > 0).ToArray();
        return s =>
        {
            if (s.Length < first.Length + last.Length || !s.StartsWith(first, StringComparison.Ordinal) || !s.EndsWith(last, StringComparison.Ordinal))
            {
                return false;
            }

            // Leftmost match of each middle part, in order, between the prefix and the suffix.
            var at = first.Length;
            var end = s.Length - last.Length;
            foreach (var part in middle)
            {
                var found = s.AsSpan(at, end - at).IndexOf(part, StringComparison.Ordinal);
                if (found < 0)
                {
                    return false;
                }

                at += found + part.Length;
            }

            return true;
        };
    }

    // The property a computed field stands for, when it is one; else the property itself.
    private static Property Resolve(Property property) => property is ComputedProperty { Alias: { } alias } ? alias : property;

    private static NotSupportedException Unsupported(Property property) => new($"Unsupported property {property.GetType().Name}.");
}
