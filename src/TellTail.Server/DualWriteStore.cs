using TellTail.Core.Events;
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
/// catch-up copies whatever is missing (it copies every segment, skipping rows already there).
/// </summary>
public sealed partial class DualWriteStore(DuckDbEventStore embedded, string dataPath, TimeProvider time, ILogger<DualWriteStore> logger)
    : IEventStore, ISpanStore, IDisposable
{
    private static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(30);

    private DateTime _stateWrittenAt;
    private string? _connectionString;
    private ClickHouseEventStore? _target;
    private DateTimeOffset _pausedUntil;

    // Whether to dual-write is decided before the embedded commit: a batch that goes to ClickHouse was committed after
    // the migration started, so it can't be in the segments listed at its start (the online backfill), only in later
    // ones, which the cutover copies with the server stopped.
    public async Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default)
    {
        var target = await TargetAsync(cancellationToken);
        await embedded.AppendAsync(events, cancellationToken);
        await DualWriteAsync(target, "events", t => t.AppendAsync(events, cancellationToken), cancellationToken);
    }

    public async Task AppendAsync(IReadOnlyList<Span> spans, CancellationToken cancellationToken = default)
    {
        var target = await TargetAsync(cancellationToken);
        await embedded.AppendAsync(spans, cancellationToken);
        await DualWriteAsync(target, "spans", t => t.AppendAsync(spans, cancellationToken), cancellationToken);
    }

    public Task<RetentionResult> ApplyRetentionAsync(RetentionPolicy policy, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        embedded.ApplyRetentionAsync(policy, now, cancellationToken);

    public void Dispose()
    {
        _target?.Dispose();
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
    /// per batch. Batches come from the single ingest writer, so this never runs concurrently with itself.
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
                _target = await ClickHouseEventStore.OpenAsync(new ClickHouseOptions { ConnectionString = _connectionString }, cancellationToken);
                LogDualWriteStarted();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Pause(e, "the batch");
            }
        }

        return _target;
    }

    [LoggerMessage(LogLevel.Information, "A ClickHouse migration is in progress: new events and spans are written to ClickHouse too")]
    private partial void LogDualWriteStarted();

    [LoggerMessage(LogLevel.Warning, "Writing {Signal} to the ClickHouse migration target failed; pausing for {Pause} (the cutover copies what is missing)")]
    private partial void LogDualWriteFailed(Exception exception, string signal, TimeSpan pause);
}
