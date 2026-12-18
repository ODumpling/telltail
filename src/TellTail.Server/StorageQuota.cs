using Microsoft.Extensions.Options;
using TellTail.Core.Storage;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>How much the event store holds: events, and bytes on disk of every signal, as Settings › Storage counts them.</summary>
public sealed class StorageTotals(IServiceProvider services)
{
    public async Task<(long Events, long Bytes)> ReadAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<DuckDbEventStore>() is { } embedded)
        {
            var usage = await embedded.GetUsageAsync(cancellationToken);
            return (usage.TotalRows, usage.TotalBytes);
        }

        // Null only where tests put a store of their own in.
        if (services.GetService<ClickHouseEventStore>() is not { } clickHouse)
        {
            return (0, 0);
        }

        var (rows, bytes) = await clickHouse.GetUsageAsync(cancellationToken);
        var (_, spans) = await clickHouse.GetSpanUsageAsync(cancellationToken);
        var (_, metrics) = await clickHouse.GetMetricUsageAsync(cancellationToken);
        var (_, profiles) = await clickHouse.GetProfileUsageAsync(cancellationToken);
        return (rows, bytes + spans + metrics + profiles);
    }
}

/// <summary>
/// <c>Storage:MaxBytes</c>: while the store holds more, <see cref="IngestQueue"/> takes nothing
/// (<see cref="EnqueueResult.OverLimit"/>; HTTP 507, gRPC RESOURCE_EXHAUSTED). Retention, or a higher limit, makes room.
/// </summary>
public sealed partial class StorageQuota(IOptions<StorageOptions> options, StorageTotals totals, TimeProvider time, ILogger<StorageQuota> logger)
    : BackgroundService
{
    public const string Message = "The storage limit is reached (Storage:MaxBytes): nothing is stored until retention makes room or the limit is raised.";

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private volatile bool _reached;

    /// <summary>Whether the store held at least the limit when it was last measured.</summary>
    public bool Reached => _reached;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.MaxBytes is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await CheckAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Keeps the last answer: a store that can't be measured for a moment isn't a reason to refuse or to overfill.
                LogCheckFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Measures the store now.</summary>
    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (options.Value.MaxBytes is not { } max)
        {
            return;
        }

        var (_, bytes) = await totals.ReadAsync(cancellationToken);
        var reached = bytes >= max;
        if (reached && !_reached)
        {
            LogReached(bytes, max);
        }
        else if (!reached && _reached)
        {
            LogRoom(bytes, max);
        }

        _reached = reached;
    }

    [LoggerMessage(LogLevel.Warning, "The storage limit is reached ({Bytes} of {MaxBytes} bytes, Storage:MaxBytes): ingest is refused until retention makes room")]
    private partial void LogReached(long bytes, long maxBytes);

    [LoggerMessage(LogLevel.Information, "Below the storage limit again ({Bytes} of {MaxBytes} bytes): ingest is accepted")]
    private partial void LogRoom(long bytes, long maxBytes);

    [LoggerMessage(LogLevel.Warning, "Measuring the store against Storage:MaxBytes failed")]
    private partial void LogCheckFailed(Exception exception);
}
