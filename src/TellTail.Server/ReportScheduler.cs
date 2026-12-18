using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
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
/// <see cref="Report.RunningSince"/> set) before it runs, so a leader taking over (or two nodes both believing they lead
/// for a moment) never sends a slot again. Only the latest slot that is due runs: slots missed while no node ran reports
/// (the server was down) are passed over, and the latest of them runs late only if it is at most
/// <see cref="ReportOptions.MissedRunWindow"/> old (else it is recorded as skipped). A run that loses leadership before it
/// starts sending gives its claim back (the next leader runs the slot); once sending, it finishes. A run whose node
/// stopped mid-way (<see cref="Report.RunningSince"/> older than <see cref="ReportOptions.RunTimeout"/> and a minute) is
/// recorded as failed, as it may or may not have been sent. At most <see cref="ReportOptions.MaxConcurrency"/> run at
/// once; one more waits for the next tick, unclaimed. Off when <see cref="ReportOptions.Enabled"/> is false.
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
        var running = new Dictionary<int, Task>();
        try
        {
            while (true)
            {
                await StartDueAsync(time.GetUtcNow(), running, cancellationToken);
                await Task.Delay(options.Value.TickInterval, time, cancellationToken);
            }
        }
        finally
        {
            await Task.WhenAll(running.Values);
            LogStopped();
        }
    }

    /// <summary>
    /// Runs the reports due at <paramref name="now"/> as the leader would (as one tick does), and waits for them: for
    /// tests, with <c>Reports:Enabled=false</c>.
    /// </summary>
    public async Task RunDueAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var running = new Dictionary<int, Task>();
        await StartDueAsync(now, running, cancellationToken);
        await Task.WhenAll(running.Values);
    }

    /// <summary>One tick: claims and starts the reports due (into <paramref name="running"/>), skips or baselines others.</summary>
    private async Task StartDueAsync(DateTimeOffset now, Dictionary<int, Task> running, CancellationToken cancellationToken)
    {
        foreach (var id in running.Where(r => r.Value.IsCompleted).Select(r => r.Key).ToList())
        {
            running.Remove(id);
        }

        var readIn = restores.Generation;
        List<Due> reports;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            reports = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.AsNoTracking()
                .Where(r => r.Enabled || r.RunningSince != null)
                .Select(r => new Due(r.Id, r.Title, r.Enabled, r.Cron, r.IntervalMinutes, r.TimeZone, r.LastSlot, r.RunningSince))
                .ToListAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogLoadFailed(ex);
            return;
        }

        var o = options.Value;
        foreach (var report in reports.OrderBy(r => r.Id))
        {
            if (running.ContainsKey(report.Id))
            {
                continue;
            }

            try
            {
                if (report.RunningSince is { } since)
                {
                    // Claimed by a run that isn't this node's: still going elsewhere, or its node stopped.
                    if (now - since > o.RunTimeout + InterruptedAfter)
                    {
                        await InterruptedAsync(report, since, now, readIn, cancellationToken);
                    }

                    continue;
                }

                if (!report.Enabled || ReportSchedule.Parse(report.Cron, report.IntervalMinutes, report.TimeZone, now).Schedule is not { } schedule)
                {
                    continue;
                }

                switch (schedule.Due(report.LastSlot, now, o.MissedRunWindow))
                {
                    case null:
                        break;
                    case { Action: ReportDueAction.Baseline } due:
                        await ClaimAsync(report, due.Slot, now, running: false, readIn, cancellationToken, u => u);
                        break;
                    case { Action: ReportDueAction.Skip } due:
                        var error = $"Skipped the run of {ReportSchedule.Format(due.Slot, schedule.Zone)}: no node ran reports then, and a run more than "
                            + $"{QueryLimitOptions.Describe(o.MissedRunWindow)} late is skipped (Reports:MissedRunWindow).";
                        if (await ClaimAsync(report, due.Slot, now, running: false, readIn, cancellationToken, u => u
                            .SetProperty(r => r.LastRunAt, now)
                            .SetProperty(r => r.LastStatus, ReportRunStatus.Skipped)
                            .SetProperty(r => r.LastError, error)))
                        {
                            LogSkipped(report.Title, due.Slot);
                        }

                        break;
                    case { Action: ReportDueAction.Run } due:
                        if (running.Count >= o.MaxConcurrency)
                        {
                            // Unclaimed: the next tick (or the next leader) runs it.
                            break;
                        }

                        if (await ClaimAsync(report, due.Slot, now, running: true, readIn, cancellationToken, u => u))
                        {
                            if (due.Missed > 0)
                            {
                                LogMissed(report.Title, due.Missed);
                            }

                            running[report.Id] = RunSlotAsync(report, due.Slot, readIn, cancellationToken);
                        }

                        break;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogTickFailed(ex, report.Title);
            }
        }
    }

    /// <summary>
    /// Moves the report's last slot from what was read to <paramref name="slot"/> (a scheduled run also marks it running),
    /// in one update that only applies if no one else did meanwhile: whether this node got the slot.
    /// </summary>
    private async Task<bool> ClaimAsync(
        Due report, DateTimeOffset slot, DateTimeOffset now, bool running, long readIn, CancellationToken cancellationToken,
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
        DateTimeOffset? since = running ? now : null;
        return await db.Reports.Where(r => r.Id == report.Id && r.Enabled && r.LastSlot == last && r.RunningSince == null)
            .ExecuteUpdateAsync(u => more(u.SetProperty(r => r.LastSlot, slot).SetProperty(r => r.RunningSince, since)), cancellationToken) == 1;
    }

    /// <summary>A run whose node stopped mid-way: recorded as failed (it may or may not have been sent).</summary>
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
        if (await db.Reports.Where(r => r.Id == report.Id && r.RunningSince == since).ExecuteUpdateAsync(
                u => u.SetProperty(r => r.RunningSince, (DateTimeOffset?)null)
                    .SetProperty(r => r.LastRunAt, now)
                    .SetProperty(r => r.LastStatus, ReportRunStatus.Failed)
                    .SetProperty(r => r.LastError, error),
                cancellationToken) == 1)
        {
            LogInterrupted(report.Title);
        }
    }

    /// <summary>
    /// Runs a claimed slot: makes the report (given back if leadership is lost meanwhile), sends it (not stopped by
    /// losing leadership: no other node will send this slot) and records how it went, all within
    /// <see cref="ReportOptions.RunTimeout"/>.
    /// </summary>
    private async Task RunSlotAsync(Due due, DateTimeOffset slot, long readIn, CancellationToken cancellationToken)
    {
        await Task.Yield();
        using var timeout = new CancellationTokenSource(options.Value.RunTimeout, time);
        using var making = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        Report? report = null;
        ReportBuild build;
        try
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                report = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.AsNoTracking()
                    .Include(r => r.Dashboard).Include(r => r.Channels).Include(r => r.Signals).AsSplitQuery()
                    .SingleOrDefaultAsync(r => r.Id == due.Id, making.Token);
            }

            if (report is null || !report.Enabled || report.LastSlot != slot)
            {
                // Deleted, disabled or rescheduled since it was claimed: nothing to send.
                await ReleaseAsync(due, slot, readIn, giveBack: false);
                return;
            }

            var (reader, readerError) = await runner.ReaderAsync(report, making.Token);
            build = reader is null ? new ReportBuild(null, readerError, [], slot, slot, slot) : await runner.BuildAsync(report, reader, slot, making.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Lost leadership (or stopping) before sending: the next leader runs the slot.
            await ReleaseAsync(due, slot, readIn, giveBack: true);
            return;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            await runner.SaveAsync(due.Id, new ReportOutcome(ReportRunStatus.Failed, runner.TookTooLong(), time.GetUtcNow()), readIn, slot, CancellationToken.None);
            return;
        }
        catch (Exception ex)
        {
            LogRunFailed(ex, due.Title);
            await runner.SaveAsync(
                due.Id, new ReportOutcome(ReportRunStatus.Failed, "It failed on the server (see its log).", time.GetUtcNow()), readIn, slot, CancellationToken.None);
            return;
        }

        ReportOutcome outcome;
        try
        {
            outcome = await runner.DeliverAsync(report, build, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            outcome = new ReportOutcome(ReportRunStatus.Failed, $"{runner.TookTooLong()} It may have reached some recipients.", time.GetUtcNow());
        }
        catch (Exception ex)
        {
            LogRunFailed(ex, due.Title);
            outcome = new ReportOutcome(ReportRunStatus.Failed, "It failed on the server while sending (see its log).", time.GetUtcNow());
        }

        if (outcome.Status != ReportRunStatus.Sent)
        {
            LogFailed(due.Title, outcome.Status.ToString(), outcome.Error);
        }

        await runner.SaveAsync(due.Id, outcome, readIn, slot, CancellationToken.None);
    }

    /// <summary>Ends a claim without a run: with <paramref name="giveBack"/> the slot is due again (its last slot as before).</summary>
    private async Task ReleaseAsync(Due due, DateTimeOffset slot, long readIn, bool giveBack)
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
            var last = giveBack ? due.LastSlot : slot;
            await db.Reports.Where(r => r.Id == due.Id && r.LastSlot == slot).ExecuteUpdateAsync(
                u => u.SetProperty(r => r.LastSlot, last).SetProperty(r => r.RunningSince, (DateTimeOffset?)null), CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogTickFailed(ex, due.Title);
        }
    }

    /// <summary>What a tick reads of a report.</summary>
    private sealed record Due(
        int Id, string Title, bool Enabled, string? Cron, int? IntervalMinutes, string TimeZone, DateTimeOffset? LastSlot, DateTimeOffset? RunningSince);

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

    [LoggerMessage(LogLevel.Error, "Report {Title} failed")]
    private partial void LogRunFailed(Exception ex, string title);

    [LoggerMessage(LogLevel.Warning, "Report {Title}: {Status}: {Error}")]
    private partial void LogFailed(string title, string status, string? error);
}
