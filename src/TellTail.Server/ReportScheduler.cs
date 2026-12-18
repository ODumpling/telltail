using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Alerts.Email;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Reports;
using TellTail.Reports;

namespace TellTail.Server;

public static class ReportServices
{
    /// <summary>Scheduled reports: the service (create, edit), the runner (any node sends one by hand) and the scheduler (the leader runs them).</summary>
    public static IHostApplicationBuilder AddReports(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<ReportOptions>()
            .BindConfiguration(ReportOptions.SectionName)
            .Validate(o => o.TickInterval > TimeSpan.Zero && o.RunTimeout > TimeSpan.Zero, "Reports: TickInterval and RunTimeout must be positive.")
            .Validate(o => o.MissedRunWindow >= TimeSpan.Zero, "Reports: MissedRunWindow can't be negative.")
            .Validate(o => o.MaxConcurrency > 0 && o.PanelConcurrency > 0, "Reports: MaxConcurrency and PanelConcurrency must be at least 1.")
            .Validate(o => o.MaxRows > 0 && o.MaxReports > 0, "Reports: MaxRows and MaxReports must be at least 1.")
            .Validate(o => o.MaxAttachmentBytes >= 64 * 1024, "Reports: MaxAttachmentBytes must be at least 65536 (64 KiB).")
            .ValidateOnStart();
        builder.Services.TryAddSingleton<MetadataRestoreGate>();
        builder.Services.AddScoped<ReportService>();
        builder.Services.TryAddSingleton<EmailNotifier>();
        builder.Services.TryAddSingleton<IReportMailer, EmailReportMailer>();
        builder.Services.AddSingleton<ReportRunner>();
        builder.Services.AddSingleton<ReportScheduler>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ReportScheduler>());
        return builder;
    }
}

