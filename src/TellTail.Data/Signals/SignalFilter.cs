using System.Globalization;
using TellTail.Query;
using TellTail.Query.Sql;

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
    /// Most nodes (<see cref="TqlTree.Size"/>, "terms" to users) selected signals and the filter (or whole aggregate
    /// query) with them may come to together; more is refused (<see cref="Combine"/>), on every store alike, before it
    /// runs. Each filter is at most
    /// <see cref="TqlParser.MaxLength"/> characters, but up to <see cref="Signal.MaxSelected"/> signals and the filter
    /// would otherwise reach a store as one: on ClickHouse, past the query size and syntax tree limits its reads allow
    /// (#206). The densest filter at the length limit has about 4,900 nodes (<c>a[*][?].b[*][?]=1</c>), so two such (a
    /// filter and a signal) fit unless computed fields add to them, as do dozens of everyday signals. The SQL of any
    /// filter is linear in its nodes, at most about 500 bytes per node (<c>a=b</c> on ClickHouse; SqlGrowthTests), so
    /// the most this allows is about 5 MB (4.7 MB measured), under a third of ClickHouse's <c>max_query_size</c> for
    /// reads.
    /// </summary>
    public const int MaxCombinedSize = 10_000;

    /// <summary>
    /// Most characters the selected signals' bound values (text, times, ids, numbers and property paths) may take as sent
    /// to a store (<see cref="ValuesLength"/>); more is refused (<see cref="Combine"/>) like <see cref="MaxCombinedSize"/>.
    /// ClickHouse's driver sends them in the request URL, which ClickHouse refuses over 1 MiB (<c>http_max_uri_size</c>);
    /// see <see cref="ClickHouseDialect.UrlLength"/>. Measured as sent, the term cap adds nothing to it, and a search's
    /// filter at the length limit, with computed field references that write out as much more as a query may expand
    /// (<see cref="ComputedFields.MaxExpansion"/>), adds about 95,000 more, so the most a search sends is about 615,000
    /// characters (SignalFilterTests, <c>CapShapes.Packed</c>): under three quarters of the limit. It fits fourteen signals at the length limit written in three-byte characters, and any 50
    /// of mostly ASCII text.
    /// </summary>
    public const int MaxSignalValues = 512 * 1024;

    /// <summary>
    /// Most characters signals and the filter or query they narrow may take as sent together (<see cref="ValuesLength"/>):
    /// an aggregate query's variables and ad-hoc filters can make it large on its own (its own values don't count toward
    /// <see cref="MaxSignalValues"/>). Refused past it, naming the signals' share; under the 1 MiB ClickHouse takes, with
    /// room for the rest of the URL.
    /// </summary>
    public const int MaxValues = 960 * 1024;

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
    /// signals and <paramref name="filter"/> together are past <see cref="MaxCombinedSize"/>, the signals' values past
    /// <see cref="MaxSignalValues"/>, or theirs and <paramref name="filter"/>'s together past <see cref="MaxValues"/>. <paramref name="computed"/>:
    /// the computed fields the filters may use (none if null). <paramref name="query"/>: the aggregate query they narrow
    /// (ANDed before its own <c>where</c>), measured whole with them.
    /// </summary>
    public static (Predicate? Filter, string? Error, bool TooLarge) Combine(
        IEnumerable<Signal> signals, Predicate? filter, ComputedFields? computed = null, AggregateQuery? query = null)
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
        if (combined is null)
        {
            return (result, null, false);
        }

        TqlNode measured = query is null ? result! : query with { Where = And(result, query.Where) };
        return TooLarge(measured, combined, query is null ? "filter" : "query") is { } tooLarge ? (null, tooLarge, true) : (result, null, false);
    }

    /// <summary>
    /// How many characters <paramref name="node"/>'s bound values take as sent to a store: its parameters as translated for
    /// ClickHouse, in its request URL (<see cref="ClickHouseDialect.UrlLength"/>), which every value kind counts toward at
    /// its written length. 0 if it doesn't translate (running it fails the same way). With <paramref name="within"/>: at
    /// least that, from a walk of its nodes (<see cref="ClickHouseDialect.UrlLengthBound"/>) while the walk's bound is
    /// within it, translated only past it (a translation at the term cap takes tens of milliseconds and hundreds of MB).
    /// </summary>
    public static long ValuesLength(TqlNode node, long? within = null)
    {
        if (within is { } limit && ClickHouseDialect.UrlLengthBound(node) is var bound && bound <= limit)
        {
            return bound;
        }

        try
        {
            return ClickHouseDialect.UrlLength(node switch
            {
                AggregateQuery query => SqlTranslator.TranslateAggregate(query, ClickHouseDialect.Instance, "events", [], "1").Parameters,
                Predicate filter => SqlTranslator.Translate(filter, ClickHouseDialect.Instance).Parameters,
                _ => throw new ArgumentException("A filter or an aggregate query.", nameof(node)),
            });
        }
        catch (TqlException)
        {
            return 0;
        }
    }

    /// <summary>
    /// <paramref name="query"/> narrowed by the signals' combined filter (ANDed before its <c>where</c>), as
    /// <see cref="Combine"/> measures and refuses it.
    /// </summary>
    public static (AggregateQuery? Query, string? Error, bool TooLarge) Narrow(
        IEnumerable<Signal> signals, AggregateQuery query, ComputedFields? computed = null)
    {
        var (filter, error, tooLarge) = Combine(signals, null, computed, query);
        return error is not null ? (null, error, tooLarge)
            : filter is null ? (query, null, false)
            : (query with { Where = query.Where is null ? filter : new AndPredicate(filter, query.Where, query.Where.Span) }, null, false);
    }

    /// <summary>
    /// <see cref="Narrow"/>'s query, or its error thrown: <see cref="SignalsTooLargeException"/> when the signals and the
    /// query are too large to run together, else <see cref="InvalidOperationException"/>.
    /// </summary>
    public static AggregateQuery NarrowOrThrow(IEnumerable<Signal> signals, AggregateQuery query, ComputedFields? computed = null) =>
        Narrow(signals, query, computed) switch
        {
            ({ } narrowed, _, _) => narrowed,
            (_, var error, true) => throw new SignalsTooLargeException(error!),
            (_, var error, _) => throw new InvalidOperationException(error),
        };

    /// <summary>
    /// Why the selected signals (<paramref name="signals"/>, their combined filter) and the filter or query they run in
    /// (<paramref name="what"/>), <paramref name="whole"/> together, can't run: more than <see cref="MaxCombinedSize"/>
    /// nodes, the signals' values past <see cref="MaxSignalValues"/>, or all values past <see cref="MaxValues"/>. Null if
    /// they can. The values are translated only when a walk's bound is past a cap (<see cref="ValuesLength"/>).
    /// </summary>
    private static string? TooLarge(TqlNode whole, Predicate signals, string what)
    {
        var size = whole.Size();
        if (size > MaxCombinedSize)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"The selected signals and the {what} are too large to run together: {size:N0} terms, at most {MaxCombinedSize:N0}. Select fewer signals, or shorten their filters or the {what}.");
        }

        var theirs = ValuesLength(signals, MaxSignalValues);
        if (theirs > MaxSignalValues)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"The selected signals are too large to run together: their values take {Kilobytes(theirs):N0} KB as sent to the store, at most {MaxSignalValues / 1024:N0} KB. Select fewer signals, or shorten their filters.");
        }

        // The signals' share in the message as sent (theirs may be the walk's bound).
        var all = ValuesLength(whole, MaxValues);
        return all > MaxValues
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"The selected signals and the {what} are too large to run together: their values take {Kilobytes(all):N0} KB as sent to the store ({Kilobytes(ValuesLength(signals)):N0} KB of it the signals'), at most {MaxValues / 1024:N0} KB. Select fewer signals, or shorten their filters or the {what}.")
            : null;
    }

    // Rounded up, so just over the cap never reads as at it.
    private static long Kilobytes(long characters) => (characters + 1023) / 1024;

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

/// <summary>Selected signals and the query they narrow are too large to run together (<see cref="SignalFilter.Combine"/>).</summary>
public sealed class SignalsTooLargeException(string message) : InvalidOperationException(message);
