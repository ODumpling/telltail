using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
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
        var refused = await Assert.ThrowsAsync<AccessDeniedException>(() => metrics.RunAsync(query, Now.AddDays(-4), Now.AddDays(-2), Now, 100, Ct));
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
