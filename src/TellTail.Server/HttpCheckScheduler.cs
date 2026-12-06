using Microsoft.EntityFrameworkCore;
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
/// doesn't start every check at once), then every interval. A run still going when the check is next due skips that
/// turn, but a changed check whose previous version is still running runs as soon as that run ends; at most <see cref="HttpCheckOptions.MaxConcurrency"/> run at once. Losing leadership cancels the runs and waits
/// for them; the next leader starts its own schedule (a missed run is not made up). Off when
/// <see cref="HttpCheckOptions.Enabled"/> is false.
/// </summary>
public sealed partial class HttpCheckScheduler(
    HttpCheckRunner runner,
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
        var running = new List<Task>();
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

                    await LoadAsync(schedule, now, cancellationToken);
                    nextRefresh = now + refresh;
                }

                running.RemoveAll(t => t.IsCompleted);
                var previousRuns = new List<Task>();
                foreach (var entry in schedule.Values.Where(e => e.Next <= now))
                {
                    if (entry.Running is { IsCompleted: false } previous && entry.RunningVersion != entry.Check.Version)
                    {
                        // Changed while its previous version was running: run once that run ends, not an interval later.
                        previousRuns.Add(previous);
                        continue;
                    }

                    var interval = TimeSpan.FromSeconds(entry.Check.IntervalSeconds);
                    entry.Next += interval;
                    if (entry.Next <= now)
                    {
                        entry.Next = now + interval;
                    }

                    if (entry.Running is { IsCompleted: false })
                    {
                        LogStillRunning(entry.Check.Name);
                        continue;
                    }

                    entry.Running = RunAsync(entry.Check, slots, cancellationToken);
                    entry.RunningVersion = entry.Check.Version;
                    running.Add(entry.Running);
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
            await Task.WhenAll(running);
            LogStopped();
        }
    }

    /// <summary>Reads the enabled checks: new and changed ones are scheduled soon, removed ones dropped.</summary>
    private async Task LoadAsync(Dictionary<int, Scheduled> schedule, DateTimeOffset now, CancellationToken cancellationToken)
    {
        List<HttpCheck> checks;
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
            schedule.Remove(id);
        }

        runner.Retain(ids);

        foreach (var check in checks)
        {
            if (schedule.TryGetValue(check.Id, out var entry) && entry.Check.Version == check.Version)
            {
                entry.Check = check;
                continue;
            }

            var spread = TimeSpan.FromSeconds(Math.Min(check.IntervalSeconds, MaxFirstDelay.TotalSeconds) * Random.Shared.NextDouble());
            // A run of an earlier version carries over (at most one run per check): this version waits for it to end.
            schedule[check.Id] = new Scheduled(check, now + spread) { Running = entry?.Running, RunningVersion = entry?.RunningVersion };
        }
    }

    private async Task RunAsync(HttpCheck check, SemaphoreSlim slots, CancellationToken cancellationToken)
    {
        try
        {
            await slots.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await runner.RunAsync(check, manual: false, cancellationToken);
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

        /// <summary>The check's latest run, perhaps of an earlier version of it.</summary>
        public Task? Running { get; set; }

        /// <summary>The <see cref="HttpCheck.Version"/> <see cref="Running"/> runs.</summary>
        public int? RunningVersion { get; set; }
    }

    [LoggerMessage(LogLevel.Information, "HTTP check scheduler started on this node (leader)")]
    private partial void LogLeading();

    [LoggerMessage(LogLevel.Information, "HTTP check scheduler stopped on this node")]
    private partial void LogStopped();

    [LoggerMessage(LogLevel.Warning, "HTTP checks could not be read; keeping the current schedule")]
    private partial void LogLoadFailed(Exception exception);

    [LoggerMessage(LogLevel.Debug, "HTTP check {Check} is due while its last run is still going; skipping this run")]
    private partial void LogStillRunning(string check);

    [LoggerMessage(LogLevel.Error, "HTTP check {Check} could not be run")]
    private partial void LogRunFailed(Exception exception, string check);
}
