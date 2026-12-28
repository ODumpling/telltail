using System.Globalization;
using TellTail.Core.Access;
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
    /// <exception cref="InvalidOperationException">
    /// The signals can't be combined (<see cref="SignalsTooLargeException"/>: they are too large to run with the query), or
    /// narrow a metric query.
    /// </exception>
    public static AnomalyQuery Resolve(string text, IReadOnlyCollection<Signal> signals, ComputedFields computed)
    {
        if (AlertQuery.IsMetric(text))
        {
            return signals.Count == 0 ? new(null, AlertQuery.ParseMetric(text)) : throw new InvalidOperationException(AlertQuery.MetricSignalsError);
        }

        var query = AlertQuery.Parse(text, computed);
        if (signals.Count > 0)
        {
            query = SignalFilter.NarrowOrThrow(signals, query, computed);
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

/// <summary>
/// One series' history: its value per window-wide bucket where it had a row with a value. Kept in pages of buckets from
/// <see cref="Origin"/> (the start of the read), each made when a row first falls in it, so it takes about 8 bytes per
/// bucket read, not per bucket of the range.
/// </summary>
public sealed class SeriesHistory(AlertGroupKey? key, DateTimeOffset origin, TimeSpan window)
{
    private const int PageSize = 1024;
    private readonly SortedDictionary<long, double[]> _pages = [];

    /// <summary>The group; null for an ungrouped query.</summary>
    public AlertGroupKey? Key { get; } = key;

    /// <summary><see cref="AlertGroupKey.Id"/>, or empty for an ungrouped query.</summary>
    public string Id => Key?.Id ?? "";

    /// <summary>Where bucket numbers count from: a bucket's start, any one (buckets start at multiples of the window).</summary>
    public DateTimeOffset Origin { get; } = origin;

    public TimeSpan Window { get; } = window;

    /// <summary>How many buckets have a value.</summary>
    public int Count { get; private set; }

    /// <summary>The sum of the absolute values (to rank series by size).</summary>
    public double Size { get; private set; }

    /// <summary>The first bucket with a row (with a value or not); null if none.</summary>
    public DateTimeOffset? FirstRow { get; private set; }

    /// <summary>Where the series' history starts (its first bucket, unless set otherwise).</summary>
    public DateTimeOffset HistoryFrom { get; set; } = DateTimeOffset.MaxValue;

    /// <summary>The value of the bucket starting at <paramref name="start"/>; null if it had no row or no value.</summary>
    public double? this[DateTimeOffset start]
    {
        get
        {
            var (number, offset) = Locate(start);
            return _pages.TryGetValue(number, out var page) && page[offset] is var v && !double.IsNaN(v) ? v : null;
        }
    }

    /// <summary>The buckets with a value, oldest first.</summary>
    public IEnumerable<(DateTimeOffset Start, double Value)> Values
    {
        get
        {
            foreach (var (number, page) in _pages)
            {
                for (var i = 0; i < PageSize; i++)
                {
                    if (!double.IsNaN(page[i]))
                    {
                        yield return (Origin + (Window * ((number * PageSize) + i)), page[i]);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A row's value for the bucket starting at <paramref name="start"/>: another row for the same bucket (of the same
    /// group) combines with it as <paramref name="function"/> does (an alert's grouped evaluation).
    /// </summary>
    public void Add(DateTimeOffset start, double? value, AggregateFunction function)
    {
        FirstRow = FirstRow is { } first && first <= start ? first : start;
        if (value is not { } v || double.IsNaN(v))
        {
            return;
        }

        var (number, offset) = Locate(start);
        if (!_pages.TryGetValue(number, out var page))
        {
            _pages[number] = page = new double[PageSize];
            Array.Fill(page, double.NaN);
        }

        if (double.IsNaN(page[offset]))
        {
            Count++;
        }
        else
        {
            Size -= Math.Abs(page[offset]);
        }

        page[offset] = AlertEvaluator.Combine(function, AlertOperator.GreaterThan, double.IsNaN(page[offset]) ? null : page[offset], v)!.Value;
        Size += Math.Abs(page[offset]);
    }

    // The page a bucket is in, and where in it.
    private (long Number, int Offset) Locate(DateTimeOffset start)
    {
        var index = (start - Origin).Ticks / Window.Ticks;
        var number = (long)Math.Floor(index / (double)PageSize);
        return (number, (int)(index - (number * PageSize)));
    }
}

/// <summary>What <see cref="AnomalyHistory.ReadAsync"/> read.</summary>
/// <param name="From">The start of the history read (later than asked if <see cref="Shortened"/>).</param>
/// <param name="To">The end: the end of the last whole bucket.</param>
/// <param name="Shortened">The row limit was reached: older history was left out.</param>
/// <param name="Capped">
/// More groups than one bucket's query could return (the rest of that bucket's groups are missing), or than are kept
/// (twice <c>seriesCap</c>: the largest groups of the latest range read, then those first seen while there is room).
/// </param>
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
/// whose rows are cut short is read again in halves), no more than <see cref="AnomalyOptions.MaxRows"/> rows per
/// series seen so far (up to <c>seriesCap</c> of them) and no more than <c>totalRows</c> in all (older history is then
/// left out), keeping twice <c>seriesCap</c> series at most (those with the largest values in the latest range read, then
/// those first seen while there is room). Buckets start at multiples of the window since the Unix epoch, as <c>time()</c>
/// does on every store, so ranges cut at those never split one.
/// </summary>
public static class AnomalyHistory
{
    /// <summary>
    /// The history of <paramref name="query"/> from <paramref name="from"/> to <paramref name="to"/> (both rounded down
    /// to a bucket). <paramref name="groupsHint"/>: how many groups it had last time, to size the first range.
    /// <paramref name="maxRows"/>: most rows per series, for up to <paramref name="seriesCap"/> series, and
    /// <paramref name="totalRows"/> in all; twice <paramref name="seriesCap"/> series are kept at most.
    /// </summary>
    /// <exception cref="CumulativeRefusedException">
    /// Nothing read for a caller whose metric filter reads the time, because the metric's points there are cumulative ones it
    /// leaves out (#433).
    /// </exception>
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
        long totalRows,
        TimeSpan timeout,
        int groupsHint,
        CancellationToken cancellationToken)
    {
        var start = Floor(from, window);
        var end = Floor(to, window);
        var series = new Dictionary<string, SeriesHistory>(StringComparer.Ordinal);
        var bucketsPerQuery = Math.Max(1, queryRows / Math.Max(1, groupsHint));
        var read = 0L;
        var keep = 2 * Math.Max(1, seriesCap);
        var capped = false;
        var cursor = end;
        var listed = new Listed(metrics);
        while (cursor > start && read < Math.Min((long)maxRows * Math.Clamp(series.Count, 1, Math.Max(1, seriesCap)), totalRows))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var span = TimeSpan.FromTicks(window.Ticks * Math.Min(bucketsPerQuery, (cursor - start).Ticks / window.Ticks));
            var rangeFrom = cursor - span;
            var result = await QueryTimeout.RunAsync(timeout, ct => RunAsync(events, listed, query, window, rangeFrom, cursor, now, queryRows, ct), cancellationToken);
            if (result.Truncated && bucketsPerQuery > 1)
            {
                // More rows than one query returns: the range again, in halves.
                bucketsPerQuery = Math.Max(1, (int)(span.Ticks / window.Ticks) / 2);
                continue;
            }

            capped |= result.Truncated;
            capped |= !Add(series, result, query.Function, start, window, keep);
            read += result.Rows.Count;
            cursor = rangeFrom;
            if (result.Rows.Count < queryRows / 4 && bucketsPerQuery < int.MaxValue / 2)
            {
                bucketsPerQuery *= 2;
            }
        }

        if (!listed.Found && cursor < end && query.Metric is { } metric)
        {
            // No range's list of the metric found a point the caller may read (so nothing was read, and the ranges, read to
            // the start, list all of [cursor, end) between them): refused, as a query of the lookback would be, when
            // cumulative points a caller's time condition can't narrow are why (#433), so the rule's preview, baseline and
            // chart say why, not that there is no history (council r6). Not when a point the caller may read is there and the
            // query's own where (or a chart's group) leaves it out: that is no history, as for a query (council r7). Taken
            // from the ranges' own lists, so it costs no list of its own (council r8). Checked once, after the ranges are
            // read, so it never keeps older deltas from being read; past the timeout, no history is the answer.
            try
            {
                await QueryTimeout.RunAsync(
                    timeout,
                    async ct =>
                    {
                        await metrics.ExplainNoneAsync(metric, cursor, end, ct);
                        return true;
                    },
                    cancellationToken);
            }
            catch (QueryTimeoutException)
            {
            }
        }

        foreach (var s in series.Values)
        {
            s.HistoryFrom = s.FirstRow ?? cursor;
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
            foreach (var (start, value) in series.Values)
            {
                if (start >= from && start + window <= to)
                {
                    yield return (start, value);
                }
            }

            yield break;
        }

        for (var start = Ceiling(series.HistoryFrom > from ? series.HistoryFrom : from, window); start + window <= to; start += window)
        {
            yield return (start, series[start] ?? 0);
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
            var value = series?[start] ?? (counts && start >= known ? 0 : null);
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

    // A history's metric reads, noting whether a list of the metric (each range's, as MetricQueries.RunAsync reads it before
    // the query, as the caller) found a point; the rest passes through, the caller's checks too.
    private sealed class Listed(IMetricQuery inner) : IMetricQuery
    {
        public bool Found { get; private set; }

        public async Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default)
        {
            var found = await inner.ListMetricsAsync(query, cancellationToken);
            Found |= found.Count > 0;
            return found;
        }

        public Task<MetricAttributes> ListMetricAttributesAsync(MetricAttributeQuery query, CancellationToken cancellationToken = default) =>
            inner.ListMetricAttributesAsync(query, cancellationToken);

        public Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default) =>
            inner.QueryMetricAsync(aggregation, cancellationToken);

        public Task CheckAsync(MetricQuery query, CancellationToken cancellationToken = default) => inner.CheckAsync(query, cancellationToken);

        public Task ExplainNoneAsync(MetricQuery query, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken = default) =>
            inner.ExplainNoneAsync(query, from, to, cancellationToken);
    }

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

        // A range in which a caller whose metric filter reads the time may read only cumulative points it leaves out (#433)
        // is none there for them, read on as any range without data is, so how the rest is read (and whether older deltas
        // they may read are reached) depends only on what they may read; nor is the range's time spent finding out why
        // (council r6). A history with nothing read says why (ReadAsync), as the rule's evaluations do; refusing a range here
        // would keep a metric with delta and cumulative series from ever learning.
        var metric = query.Metric!;
        return metrics.RunAsync(
            metric with { GroupBy = [new TimeBucket(window, metric.Span), .. metric.GroupBy] }, from, to, now, limit, cancellationToken, explainNone: false);
    }

    // Adds a query's rows to their series, keeping at most `keep`: from the first range read (none kept yet), the groups
    // with the largest values in all (the sum of their absolute values), so big groups get baselines whatever order the
    // store returns them in; after that, a group first seen once `keep` are kept is left out. False if any was.
    private static bool Add(
        Dictionary<string, SeriesHistory> series, AggregateResult result, AggregateFunction function, DateTimeOffset origin, TimeSpan window, int keep)
    {
        // The time column first, then the group keys, then the value.
        var keys = result.Columns.Skip(1).ToList();
        var grouped = keys.Any(c => c.Kind == ColumnKind.Group);
        var rows = result.Rows
            .Select(row => (Start: Time(row[0]), Key: grouped ? AlertGroupKey.From(keys, row[1..]) : null, Value: row[^1] is { } cell ? Convert.ToDouble(cell, CultureInfo.InvariantCulture) : (double?)null))
            .Where(r => r.Start is not null)
            .ToList();
        var all = true;
        HashSet<string>? admitted = null;
        if (series.Count == 0 && grouped)
        {
            var sizes = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var (_, key, value) in rows)
            {
                sizes[key!.Id] = sizes.GetValueOrDefault(key.Id) + (value is { } v && !double.IsNaN(v) ? Math.Abs(v) : 0);
            }

            if (sizes.Count > keep)
            {
                admitted = [.. sizes.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).Take(keep).Select(s => s.Key)];
                all = false;
            }
        }

        foreach (var (start, key, value) in rows)
        {
            var id = key?.Id ?? "";
            if (!series.TryGetValue(id, out var history))
            {
                if (series.Count >= keep || admitted?.Contains(id) == false)
                {
                    all = false;
                    continue;
                }

                series[id] = history = new SeriesHistory(key, origin, window);
            }

            history.Add(start!.Value, value, function);
        }

        return all;
    }

    private static DateTimeOffset? Time(object? cell) => cell switch
    {
        DateTimeOffset at => at,
        DateTime at => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)),
        _ => null,
    };
}
