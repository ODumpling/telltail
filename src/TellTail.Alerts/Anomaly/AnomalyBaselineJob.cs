using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Computed;
using TellTail.Query;

namespace TellTail.Alerts.Anomaly;

/// <summary>
/// The baseline job: while this node is the leader (<see cref="ILeaderElection"/>: one node learns for the cluster),
/// every <see cref="CheckInterval"/> it learns the baselines of the anomaly rules that are due (<see cref="RefreshDueAsync"/>),
/// one rule at a time so the history reads don't pile up. Off when <see cref="AlertOptions.Enabled"/> is false (tests
/// refresh explicitly).
/// </summary>
public sealed partial class AnomalyBaselineJob(
    IServiceScopeFactory scopes, ILeaderElection leadership, IOptions<AlertOptions> options, TimeProvider time, ILogger<AnomalyBaselineJob> logger)
    : BackgroundService
{
    /// <summary>How often the job looks for rules that are due.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        LogLeading();
        using var timer = new PeriodicTimer(CheckInterval, time);
        do
        {
            try
            {
                await RefreshDueAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogPassFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    /// <summary>
    /// Learns the baselines of every anomaly rule that is due: never learned, learned for another query, window or
    /// signals than it has now (<see cref="AnomalyBaselines.Basis"/>), or last learned <c>Alerts:Anomaly:RefreshInterval</c>
    /// ago. Which is next is decided again after each one (<see cref="Next"/>), so a rule edited while others are learned
    /// goes before those merely due by interval rather than waiting for the next pass. Returns how many it refreshed.
    /// </summary>
    public async Task<int> RefreshDueAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var refresh = options.Value.Anomaly.Refresh;
        var done = new HashSet<int>();
        var refreshed = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int? next;
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
                var rules = await db.AlertRules.AsNoTracking().Include(r => r.Signals)
                    .Where(r => r.Condition == AlertConditionKind.Anomaly).ToListAsync(cancellationToken);
                next = Next(rules, await db.LoadComputedFieldsAsync(cancellationToken), now, refresh, done);
            }

            if (next is not { } id)
            {
                break;
            }

            done.Add(id);
            try
            {
                using var scope = scopes.CreateScope();
                if (await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(id, time.GetUtcNow(), cancellationToken))
                {
                    refreshed++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogRefreshFailed(ex, id);
            }
        }

        return refreshed;
    }

    /// <summary>
    /// The rule <see cref="RefreshDueAsync"/> learns next: the first of <see cref="Due"/> not <paramref name="done"/>
    /// in this pass (whose interval counts from the pass's start, <paramref name="now"/>); null if none.
    /// </summary>
    public static int? Next(IEnumerable<AlertRule> rules, ComputedFields computed, DateTimeOffset now, TimeSpan refresh, IReadOnlySet<int> done) =>
        Due(rules, computed, now, refresh).Where(id => !done.Contains(id)).Select(id => (int?)id).FirstOrDefault();

    /// <summary>
    /// Which of <paramref name="rules"/> (anomaly rules, with their signals) are due, in the order they are learned: those
    /// never learned or learned for another basis first (they have no usable baseline at all), then the longest since
    /// learned.
    /// </summary>
    public static List<int> Due(IEnumerable<AlertRule> rules, ComputedFields computed, DateTimeOffset now, TimeSpan refresh) =>
        [.. rules
            .Select(r => (Rule: r, Stale: r.BaselineRefreshedAt is null || r.BaselineBasis != AnomalyBaselines.Basis(r, computed)))
            .Where(r => r.Stale || now - r.Rule.BaselineRefreshedAt!.Value >= refresh)
            .OrderBy(r => r.Stale ? 0 : 1).ThenBy(r => r.Rule.BaselineRefreshedAt ?? DateTimeOffset.MinValue).ThenBy(r => r.Rule.Id)
            .Select(r => r.Rule.Id)];

    [LoggerMessage(LogLevel.Information, "Anomaly baseline job started on this node (leader)")]
    private partial void LogLeading();

    [LoggerMessage(LogLevel.Error, "Anomaly baseline pass failed")]
    private partial void LogPassFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Saving the baselines of alert rule {RuleId} failed")]
    private partial void LogRefreshFailed(Exception exception, int ruleId);
}
