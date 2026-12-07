using System.Globalization;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data.Alerts;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Alerts.Anomaly;

/// <summary>A rule's (or a preview's) query, resolved and narrowed by its signals: an event aggregate or a metric query.</summary>
public sealed record AnomalyQuery(AggregateQuery? Events, MetricQuery? Metric)
{
    /// <summary>The query counts (a window without events is 0, not no value): event and distinct counts, a metric's count.</summary>
    public bool Counts => Events is { } query ? AlertQuery.NoEventsValue(query) == 0 : AlertQuery.NoDataValue(Metric!) == 0;

    /// <summary>The query groups (by properties): each group has a baseline of its own.</summary>
    public bool Grouped => (Events?.GroupBy ?? Metric!.GroupBy).Count > 0;

    /// <summary>How two rows of one group (and bucket) combine: as an alert's grouped evaluation combines them.</summary>
    public AggregateFunction Function => Events is { } query
        ? query.Aggregates[0].Function
        : Metric!.Function switch
        {
            MetricFunction.Count or MetricFunction.Sum or MetricFunction.Increase or MetricFunction.Rate => AggregateFunction.Sum,
            MetricFunction.Min => AggregateFunction.Min,
            MetricFunction.Max => AggregateFunction.Max,
            _ => AggregateFunction.Avg,
        };

    /// <summary>
    /// An alert query (<see cref="AlertQuery.Validate"/>) narrowed by <paramref name="signals"/> as they are now.
    /// </summary>
    /// <exception cref="TqlException">The query is invalid.</exception>
    /// <exception cref="InvalidOperationException">The signals can't be combined, or narrow a metric query.</exception>
    public static AnomalyQuery Resolve(string text, IReadOnlyCollection<Signal> signals, ComputedFields computed)
    {
        if (AlertQuery.IsMetric(text))
        {
            return signals.Count == 0 ? new(null, AlertQuery.ParseMetric(text)) : throw new InvalidOperationException(AlertQuery.MetricSignalsError);
        }

        var query = AlertQuery.Parse(text, computed);
        if (signals.Count > 0)
        {
            var (where, error) = SignalFilter.Combine(signals, query.Where, computed);
            query = error is null ? query with { Where = where } : throw new InvalidOperationException(error);
        }

        return new(query, null);
    }

    /// <summary>
    /// The query narrowed to one group's key values (<see cref="AlertGroupKey.Filter"/>: each a literal, so a bound
    /// parameter), to read that group alone; null if no key can be written. It may still return other groups.
    /// </summary>
    public AnomalyQuery? Narrow(AlertGroupKey group, ComputedFields computed)
    {
        var target = Events is null ? TqlTarget.Metrics : TqlTarget.Events;
        if (group.Filter(computed, target) is not { } text)
        {
            return null;
        }

        var filter = TqlParser.Parse(text, target, Events is null ? ComputedFields.Empty : computed);
        return Events is { } query
            ? this with { Events = query with { Where = And(query.Where, filter) } }
            : this with { Metric = Metric! with { Where = And(Metric.Where, filter) } };

        static Predicate And(Predicate? where, Predicate filter) => where is null ? filter : new AndPredicate(where, filter, default);
    }
}

/// <summary>One series' history: its value per window-wide bucket (by the bucket's start) where it had rows.</summary>
public sealed class SeriesHistory(AlertGroupKey? key)
{
    /// <summary>The group; null for an ungrouped query.</summary>
    public AlertGroupKey? Key { get; } = key;

    /// <summary><see cref="AlertGroupKey.Id"/>, or empty for an ungrouped query.</summary>
    public string Id => Key?.Id ?? "";

    public Dictionary<DateTimeOffset, double?> Buckets { get; } = [];

    /// <summary>Where the series' history starts (its first bucket, unless set otherwise).</summary>
    public DateTimeOffset HistoryFrom { get; set; } = DateTimeOffset.MaxValue;
}

/// <summary>What <see cref="AnomalyHistory.ReadAsync"/> read.</summary>
/// <param name="From">The start of the history read (later than asked if <see cref="Shortened"/>).</param>
/// <param name="To">The end: the end of the last whole bucket.</param>
/// <param name="Shortened">The row limit was reached: older history was left out.</param>
/// <param name="Capped">More groups than one bucket's query could return (the rest of that bucket's groups are missing).</param>
public sealed record HistoryRead(IReadOnlyList<SeriesHistory> Series, DateTimeOffset From, DateTimeOffset To, bool Shortened, bool Capped);