/// <summary>
/// Runs enabled reports on their schedules while this node is the leader (<see cref="ILeaderElection"/>), looking for
/// due ones every <see cref="ReportOptions.TickInterval"/>. Each slot of a schedule runs at most once cluster-wide: the
/// leader claims it in one conditional update of <see cref="Report.LastSlot"/> (from the last slot to this one, with
/// <see cref="Report.RunningSince"/> set, if the report is still the version it read) before it runs, so a leader taking
/// over (or two nodes both believing they lead for a moment) never sends a slot again. The run checks that its claim
/// (<see cref="ReportClaim"/>) still holds just before it sends, so a report disabled, deleted or rescheduled while it is
/// being made isn't sent; one edited otherwise is made again. Only the latest slot that is due runs: slots missed while no
/// node ran reports (the server was down) are passed over, and the latest of them runs late only if it is at most
/// <see cref="ReportOptions.MissedRunWindow"/> late (else it is recorded as skipped). A run that loses leadership before it
/// starts sending gives its claim back (the next leader runs the slot); once sending, it finishes. A run whose node
/// stopped mid-way (<see cref="Report.RunningSince"/> older than <see cref="ReportOptions.RunTimeout"/> and a minute) is
/// recorded as failed, as it may or may not have been sent. At most <see cref="ReportOptions.MaxConcurrency"/> run at
/// once; others wait for a later tick, unclaimed, the one due longest first. Off when <see cref="ReportOptions.Enabled"/>
/// is false.
/// </summary>
public sealed partial class ReportScheduler(
    ReportRunner runner,
    MetadataRestoreGate restores,
    IServiceScopeFactory scopes,
    ILeaderElection leadership,
    IOptions<ReportOptions> options,
    TimeProvider time,
    ILogger<ReportScheduler> logger) : BackgroundService
{
    /// <summary>How long past <see cref="ReportOptions.RunTimeout"/> a run counts as interrupted (its node stopped).</summary>
    public static readonly TimeSpan InterruptedAfter = TimeSpan.FromMinutes(1);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        LogLeading();
        var term = new Term();
        try
        {
            while (true)
            {
                await StartDueAsync(time.GetUtcNow(), term, cancellationToken);
                await Task.Delay(options.Value.TickInterval, time, cancellationToken);
            }
        }
        finally
        {
            await Task.WhenAll(term.Running.Values);
            LogStopped();
        }
    }

    /// <summary>
    /// Runs the reports due at <paramref name="now"/> as the leader would (as one tick does), and waits for them: for
    /// tests, with <c>Reports:Enabled=false</c>.
    /// </summary>
    public async Task RunDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var term = new Term();
        await StartDueAsync(now, term, cancellationToken);
        await Task.WhenAll(term.Running.Values);
    }

    /// <summary>
    /// One tick: skips or baselines the slots that aren't to run, then claims and starts those that are, the one due
    /// longest first, so a frequent report never keeps another waiting.
    /// </summary>
    internal async Task StartDueAsync(DateTimeOffset now, Term term, CancellationToken cancellationToken)
    {
        foreach (var id in term.Running.Where(r => r.Value.IsCompleted).Select(r => r.Key).ToList())
        {
            term.Running.Remove(id);
        }

        var readIn = restores.Generation;
        List<Due> reports;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            reports = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.AsNoTracking()
                .Where(r => r.Enabled || r.RunningSince != null)
                .Select(r => new Due(r.Id, r.Title, r.Enabled, r.Version, r.Cron, r.IntervalMinutes, r.TimeZone, r.LastSlot, r.RunningSince, r.LastRunAt))
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogLoadFailed(ex);
            return;
        }

        var o = options.Value;
        var waited = term.Waiting;
        term.Waiting = [];
        var runs = new List<(Due Report, ReportDue Due)>();
        foreach (var report in reports.Where(r => !term.Running.ContainsKey(r.Id)))
        {
            try
            {
                if (report.RunningSince is { } since)
                {
                    // Claimed by a run that isn't this node's: still going elsewhere, or its node stopped.
                    if (!runner.IsGoing(since, now))
                    {
                        await InterruptedAsync(report, since, now, readIn, cancellationToken);
                    }

                    continue;
                }

                if (!report.Enabled)
                {
                    continue;
                }

                if (ReportSchedule.Parse(report.Cron, report.IntervalMinutes, report.TimeZone).Schedule is not { } schedule)
                {
                    if (term.Unreadable.Add(report.Id))
                    {
                        LogUnreadable(report.Title, ReportSchedule.Describe(report.Cron, report.IntervalMinutes, report.TimeZone));
                    }

                    continue;
                }

                // A tick finds a slot up to a tick (and the time the tick before took) after it came: that isn't late.
                switch (schedule.Due(report.LastSlot, now, o.MissedRunWindow + (2 * o.TickInterval)))
                {
                    case null:
                        break;
                    case { Action: ReportDueAction.Baseline } due:
                        await ClaimAsync(report, due.Slot, since: null, readIn, cancellationToken, u => u);
                        break;
                    case { Action: ReportDueAction.Skip } due when !waited.Contains((report.Id, due.Slot)):
                        var error = $"Skipped the run of {ReportSchedule.Format(due.Slot, schedule.Zone)}: no node ran reports when it was due, and by "
                            + $"{ReportSchedule.Format(now, schedule.Zone)} it was later than Reports:MissedRunWindow ({QueryLimitOptions.Describe(o.MissedRunWindow)}) allows.";
                        if (await ClaimAsync(report, due.Slot, since: null, readIn, cancellationToken, u => u
                            .SetProperty(r => r.LastRunAt, now)
                            .SetProperty(r => r.LastStatus, ReportRunStatus.Skipped)
                            .SetProperty(r => r.LastError, error)
                            .SetProperty(r => r.LastScopeKey, (string?)null)))
                        {
                            LogSkipped(report.Title, due.Slot);
                        }

                        break;
                    case { } due:
                        runs.Add((report, due));
                        break;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogTickFailed(ex, report.Title);
            }
        }

        foreach (var (report, due) in runs.OrderBy(r => r.Due.Slot).ThenBy(r => r.Report.Id))
        {
            if (term.Running.Count >= o.MaxConcurrency)
            {
                // Unclaimed: a later tick runs it, however late it is by then (or the next leader does).
                term.Waiting.Add((report.Id, due.Slot));
                continue;
            }

            try
            {
                if (await ClaimAsync(report, due.Slot, now, readIn, cancellationToken, u => u))
                {
                    if (due.Missed > 0)
                    {
                        LogMissed(report.Title, due.Missed);
                    }

                    term.Running[report.Id] = RunSlotAsync(report, new ReportClaim(due.Slot, now), readIn, cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogTickFailed(ex, report.Title);
            }
        }
    }

    /// <summary>
    /// Moves the report's last slot from what was read to <paramref name="slot"/>, marked running since
    /// <paramref name="since"/> (null: not to be run), in one update that only applies if the report is still as read (not
    /// claimed, edited or disabled meanwhile): whether this node got the slot.
    /// </summary>
    private async Task<bool> ClaimAsync(
        Due report, DateTimeOffset slot, DateTimeOffset? since, long readIn, CancellationToken cancellationToken,
        Func<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<Report>, Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<Report>> more)
    {
        using var hold = await restores.TryEnterAsync(readIn, cancellationToken);
        if (hold is null)
        {
            return false;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var last = report.LastSlot;
        return await db.Reports.Where(r => r.Id == report.Id && r.Enabled && r.Version == report.Version && r.LastSlot == last && r.RunningSince == null)
            .ExecuteUpdateAsync(u => more(u.SetProperty(r => r.LastSlot, slot).SetProperty(r => r.RunningSince, since)), cancellationToken) == 1;
    }

    /// <summary>
    /// A run whose node stopped mid-way: recorded as failed (it may or may not have been sent), unless the report was sent
    /// by hand since, which is then its latest run.
    /// </summary>
    private async Task InterruptedAsync(Due report, DateTimeOffset since, DateTimeOffset now, long readIn, CancellationToken cancellationToken)
    {
        using var hold = await restores.TryEnterAsync(readIn, cancellationToken);
        if (hold is null)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        const string error = "The node running it stopped before it finished, so it may not have been sent. The next run goes as usual.";
        var lastRun = report.LastRunAt;
        var cut = db.Reports.Where(r => r.Id == report.Id && r.RunningSince == since && r.LastRunAt == lastRun);
        if (await (lastRun > since
                ? cut.ExecuteUpdateAsync(u => u.SetProperty(r => r.RunningSince, (DateTimeOffset?)null), cancellationToken)
                : cut.ExecuteUpdateAsync(
                    u => u.SetProperty(r => r.RunningSince, (DateTimeOffset?)null)
                        .SetProperty(r => r.LastRunAt, now)
                        .SetProperty(r => r.LastStatus, ReportRunStatus.Failed)
                        .SetProperty(r => r.LastError, error)
                        .SetProperty(r => r.LastScopeKey, (string?)null),
                    cancellationToken)) == 1)
        {
            LogInterrupted(report.Title);
        }
    }

    /// <summary>
    /// Runs a claimed slot and records how it went (<see cref="ReportRunner.RunAsync"/>). Making the report stops when
    /// leadership is lost, and the slot is given back; sending it doesn't (no other node will send this slot).
    /// </summary>
    private async Task RunSlotAsync(Due due, ReportClaim claim, long readIn, CancellationToken cancellationToken)
    {
        await Task.Yield();
        ReportOutcome? outcome;
        try
        {
            outcome = await runner.RunAsync(due.Id, claim.Slot, claim, readIn, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Lost leadership (or stopping) before sending: the next leader runs the slot.
            await ReleaseAsync(due, claim, readIn, giveBack: true);
            return;
        }

        if (outcome is null)
        {
            // Deleted, disabled or rescheduled since it was claimed: nothing was sent.
            await ReleaseAsync(due, claim, readIn, giveBack: false);
            return;
        }

        if (outcome.Status != ReportRunStatus.Sent)
        {
            LogFailed(due.Title, outcome.Status.ToString(), outcome.Error);
        }

        await runner.SaveAsync(due.Id, outcome, readIn, claim);
    }

    /// <summary>
    /// Ends a claim without a run, if the report still has it: with <paramref name="giveBack"/> the slot is due again (its
    /// last slot as before).
    /// </summary>
    private async Task ReleaseAsync(Due due, ReportClaim claim, long readIn, bool giveBack)
    {
        try
        {
            using var hold = await restores.TryEnterAsync(readIn, CancellationToken.None);
            if (hold is null)
            {
                return;
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var (slot, since) = claim;
            var last = giveBack ? due.LastSlot : slot;
            await db.Reports.Where(r => r.Id == due.Id && r.LastSlot == slot && r.RunningSince == since).ExecuteUpdateAsync(
                u => u.SetProperty(r => r.LastSlot, last).SetProperty(r => r.RunningSince, (DateTimeOffset?)null), CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogTickFailed(ex, due.Title);
        }
    }

    /// <summary>What a tick reads of a report.</summary>
    private sealed record Due(
        int Id, string Title, bool Enabled, int Version, string? Cron, int? IntervalMinutes, string TimeZone, DateTimeOffset? LastSlot, DateTimeOffset? RunningSince,
        DateTimeOffset? LastRunAt);

    /// <summary>What a node keeps from tick to tick while it leads.</summary>
    internal sealed class Term
    {
        /// <summary>The runs going on this node, by report.</summary>
        public Dictionary<int, Task> Running { get; } = [];

        /// <summary>Slots that were due in time at the last tick but waited for others to finish: never skipped as late.</summary>
        public HashSet<(int Id, DateTimeOffset Slot)> Waiting { get; set; } = [];

        /// <summary>Reports whose schedule this node can't read (logged once).</summary>
        public HashSet<int> Unreadable { get; } = [];
    }

    [LoggerMessage(LogLevel.Information, "Report scheduler started on this node (leader)")]
    private partial void LogLeading();

    [LoggerMessage(LogLevel.Information, "Report scheduler stopped on this node")]
    private partial void LogStopped();

    [LoggerMessage(LogLevel.Warning, "Couldn't read the reports; trying again at the next tick")]
    private partial void LogLoadFailed(Exception ex);

    [LoggerMessage(LogLevel.Warning, "Couldn't schedule report {Title}")]
    private partial void LogTickFailed(Exception ex, string title);

    [LoggerMessage(LogLevel.Warning, "Report {Title}: skipped the run of {Slot}, more than Reports:MissedRunWindow late")]
    private partial void LogSkipped(string title, DateTimeOffset slot);

    [LoggerMessage(LogLevel.Information, "Report {Title}: {Missed} earlier runs were missed (no node ran reports); running the latest")]
    private partial void LogMissed(string title, int missed);

    [LoggerMessage(LogLevel.Warning, "Report {Title}: the node running it stopped before it finished")]
    private partial void LogInterrupted(string title);

    [LoggerMessage(LogLevel.Warning, "Report {Title} doesn't run: this node can't read its schedule ({Schedule})")]
    private partial void LogUnreadable(string title, string schedule);

    [LoggerMessage(LogLevel.Warning, "Report {Title}: {Status}: {Error}")]
    private partial void LogFailed(string title, string status, string? error);
}
