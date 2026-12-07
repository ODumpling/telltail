using TellTail.Query;

namespace TellTail.Data.Signals;

/// <summary>
/// How selected signals combine into one filter, for every read path (event search and export, <c>/api/query</c>,
/// live tail, dashboards and alerts): signals that share a <see cref="Signal.Group"/> (compared case-insensitively)
/// are ORed together and the groups are ANDed; each ungrouped signal is ANDed on its own. The caller's own filter is
/// ANDed on the end.
/// </summary>
public static class SignalFilter
{
    /// <summary>Group names compare case-insensitively.</summary>
    public static readonly StringComparer GroupComparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// A group's name, wherever its signals' spellings could differ (saving re-spells them alike, but a race can leave
    /// two): the spelling of its lowest-id signal. Null if none has a group. The web app's <c>arrangeSignals</c> agrees.
    /// </summary>
    public static string? GroupName(IEnumerable<Signal> members) =>
        members.Where(s => s.Group is not null).MinBy(s => s.Id)?.Group;

    /// <summary>
    /// The signals in combine order: ungrouped ones first (by id), then each group (by name, its signals by id). A
    /// group's name is <see cref="GroupName"/>. Duplicates (by id) are dropped.
    /// </summary>
    public static IReadOnlyList<(string? Group, IReadOnlyList<Signal> Signals)> Arrange(IEnumerable<Signal> signals)
    {
        var unique = signals.DistinctBy(s => s.Id).OrderBy(s => s.Id).ToList();
        var ungrouped = unique.Where(s => s.Group is null).Select(s => ((string?)null, (IReadOnlyList<Signal>)[s]));
        var grouped = unique.Where(s => s.Group is not null)
            .GroupBy(s => s.Group!, GroupComparer)
            .Select(g => (Group: GroupName(g), Signals: (IReadOnlyList<Signal>)[.. g]))
            .OrderBy(g => g.Group, GroupComparer).ThenBy(g => g.Group, StringComparer.Ordinal);
        return [.. ungrouped, .. grouped];
    }

    /// <summary>
    /// The signals' combined filter with <paramref name="filter"/> ANDed on the end (just <paramref name="filter"/>
    /// if there are none). Error = a stored filter no longer parses. <paramref name="computed"/>: the computed fields the
    /// filters may use (none if null).
    /// </summary>
    public static (Predicate? Filter, string? Error) Combine(IEnumerable<Signal> signals, Predicate? filter, ComputedFields? computed = null)
    {
        Predicate? combined = null;
        foreach (var (_, members) in Arrange(signals))
        {
            Predicate? either = null;
            foreach (var signal in members)
            {
                Predicate parsed;
                try
                {
                    parsed = TqlParser.Parse(signal.Filter, computed: computed ?? ComputedFields.Empty);
                }
                catch (TqlException ex)
                {
                    return (null, $"Signal “{signal.Title}” has an invalid filter: {ex.Message}");
                }

                either = either is null ? parsed : new OrPredicate(either, parsed, Empty);
            }

            combined = And(combined, either);
        }

        return (And(combined, filter), null);
    }

    /// <summary>
    /// The combination in words, for status lines and alert messages: <c>Errors · Level: Error or Warning · Service: api</c>
    /// (ungrouped signals by title, then each group); null if there are none.
    /// </summary>
    public static string? Describe(IEnumerable<Signal> signals)
    {
        var parts = Arrange(signals).Select(g => g.Group is null
            ? g.Signals[0].Title
            : $"{g.Group}: {string.Join(" or ", g.Signals.Select(s => s.Title))}").ToList();
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>A group as stored: trimmed, null if empty.</summary>
    public static string? NormalizeGroup(string? group) => string.IsNullOrWhiteSpace(group) ? null : group.Trim();

    private static readonly TextSpan Empty = new(0, 0);

    private static Predicate? And(Predicate? left, Predicate? right) =>
        left is null ? right : right is null ? left : new AndPredicate(left, right, Empty);
}
