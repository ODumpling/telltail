using Microsoft.Extensions.Options;
using TellTail.Core.Storage;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Seals each hot table (events, spans, metric points, profile samples) into a Parquet segment when it holds <see cref="SealOptions.MaxRows"/> rows
/// (profile samples also once their stacks' sizes sum to <see cref="SealOptions.MaxProfileStackBytes"/>)
/// or its oldest unsealed row was ingested <see cref="SealOptions.Interval"/> ago (also across restarts). Every
/// <see cref="SealOptions.Interval"/> (the first one after start), it also seals old rollup buckets out of the hot database
/// (<see cref="DuckDbEventStore.SealRollupsAsync(DateTimeOffset, CancellationToken)"/>), again on the next tick while a
/// pass leaves more to do.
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
        var maxProfileStackBytes = Math.Max(1, seal.MaxProfileStackBytes);
        var period = interval < MaxPollPeriod ? interval : MaxPollPeriod;

        Target[] targets =
        [
            new("events", () => store.HotRowCount, store.GetOldestHotIngestedAtAsync, store.SealAsync, () => false),
            new("spans", () => store.SpanHotRowCount, store.GetOldestHotSpanIngestedAtAsync, store.SealSpansAsync, () => false),
            new("metrics", () => store.MetricHotRowCount, store.GetOldestHotMetricIngestedAtAsync, store.SealMetricsAsync, () => false),
            new("profiles", () => store.ProfileHotRowCount, store.GetOldestHotProfileIngestedAtAsync, store.SealProfilesAsync,
                () => store.ProfileHotStackBytes >= maxProfileStackBytes),
        ];

        // On a loop of its own: a pass waits for any rollup write running, which event seals never wait for.
        var rollups = SealRollupsLoopAsync(interval, stoppingToken);
        try
        {
            using var timer = new PeriodicTimer(period, time);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                foreach (var target in targets)
                {
                    await TickAsync(target, interval, maxRows, stoppingToken);
                }
            }
        }
        finally
        {
            // Stopping (the timer throws): a rollup pass running ends before the store it uses is disposed.
            await rollups;
        }
    }

    private async Task SealRollupsLoopAsync(TimeSpan interval, CancellationToken stoppingToken)
    {
        try
        {
            for (var wait = interval; ; wait = await SealRollupsAsync(interval, stoppingToken))
            {
                await Task.Delay(wait, time, stoppingToken);
            }
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: a pass the stop cut short fails however the store reports it; the next start goes on.
        }
    }

    private async Task TickAsync(Target target, TimeSpan interval, long maxRows, CancellationToken stoppingToken)
    {
        var now = time.GetUtcNow();
        var rows = target.HotRows();
        if (rows <= 0)
        {
            target.PendingSince = null;
            return;
        }

        if (now < target.NotBefore)
        {
            return;
        }

        try
        {
            // Read once per pending batch (not every tick): rows survive restarts and seals.
            target.PendingSince ??= await target.OldestHotIngestedAt(stoppingToken) ?? now;
            if (rows < maxRows && !target.Full() && now - target.PendingSince < interval)
            {
                return;
            }

            var segment = await target.Seal(stoppingToken);
            if (segment is not null)
            {
                if (segment.RowGroupRows is { } rowGroupRows)
                {
                    LogSealedCut(segment.Rows, target.Name, segment.Path, segment.Bytes, rowGroupRows);
                }
                else
                {
                    LogSealed(segment.Rows, target.Name, segment.Path, segment.Bytes);
                }
            }

            target.PendingSince = null;
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            LogSealFailed(ex, target.Name, RetryDelay);
            target.NotBefore = now + RetryDelay;
        }
    }

    // One rollup seal pass; how long until the next.
    private async Task<TimeSpan> SealRollupsAsync(TimeSpan interval, CancellationToken stoppingToken)
    {
        var now = time.GetUtcNow();
        try
        {
            var pass = await store.SealRollupsAsync(now, stoppingToken);
            if (pass.Sealed + pass.Merged > 0)
            {
                LogRollupsSealed(pass.Rows, pass.Sealed, pass.Merged);
            }

            return pass.More ? TimeSpan.Zero : interval;
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            LogSealFailed(ex, "rollups", RetryDelay);
            return RetryDelay;
        }
    }

    [LoggerMessage(LogLevel.Information, "Sealed {Rows} rollup rows into {Files} files, and merged {Merged} files")]
    private partial void LogRollupsSealed(long rows, int files, int merged);

    [LoggerMessage(LogLevel.Information, "Sealed {Rows} {Signal} into {Path} ({Bytes} bytes)")]
    private partial void LogSealed(long rows, string signal, string path, long bytes);

    // A profile segment whose deep stacks cut its file into row groups below DuckDB's default, which can make it larger
    // (SegmentInfo.RowGroupRows; counted on the storage page).
    [LoggerMessage(LogLevel.Information, "Sealed {Rows} {Signal} into {Path} ({Bytes} bytes) in row groups of {RowGroupRows} rows, cut below the default for deep stacks")]
    private partial void LogSealedCut(long rows, string signal, string path, long bytes, int rowGroupRows);

    [LoggerMessage(LogLevel.Error, "Sealing {Signal} failed; retrying in {Delay}")]
    private partial void LogSealFailed(Exception exception, string signal, TimeSpan delay);

    /// <summary>One hot table and its seal state.</summary>
    private sealed class Target(
        string name,
        Func<long> hotRows,
        Func<CancellationToken, Task<DateTimeOffset?>> oldestHotIngestedAt,
        Func<CancellationToken, Task<SegmentInfo?>> seal,
        Func<bool> full)
    {
        public string Name => name;

        public Func<long> HotRows => hotRows;

        public Func<CancellationToken, Task<DateTimeOffset?>> OldestHotIngestedAt => oldestHotIngestedAt;

        public Func<CancellationToken, Task<SegmentInfo?>> Seal => seal;

        /// <summary>Whether the hot table is past a limit other than its rows (profile samples: their stacks' sizes).</summary>
        public Func<bool> Full => full;

        public DateTimeOffset? PendingSince { get; set; }

        public DateTimeOffset NotBefore { get; set; } = DateTimeOffset.MinValue;
    }
}
