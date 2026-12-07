using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Data;
using TellTail.Data.Alerts;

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
    /// ago. Returns how many it refreshed.
    /// </summary>
    public async Task<int> RefreshDueAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var refresh = options.Value.Anomaly.Refresh;
        List<int> due;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var rules = await db.AlertRules.AsNoTracking().Include(r => r.Signals)
                .Where(r => r.Condition == AlertConditionKind.Anomaly).ToListAsync(cancellationToken);
            due = [.. rules
                .Where(r => r.BaselineRefreshedAt is not { } at || r.BaselineBasis != AnomalyBaselines.Basis(r) || now - at >= refresh)
                .OrderBy(r => r.BaselineRefreshedAt ?? DateTimeOffset.MinValue).ThenBy(r => r.Id)
                .Select(r => r.Id)];
        }

        var refreshed = 0;
        foreach (var id in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

    [LoggerMessage(LogLevel.Information, "Anomaly baseline job started on this node (leader)")]
    private partial void LogLeading();

    [LoggerMessage(LogLevel.Error, "Anomaly baseline pass failed")]
    private partial void LogPassFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Saving the baselines of alert rule {RuleId} failed")]
    private partial void LogRefreshFailed(Exception exception, int ruleId);
}
