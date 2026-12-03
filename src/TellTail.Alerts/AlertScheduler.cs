using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;

namespace TellTail.Alerts;

/// <summary>
/// Every <see cref="AlertOptions.TickInterval"/>, while this node is the leader (<see cref="ILeaderElection"/>: one
/// node evaluates rules cluster-wide, else notifications repeat), starts the rules that are due. Losing leadership
/// cancels the scheduler and the evaluations it started, and waits for them to save what they sent. Off when <see cref="AlertOptions.Enabled"/> is false.
/// </summary>
public sealed partial class AlertScheduler(
    AlertRunner runner, ILeaderElection leadership, IOptions<AlertOptions> options, TimeProvider time, ILogger<AlertScheduler> logger)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        LogLeading();
        try
        {
            var tick = options.Value.TickInterval > TimeSpan.Zero ? options.Value.TickInterval : TimeSpan.FromSeconds(5);
            using var timer = new PeriodicTimer(tick, time);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await runner.StartDueAsync(cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    LogTickFailed(ex);
                }
            }
        }
        finally
        {
            // Let running evaluations save what they sent before another node (or a restart) takes over.
            await runner.WhenIdleAsync();
            LogStopped();
        }
    }

    [LoggerMessage(LogLevel.Information, "Alert scheduler started on this node (leader)")]
    private partial void LogLeading();

    [LoggerMessage(LogLevel.Information, "Alert scheduler stopped on this node")]
    private partial void LogStopped();

    [LoggerMessage(LogLevel.Error, "Alert scheduler pass failed")]
    private partial void LogTickFailed(Exception exception);
}
