using System.Globalization;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Ingest;
using TellTail.Ingest.Text;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Log patterns (<see cref="EventPatterns"/>) over the events a search finds: each pattern's events and their trend, the
/// largest first. Built from TQL aggregates (<see cref="IEventQuery.AggregateAsync"/>), so every store answers it the
/// same way and the <c>Query:*</c> limits apply as to any query.
/// </summary>
public static class PatternEndpoints
{
    /// <summary>Patterns returned by default.</summary>
    public const int DefaultLimit = 50;

    /// <summary>Most patterns one request returns.</summary>
    public const int MaxLimit = 200;

    /// <summary>Most buckets in a trend (fewer when <c>Query:MaxRows</c> can't hold that many for every pattern).</summary>
    public const int MaxBuckets = 40;

    // Longest sample message returned.
    private const int MaxSampleLength = 1000;

    // Newest events read for the listed patterns' samples, per pattern listed (Samples).
    private const int SamplesPerPattern = 4;

    // Searches run at once for the samples of patterns the newest events miss (Samples).
    private const int SampleSearches = 4;

    // Times events can have (ingest refuses others): the range is clamped to them, so bounds such as 0001-01-01 and
    // 9999-12-31 don't reach the stores or the bucket arithmetic.
    private static readonly DateTimeOffset StoredFrom = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset StoredTo = EventNormalizer.MaxTimestamp.AddTicks(1);

    // Trend bucket widths, narrowest first, as TQL time() widths; a range too long for the widest (over 40 years) takes
    // whole days, as many as fit the buckets (Width).
    private static readonly (TimeSpan Width, string Tql)[] Steps =
    [
        .. new[] { 1, 2, 5, 10, 15, 30 }.Select(n => (TimeSpan.FromSeconds(n), $"{n}s")),
        .. new[] { 1, 2, 5, 10, 15, 30 }.Select(n => (TimeSpan.FromMinutes(n), $"{n}m")),
        .. new[] { 1, 2, 3, 6, 12 }.Select(n => (TimeSpan.FromHours(n), $"{n}h")),
        .. new[] { 1, 2, 7, 14, 30, 90, 180, 366 }.Select(n => (TimeSpan.FromDays(n), $"{n}d")),
    ];

    // Events stored before patterns have none: they group by event type instead.
    private const string GroupKeys = "@Pattern, if @Pattern = null then @EventType else null";

