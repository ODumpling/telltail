using TellTail.Query;

namespace TellTail.Core.Events;

public sealed partial class EventPredicate
{
    // BM25's usual constants: how soon more occurrences stop adding (k1), and how much a longer value counts against them (b).
    private const double K1 = 1.2;
    private const double B = 0.75;

    /// <summary>
    /// Builds a ranking of events by how well they match the word searches (<c>property search '...'</c>) of
    /// <paramref name="filter"/>: those outside any <c>not</c>, an array's elements (<c>[?]</c>, <c>[*]</c>) and an
    /// <c>if</c>. Given events the filter matched, it scores each, higher for a better match; with no such search every
    /// score is 0. <paramref name="caseMapping"/> and <paramref name="time"/> as for <see cref="Compile"/>.
    /// </summary>
    /// <remarks>
    /// BM25 over the events given: a term adds more the more often it occurs in its property's value (a fuzzy word less
    /// for each edit: 1 / (1 + edits) an occurrence), the shorter that value is in words next to the others', and the
    /// fewer of the events have it at all (so a term all of them have, as each term of a search they all match, adds by
    /// its occurrences and the value's length only).
    /// </remarks>
    public static Func<IReadOnlyList<LogEvent>, double[]> CompileRelevance(Predicate filter, CaseMapping? caseMapping = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var predicate = new EventPredicate(caseMapping ?? CaseMapping.Embedded, time ?? TimeProvider.System);
        var fields = new List<Func<Scope, string?>>();
        var fieldOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var terms = new List<(int Field, SearchTerm Term, string Words)>();
        foreach (var search in Searches(filter))
        {
            var key = search.Property.ToString()!;
            if (!fieldOf.TryGetValue(key, out var field))
            {
                fieldOf[key] = field = fields.Count;
                fields.Add(predicate.TextMatchValue(search.Property));
            }

            foreach (var term in SearchQuery.Parse(search.Pattern.Value))
            {
                terms.Add((field, term, SearchQuery.Words(predicate.Lower(term.Text)).Trim(' ')));
            }
        }

        return events =>
        {
            var scores = new double[events.Count];
            if (terms.Count == 0 || events.Count == 0)
            {
                return scores;
            }

            // Each event's values made words, their lengths in words, and each term's weighted occurrences.
            var lengths = new int[events.Count, fields.Count];
            var frequencies = new double[events.Count, terms.Count];
            for (var i = 0; i < events.Count; i++)
            {
                var scope = new Scope(events[i], null);
                for (var f = 0; f < fields.Count; f++)
                {
                    var words = fields[f](scope) is { } value ? SearchQuery.Words(predicate.Lower(value)) : null;
                    lengths[i, f] = words is null ? 0 : words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                    for (var t = 0; t < terms.Count; t++)
                    {
                        if (terms[t].Field == f && words is not null)
                        {
                            frequencies[i, t] = Occurrences(words, terms[t].Term, terms[t].Words);
                        }
                    }
                }
            }

            for (var t = 0; t < terms.Count; t++)
            {
                var field = terms[t].Field;
                double total = 0;
                var having = 0;
                for (var i = 0; i < events.Count; i++)
                {
                    total += lengths[i, field];
                    having += frequencies[i, t] > 0 ? 1 : 0;
                }

                var average = Math.Max(total / events.Count, 1);
                var idf = Math.Log(1 + ((events.Count - having + 0.5) / (having + 0.5)));
                for (var i = 0; i < events.Count; i++)
                {
                    var tf = frequencies[i, t];
                    if (tf > 0)
                    {
                        scores[i] += idf * tf * (K1 + 1) / (tf + (K1 * (1 - B + (B * lengths[i, field] / average))));
                    }
                }
            }

            return scores;
        };
    }

    // The word searches a match is ranked by: under and/or only.
    private static IEnumerable<TextMatch> Searches(Predicate filter) => filter switch
    {
        AndPredicate and => Searches(and.Left).Concat(Searches(and.Right)),
        OrPredicate or => Searches(or.Left).Concat(Searches(or.Right)),
        TextMatch { Operator: TextMatchOperator.Search } m => [m],
        _ => [],
    };

    // How often words (SearchQuery.Words) hold the term: its occurrences, or for a fuzzy word each word near enough,
    // counting 1 / (1 + its edits).
    private static double Occurrences(string words, SearchTerm term, string termWords)
    {
        if (termWords.Length == 0)
        {
            return 0;
        }

        if (term.Fuzzy)
        {
            double weight = 0;
            foreach (var word in words.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (SearchQuery.EditDistance(word, termWords, term.Distance) is var edits && edits <= term.Distance)
                {
                    weight += 1.0 / (1 + edits);
                }
            }

            return weight;
        }

        var text = " " + words + " ";
        var needle = " " + termWords + (term.Prefix ? "" : " ");
        var count = 0;

        // Occurrences side by side share the space between them (" a a " holds " a " twice).
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length - 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
