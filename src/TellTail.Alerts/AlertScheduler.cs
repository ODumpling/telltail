using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TellTail.Alerts;

/// <summary>
/// Decides whether this node runs the alert scheduler. One node: always. With several server nodes only one may
/// evaluate rules (else notifications repeat); a leader-election implementation replaces this registration.
/// </summary>
public interface IAlertLeadership
{
    ValueTask<bool> IsLeaderAsync(CancellationToken cancellationToken);
}

/// <summary>The single-node default: this node is always the leader.</summary>
public sealed class SingleNodeLeadership : IAlertLeadership
{
    public ValueTask<bool> IsLeaderAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
}

/// <summary>
/// Every <see cref="AlertOptions.TickInterval"/>, while this node is the leader, starts the rules that are due.
/// Off when <see cref="AlertOptions.Enabled"/> is false.
/// </summary>
public sealed partial class AlertScheduler(
    AlertRunner runner, IAlertLeadership leadership, IOptions<AlertOptions> options, TimeProvider time, ILogger<AlertScheduler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        var tick = options.Value.TickInterval > TimeSpan.Zero ? options.Value.TickInterval : TimeSpan.FromSeconds(5);
        using var timer = new PeriodicTimer(tick, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (await leadership.IsLeaderAsync(stoppingToken))
                {
                    await runner.StartDueAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                LogTickFailed(ex);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "Alert scheduler pass failed")]
    private partial void LogTickFailed(Exception exception);
}
