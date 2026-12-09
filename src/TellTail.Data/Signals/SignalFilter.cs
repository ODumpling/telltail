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
    /// Most bytes of text (<see cref="TqlTree.TextBytes"/>: quoted values and attribute names, UTF-8) selected signals and
    /// the filter or query with them may bind together; more is refused (<see cref="Combine"/>) like
    /// <see cref="MaxCombinedSize"/>. ClickHouse's driver sends bound values in the request URL, escaped and
    /// percent-encoded, and ClickHouse refuses a URL over 1 MiB (<c>http_max_uri_size</c>); sending them as form data
    /// instead would cap the SQL itself at 128 KiB (<c>http_max_field_value_size</c>, set only in a server profile). A
    /// byte of text takes at most 12 characters there (a backslash in a <c>like</c> pattern: escaped for the pattern, again
    /// by the driver, then percent-encoded; three for most bytes) and a term about 20: the two caps reached at once, the
    /// worst way, come to about 570,000 characters (SignalFilterTests). It fits four signals at the length limit written in
    /// three-byte characters, a dozen in ASCII, beside everyday ones.
    /// </summary>
    public const int MaxCombinedText = 48 * 1024;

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
    /// signals and <paramref name="filter"/> together are past <see cref="MaxCombinedSize"/> or <see cref="MaxCombinedText"/>. <paramref name="computed"/>:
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
        return TooLarge(measured, query is null ? "filter" : "query") is { } tooLarge ? (null, tooLarge, true) : (result, null, false);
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
    /// Why selected signals and the filter or query they run in (<paramref name="what"/>), <paramref name="combined"/>
    /// together, can't run: more than <see cref="MaxCombinedSize"/> nodes or <see cref="MaxCombinedText"/> bytes of text.
    /// Null if they can.
    /// </summary>
    private static string? TooLarge(TqlNode combined, string what)
    {
        var size = combined.Size();
        var text = combined.TextBytes();
        var over = size > MaxCombinedSize ? string.Create(CultureInfo.InvariantCulture, $"{size:N0} terms, at most {MaxCombinedSize:N0}")
            : text > MaxCombinedText ? string.Create(CultureInfo.InvariantCulture, $"{Kilobytes(text):N0} KB of quoted text and names, at most {MaxCombinedText / 1024:N0} KB")
            : null;
        return over is null ? null : $"The selected signals and the {what} are too large to run together: {over}. Select fewer signals, or shorten their filters or your {what}.";
    }

    // Rounded up, so just over the cap never reads as at it.
    private static int Kilobytes(int bytes) => (bytes + 1023) / 1024;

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
