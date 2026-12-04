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
/// (UTF-8 byte order); <c>ci_contains</c> lower-cases both sides one code point at a time with the store's own table
/// (<see cref="CaseMapping"/>: simple case mapping, U+0130 to <c>i</c>); <c>matches</c> runs <see cref="TqlRegex"/>'s
/// .NET translation of the RE2 pattern (time-limited per value, see <see cref="TqlRegex.Matcher"/>); attribute paths
/// follow JSON Pointer rules (the first of duplicate keys; array elements by a canonical index); numbers compare as
/// doubles, so a JSON number too large for one is ±infinity.
/// </remarks>
public static class EventPredicate
{
    /// <summary>Builds the test once; it is then cheap to run per event and safe to share across threads.</summary>
    public static Func<LogEvent, bool> Compile(Predicate filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return Build(filter);
    }

    private static Func<LogEvent, bool> Build(Predicate predicate)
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

            case TextMatch m:
                return TextMatch(m);
            case InList list:
                {
                    // Exactly the OR of property = value for each value.
                    var tests = list.Comparisons.Select(Comparison).ToArray();
                    var negated = list.Negated;
                    return e => Array.Exists(tests, test => test(e)) != negated;
                }

            default:
                throw new NotSupportedException($"Unsupported predicate {predicate.GetType().Name}.");
        }
    }

    private static Func<LogEvent, bool> Comparison(Comparison c)
    {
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
                    return e => BuiltInExtensions.Severity(e.Level) is var r && r >= 0 && Holds(r.CompareTo(rank), op);
                }

            case BuiltInProperty { Field: BuiltIn.Timestamp }:
                {
                    var value = Microseconds(((TimestampLiteral)c.Value).Value);
                    return e => Holds(Microseconds(e.Timestamp).CompareTo(value), op);
                }

            case BuiltInProperty { Field: BuiltIn.EventType }:
                {
                    var value = ((NumberLiteral)c.Value).Value;
                    return e => Holds(((double)e.TemplateHash).CompareTo(value), op);
                }

            case BuiltInProperty { Field: BuiltIn.Id }:
                {
                    var value = ((UuidLiteral)c.Value).Value;
                    return e => Holds(CompareUuids(e.Id, value), op);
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
                    return e => e.Resource.TryGetValue(key, out var s) && s is not null && Holds(CompareCodePoints(s, value), op);
                }

            case AttributeProperty attribute:
                return AttributeComparison(attribute.Path, op, c.Value);
            default:
                throw Unsupported(c.Property);
        }
    }

    private static Func<LogEvent, bool> AttributeComparison(IReadOnlyList<string> path, ComparisonOperator op, Literal literal)
    {
        switch (literal)
        {
            case StringLiteral { Value: var value }:
                return e => Resolve(e, path) is { ValueKind: JsonValueKind.String } s && Holds(CompareCodePoints(s.GetString()!, value), op);
            case NumberLiteral { Value: var value }:
                return e => Resolve(e, path) is { ValueKind: JsonValueKind.Number } n && Holds(Number(n).CompareTo(value), op);
            case BooleanLiteral { Value: var value }:
                return e => Resolve(e, path) is { ValueKind: JsonValueKind.True or JsonValueKind.False } b
                    && Holds((b.ValueKind == JsonValueKind.True).CompareTo(value), op);
            default:
                throw new NotSupportedException($"Attributes are never compared with {literal.GetType().Name}.");
        }
    }

    private static Func<LogEvent, bool> TextMatch(TextMatch m)
    {
        Func<LogEvent, string?> value = m.Property switch
        {
            BuiltInProperty b => Text(b.Field),
            AttributeProperty a => e => Resolve(e, a.Path) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null,
            ResourceProperty r => e => e.Resource.TryGetValue(r.Key, out var s) ? s : null,
            _ => throw Unsupported(m.Property),
        };

        if (m.Operator == TextMatchOperator.Matches)
        {
            var regex = TqlRegex.Compile(m.Pattern.Value);
            return e => value(e) is { } s && regex.IsMatch(s);
        }

        if (m.Operator == TextMatchOperator.CiContains)
        {
            var needle = Lower(m.Pattern.Value);
            return e => value(e) is { } s && Lower(s).Contains(needle, StringComparison.Ordinal);
        }

        var like = Like(m.Pattern.Value);
        return e => value(e) is { } s && like(s);
    }

    // Missing or null: a nullable built-in without a value, a missing resource key, an attribute that is absent or JSON null.
    private static Func<LogEvent, bool> IsNull(Property property)
    {
        switch (property)
        {
            case BuiltInProperty b when b.Field.IsText():
                var text = Text(b.Field);
                return e => text(e) is null;
            case BuiltInProperty:
                return _ => false;
            case ResourceProperty r:
                return e => !e.Resource.TryGetValue(r.Key, out var s) || s is null;
            case AttributeProperty a:
                return e => Resolve(e, a.Path) is not { ValueKind: not JsonValueKind.Null };
            default:
                throw Unsupported(property);
        }
    }

    private static Func<LogEvent, string?> Text(BuiltIn field) => field switch
    {
        BuiltIn.Level => e => e.Level,
        BuiltIn.Message => e => e.Message,
        BuiltIn.MessageTemplate => e => e.MessageTemplate,
        BuiltIn.Exception => e => e.Exception,
        BuiltIn.TraceId => e => e.TraceId,
        BuiltIn.SpanId => e => e.SpanId,
        BuiltIn.Service => e => e.Service,
        BuiltIn.Environment => e => e.Environment,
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

    /// <summary>The value at a JSON Pointer-style path into the attributes; null when any step is missing.</summary>
    private static JsonElement? Resolve(LogEvent e, IReadOnlyList<string> path)
    {
        if (!e.Attributes.TryGetValue(path[0], out var current))
        {
            return null;
        }

        for (var i = 1; i < path.Count; i++)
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

    // Lower-cases one code point at a time (simple case mapping), as the store's lower() does.
    private static string Lower(string text) => CaseMapping.ToLower(text);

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

    private static NotSupportedException Unsupported(Property property) => new($"Unsupported property {property.GetType().Name}.");
}
