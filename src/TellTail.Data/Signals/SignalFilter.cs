using System.Globalization;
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
    /// Most nodes (<see cref="TqlTree.Size"/>, "terms" to users) selected signals and the filter with them may come to
    /// together; more is refused (<see cref="TooLarge"/>), on every store alike, before it runs. Each filter is at most
    /// <see cref="TqlParser.MaxLength"/> characters, but up to <see cref="Signal.MaxSelected"/> signals and the filter
    /// would otherwise reach a store as one: on ClickHouse, past the query size and syntax tree limits its reads allow
    /// (#206). The densest filter at the length limit has about 4,300 nodes, so two such (a filter and a signal) fit, as
    /// do dozens of everyday signals; no filter at the limit comes to more than about 500 bytes of SQL per node, so the
    /// most this allows is about 5 MB, a third of ClickHouse's <c>max_query_size</c> for reads.
    /// </summary>
    public const int MaxCombinedSize = 10_000;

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
    /// if there are none, never refused for its size). Error = a stored filter no longer parses, or (<c>TooLarge</c>) the
    /// signals and <paramref name="filter"/> together are past <see cref="MaxCombinedSize"/>. <paramref name="computed"/>:
    /// the computed fields the filters may use (none if null).
    /// </summary>
    public static (Predicate? Filter, string? Error, bool TooLarge) Combine(IEnumerable<Signal> signals, Predicate? filter, ComputedFields? computed = null)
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
                    return (null, $"Signal “{signal.Title}” has an invalid filter: {ex.Message}", false);
                }

                either = either is null ? parsed : new OrPredicate(either, parsed, Empty);
            }

            combined = And(combined, either);
        }

        var result = And(combined, filter);
        return combined is not null && TooLarge(result!) is { } tooLarge ? (null, tooLarge, true) : (result, null, false);
    }

    /// <summary>
    /// Why selected signals and the filter with them (<paramref name="combined"/>, ANDed) can't run together: they come
    /// to more than <see cref="MaxCombinedSize"/> nodes. Null if they can.
    /// </summary>
    public static string? TooLarge(Predicate combined)
    {
        var size = combined.Size();
        return size <= MaxCombinedSize
            ? null
            : string.Create(
                CultureInfo.InvariantCulture,
                $"The selected signals and the filter are too large to run together: {size:N0} terms, at most {MaxCombinedSize:N0}. Select fewer signals, or shorten their filters or your own.");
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
