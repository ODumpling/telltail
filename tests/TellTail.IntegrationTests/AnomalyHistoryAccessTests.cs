using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>An anomaly rule's history read through a caller's access policies (#433).</summary>
public sealed class AnomalyHistoryAccessTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-anomaly-access-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    /// <summary>
    /// The history's own wrapper of the caller's metric reads passes every member on itself: a member it left to the
    /// interface's default (CheckAsync and ExplainNoneAsync do nothing there) would skip the caller's check (council r9).
    /// </summary>
    [Fact]
    public void The_historys_metric_reader_passes_every_member_on()
    {
        var listed = typeof(AnomalyHistory).GetNestedType("Listed", System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(listed);
        var map = listed.GetInterfaceMap(typeof(IMetricQuery));
        Assert.All(map.TargetMethods, m => Assert.Equal(listed, m.DeclaringType));
        Assert.Equal(typeof(IMetricQuery).GetMethods().Length, map.TargetMethods.Length);
    }

    /// <summary>
    /// A metric with a delta series and a cumulative one, under a metric filter that reads the time: a range of the history
    /// with only cumulative points is refused on its own, but read as none there, so the rule learns from the deltas
    /// (council r3: refusing would keep it from ever learning).
    /// </summary>
    [Fact]
    public async Task A_time_conditions_cumulative_refusal_of_an_older_range_is_none_there()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await store.AppendAsync(
        [
            .. Enumerable.Range(0, 6).Select(h => Jobs("a", MetricTemporalities.Delta, Now.AddHours(-h - 2), Now.AddHours(-h - 1), 1)),
            Jobs("b", MetricTemporalities.Cumulative, Now.AddDays(-4), Now.AddDays(-3), 10),
            Jobs("b", MetricTemporalities.Cumulative, Now.AddDays(-4), Now.AddDays(-3).AddHours(1), 20),
        ], Ct);
        var scope = AccessScope.Of([new AccessRule(1, "This year", null, [], "@Timestamp >= '2026-01-01T00:00:00Z'")]);
        var metrics = new ScopedMetricQuery(store, new FixedAccessScope(scope));
        var query = TqlParser.ParseMetric("metric increase(jobs)");

        // The range with the cumulative points alone is refused.
        var refused = await Assert.ThrowsAsync<CumulativeRefusedException>(() => metrics.RunAsync(query, Now.AddDays(-4), Now.AddDays(-2), Now, 100, Ct));
        Assert.Equal(AccessScope.CumulativeRefused, refused.Message);

        // A history read in ranges of 12 hours, newest first, reads it as none there.
        var history = await AnomalyHistory.ReadAsync(
            null!, metrics, new AnomalyQuery(null, query), TimeSpan.FromHours(1), Now.AddDays(-7), Now, Now,
            queryRows: 12, maxRows: 10_000, seriesCap: 10, totalRows: 100_000, TimeSpan.FromSeconds(30), groupsHint: 1, Ct);

        Assert.False(history.Shortened);
        Assert.Equal(Now.AddDays(-7), history.From);
        var series = Assert.Single(history.Series);
        Assert.Equal(Enumerable.Repeat(1d, 6), series.Values.Select(v => v.Value));
    }

    /// <summary>
    /// How the history is read on (how many buckets a range has, so which group a full set of series takes next) depends
    /// only on what the caller may read: a range refused for cumulative points left out is read as one without data is
    /// (council r4). The same deltas under two names, one with such a point in a range otherwise empty, keep the same groups.
    /// </summary>
    [Fact]
    public async Task Cumulative_points_left_out_dont_change_how_the_history_is_read()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        MetricPoint[] Deltas(string name) =>
        [
            Jobs("a", MetricTemporalities.Delta, Now.AddHours(-3), Now.AddHours(-2), 1) with { Name = name },
            Jobs("b", MetricTemporalities.Delta, Now.AddHours(-31), Now.AddHours(-30), 1) with { Name = name },
            Jobs("b", MetricTemporalities.Delta, Now.AddHours(-30), Now.AddHours(-29), 1) with { Name = name },
            Jobs("c", MetricTemporalities.Delta, Now.AddHours(-46), Now.AddHours(-45), 1) with { Name = name },
            Jobs("c", MetricTemporalities.Delta, Now.AddHours(-45), Now.AddHours(-44), 1) with { Name = name },
        ];
        await store.AppendAsync([.. Deltas("jobs"), .. Deltas("plain"), Jobs("z", MetricTemporalities.Cumulative, Now.AddDays(-5), Now.AddHours(-20), 9)], Ct);
        var scope = AccessScope.Of([new AccessRule(1, "This year", null, [], "@Timestamp >= '2026-01-01T00:00:00Z'")]);
        var metrics = new ScopedMetricQuery(store, new FixedAccessScope(scope));

        async Task<string[]> GroupsAsync(string name)
        {
            var history = await AnomalyHistory.ReadAsync(
                null!, metrics, new AnomalyQuery(null, TqlParser.ParseMetric($"metric increase({name}) group by @Service")), TimeSpan.FromHours(1),
                Now.AddDays(-3), Now, Now, queryRows: 8, maxRows: 10_000, seriesCap: 1, totalRows: 100_000, TimeSpan.FromSeconds(30), groupsHint: 1, Ct);
            return [.. history.Series.Select(s => s.Id)];
        }

        await Assert.ThrowsAsync<CumulativeRefusedException>(() => metrics.RunAsync(TqlParser.ParseMetric("metric increase(jobs)"), Now.AddHours(-24), Now.AddHours(-8), Now, 100, Ct));
        Assert.Equal(await GroupsAsync("plain"), await GroupsAsync("jobs"));
    }

    /// <summary>
    /// The newest range refused too (its only point a cumulative one left out) is read as none there, so the deltas the
    /// caller may read further back are learned from (council r5).
    /// </summary>
    [Fact]
    public async Task A_refused_newest_range_doesnt_keep_the_history_from_older_deltas()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await store.AppendAsync(
        [
            Jobs("a", MetricTemporalities.Delta, Now.AddHours(-11), Now.AddHours(-10), 4),
            Jobs("b", MetricTemporalities.Cumulative, Now.AddDays(-4), Now.AddHours(-2), 10),
        ], Ct);
        var scope = AccessScope.Of([new AccessRule(1, "This year", null, [], "@Timestamp >= '2026-01-01T00:00:00Z'")]);
        var metrics = new ScopedMetricQuery(store, new FixedAccessScope(scope));
        var query = TqlParser.ParseMetric("metric increase(jobs)");
        await Assert.ThrowsAsync<CumulativeRefusedException>(() => metrics.RunAsync(query, Now.AddHours(-8), Now, Now, 100, Ct));

        var history = await AnomalyHistory.ReadAsync(
            null!, metrics, new AnomalyQuery(null, query), TimeSpan.FromHours(1), Now.AddDays(-1), Now, Now,
            queryRows: 8, maxRows: 10_000, seriesCap: 10, totalRows: 100_000, TimeSpan.FromSeconds(30), groupsHint: 1, Ct);

        Assert.Equal([4d], Assert.Single(history.Series).Values.Select(v => v.Value));

        // Nor does the check of why a range has none take a range's time: one that would run past it isn't run (council r6).
        history = await AnomalyHistory.ReadAsync(
            null!, new NeverExplained(metrics), new AnomalyQuery(null, query), TimeSpan.FromHours(1), Now.AddDays(-1), Now, Now,
            queryRows: 8, maxRows: 10_000, seriesCap: 10, totalRows: 100_000, TimeSpan.FromSeconds(5), groupsHint: 1, Ct);
        Assert.Equal([4d], Assert.Single(history.Series).Values.Select(v => v.Value));
    }

    /// <summary>
    /// A history with nothing read for a caller, because its only points are cumulative ones their time condition leaves
    /// out, is refused with the reason, as a query of the lookback is, so the rule's preview, baseline and chart say why rather
    /// than that there is no history (council r6); with no data at all, or a check past the timeout, it is just empty.
    /// </summary>
    [Fact]
    public async Task A_history_of_nothing_but_cumulative_points_left_out_is_refused_with_the_reason()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        await store.AppendAsync([Jobs("b", MetricTemporalities.Cumulative, Now.AddDays(-4), Now.AddHours(-2), 10)], Ct);
        var scope = AccessScope.Of([new AccessRule(1, "This year", null, [], "@Timestamp >= '2026-01-01T00:00:00Z'")]);
        var metrics = new ScopedMetricQuery(store, new FixedAccessScope(scope));

        Task<HistoryRead> ReadAsync(IMetricQuery reads, string query, TimeSpan timeout) => AnomalyHistory.ReadAsync(
            null!, reads, new AnomalyQuery(null, TqlParser.ParseMetric(query)), TimeSpan.FromHours(1), Now.AddDays(-1), Now, Now,
            queryRows: 8, maxRows: 10_000, seriesCap: 10, totalRows: 100_000, timeout, groupsHint: 1, Ct);

        var refused = await Assert.ThrowsAsync<CumulativeRefusedException>(() => ReadAsync(metrics, "metric increase(jobs)", TimeSpan.FromSeconds(30)));
        Assert.Equal(AccessScope.CumulativeRefused, refused.Message);
        Assert.Empty((await ReadAsync(metrics, "metric increase(other)", TimeSpan.FromSeconds(30))).Series);
        Assert.Empty((await ReadAsync(new NeverExplained(metrics), "metric increase(jobs)", TimeSpan.FromSeconds(1))).Series);
        // The query's own where is no reason, as with a query of the lookback: refused while the caller may read no point.
        await Assert.ThrowsAsync<CumulativeRefusedException>(() => ReadAsync(metrics, "metric increase(jobs) where @Service = 'checkout'", TimeSpan.FromSeconds(30)));

        // Once the caller may read a delta of the metric, a where (or a chart's group) that finds none of its points is no
        // history, not a refusal (council r7).
        await store.AppendAsync([Jobs("a", MetricTemporalities.Delta, Now.AddHours(-6), Now.AddHours(-5), 3)], Ct);
        Assert.Empty((await ReadAsync(metrics, "metric increase(jobs) where @Service = 'checkout'", TimeSpan.FromSeconds(30))).Series);
        Assert.Equal([3d], Assert.Single((await ReadAsync(metrics, "metric increase(jobs)", TimeSpan.FromSeconds(30))).Series).Values.Select(v => v.Value));

        // Whether the caller may read a point of the metric is taken from the ranges' own lists: the check's list (of one
        // metric) is read only when none found one, and only for a caller whose metric filter reads the time (council r8).
        var counted = new ListCounter(store);
        Assert.Empty((await ReadAsync(new ScopedMetricQuery(counted, new FixedAccessScope(scope)), "metric increase(jobs) where @Service = 'checkout'", TimeSpan.FromSeconds(30))).Series);
        Assert.Equal(0, counted.Checks);
        Assert.Empty((await ReadAsync(new ScopedMetricQuery(counted, new FixedAccessScope(scope)), "metric increase(nothing)", TimeSpan.FromSeconds(30))).Series);
        Assert.Equal(1, counted.Checks);
        counted.Checks = 0;
        // Nor with no range to read (its start and end in one bucket, council r10).
        var none = await AnomalyHistory.ReadAsync(
            null!, new ScopedMetricQuery(counted, new FixedAccessScope(scope)), new AnomalyQuery(null, TqlParser.ParseMetric("metric increase(nothing)")),
            TimeSpan.FromHours(1), Now.AddMinutes(10), Now.AddMinutes(20), Now, queryRows: 8, maxRows: 10_000, seriesCap: 10, totalRows: 100_000,
            TimeSpan.FromSeconds(30), groupsHint: 1, Ct);
        Assert.Empty(none.Series);
        Assert.Equal(0, counted.Checks);
        var untimed = AccessScope.Of([new AccessRule(1, "Jobs", null, [], "@Name = 'jobs'")]);
        Assert.Empty((await ReadAsync(new ScopedMetricQuery(counted, new FixedAccessScope(untimed)), "metric increase(jobs) where @Service = 'checkout'", TimeSpan.FromSeconds(30))).Series);
        Assert.Empty((await ReadAsync(counted, "metric increase(jobs) where @Service = 'checkout'", TimeSpan.FromSeconds(30))).Series);
        Assert.Empty((await ReadAsync(counted, "metric increase(nothing)", TimeSpan.FromSeconds(30))).Series);
        Assert.Equal(0, counted.Checks);
    }

    // A store's reads, counting the lists of one metric (the check's; a query's own list reads up to the default limit).
    private sealed class ListCounter(IMetricQuery inner) : IMetricQuery
    {
        public int Checks { get; set; }

        public Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default)
        {
            Checks += query.Limit == 1 ? 1 : 0;
            return inner.ListMetricsAsync(query, cancellationToken);
        }

        public Task<MetricAttributes> ListMetricAttributesAsync(MetricAttributeQuery query, CancellationToken cancellationToken = default) =>
            inner.ListMetricAttributesAsync(query, cancellationToken);

        public Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default) =>
            inner.QueryMetricAsync(aggregation, cancellationToken);
    }

    // A caller's reads whose check of why a query found none never ends (it would run past the range's timeout).
    private sealed class NeverExplained(IMetricQuery inner) : IMetricQuery
    {
        public Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default) =>
            inner.ListMetricsAsync(query, cancellationToken);

        public Task<MetricAttributes> ListMetricAttributesAsync(MetricAttributeQuery query, CancellationToken cancellationToken = default) =>
            inner.ListMetricAttributesAsync(query, cancellationToken);

        public Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default) =>
            inner.QueryMetricAsync(aggregation, cancellationToken);

        public Task CheckAsync(MetricQuery query, CancellationToken cancellationToken = default) => inner.CheckAsync(query, cancellationToken);

        public Task ExplainNoneAsync(MetricQuery query, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken = default) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private static MetricPoint Jobs(string service, string temporality, DateTimeOffset start, DateTimeOffset at, double value) => new()
    {
        Name = "jobs",
        Type = MetricType.Sum,
        Temporality = temporality,
        Monotonic = true,
        Timestamp = at,
        StartTime = start,
        Value = value,
        Service = service,
        Resource = new Dictionary<string, string> { ["service.name"] = service },
        IngestedAt = at,
    };
}
