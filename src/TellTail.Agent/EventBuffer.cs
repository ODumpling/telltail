using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Agent;

/// <summary>
/// The agent's durable buffer (<see cref="ForwardingQueue"/> in <c>&lt;data&gt;/buffer</c>): inputs hand their events to
/// <see cref="WriteAsync"/>, which returns once they are flushed to disk; writes waiting together share one append and one
/// flush. Beyond <c>MaxBufferBytes</c> the oldest buffered events are dropped (counted in <see cref="Dropped"/>), never the
/// inputs slowed.
/// </summary>
internal sealed partial class EventBuffer : IEventSink, IAsyncDisposable
{
    /// <summary>Most bytes appended at once (several inputs' writes).</summary>
    private const long MaxAppendBytes = 8 * 1024 * 1024;

    private readonly Channel<Pending> _writes = Channel.CreateBounded<Pending>(new BoundedChannelOptions(64) { SingleReader = true });
    private readonly SemaphoreSlim _appended = new(0, 1);
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Task _writer;
    private long _dropped;

    private sealed record Pending(IReadOnlyList<byte[]> Payloads, TaskCompletionSource Done);

    public EventBuffer(ForwardingQueue queue, TimeProvider time, ILogger logger)
    {
        Queue = queue;
        _time = time;
        _logger = logger;
        _writer = Task.Run(WriteLoopAsync);
    }

    public ForwardingQueue Queue { get; }

    /// <summary>Buffered events dropped to stay within the size limit (or too large to buffer).</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public async Task WriteAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return;
        }

        var payloads = new List<byte[]>(events.Count);
        foreach (var e in events)
        {
            var payload = ForwardingEncoding.Serialize(e);
            if (payload.Length > ForwardingQueue.MaxRecordBytes)
            {
                Interlocked.Increment(ref _dropped);
                continue;
            }

            payloads.Add(payload);
        }

        if (payloads.Count == 0)
        {
            return;
        }

        var pending = new Pending(payloads, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await _writes.Writer.WriteAsync(pending, cancellationToken);
        await pending.Done.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Waits until something was appended since the last call (or <paramref name="timeout"/> passed).</summary>
    public Task<bool> WaitForAppendAsync(TimeSpan timeout, CancellationToken cancellationToken) => _appended.WaitAsync(timeout, cancellationToken);

    /// <summary>Appends what is still handed over, then stops (the queue stays open: its owner closes it).</summary>
    /// <remarks>
    /// <see cref="_appended"/> isn't disposed: disposing a <see cref="SemaphoreSlim"/> drops its pending waits without ending
    /// them, so a <see cref="WaitForAppendAsync"/> still waiting would never return, not even at its timeout or when cancelled.
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        _writes.Writer.TryComplete();
        await _writer;
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<Pending>();
        while (await _writes.Reader.WaitToReadAsync())
        {
            long bytes = 0;
            while (bytes < MaxAppendBytes && _writes.Reader.TryRead(out var pending))
            {
                batch.Add(pending);
                bytes += pending.Payloads.Sum(p => (long)p.Length);
            }

            try
            {
                var dropped = Queue.Append(batch.SelectMany(p => p.Payloads).ToList(), _time.GetUtcNow().ToUnixTimeMilliseconds());
                if (dropped > 0)
                {
                    Interlocked.Add(ref _dropped, dropped);
                    LogBufferFull(_logger, dropped);
                }

                batch.ForEach(p => p.Done.TrySetResult());
                if (_appended.CurrentCount == 0)
                {
                    try
                    {
                        _appended.Release();
                    }
                    catch (SemaphoreFullException)
                    {
                    }
                }
            }
            catch (Exception ex)
            {
                // Nothing of the batch is buffered: each input retries its own events.
                var error = ex is IOException ? ex : new IOException(ex.Message, ex);
                batch.ForEach(p => p.Done.TrySetException(error));
            }

            batch.Clear();
        }
    }

    [LoggerMessage(LogLevel.Warning, "The buffer is full: dropped its {Events} oldest events (Agent:MaxBufferBytes)")]
    private static partial void LogBufferFull(ILogger logger, long events);
}
