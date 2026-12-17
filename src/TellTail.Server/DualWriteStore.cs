using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Migration.Events;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// The embedded store's write side. While a ClickHouse migration is in progress (<see cref="EventMigrationState"/>,
/// re-read whenever the file changes) each committed batch is also written to ClickHouse. The embedded commit comes
/// first and decides the outcome: a ClickHouse failure is logged, dual-writing pauses for a while, and the cutover's
/// catch-up copies whatever is missing (it copies every segment, skipping rows already there). Batches go through one
/// at a time: <see cref="HoldWritesAsync"/> stops them (an in-server cutover), and once that cutover succeeds
/// (<see cref="WriteClickHouseFirst"/>) ClickHouse decides each batch's outcome until the restart switches stores.
/// </summary>
public sealed partial class DualWriteStore(DuckDbEventStore embedded, string dataPath, TimeProvider time, ILogger<DualWriteStore> logger)
    : IEventStore, ISpanStore, IMetricStore, IProfileStore, IDisposable
{
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _writes = new(1, 1);
    private DateTime _stateWrittenAt;
    private bool _clickHouseFirst;
    private string? _connectionString;
    private ClickHouseEventStore? _target;
    private DateTimeOffset _pausedUntil;

    // Whether to dual-write is decided before the embedded commit: a batch that goes to ClickHouse was committed after
    // the migration started, so it can't be in the segments listed at its start (the online backfill), only in later
    // ones, which the cutover copies with the server stopped.
    public Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default) =>
        WriteAsync("events", t => t.AppendAsync(events, cancellationToken), () => embedded.AppendAsync(events, cancellationToken), cancellationToken);

    public Task AppendAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default) =>
        WriteAsync("spans", t => t.AppendAsync(spans, cancellationToken), () => embedded.AppendAsync(spans, cancellationToken), cancellationToken);

    public Task AppendAsync(IReadOnlyList<MetricPoint> points, CancellationToken cancellationToken = default) =>
        WriteAsync("metric points", t => t.AppendAsync(points, cancellationToken), () => embedded.AppendAsync(points, cancellationToken), cancellationToken);

    public Task AppendAsync(IReadOnlyList<ProfileSample> samples, CancellationToken cancellationToken = default) =>
        WriteAsync("profile samples", t => t.AppendAsync(samples, cancellationToken), () => embedded.AppendAsync(samples, cancellationToken), cancellationToken);

    /// <summary>
    /// Waits for the batch being written (if any) and holds every later one until disposed. Once this returns, every
    /// committed batch has also finished its ClickHouse write.
    /// </summary>
    public async Task<IDisposable> HoldWritesAsync(CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken);
        return new Release(_writes);
    }

    /// <summary>
    /// After a cutover done by this process (call it while holding writes): each batch is written to ClickHouse first
    /// and fails if that fails (the client retries); the embedded copy, still what reads see until the restart, is
    /// best effort.
    /// </summary>
    public void WriteClickHouseFirst() => _clickHouseFirst = true;

    public Task<RetentionResult> ApplyRetentionAsync(RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        embedded.ApplyRetentionAsync(policy, now, cancellationToken);

    public void Dispose()
    {
        _target?.Dispose();
    }

    private async Task WriteAsync(
        string signal, Func<ClickHouseEventStore, Task> toClickHouse, Func<Task> toEmbedded, CancellationToken cancellationToken)
    {
        using var hold = await HoldWritesAsync(cancellationToken);
        if (_clickHouseFirst)
        {
            _pausedUntil = default;
            var target = await TargetAsync(cancellationToken)
                ?? throw new InvalidOperationException("The events were moved to ClickHouse, which can't be reached; see the earlier warning.");
            await toClickHouse(target);
            try
            {
                await toEmbedded();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogEmbeddedWriteFailed(e, signal);
            }

            return;
        }

        var dualWriteTarget = await TargetAsync(cancellationToken);
        await toEmbedded();
        await DualWriteAsync(dualWriteTarget, signal, toClickHouse, cancellationToken);
    }

    private async Task DualWriteAsync(
        ClickHouseEventStore? target, string signal, Func<ClickHouseEventStore, Task> write, CancellationToken cancellationToken)
    {
        if (target is null)
        {
            return;
        }

        try
        {
            await write(target);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Pause(e, signal);
        }
    }

    private void Pause(Exception e, string signal)
    {
        _pausedUntil = time.GetUtcNow() + PauseAfterFailure;
        LogDualWriteFailed(e, signal, PauseAfterFailure);
    }

    /// <summary>
    /// The migration target, or <c>null</c> when no migration is in progress or dual-writing is paused. One file stat
    /// per batch. Runs under the write hold, so never concurrently with itself.
    /// </summary>
    private async Task<ClickHouseEventStore?> TargetAsync(CancellationToken cancellationToken)
    {
        if (time.GetUtcNow() < _pausedUntil)
        {
            return null;
        }

        try
        {
            var writtenAt = File.GetLastWriteTimeUtc(EventMigrationState.PathIn(dataPath));
            if (writtenAt != _stateWrittenAt)
            {
                var connectionString = EventMigrationState.Read(dataPath)?.ConnectionString;
                _stateWrittenAt = writtenAt;
                if (connectionString != _connectionString)
                {
                    _target?.Dispose();
                    _target = null;
                    _connectionString = connectionString;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Never fails the embedded write; read again after the pause.
            Pause(e, "the batch");
            return null;
        }

        if (_connectionString is not null && _target is null)
        {
            try
            {
                // With a log comment of its own, so the migration can wait for a write ClickHouse still runs after the server gave
                // up on it (ClickHouseMigration.WaitForAbandonedWritesAsync).
                _target = await ClickHouseEventStore.OpenAsync(
                    new ClickHouseOptions { ConnectionString = ClickHouseMigration.DualWriteConnectionString(_connectionString) }, cancellationToken);
                LogDualWriteStarted();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Pause(e, "the batch");
            }
        }

        return _target;
    }

    [LoggerMessage(LogLevel.Warning, "Writing {Signal} to the embedded store failed after the cutover; they are in ClickHouse, which the server reads after its restart")]
    private partial void LogEmbeddedWriteFailed(Exception exception, string signal);

    [LoggerMessage(LogLevel.Information, "A ClickHouse migration is in progress: new events and spans are written to ClickHouse too")]
    private partial void LogDualWriteStarted();

    [LoggerMessage(LogLevel.Warning, "Writing {Signal} to the ClickHouse migration target failed; pausing for {Pause} (the cutover copies what is missing)")]
    private partial void LogDualWriteFailed(Exception exception, string signal, TimeSpan pause);

    private sealed class Release(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
