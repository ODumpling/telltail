using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Data;
using TellTail.Data.HttpChecks;

namespace TellTail.Server;

public static class HttpCheckServices
{
    /// <summary>HTTP checks: the runner (any node runs a check by hand) and the scheduler (the leader runs them on their interval).</summary>
    public static IHostApplicationBuilder AddHttpChecks(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<HttpCheckOptions>()
            .BindConfiguration(HttpCheckOptions.SectionName)
            .Validate(o => o.MaxConcurrency > 0 && o.RefreshInterval > TimeSpan.Zero, "HttpChecks: MaxConcurrency and RefreshInterval must be positive.")
            .Validate(o => o.RefreshInterval <= HttpCheckOptions.MaxRefreshInterval, "HttpChecks: RefreshInterval can be at most 1 day.")
            .Validate(
                o => HttpCheckOptions.ParseMethods(o.AllowedMethods) is not null,
                $"HttpChecks: AllowedMethods must list one or more of {string.Join(", ", HttpCheckOptions.SupportedMethods)}, comma-separated.")
            .Validate(ValidNetworks, "HttpChecks: AllowedNetworks and DeniedNetworks must be CIDRs such as 10.1.0.0/16.")
            .ValidateOnStart();
        builder.Services.TryAddSingleton<MetadataRestoreGate>();
        builder.Services.AddSingleton<HttpCheckRunner>();
        builder.Services.AddSingleton<HttpCheckScheduler>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HttpCheckScheduler>());
        return builder;
    }

    private static bool ValidNetworks(HttpCheckOptions options)
    {
        try
        {
            HttpCheckRunner.Policy(options);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>
/// Runs enabled HTTP checks on their interval while this node is the leader (<see cref="ILeaderElection"/>: one node runs
/// them cluster-wide, else every node would write the same runs). Checks are read every
/// <see cref="HttpCheckOptions.RefreshInterval"/> and at once after a change on this node (<see cref="Invalidate"/>).
/// A new or changed check first runs within its interval or 5 seconds, whichever is shorter (spread, so a new leader
/// doesn't start every check at once), then every interval. At most one run per check goes at once: a run still going
/// when the check is next due skips that turn, but a check changed (or disabled and enabled again) while it runs isn't
/// skipped: it runs once that run ends. A run still waiting for one of the <see cref="HttpCheckOptions.MaxConcurrency"/>
/// slots is dropped once the leader has read that its check was changed, disabled or deleted (at once for a change on
/// the leader, within <see cref="HttpCheckOptions.RefreshInterval"/> for one on another node). Losing leadership
/// cancels the runs and waits for them; the next leader starts its own schedule (a missed run is not made up). Off when
/// <see cref="HttpCheckOptions.Enabled"/> is false.
/// </summary>
public sealed partial class HttpCheckScheduler(
    HttpCheckRunner runner,
    MetadataRestoreGate restores,
    IServiceScopeFactory scopes,
    ILeaderElection leadership,
    IOptions<HttpCheckOptions> options,
    TimeProvider time,
    ILogger<HttpCheckScheduler> logger) : BackgroundService
{
    private static readonly TimeSpan MaxFirstDelay = TimeSpan.FromSeconds(5);

    private TaskCompletionSource _changed = NewSignal();

    /// <summary>Reads the checks again now (after a change on this node).</summary>
    public void Invalidate() => Volatile.Read(ref _changed).TrySetResult();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        LogLeading();
        var refresh = options.Value.RefreshInterval > TimeSpan.Zero && options.Value.RefreshInterval <= HttpCheckOptions.MaxRefreshInterval
            ? options.Value.RefreshInterval
            : TimeSpan.FromSeconds(10);
        using var slots = new SemaphoreSlim(Math.Max(1, options.Value.MaxConcurrency));
        var schedule = new Dictionary<int, Scheduled>();

        // The version of each scheduled check, read by runs waiting for a slot (on other threads).
        var latest = new ConcurrentDictionary<int, int>();

        // Each check's run still going, perhaps of an earlier version of it or of a check no longer scheduled (disabled
        // or deleted): kept apart from the schedule so a check scheduled again waits for it.
        var running = new Dictionary<int, (Task Task, int Version)>();
        var nextRefresh = DateTimeOffset.MinValue;
        try
        {
            while (true)
            {
                var now = time.GetUtcNow();
                var changed = Volatile.Read(ref _changed);
                if (now >= nextRefresh || changed.Task.IsCompleted)
                {
                    if (changed.Task.IsCompleted)
                    {
                        Interlocked.CompareExchange(ref _changed, NewSignal(), changed);
                    }

                    await LoadAsync(schedule, latest, now, cancellationToken);
                    nextRefresh = now + refresh;
                }

                foreach (var id in running.Where(r => r.Value.Task.IsCompleted).Select(r => r.Key).ToList())
                {
                    running.Remove(id);
                }

                var previousRuns = new List<Task>();
                foreach (var entry in schedule.Values.Where(e => e.Next <= now))
                {
                    var busy = running.TryGetValue(entry.Check.Id, out var run) && !run.Task.IsCompleted;
                    if (busy && run.Version != entry.Check.Version)
                    {
                        // Changed while its previous version was running: run once that run ends, not an interval later.
                        if (!entry.Waiting)
                        {
                            entry.Waiting = true;
                            LogWaiting(entry.Check.Name);
                        }

                        previousRuns.Add(run.Task);
                        continue;
                    }

                    var interval = TimeSpan.FromSeconds(entry.Check.IntervalSeconds);
                    entry.Next += interval;
                    if (entry.Next <= now)
                    {
                        entry.Next = now + interval;
                    }

                    if (busy)
                    {
                        LogStillRunning(entry.Check.Name);
                        continue;
                    }

                    running[entry.Check.Id] = (RunAsync(entry.Check, entry.ReadIn, slots, latest, cancellationToken), entry.Check.Version);
                }

                // Entries still due wait for their previous version's run, which wakes the loop when it ends.
                var wake = schedule.Values.Where(e => e.Next > now).Select(e => e.Next).Append(nextRefresh).Min();
                var delay = wake - time.GetUtcNow();
                if (delay > TimeSpan.Zero)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    await Task.WhenAny([Task.Delay(delay, time, wait.Token), Volatile.Read(ref _changed).Task, .. previousRuns]);
                    await wait.CancelAsync();
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            await Task.WhenAll(running.Values.Select(r => r.Task));
            LogStopped();
        }
    }

    /// <summary>Reads the enabled checks: new and changed ones are scheduled soon, removed ones dropped.</summary>
    private async Task LoadAsync(
        Dictionary<int, Scheduled> schedule, ConcurrentDictionary<int, int> latest, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<HttpCheck> checks;
        var readIn = restores.Generation;
        try
        {
            using var scope = scopes.CreateScope();
            checks = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().HttpChecks.AsNoTracking()
                .Where(c => c.Enabled).ToListAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Keep the schedule as it was; the next refresh tries again.
            LogLoadFailed(ex);
            return;
        }

        var ids = checks.Select(c => c.Id).ToHashSet();
        foreach (var id in schedule.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            LogRemoved(schedule[id].Check.Name);
            schedule.Remove(id);
            latest.TryRemove(id, out _);
        }

        runner.Retain(ids);

        foreach (var check in checks)
        {
            latest[check.Id] = check.Version;
            if (schedule.TryGetValue(check.Id, out var entry) && entry.Check.Version == check.Version)
            {
                entry.Check = check;
                entry.ReadIn = readIn;
                continue;
            }

            // A run of an earlier version still going (at most one run per check) holds this one back until it ends.
            var spread = TimeSpan.FromSeconds(Math.Min(check.IntervalSeconds, MaxFirstDelay.TotalSeconds) * Random.Shared.NextDouble());
            schedule[check.Id] = new Scheduled(check, now + spread) { ReadIn = readIn };
        }
    }

    private async Task RunAsync(HttpCheck check, long readIn, SemaphoreSlim slots, ConcurrentDictionary<int, int> latest, CancellationToken cancellationToken)
    {
        try
        {
            if (!slots.Wait(0, CancellationToken.None))
            {
                LogQueued(check.Name);
                await slots.WaitAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            // Changed, disabled or deleted while waiting for a slot: this version's result would be stale.
            if (!latest.TryGetValue(check.Id, out var version) || version != check.Version)
            {
                LogDropped(check.Name);
                return;
            }

            await runner.RunAsync(check, readIn, manual: false, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogRunFailed(ex, check.Name);
        }
        finally
        {
            slots.Release();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Scheduled(HttpCheck check, DateTimeOffset next)
    {
        public HttpCheck Check { get; set; } = check;

        public DateTimeOffset Next { get; set; } = next;

        /// <summary>The <see cref="MetadataRestoreGate.Generation"/> <see cref="Check"/> was read in.</summary>
        public long ReadIn { get; set; }

        /// <summary>
        /// Due and waiting for its previous version's run (logged once). Never reset: it belongs to this version's entry,
        /// and a newer version gets a new entry.
        /// </summary>
        public bool Waiting { get; set; }
    }

    [LoggerMessage(LogLevel.Information, "HTTP check scheduler started on this node (leader)")]
    private partial void LogLeading();

    [LoggerMessage(LogLevel.Information, "HTTP check scheduler stopped on this node")]
    private partial void LogStopped();

    [LoggerMessage(LogLevel.Warning, "HTTP checks could not be read; keeping the current schedule")]
    private partial void LogLoadFailed(Exception exception);

    [LoggerMessage(LogLevel.Debug, "HTTP check {Check} is due while its last run is still going; skipping this run")]
    private partial void LogStillRunning(string check);

    [LoggerMessage(LogLevel.Debug, "HTTP check {Check} changed while its previous version runs; running it once that run ends")]
    private partial void LogWaiting(string check);

    [LoggerMessage(LogLevel.Debug, "HTTP check {Check} changed or was removed while waiting to run; dropping that run")]
    private partial void LogDropped(string check);

    [LoggerMessage(LogLevel.Debug, "HTTP check {Check} is waiting for a free slot (HttpChecks:MaxConcurrency)")]
    private partial void LogQueued(string check);

    [LoggerMessage(LogLevel.Debug, "HTTP check {Check} left the schedule (disabled or deleted)")]
    private partial void LogRemoved(string check);

    [LoggerMessage(LogLevel.Error, "HTTP check {Check} could not be run")]
    private partial void LogRunFailed(Exception exception, string check);
}