/// <summary>A series' values over a range with what its baseline expected (null where nothing was), for charts.</summary>
public sealed record AnomalyPoints(
    IReadOnlyList<DateTimeOffset> Times,
    IReadOnlyList<double?> Values,
    IReadOnlyList<double?> Expected,
    IReadOnlyList<double?> Lower,
    IReadOnlyList<double?> Upper,
    IReadOnlyList<bool> Anomalies);

/// <summary>
/// Reads a query's history in window-wide buckets (<c>group by time(window), …</c>), bounded: from the end of the last
/// whole bucket back, a range at a time, each query at most <c>Query:MaxRows</c> rows under <c>Query:Timeout</c> (a range
/// whose rows are cut short is read again in halves), and no more than <see cref="AnomalyOptions.MaxRows"/> rows per
/// series seen so far (up to <c>seriesCap</c> of them; older history is then left out). Buckets start at multiples of
/// the window since the Unix epoch, as <c>time()</c> does on every store, so ranges cut at those never split one.
/// </summary>
public static class AnomalyHistory
{
    /// <summary>
    /// The history of <paramref name="query"/> from <paramref name="from"/> to <paramref name="to"/> (both rounded down
    /// to a bucket). <paramref name="groupsHint"/>: how many groups it had last time, to size the first range.
    /// <paramref name="maxRows"/>: most rows per series, for up to <paramref name="seriesCap"/> series.
    /// </summary>
    public static async Task<HistoryRead> ReadAsync(
        IEventQuery events,
        IMetricQuery metrics,
        AnomalyQuery query,
        TimeSpan window,
        DateTimeOffset from,
        DateTimeOffset to,
        DateTimeOffset now,
        int queryRows,
        int maxRows,
        int seriesCap,
        TimeSpan timeout,
        int groupsHint,
        CancellationToken cancellationToken)
    {
        var start = Floor(from, window);
        var end = Floor(to, window);
        var series = new Dictionary<string, SeriesHistory>(StringComparer.Ordinal);
        var bucketsPerQuery = Math.Max(1, queryRows / Math.Max(1, groupsHint));
        var read = 0;
        var capped = false;
        var cursor = end;
        while (cursor > start && read < (long)maxRows * Math.Clamp(series.Count, 1, Math.Max(1, seriesCap)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var span = TimeSpan.FromTicks(window.Ticks * Math.Min(bucketsPerQuery, (cursor - start).Ticks / window.Ticks));
            var rangeFrom = cursor - span;
            var result = await QueryTimeout.RunAsync(timeout, ct => RunAsync(events, metrics, query, window, rangeFrom, cursor, now, queryRows, ct), cancellationToken);
            if (result.Truncated && bucketsPerQuery > 1)
            {
                // More rows than one query returns: the range again, in halves.
                bucketsPerQuery = Math.Max(1, (int)(span.Ticks / window.Ticks) / 2);
                continue;
            }

            capped |= result.Truncated;
            Add(series, result, query.Function);
            read += result.Rows.Count;
            cursor = rangeFrom;
            if (result.Rows.Count < queryRows / 4 && bucketsPerQuery < int.MaxValue / 2)
            {
                bucketsPerQuery *= 2;
            }
        }

        foreach (var s in series.Values)
        {
            s.HistoryFrom = s.Buckets.Count == 0 ? cursor : s.Buckets.Keys.Min();
        }

        return new HistoryRead([.. series.Values.OrderBy(s => s.Id, StringComparer.Ordinal)], cursor, end, cursor > start, capped);
    }

    /// <summary>
    /// When an event store's history starts in <paramref name="from"/> to <paramref name="to"/>: the first hour with
    /// any event (null if none), so an ungrouped count is 0, not unknown, from then on.
    /// </summary>
    public static async Task<DateTimeOffset?> EventsStartAsync(
        IEventQuery events, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var span = new TextSpan(0, 0);
        var count = new Aggregate(AggregateFunction.Count, null, null, span);
        var query = new AggregateQuery([count], null, [new TimeBucket(TimeSpan.FromHours(1), span)], span);
        var result = await QueryTimeout.RunAsync(
            timeout,
            ct => events.AggregateAsync(new EventAggregation { Query = query, From = from, To = to, Now = now, Limit = 1 }, ct),
            cancellationToken);
        return result.Rows.Count > 0 && Time(result.Rows[0][0]) is { } first ? first : null;
    }

    /// <summary>
    /// The values a baseline learns from: each bucket from the series' history start, but not before
    /// <paramref name="from"/> (the start of what was read), to <paramref name="to"/>; for a count, buckets without a row
    /// are 0.
    /// </summary>
    public static IEnumerable<(DateTimeOffset Start, double Value)> Samples(
        SeriesHistory series, TimeSpan window, DateTimeOffset from, DateTimeOffset to, bool counts)
    {
        if (!counts)
        {
            foreach (var (start, value) in series.Buckets.OrderBy(b => b.Key))
            {
                if (value is { } v && start >= from && start + window <= to)
                {
                    yield return (start, v);
                }
            }

            yield break;
        }

        for (var start = Ceiling(series.HistoryFrom > from ? series.HistoryFrom : from, window); start + window <= to; start += window)
        {
            yield return (start, series.Buckets.GetValueOrDefault(start) ?? 0);
        }
    }

    /// <summary>
    /// The series from <paramref name="from"/> to <paramref name="to"/>, bucket by bucket, with its band and which
    /// buckets deviate (none while <paramref name="ready"/> is false). A count is 0 in buckets without a row after its
    /// history starts and <paramref name="readFrom"/> (where what was read starts: before it, it is unknown).
    /// </summary>
    public static AnomalyPoints Points(
        SeriesHistory? series, BaselineSlots? slots, TimeSpan window, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readFrom, bool counts,
        double sensitivity, AnomalyDirection direction, double minDeviation, bool ready)
    {
        var known = series is null ? DateTimeOffset.MaxValue : Floor(series.HistoryFrom, window) is var first && first > readFrom ? first : readFrom;
        var times = new List<DateTimeOffset>();
        var values = new List<double?>();
        var expected = new List<double?>();
        var lower = new List<double?>();
        var upper = new List<double?>();
        var anomalies = new List<bool>();
        for (var start = Floor(from, window); start + window <= to; start += window)
        {
            var value = series?.Buckets.GetValueOrDefault(start) ?? (counts && start >= known ? 0 : null);
            var band = slots is null ? null : AnomalyModel.Band(slots, start + window, window, sensitivity, counts);
            times.Add(start);
            values.Add(value);
            expected.Add(band?.Expected);
            lower.Add(band?.Lower);
            upper.Add(band?.Upper);
            anomalies.Add(ready && band is not null && AnomalyModel.Deviates(band, value, direction, minDeviation));
        }

        return new AnomalyPoints(times, values, expected, lower, upper, anomalies);
    }

    /// <summary><paramref name="at"/> rounded down to a multiple of <paramref name="window"/> since the Unix epoch.</summary>
    public static DateTimeOffset Floor(DateTimeOffset at, TimeSpan window)
    {
        var ticks = (at - DateTimeOffset.UnixEpoch).Ticks;
        var floored = ticks - (((ticks % window.Ticks) + window.Ticks) % window.Ticks);
        return DateTimeOffset.UnixEpoch.AddTicks(floored);
    }

    private static DateTimeOffset Ceiling(DateTimeOffset at, TimeSpan window) => Floor(at, window) is var floor && floor < at ? floor + window : floor;

    // One query of buckets: the rule's query grouped by time(window) first (so rows come oldest first), then its groups.
    private static Task<AggregateResult> RunAsync(
        IEventQuery events, IMetricQuery metrics, AnomalyQuery query, TimeSpan window, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now,
        int limit, CancellationToken cancellationToken)
    {
        if (query.Events is { } aggregate)
        {
            var bucketed = aggregate with { GroupBy = [new TimeBucket(window, aggregate.Span), .. aggregate.GroupBy], OrderBy = [], Limit = null };
            return events.AggregateAsync(new EventAggregation { Query = bucketed, From = from, To = to, Now = now, Limit = limit }, cancellationToken);
        }

        var metric = query.Metric!;
        return metrics.RunAsync(metric with { GroupBy = [new TimeBucket(window, metric.Span), .. metric.GroupBy] }, from, to, now, limit, cancellationToken);
    }

    private static void Add(Dictionary<string, SeriesHistory> series, AggregateResult result, AggregateFunction function)
    {
        // The time column first, then the group keys, then the value.
        var keys = result.Columns.Skip(1).ToList();
        foreach (var row in result.Rows)
        {
            if (Time(row[0]) is not { } start)
            {
                continue;
            }

            var key = keys.Any(c => c.Kind == ColumnKind.Group) ? AlertGroupKey.From(keys, row[1..]) : null;
            var id = key?.Id ?? "";
            if (!series.TryGetValue(id, out var history))
            {
                series[id] = history = new SeriesHistory(key);
            }

            var value = row[^1] is { } cell ? Convert.ToDouble(cell, CultureInfo.InvariantCulture) : (double?)null;
            history.Buckets[start] = history.Buckets.TryGetValue(start, out var existing)
                ? AlertEvaluator.Combine(function, AlertOperator.GreaterThan, existing, value)
                : value;
        }
    }

    private static DateTimeOffset? Time(object? cell) => cell switch
    {
        DateTimeOffset at => at,
        DateTime at => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)),
        _ => null,
    };
}
