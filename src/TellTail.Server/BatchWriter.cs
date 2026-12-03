using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;

namespace TellTail.Server;

/// <summary>
/// Single consumer of the <see cref="IngestQueue"/>: groups queued requests into one <see cref="IEventStore.AppendAsync"/>
/// commit once it holds <see cref="IngestOptions.BatchSize"/> events or the first waited <see cref="IngestOptions.BatchDelay"/>,
/// then completes each request (ack after commit) and notifies <see cref="ICommittedEventsListener"/>s.
/// Admission closes as soon as the app starts stopping, so partial batches flush while in-flight requests wait;
/// the writer stops once the queue is drained.
/// </summary>
public sealed partial class BatchWriter(
    IngestQueue queue,
    IEventStore store,
    IEnumerable<ICommittedEventsListener> listeners,
    IngestMetrics metrics,
    IOptions<IngestOptions> options,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<BatchWriter> logger) : BackgroundService
{
    private readonly ICommittedEventsListener[] _listeners = listeners.ToArray();

    // Runs until the queue is completed and empty; ignores the stopping token so a shutdown drains instead of dropping.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batchSize = options.Value.BatchSize;
        var batchDelay = options.Value.BatchDelay;
        var reader = queue.Reader;
        var batch = new List<PendingIngest>();
        using var stopping = lifetime.ApplicationStopping.Register(queue.Complete);

        try
        {
            await RunAsync(reader, batch, batchSize, batchDelay);
        }
        catch (Exception ex)
        {
            // Unexpected: never leave requests waiting on a writer that is gone. Settle first; logging comes last.
            queue.Complete();
            foreach (var pending in batch.Where(p => !p.Committed.IsCompleted))
            {
                Settle(pending, ex);
            }

            while (reader.TryRead(out var pending))
            {
                Settle(pending, ex);
            }

            LogWriterFailed(ex);
            throw;
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Complete();
        return base.StopAsync(cancellationToken);
    }

    private async Task RunAsync(ChannelReader<PendingIngest> reader, List<PendingIngest> batch, int batchSize, TimeSpan batchDelay)
    {
        while (await reader.WaitToReadAsync(CancellationToken.None))
        {
            var events = 0;
            var started = time.GetTimestamp();
            while (true)
            {
                while (events < batchSize && reader.TryRead(out var pending))
                {
                    batch.Add(pending);
                    events += pending.Events.Count;
                }

                var remaining = batchDelay - time.GetElapsedTime(started);
                if (events >= batchSize || remaining <= TimeSpan.Zero || !await WaitForMoreAsync(reader, remaining))
                {
                    break;
                }
            }

            await CommitAsync(batch);
            batch.Clear();
        }
    }

    private async Task<bool> WaitForMoreAsync(ChannelReader<PendingIngest> reader, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout, time);
        try
        {
            return await reader.WaitToReadAsync(cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return false;
        }
    }

    // Every request is settled (acked or failed) before metrics, logs and listeners run, so none of those can strand it.
    private async Task CommitAsync(List<PendingIngest> batch)
    {
        var all = batch.Count == 1 ? batch[0].Events : batch.SelectMany(p => p.Events).ToList();
        var (error, elapsed) = await TryAppendAsync(all);
        if (error is null)
        {
            foreach (var pending in batch)
            {
                Settle(pending, null);
            }

            OnCommitted(all, elapsed);
            return;
        }

        if (batch.Count == 1)
        {
            Settle(batch[0], error);
            OnFailed(batch[0].Events.Count, error);
            return;
        }

        // A batch is one transaction: isolate the failing request(s) so others' events are still stored.
        foreach (var pending in batch)
        {
            var (requestError, requestElapsed) = await TryAppendAsync(pending.Events);
            Settle(pending, requestError);
            if (requestError is null)
            {
                OnCommitted(pending.Events, requestElapsed);
            }
            else
            {
                OnFailed(pending.Events.Count, requestError);
            }
        }
    }

    private async Task<(Exception? Error, TimeSpan Elapsed)> TryAppendAsync(IReadOnlyList<LogEvent> events)
    {
        var started = time.GetTimestamp();
        try
        {
            // Never cancelled: once started, a commit runs to completion so its outcome is known.
            await store.AppendAsync(events, CancellationToken.None);
        }
        catch (Exception ex)
        {
            return (ex, TimeSpan.Zero);
        }

        return (null, time.GetElapsedTime(started));
    }

    // Capacity is released before the response can be sent, so an acked client never sees its own events as queued.
    private void Settle(PendingIngest pending, Exception? error)
    {
        queue.Release(pending.Events.Count);
        if (error is null)
        {
            pending.Succeed();
        }
        else
        {
            pending.Fail(error);
        }
    }

    private void OnCommitted(IReadOnlyList<LogEvent> events, TimeSpan elapsed)
    {
        Notify(events);
        metrics.Committed(events.Count, elapsed);
    }

    private void OnFailed(int events, Exception error)
    {
        LogAppendFailed(error, events);
        metrics.Failed(events);
    }

    private void Notify(IReadOnlyList<LogEvent> events)
    {
        foreach (var listener in _listeners)
        {
            try
            {
                listener.OnCommitted(events);
            }
            catch (Exception ex)
            {
                LogListenerFailed(ex, listener.GetType().Name);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "Storing {Count} ingested events failed")]
    private partial void LogAppendFailed(Exception exception, int count);

    [LoggerMessage(LogLevel.Critical, "Ingest batch writer failed; ingest is stopped")]
    private partial void LogWriterFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Committed-events listener {Listener} failed")]
    private partial void LogListenerFailed(Exception exception, string listener);
}
