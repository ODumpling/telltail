using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Core.Storage;
using TellTail.Data.Retention;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Merges small segments (<see cref="DuckDbEventStore.CompactAsync"/>) at startup and every
/// <see cref="CompactionOptions.Interval"/>, dropping rows the saved retention policy has expired. Leader-only like the
/// other singleton jobs. Pauses (the store refuses rewrites) while an event migration copies segments. Each pass also
/// rewrites a few profile segments written before frame ids (<see cref="DuckDbEventStore.UpgradeProfileSegmentsAsync"/>).
/// </summary>
public sealed partial class SegmentCompactor(
    DuckDbEventStore store, IServiceScopeFactory scopes, ILeaderElection leadership, IOptions<StorageOptions> options, TimeProvider time,
    ILogger<SegmentCompactor> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    // Older profile segments the last pass left as they are, over the limit on stack bytes: logged when it changes.
    private int _profileSegmentsTooLarge;

    /// <summary>One pass with the current retention policy.</summary>
    public async Task<CompactionResult> RunAsync(CancellationToken cancellationToken = default)
    {
        RetentionSettings settings;
        using (var scope = scopes.CreateScope())
        {
            settings = await scope.ServiceProvider.GetRequiredService<RetentionSettingsService>().GetAsync(cancellationToken);
        }

        var compaction = options.Value.Compaction;
        var policy = RetentionRunner.ToPolicy(settings);
        var result = await store.CompactAsync(policy, time.GetUtcNow(), compaction.MaxRows, compaction.MaxProfileStackBytes, cancellationToken);
        foreach (var unreadable in result.Unreadable)
        {
            LogUnreadable(unreadable.Path, unreadable.Error);
        }

        if (result.SegmentsMerged > 0)
        {
            LogCompacted(result.SegmentsMerged, result.SegmentsWritten, result.BytesBefore, result.BytesAfter, result.RowsDropped);
        }

        if (!result.Paused)
        {
            await UpgradeProfileSegmentsAsync(policy, compaction.MaxProfileStackBytes, [.. result.Unreadable.Select(u => u.Path)], cancellationToken);
        }

        return result;
    }

    /// <summary>How many profile segments of an older format a pass rewrites with frame ids, at most.</summary>
    public const int ProfileUpgradesPerPass = 4;

    /// <summary>
    /// Profile segments written before frame ids (#303): a few rewritten with them per pass, so the old ones compaction
    /// leaves alone (big enough already) are read at the new cost too, without one pass holding the store for long. Each
    /// is rewritten whole, as a merge of it alone would be, so under the same limit on stack bytes (none at 0 or less).
    /// Segments compaction reported this pass (<paramref name="reported"/>) aren't reported again. The progress line is
    /// logged when a rewrite was made or failed, or the count of segments left as they are (over the limit) changed.
    /// </summary>
    private async Task UpgradeProfileSegmentsAsync(
        RetentionPolicy policy, long maxStackBytes, HashSet<string> reported, CancellationToken cancellationToken)
    {
        var upgrade = await store.UpgradeProfileSegmentsAsync(policy, time.GetUtcNow(), ProfileUpgradesPerPass, maxStackBytes, cancellationToken);
        foreach (var unreadable in upgrade.Unreadable.Where(u => reported.Add(u.Path)))
        {
            LogUnreadable(unreadable.Path, unreadable.Error);
        }

        if (upgrade.Upgraded > 0 || upgrade.Failed > 0 || upgrade.TooLarge != _profileSegmentsTooLarge)
        {
            LogUpgraded(upgrade.Upgraded, upgrade.BytesBefore, upgrade.BytesAfter, upgrade.Remaining, upgrade.TooLarge);
        }

        _profileSegmentsTooLarge = upgrade.TooLarge;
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

    [LoggerMessage(LogLevel.Information, "Rewrote {Upgraded} profile segments with frame ids ({BytesBefore} → {BytesAfter} bytes, frames files included); {Remaining} still to do; {TooLarge} left as they are, their stacks over Storage:Compaction:MaxProfileStackBytes")]
    private partial void LogUpgraded(int upgraded, long bytesBefore, long bytesAfter, int remaining, int tooLarge);

    [LoggerMessage(LogLevel.Warning, "Compaction left profile segment {Path} as it is: {Error}")]
    private partial void LogUnreadable(string path, string error);

    [LoggerMessage(LogLevel.Error, "Compaction pass failed; retrying in {Delay}")]
    private partial void LogFailed(Exception exception, TimeSpan delay);
}
