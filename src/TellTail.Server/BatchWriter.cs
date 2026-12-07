using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;

namespace TellTail.Server;

/// <summary>
/// Single consumer of the <see cref="IngestQueue"/>: groups queued requests into one commit per signal
/// (<see cref="IEventStore.AppendAsync"/>, <see cref="ISpanStore.AppendAsync"/>, <see cref="IMetricStore.AppendAsync"/>, <see cref="IProfileStore.AppendAsync"/>) once it holds
/// <see cref="IngestOptions.BatchSize"/> records or the first waited <see cref="IngestOptions.BatchDelay"/>,
/// then completes each request (ack after commit) and notifies <see cref="ICommittedEventsListener"/>s of events and
/// <see cref="ICommittedSpansListener"/>s of spans.
/// Admission closes as soon as the app starts stopping, so partial batches flush while in-flight requests wait;
/// the writer stops once the queue is drained.
/// </summary>
public sealed partial class BatchWriter(
    IngestQueue queue,
    IEventStore store,
    ISpanStore spanStore,
    IMetricStore metricStore,
    IProfileStore profileStore,
    IEnumerable<ICommittedEventsListener> listeners,
    IEnumerable<ICommittedSpansListener> spanListeners,
    IngestMetrics metrics,
    IOptions<IngestOptions> options,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    ILogger<BatchWriter> logger) : BackgroundService
{
    private readonly ICommittedEventsListener[] _listeners = listeners.ToArray();
    private readonly ICommittedSpansListener[] _spanListeners = spanListeners.ToArray();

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
                    events += pending.Count;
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

    private async Task CommitAsync(List<PendingIngest> batch)
    {
        if (batch.OfType<PendingEvents>().ToList() is { Count: > 0 } events)
        {
            await CommitAsync(events, p => p.Events, store.AppendAsync, Notify, "logs");
        }

        if (batch.OfType<PendingSpans>().ToList() is { Count: > 0 } spans)
        {
            await CommitAsync(spans, p => p.Spans, spanStore.AppendAsync, NotifySpans, "traces");
        }

        if (batch.OfType<PendingMetrics>().ToList() is { Count: > 0 } metrics)
        {
            await CommitAsync(metrics, p => p.Points, metricStore.AppendAsync, null, "metrics");
        }

        if (batch.OfType<PendingProfiles>().ToList() is { Count: > 0 } profiles)
        {
            await CommitAsync(profiles, p => p.Samples, profileStore.AppendAsync, null, "profiles");
        }
    }

    // Every request is settled (acked or failed) before metrics, logs and listeners run, so none of those can strand it.
    private async Task CommitAsync<TPending, T>(
        List<TPending> batch,
        Func<TPending, IReadOnlyList<T>> records,
        Func<IReadOnlyList<T>, CancellationToken, Task> append,
        Action<IReadOnlyList<T>>? notify,
        string signal)
        where TPending : PendingIngest
    {
        var all = batch.Count == 1 ? records(batch[0]) : batch.SelectMany(records).ToList();
        var (error, elapsed) = await TryAppendAsync(all, append);
        if (error is null)
        {
            foreach (var pending in batch)
            {
                Settle(pending, null);
            }

            OnCommitted(all, elapsed, notify, signal);
            return;
        }

        if (batch.Count == 1)
        {
            Settle(batch[0], error);
            OnFailed(batch[0].Count, error, signal);
            return;
        }

        // A batch is one transaction: isolate the failing request(s) so others' records are still stored.
        foreach (var pending in batch)
        {
            var (requestError, requestElapsed) = await TryAppendAsync(records(pending), append);
            Settle(pending, requestError);
            if (requestError is null)
            {
                OnCommitted(records(pending), requestElapsed, notify, signal);
            }
            else
            {
                OnFailed(pending.Count, requestError, signal);
            }
        }
    }

    private async Task<(Exception? Error, TimeSpan Elapsed)> TryAppendAsync<T>(
        IReadOnlyList<T> records, Func<IReadOnlyList<T>, CancellationToken, Task> append)
    {
        var started = time.GetTimestamp();
        try
        {
            // Never cancelled: once started, a commit runs to completion so its outcome is known.
            await append(records, CancellationToken.None);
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
        queue.Release(pending.Count);
        if (error is null)
        {
            pending.Succeed();
        }
        else
        {
            pending.Fail(error);
        }
    }

    private void OnCommitted<T>(IReadOnlyList<T> records, TimeSpan elapsed, Action<IReadOnlyList<T>>? notify, string signal)
    {
        notify?.Invoke(records);
        metrics.Committed(signal, records.Count, elapsed);
    }

    private void OnFailed(int records, Exception error, string signal)
    {
        LogAppendFailed(error, records, signal);
        metrics.Failed(signal, records);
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

    private void NotifySpans(IReadOnlyList<Span> spans)
    {
        foreach (var listener in _spanListeners)
        {
            try
            {
                listener.OnCommitted(spans);
            }
            catch (Exception ex)
            {
                LogListenerFailed(ex, listener.GetType().Name);
            }
        }
    }

    [LoggerMessage(LogLevel.Error, "Storing {Count} ingested {Signal} records failed")]
    private partial void LogAppendFailed(Exception exception, int count, string signal);

    [LoggerMessage(LogLevel.Critical, "Ingest batch writer failed; ingest is stopped")]
    private partial void LogWriterFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "Committed-events listener {Listener} failed")]
    private partial void LogListenerFailed(Exception exception, string listener);
}
