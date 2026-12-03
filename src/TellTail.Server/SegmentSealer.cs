using Microsoft.Extensions.Options;
using TellTail.Core.Storage;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Seals the hot table into a Parquet segment when it holds <see cref="SealOptions.MaxRows"/> events
/// or its oldest unsealed event was ingested <see cref="SealOptions.Interval"/> ago (also across restarts).
/// </summary>
public sealed partial class SegmentSealer(
    DuckDbEventStore store, IOptions<StorageOptions> options, TimeProvider time, ILogger<SegmentSealer> logger)
    : BackgroundService
{
    private static readonly TimeSpan MaxPollPeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seal = options.Value.Seal;
        var interval = seal.Interval > TimeSpan.Zero ? seal.Interval : TimeSpan.FromMinutes(15);
        var maxRows = Math.Max(1, seal.MaxRows);
        var period = interval < MaxPollPeriod ? interval : MaxPollPeriod;

        DateTimeOffset? pendingSince = null;
        var notBefore = DateTimeOffset.MinValue;

        using var timer = new PeriodicTimer(period, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = time.GetUtcNow();
            var rows = store.HotRowCount;
            if (rows <= 0)
            {
                pendingSince = null;
                continue;
            }

            if (now < notBefore)
            {
                continue;
            }

            try
            {
                // Read once per pending batch (not every tick): rows survive restarts and seals.
                pendingSince ??= await store.GetOldestHotIngestedAtAsync(stoppingToken) ?? now;
                if (rows < maxRows && now - pendingSince < interval)
                {
                    continue;
                }

                var segment = await store.SealAsync(stoppingToken);
                if (segment is not null)
                {
                    LogSealed(segment.Rows, segment.Path, segment.Bytes);
                }

                pendingSince = null;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                LogSealFailed(ex, RetryDelay);
                notBefore = now + RetryDelay;
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Sealed {Rows} events into {Path} ({Bytes} bytes)")]
    private partial void LogSealed(long rows, string path, long bytes);

    [LoggerMessage(LogLevel.Error, "Seal failed; retrying in {Delay}")]
    private partial void LogSealFailed(Exception exception, TimeSpan delay);
}