    public static RouteGroupBuilder MapPatternEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/events/patterns", List).WithName("ListEventPatterns").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        return api;
    }

    /// <summary>
    /// The log patterns of the events matching <c>filter</c> and <c>signals</c> in <c>from</c> (inclusive) to <c>to</c>
    /// (exclusive), as <c>GET /api/events</c> takes them: the <c>limit</c> largest (default <see cref="DefaultLimit"/>, at
    /// most <see cref="MaxLimit"/> and <c>Query:MaxRows</c>), each with its events, its text, a sample message, the TQL
    /// that finds its events, and its events per bucket of <c>times</c> (the same buckets for every pattern, at most
    /// <see cref="MaxBuckets"/> over the range; without <c>from</c>, from the day of the oldest event). <c>total</c> counts
    /// every matching event, <c>groups</c> every pattern; <c>truncated</c> when there are more than returned;
    /// <c>trendsOmitted</c> when patterns are listed without trends (<c>Query:MaxRows</c> can't hold them). Events stored
    /// before patterns group by event type (<c>key</c> null). The range is clamped to the times events can have (1970 to
    /// 2149-06-06). Errors as <c>GET /api/events</c>.
    /// </summary>
    private static async Task<IResult> List(
        IEventQuery query, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter, string? signals,
        SignalService signalService, RequestAccessScope access, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (limit is < 1)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["The limit must be at least 1."] });
        }

        var (where, invalid) = await EventEndpoints.ResolveFilterAsync(filter, signals, from, to, signalService, limits.Value, time, access, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        var now = time.GetUtcNow();
        from = from is { } f ? Stored(f) : null;
        to = to is { } t ? Stored(t) : null;
        var take = limits.Value.CapRows(Math.Min(limit ?? DefaultLimit, MaxLimit));
        Task<AggregateResult> RunAsync(AggregateQuery aggregate, Predicate? also, int rows, DateTimeOffset? until = null) =>
            query.AggregateAsync(
                new EventAggregation
                {
                    Query = aggregate with { Where = And(where, also) },
                    From = from,
                    To = until ?? to,
                    Now = now,
                    Limit = limits.Value.CapRows(rows),
                },
                cancellationToken);

        // The largest groups, one more than asked for to tell whether there are more; only counted, so no message is read.
        // A key TQL can't hold (NUL: not one ingest gives) is left out: its events couldn't be found by it.
        var groups = await RunAsync(TqlParser.ParseAggregate($"select count(*) group by {GroupKeys} order by count(*) desc"), null, take + 1);
        var truncated = groups.Truncated || groups.Rows.Count > take;
        var listed = groups.Rows.Take(take)
            .Select(r => new Group((string?)r[0], (string?)r[0] is null ? EventType(r[1]) : null, Long(r[2])))
            .Where(g => g.Key?.Contains('\0', StringComparison.Ordinal) != true)
            .ToList();
        var samples = await SamplesAsync(query, listed, where, from, to, now, limits.Value, cancellationToken);
        var rows = listed.Select(g => Row(g, samples.GetValueOrDefault(g.Id, ("", "")))).ToList();

        long total;
        int distinct;
        if (truncated)
        {
            // Every event has an event type, so an event without a pattern is in one of the second count's groups.
            var counts = (await RunAsync(
                TqlParser.ParseAggregate("select count(*), count(distinct @Pattern), count(distinct if @Pattern = null then @EventType else null)"),
                null,
                1)).Rows[0];
            total = Long(counts[0]);
            distinct = (int)(Long(counts[1]) + Long(counts[2]));
        }
        else
        {
            total = rows.Sum(r => r.Count);
            distinct = rows.Count;
        }

        // Trends: every listed group's events per bucket, in one query. Without a from, from the day of the oldest event.
        var start = from;
        if (start is null && rows.Count > 0)
        {
            var oldest = await query.SearchAsync(
                new EventSearch { Filter = where, To = to, Now = now, Order = EventOrder.OldestFirst, Limit = 1 }, cancellationToken);
            start = oldest.Count > 0 ? Stored(new DateTimeOffset(oldest[0].Timestamp.UtcDateTime.Date, TimeSpan.Zero)) : null;
        }

        // Without a to, now; or from, when it is later (a range of events dated in the future: no buckets).
        var end = to ?? (from > now ? from.Value : Stored(now));

        // Each group's buckets, plus two for the edges (alignment, events outside the range) must fit in Query:MaxRows.
        var buckets = rows.Count == 0 ? 0 : Math.Min(MaxBuckets, (limits.Value.MaxRows / rows.Count) - 2);
        IReadOnlyList<DateTimeOffset> times = [];
        string? bucket = null;
        var trendsOmitted = false;
        if (start is { } first && first < end)
        {
            trendsOmitted = true;
            var trend = (AggregateResult?)null;
            var (width, label) = buckets < 2 ? default : Width(first, end, buckets);
            if (buckets >= 2)
            {
                // Built with the width itself: one over 366 days is past what time() takes.
                var aggregate = TqlParser.ParseAggregate($"select count(*) group by time(1d), {GroupKeys}");
                aggregate = aggregate with { GroupBy = [new TimeBucket(width, aggregate.GroupBy[0].Span), .. aggregate.GroupBy.Skip(1)] };

                // Up to end even without a to, so events dated in the future (ingest takes them) can't add buckets or rows.
                trend = await RunAsync(aggregate, Listed(listed), rows.Count * (buckets + 2), end);
            }

            if (trend is { Truncated: false })
            {
                trendsOmitted = false;
                bucket = label;
                times = Times(width, first, end);
                var series = rows.ToDictionary(r => (r.Key, r.EventType), _ => new long[times.Count]);
                foreach (var row in trend.Rows)
                {
                    if (row[0] is DateTimeOffset at && series.TryGetValue(((string?)row[1], EventType(row[2])), out var counts))
                    {
                        counts[Bucket(width, times[0], times.Count, at)] += Long(row[3]);
                    }
                }

                // Without a to, the counts take in events after end (dated in the future): they count in the last bucket,
                // so a trend sums to its count (but for events stored between the two queries).
                if (to is null)
                {
                    foreach (var r in rows)
                    {
                        var counts = series[(r.Key, r.EventType)];
                        counts[^1] += Math.Max(0, r.Count - counts.Sum());
                    }
                }

                rows = [.. rows.Select(r => r with { Trend = series[(r.Key, r.EventType)] })];
            }
        }

        return TypedResults.Ok(new PatternsDto(total, distinct, truncated, from ?? start, end, bucket, times, rows, trendsOmitted));
    }

    // A listed group: its pattern key, or (stored before patterns) its event type, and its events.
    private sealed record Group(string? Key, uint? EventType, long Count)
    {
        public (string? Key, uint? EventType) Id => (Key, EventType);
    }

    // The latest event's template and message of each group: from the newest events of the listed groups, a few per group,
    // so most groups never read a message; each group not among them (one group's events crowd it out) from its own newest
    // event, a few searches at a time.
    private static async Task<Dictionary<(string? Key, uint? EventType), (string Template, string Message)>> SamplesAsync(
        IEventQuery query, List<Group> listed, Predicate? where, DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset now,
        QueryLimitOptions limits, CancellationToken cancellationToken)
    {
        var samples = new Dictionary<(string? Key, uint? EventType), (string Template, string Message)>();
        if (listed.Count == 0)
        {
            return samples;
        }

        var wanted = listed.Select(g => g.Id).ToHashSet();
        var newest = await query.SearchAsync(
            new EventSearch
            {
                Filter = And(where, Listed(listed)),
                From = from,
                To = to,
                Now = now,
                Limit = limits.CapRows(Math.Min(EventSearch.MaxLimit, listed.Count * SamplesPerPattern)),
            },
            cancellationToken);
        foreach (var e in newest)
        {
            (string?, uint?) id = (e.Pattern, e.Pattern is null ? e.TemplateHash : null);
            if (wanted.Contains(id))
            {
                samples.TryAdd(id, (e.MessageTemplate, e.Message));
            }
        }

        var missing = listed.Where(g => !samples.ContainsKey(g.Id)).ToList();
        var found = new System.Collections.Concurrent.ConcurrentDictionary<(string? Key, uint? EventType), (string Template, string Message)>();
        await Parallel.ForEachAsync(
            missing,
            new ParallelOptions { MaxDegreeOfParallelism = SampleSearches, CancellationToken = cancellationToken },
            async (group, token) =>
            {
                var latest = await query.SearchAsync(
                    new EventSearch { Filter = And(where, Listed([group])), From = from, To = to, Now = now, Limit = 1 }, token);
                if (latest.Count > 0)
                {
                    found[group.Id] = (latest[0].MessageTemplate, latest[0].Message);
                }
            });
        foreach (var (id, sample) in found)
        {
            samples.TryAdd(id, sample);
        }

        return samples;
    }

    private static PatternDto Row(Group group, (string Template, string Message) sample)
    {
        var pattern = EventPatterns.Of(sample.Template, sample.Message, group.Key);
        var filter = group.Key is not null
            ? $"@Pattern = {Literal(group.Key)}"
            : $"@EventType = {group.EventType!.Value.ToString(CultureInfo.InvariantCulture)} and @Pattern = null";
        return new PatternDto(group.Key, group.EventType, pattern.Text, pattern.Templated, group.Count, Sample(sample.Message), filter, null);
    }

    // A TQL string of text (whatever the store holds: a key that isn't one can't change the query).
    private static string Literal(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string Sample(string message) =>
        message.Length <= MaxSampleLength
            ? message
            : message[..(char.IsHighSurrogate(message[MaxSampleLength - 1]) ? MaxSampleLength - 1 : MaxSampleLength)] + MessageMasker.Cut;

    // Only the listed groups' events (at least one): by key, or (stored before patterns) by event type without one.
    private static Predicate Listed(IEnumerable<Group> rows)
    {
        var keys = rows.Where(r => r.Key is not null).Select(r => Literal(r.Key!)).ToList();
        var types = rows.Where(r => r.Key is null).Select(r => r.EventType!.Value.ToString(CultureInfo.InvariantCulture)).ToList();
        var parts = new List<string>(2);
        if (keys.Count > 0)
        {
            parts.Add($"@Pattern in [{string.Join(", ", keys)}]");
        }

        if (types.Count > 0)
        {
            parts.Add($"(@Pattern = null and @EventType in [{string.Join(", ", types)}])");
        }

        return TqlParser.Parse(string.Join(" or ", parts));
    }

    private static Predicate? And(Predicate? left, Predicate? right) =>
        left is null ? right : right is null ? left : new AndPredicate(left, right, left.Span);

    // A time clamped to those events can have.
    private static DateTimeOffset Stored(DateTimeOffset at) => at < StoredFrom ? StoredFrom : at > StoredTo ? StoredTo : at;

    // The narrowest step whose buckets over [first, end) number at most buckets (2 or more); past the widest, whole days.
    private static (TimeSpan Width, string Tql) Width(DateTimeOffset first, DateTimeOffset end, int buckets)
    {
        foreach (var step in Steps)
        {
            if (Count(step.Width, first, end) <= buckets)
            {
                return step;
            }
        }

        // Alignment adds at most one bucket, so this fits or is a day short.
        var days = (long)Math.Ceiling((end - first).TotalDays / (buckets - 1));
        while (Count(TimeSpan.FromDays(days), first, end) > buckets)
        {
            days++;
        }

        return (TimeSpan.FromDays(days), $"{days.ToString(CultureInfo.InvariantCulture)}d");
    }

    // Buckets of width that cover [start, end) (both stored times, Stored): the first starts at start aligned down to a
    // multiple of width from the epoch, as time() aligns them. In whole ticks: a double loses ticks this far from 1970.
    private static long Count(TimeSpan width, DateTimeOffset start, DateTimeOffset end) =>
        Index(width, end - TimeSpan.FromTicks(1)) - Index(width, start) + 1;

    // Every bucket start from start aligned down to end: Count(width, start, end) of them.
    private static List<DateTimeOffset> Times(TimeSpan width, DateTimeOffset start, DateTimeOffset end)
    {
        var first = Index(width, start);
        var count = Count(width, start, end);
        var times = new List<DateTimeOffset>((int)count);
        for (var i = 0L; i < count; i++)
        {
            times.Add(DateTimeOffset.UnixEpoch + TimeSpan.FromTicks((first + i) * width.Ticks));
        }

        return times;
    }

    // The bucket from the epoch (width apart) that holds at.
    private static long Index(TimeSpan width, DateTimeOffset at)
    {
        var (quotient, remainder) = Math.DivRem((at - DateTimeOffset.UnixEpoch).Ticks, width.Ticks);
        return remainder < 0 ? quotient - 1 : quotient;
    }

    // The bucket of times (count of them from first, width apart) that holds a time() bucket starting at; one outside them
    // (never: the trend query covers the same range) in the nearest.
    private static int Bucket(TimeSpan width, DateTimeOffset first, int count, DateTimeOffset at) =>
        (int)Math.Clamp(Index(width, at) - Index(width, first), 0, count - 1);

    private static long Long(object? value) => value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static uint? EventType(object? value) => value is null ? null : Convert.ToUInt32(value, CultureInfo.InvariantCulture);

    /// <param name="Total">Events matching the filter in the range.</param>
    /// <param name="Groups">Patterns those events have (events stored before patterns: event types).</param>
    /// <param name="Truncated">More patterns than <paramref name="Patterns"/> holds.</param>
    /// <param name="From">Where the trends start: the range's <c>from</c>, else the day of the oldest event.</param>
    /// <param name="To">The range's end: its <c>to</c>, else now.</param>
    /// <param name="Bucket">The trend bucket width as TQL writes it (<c>5m</c>); null without trends.</param>
    /// <param name="Times">Each trend bucket's start (UTC), oldest first.</param>
    /// <param name="Patterns">The largest patterns, the most events first.</param>
    /// <param name="TrendsOmitted">
    /// Patterns are listed without trends: <c>Query:MaxRows</c> can't hold even two buckets for each, or their buckets.
    /// </param>
    public sealed record PatternsDto(
        long Total, int Groups, bool Truncated, DateTimeOffset? From, DateTimeOffset To, string? Bucket,
        IReadOnlyList<DateTimeOffset> Times, IReadOnlyList<PatternDto> Patterns, bool TrendsOmitted);

    /// <param name="Key">The pattern key (<c>@Pattern</c>); null for events stored before patterns.</param>
    /// <param name="EventType">For events stored before patterns, their event type (<c>@EventType</c>).</param>
    /// <param name="Text">The message template, or the message with what varies masked (<c>&lt;n&gt;</c>, <c>&lt;ip&gt;</c>, ...).</param>
    /// <param name="Templated">Whether <paramref name="Text"/> is a message template.</param>
    /// <param name="Count">Events of the pattern matching the filter in the range.</param>
    /// <param name="Sample">The message of the pattern's latest event.</param>
    /// <param name="Filter">TQL that finds the pattern's events (<c>@Pattern = '…'</c>); <c>not (…)</c> leaves them out.</param>
    /// <param name="Trend">Events per bucket of <see cref="PatternsDto.Times"/>; null without trends.</param>
    public sealed record PatternDto(
        string? Key, uint? EventType, string Text, bool Templated, long Count, string Sample, string Filter, IReadOnlyList<long>? Trend);
}
