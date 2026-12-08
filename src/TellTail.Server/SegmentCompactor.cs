using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Core.Storage;
using TellTail.Data.Retention;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Merges small segments (<see cref="DuckDbEventStore.CompactAsync"/>) at startup and every
/// <see cref="CompactionOptions.Interval"/>, dropping rows the saved retention policy has expired. Leader-only like the
/// other singleton jobs. Pauses (the store refuses rewrites) while an event migration copies segments.
/// </summary>
public sealed partial class SegmentCompactor(
    DuckDbEventStore store, IServiceScopeFactory scopes, ILeaderElection leadership, IOptions<StorageOptions> options, TimeProvider time,
    ILogger<SegmentCompactor> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>One pass with the current retention policy.</summary>
    public async Task<CompactionResult> RunAsync(CancellationToken cancellationToken = default)
    {
        RetentionSettings settings;
        using (var scope = scopes.CreateScope())
        {
            settings = await scope.ServiceProvider.GetRequiredService<RetentionSettingsService>().GetAsync(cancellationToken);
        }

        var compaction = options.Value.Compaction;
        var result = await store.CompactAsync(
            RetentionRunner.ToPolicy(settings), time.GetUtcNow(), compaction.MaxRows, compaction.MaxProfileStackBytes, cancellationToken);
        foreach (var unreadable in result.Unreadable)
        {
            LogUnreadable(unreadable.Path, unreadable.Error);
        }

        if (result.SegmentsMerged > 0)
        {
            LogCompacted(result.SegmentsMerged, result.SegmentsWritten, result.BytesBefore, result.BytesAfter, result.RowsDropped);
        }

        return result;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Compaction.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        var interval = options.Value.Compaction.Interval;
        using var timer = new PeriodicTimer(interval > TimeSpan.Zero ? interval : TimeSpan.FromMinutes(10), time);
        do
        {
            try
            {
                await RunAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogFailed(ex, RetryDelay);
                await Task.Delay(RetryDelay, time, cancellationToken);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    [LoggerMessage(LogLevel.Information, "Compacted {Merged} segments into {Written} ({BytesBefore} → {BytesAfter} bytes, {Dropped} expired rows dropped)")]
    private partial void LogCompacted(int merged, int written, long bytesBefore, long bytesAfter, long dropped);

    [LoggerMessage(LogLevel.Warning, "Compaction left profile segment {Path} as it is: its stacks' sizes couldn't be read from the file ({Error})")]
    private partial void LogUnreadable(string path, string error);

    [LoggerMessage(LogLevel.Error, "Compaction pass failed; retrying in {Delay}")]
    private partial void LogFailed(Exception exception, TimeSpan delay);
}
