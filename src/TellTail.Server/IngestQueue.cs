using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;

namespace TellTail.Server;

/// <summary>Outcome of <see cref="IngestQueue.TryEnqueue"/>.</summary>
public enum EnqueueResult
{
    Accepted,

    /// <summary>The queue holds <see cref="IngestOptions.QueueCapacity"/> events; retry later.</summary>
    Full,

    /// <summary>Shutting down: no more events are accepted.</summary>
    Closed,

    /// <summary>The request alone has more events than <see cref="IngestOptions.QueueCapacity"/>; it can never fit.</summary>
    TooLarge,
}

/// <summary>
/// Bounded hand-off from ingest requests to the <see cref="BatchWriter"/>. The bound is in events (not requests)
/// and covers events until their batch is committed, so memory stays bounded however clients behave.
/// </summary>
public sealed class IngestQueue
{
    private readonly Channel<PendingIngest> _channel =
        Channel.CreateUnbounded<PendingIngest>(new UnboundedChannelOptions { SingleReader = true });

    private readonly int _capacity;
    private long _depth;

    public IngestQueue(IOptions<IngestOptions> options, IngestMetrics metrics)
    {
        _capacity = options.Value.QueueCapacity;
        metrics.ObserveQueueDepth(() => Depth);
    }

    /// <summary>Events queued or being committed.</summary>
    public long Depth => Interlocked.Read(ref _depth);

    internal ChannelReader<PendingIngest> Reader => _channel.Reader;

    /// <summary>Most events the queue holds (<see cref="IngestOptions.QueueCapacity"/>).</summary>
    public int Capacity => _capacity;

    /// <summary>
    /// Queues <paramref name="events"/> (stored together, all or none) unless the queue is full or closed.
    /// <paramref name="committed"/> completes once they are durably stored, or faults if storing failed.
    /// </summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<LogEvent> events, out Task committed)
    {
        ArgumentOutOfRangeException.ThrowIfZero(events.Count);
        committed = Task.CompletedTask;
        if (events.Count > _capacity)
        {
            return EnqueueResult.TooLarge;
        }

        if (Interlocked.Add(ref _depth, events.Count) > _capacity)
        {
            Interlocked.Add(ref _depth, -events.Count);
            return EnqueueResult.Full;
        }

        var pending = new PendingIngest(events);
        if (!_channel.Writer.TryWrite(pending))
        {
            Interlocked.Add(ref _depth, -events.Count);
            return EnqueueResult.Closed;
        }

        committed = pending.Committed;
        return EnqueueResult.Accepted;
    }

    /// <summary>Stops accepting events; the writer drains what is queued, then stops.</summary>
    internal void Complete() => _channel.Writer.TryComplete();

    /// <summary>Called by the writer once a batch's events are done with (stored or failed).</summary>
    internal void Release(int events) => Interlocked.Add(ref _depth, -events);
}

/// <summary>One request's events and the completion its HTTP response awaits.</summary>
internal sealed class PendingIngest(IReadOnlyList<LogEvent> events)
{
    private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<LogEvent> Events { get; } = events;

    public Task Committed => _committed.Task;

    public void Succeed() => _committed.TrySetResult();

    public void Fail(Exception exception) => _committed.TrySetException(exception);
}
