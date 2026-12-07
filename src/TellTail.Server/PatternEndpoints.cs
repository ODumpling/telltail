using System.Globalization;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Signals;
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

    // Trend bucket widths, narrowest first, as TQL time() widths.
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
        api.MapGet("/events/patterns", List).WithName("ListEventPatterns").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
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
    /// before patterns group by event type (<c>key</c> null). Errors as <c>GET /api/events</c>.
    /// </summary>
    private static async Task<IResult> List(
        IEventQuery query, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter, string? signals,
        SignalService signalService, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (limit is < 1)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["The limit must be at least 1."] });
        }

        var (where, invalid) = await EventEndpoints.ResolveFilterAsync(filter, signals, from, to, signalService, limits.Value, time, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        var now = time.GetUtcNow();
        var take = limits.Value.CapRows(Math.Min(limit ?? DefaultLimit, MaxLimit));
        Task<AggregateResult> RunAsync(string tql, Predicate? also, int rows) =>
            query.AggregateAsync(
                new EventAggregation
                {
                    Query = TqlParser.ParseAggregate(tql) with { Where = And(where, also) },
                    From = from,
                    To = to,
                    Now = now,
                    Limit = limits.Value.CapRows(rows),
                },
                cancellationToken);

        // The largest groups, one more than asked for to tell whether there are more; only counted, so no message is read.
        var groups = await RunAsync($"select count(*) group by {GroupKeys} order by count(*) desc", null, take + 1);
        var truncated = groups.Truncated || groups.Rows.Count > take;
        var listed = groups.Rows.Take(take).Select(r => new Group((string?)r[0], (string?)r[0] is null ? EventType(r[1]) : null, Long(r[2]))).ToList();
        var samples = await SamplesAsync(query, listed, where, from, to, now, limits.Value, RunAsync, cancellationToken);
        var rows = listed.Select(g => Row(g, samples.GetValueOrDefault(g.Id, ("", "")))).ToList();

        long total;
        int distinct;
        if (truncated)
        {
            var counts = (await RunAsync(
                $"select count(*), count(distinct @Pattern), count(distinct if @Pattern = null then @EventType else null)", null, 1)).Rows[0];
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
            start = oldest.Count > 0 ? new DateTimeOffset(oldest[0].Timestamp.UtcDateTime.Date, TimeSpan.Zero) : null;
        }

        var end = to ?? now;

        // Each group's buckets, plus two for the edges (alignment, events outside the range) must fit in Query:MaxRows.
        var buckets = rows.Count == 0 ? 0 : Math.Min(MaxBuckets, (limits.Value.MaxRows / rows.Count) - 2);
        IReadOnlyList<DateTimeOffset> times = [];
        string? bucket = null;
        var trendsOmitted = false;
        if (start is { } first && first < end)
        {
            trendsOmitted = true;
            var (width, tql) = Steps.FirstOrDefault(s => Count(s.Width, first, end) <= buckets, Steps[^1]);
            var trend = buckets < 2 ? null : await RunAsync($"select count(*) group by time({tql}), {GroupKeys}", Listed(listed), rows.Count * (buckets + 2));
            if (trend is { Truncated: false })
            {
                trendsOmitted = false;
                bucket = tql;
                times = Times(width, first, end, trend.Rows.Select(r => (DateTimeOffset)r[0]!));
                var index = times.Select((t, i) => (t, i)).ToDictionary(x => x.t, x => x.i);
                var series = rows.ToDictionary(r => (r.Key, r.EventType), _ => new long[times.Count]);
                foreach (var row in trend.Rows)
                {
                    if (series.TryGetValue(((string?)row[1], EventType(row[2])), out var counts))
                    {
                        counts[index[(DateTimeOffset)row[0]!]] += Long(row[3]);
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
    // so most groups never read a message; the groups not among them (no recent events) from last() over their own events.
    private static async Task<Dictionary<(string? Key, uint? EventType), (string Template, string Message)>> SamplesAsync(
        IEventQuery query, List<Group> listed, Predicate? where, DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset now,
        QueryLimitOptions limits, Func<string, Predicate?, int, Task<AggregateResult>> runAsync, CancellationToken cancellationToken)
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
        if (missing.Count > 0)
        {
            var rest = await runAsync($"select last(@MessageTemplate), last(@Message) group by {GroupKeys}", Listed(missing), missing.Count + 1);
            foreach (var row in rest.Rows)
            {
                var key = (string?)row[0];
                samples.TryAdd((key, key is null ? EventType(row[1]) : null), ((string?)row[2] ?? "", (string?)row[3] ?? ""));
            }
        }

        return samples;
    }

    private static PatternDto Row(Group group, (string Template, string Message) sample)
    {
        var pattern = EventPatterns.Of(sample.Template, sample.Message);
        var filter = group.Key is not null
            ? $"@Pattern = '{group.Key}'"
            : group.EventType is { } type ? $"@EventType = {type.ToString(CultureInfo.InvariantCulture)} and @Pattern = null" : "@Pattern = null";
        return new PatternDto(group.Key, group.EventType, pattern.Text, pattern.Templated, group.Count, Sample(sample.Message), filter, null);
    }

    private static string Sample(string message) =>
        message.Length <= MaxSampleLength
            ? message
            : message[..(char.IsHighSurrogate(message[MaxSampleLength - 1]) ? MaxSampleLength - 1 : MaxSampleLength)] + MessageMasker.Cut;

    // Only the listed groups' events: by key, or (stored before patterns) by event type without one.
    private static Predicate Listed(IEnumerable<Group> rows)
    {
        var keys = rows.Where(r => r.Key is not null).Select(r => $"'{r.Key}'").ToList();
        var types = rows.Where(r => r.Key is null && r.EventType is not null)
            .Select(r => r.EventType!.Value.ToString(CultureInfo.InvariantCulture)).ToList();
        var parts = new List<string>(2);
        if (keys.Count > 0)
        {
            parts.Add($"@Pattern in [{string.Join(", ", keys)}]");
        }

        if (types.Count > 0)
        {
            parts.Add($"(@Pattern = null and @EventType in [{string.Join(", ", types)}])");
        }

        return TqlParser.Parse(parts.Count > 0 ? string.Join(" or ", parts) : "@Pattern = null and @EventType = null");
    }

    private static Predicate? And(Predicate? left, Predicate? right) =>
        left is null ? right : right is null ? left : new AndPredicate(left, right, left.Span);

    // Buckets of width that cover [start, end): the first starts at start aligned down (as time() aligns them).
    private static long Count(TimeSpan width, DateTimeOffset start, DateTimeOffset end) =>
        (long)Math.Ceiling((end - DateTimeOffset.UnixEpoch) / width) - (long)Math.Floor((start - DateTimeOffset.UnixEpoch) / width);

    // Every bucket start from start aligned down to end, widened to any bucket with events outside (no from, future events).
    private static List<DateTimeOffset> Times(TimeSpan width, DateTimeOffset start, DateTimeOffset end, IEnumerable<DateTimeOffset> seen)
    {
        var low = DateTimeOffset.UnixEpoch + (width * Math.Floor((start - DateTimeOffset.UnixEpoch) / width));
        var high = end;
        foreach (var t in seen)
        {
            low = t < low ? t : low;
            high = t + width > high ? t + width : high;
        }

        var times = new List<DateTimeOffset>();
        for (var t = low; t < high; t += width)
        {
            times.Add(t);
        }

        return times;
    }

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
