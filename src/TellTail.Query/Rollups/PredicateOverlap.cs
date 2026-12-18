using System.Globalization;

namespace TellTail.Query.Rollups;

/// <summary>Whether two filters can't both hold for one event, as far as their written equalities show.</summary>
public static class PredicateOverlap
{
    /// <summary>
    /// True when no event can match both <paramref name="a"/> and <paramref name="b"/>: each <c>and</c>s an equality (or
    /// <c>in</c> list) on the same property, with no value in common (<c>@Service = 'debug'</c> and
    /// <c>@Service in ['api', 'web']</c>). False whenever that isn't shown (any other conditions, a missing filter).
    /// </summary>
    public static bool Disjoint(Predicate? a, Predicate? b)
    {
        var left = Allowed(a);
        if (left.Count == 0)
        {
            return false;
        }

        foreach (var (property, values) in Allowed(b))
        {
            if (left.TryGetValue(property, out var other) && !values.Overlaps(other))
            {
                return true;
            }
        }

        return false;
    }

    // The values each property is limited to by the filter's and-ed equalities and in lists (by property text).
    private static Dictionary<string, HashSet<string>> Allowed(Predicate? filter)
    {
        var allowed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var pending = new Stack<Predicate>();
        if (filter is not null)
        {
            pending.Push(filter);
        }

        while (pending.TryPop(out var next))
        {
            IEnumerable<Literal>? values = null;
            Property? property = null;
            switch (next)
            {
                case AndPredicate and:
                    pending.Push(and.Left);
                    pending.Push(and.Right);
                    continue;
                case Comparison { Operator: ComparisonOperator.Equal } comparison:
                    (property, values) = (comparison.Property, [comparison.Value]);
                    break;
                case InList { Negated: false } list:
                    (property, values) = (list.Property, list.Values);
                    break;
            }

            if (property is null || values is null)
            {
                continue;
            }

            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in values)
            {
                if (Key(value) is not { } key)
                {
                    // A value this can't compare (null, a time): any.
                    keys = null;
                    break;
                }

                keys.Add(key);
            }

            if (keys is null)
            {
                continue;
            }

            var name = property.ToString()!;
            if (allowed.TryGetValue(name, out var existing))
            {
                existing.IntersectWith(keys);
            }
            else
            {
                allowed[name] = keys;
            }
        }

        return allowed;
    }

    // Values that are equal only when these are: typed, so 1 and '1' (which never equal the same value) differ.
    private static string? Key(Literal value) => value switch
    {
        StringLiteral s => "s:" + s.Value,
        NumberLiteral n => "n:" + (n.Value == 0 ? "0" : n.Value.ToString("R", CultureInfo.InvariantCulture)),
        BooleanLiteral b => b.Value ? "b:true" : "b:false",
        _ => null,
    };
}
