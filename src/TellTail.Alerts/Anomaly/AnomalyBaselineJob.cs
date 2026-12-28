using System.Globalization;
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
    /// ago. Which is next is decided again after each one (<see cref="Next(IEnumerable{AlertRule}, ComputedFields, DateTimeOffset, TimeSpan, IReadOnlySet{int})"/>), so a rule edited while others are learned
    /// goes before those merely due by interval rather than waiting for the next pass. Returns how many it refreshed.
    /// </summary>
    public async Task<int> RefreshDueAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var refresh = options.Value.Anomaly.Refresh;
        var done = new HashSet<int>();
        var bases = new BasisCache();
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
                var basis = bases.For(await db.LoadComputedFieldsAsync(cancellationToken));

                // A restricted rule that couldn't learn for want of local history (#430) is due as soon as that no longer
                // holds (Storage:Archive:After raised, or RestrictedReads on), not a refresh interval later.
                var unblocked = scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RestrictedUnusableError(restricted: true) is null;
                next = Next(
                    rules,
                    rule => unblocked && rule.BaselineError?.StartsWith(AnomalyBaselines.RestrictedUnusable, StringComparison.Ordinal) == true ? "" : basis(rule),
                    now,
                    refresh,
                    done);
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
    /// The rule <see cref="RefreshDueAsync"/> learns next: the first of <see cref="Due(IEnumerable{AlertRule}, Func{AlertRule, string}, DateTimeOffset, TimeSpan)"/>
    /// not <paramref name="done"/> in this pass (whose interval counts from the pass's start, <paramref name="now"/>); null if none.
    /// </summary>
    public static int? Next(IEnumerable<AlertRule> rules, ComputedFields computed, DateTimeOffset now, TimeSpan refresh, IReadOnlySet<int> done) =>
        Next(rules, r => AnomalyBaselines.Basis(r, computed), now, refresh, done);

    /// <summary><see cref="Next(IEnumerable{AlertRule}, ComputedFields, DateTimeOffset, TimeSpan, IReadOnlySet{int})"/> with each rule's basis from <paramref name="basis"/>.</summary>
    public static int? Next(IEnumerable<AlertRule> rules, Func<AlertRule, string> basis, DateTimeOffset now, TimeSpan refresh, IReadOnlySet<int> done) =>
        Due(rules, basis, now, refresh).Where(id => !done.Contains(id)).Select(id => (int?)id).FirstOrDefault();

    /// <summary>
    /// Which of <paramref name="rules"/> (anomaly rules, with their signals) are due, in the order they are learned: those
    /// never learned or learned for another basis first (they have no usable baseline at all), then the longest since
    /// learned.
    /// </summary>
    public static List<int> Due(IEnumerable<AlertRule> rules, ComputedFields computed, DateTimeOffset now, TimeSpan refresh) =>
        Due(rules, r => AnomalyBaselines.Basis(r, computed), now, refresh);

    /// <summary><see cref="Due(IEnumerable{AlertRule}, ComputedFields, DateTimeOffset, TimeSpan)"/> with each rule's basis from <paramref name="basis"/>.</summary>
    public static List<int> Due(IEnumerable<AlertRule> rules, Func<AlertRule, string> basis, DateTimeOffset now, TimeSpan refresh) =>
        [.. rules
            .Select(r => (Rule: r, Stale: r.BaselineRefreshedAt is null || r.BaselineBasis != basis(r)))
            .Where(r => r.Stale || now - r.Rule.BaselineRefreshedAt!.Value >= refresh)
            .OrderBy(r => r.Stale ? 0 : 1).ThenBy(r => r.Rule.BaselineRefreshedAt ?? DateTimeOffset.MinValue).ThenBy(r => r.Rule.Id)
            .Select(r => r.Rule.Id)];

    [LoggerMessage(LogLevel.Information, "Anomaly baseline job started on this node (leader)")]
    private partial void LogLeading();

    [LoggerMessage(LogLevel.Error, "Anomaly baseline pass failed")]
    private partial void LogPassFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Saving the baselines of alert rule {RuleId} failed")]
    private partial void LogRefreshFailed(Exception exception, int ruleId);

    /// <summary>
    /// The rules' bases over one pass (it reloads the rules after each refresh): taken again only for a rule whose query,
    /// window, signals or scope (<see cref="AlertRule.RunScopeKey"/>), or the computed fields, changed since
    /// (<see cref="AnomalyBaselines.Basis"/> parses the TQL).
    /// </summary>
    private sealed class BasisCache
    {
        private readonly Dictionary<int, (string Inputs, string Basis)> _bases = [];

        public Func<AlertRule, string> For(ComputedFields computed)
        {
            var fields = string.Join('\u001e', computed.Names.Order(StringComparer.Ordinal).Select(n => n + '\u001f' + computed.Text(n)));
            return rule =>
            {
                var inputs = string.Join(
                    '\u001e',
                    [rule.Query, rule.Window.Ticks.ToString(CultureInfo.InvariantCulture), rule.RunScopeKey ?? "", fields,
                        .. rule.Signals.OrderBy(s => s.Id).Select(s => $"{s.Id}\u001f{s.Filter}\u001f{s.Group}")]);
                if (!_bases.TryGetValue(rule.Id, out var known) || known.Inputs != inputs)
                {
                    _bases[rule.Id] = known = (inputs, AnomalyBaselines.Basis(rule, computed));
                }

                return known.Basis;
            };
        }
    }
}
