using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Traces;
using TellTail.Ingest.Errors;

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
/// Bounded hand-off from ingest requests to the <see cref="BatchWriter"/>, shared by every signal. The bound is in
/// records (events, spans and metric data points; not requests) and covers them until their batch is committed, so memory stays bounded
/// however clients behave.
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
    /// <paramref name="committed"/> completes once they are durably stored, or faults if storing failed. Every ingest path
    /// comes through here, so this is where events get their error group (<see cref="ErrorFingerprints"/>): once they are
    /// accepted, so a request retried while the queue is full isn't fingerprinted again each time.
    /// </summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<LogEvent> events, out Task committed) =>
        TryEnqueue(events.Count, () => new PendingEvents(ErrorFingerprints.Assign(events)), out committed);

    /// <summary>Queues <paramref name="spans"/> like <see cref="TryEnqueue(IReadOnlyList{LogEvent}, out Task)"/>.</summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<Span> spans, out Task committed) =>
        TryEnqueue(spans.Count, () => new PendingSpans(ErrorFingerprints.Assign(spans)), out committed);

    /// <summary>Queues metric data <paramref name="points"/> like <see cref="TryEnqueue(IReadOnlyList{LogEvent}, out Task)"/>.</summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<MetricPoint> points, out Task committed) =>
        TryEnqueue(points.Count, () => new PendingMetrics(points), out committed);

    // The records are made (fingerprinted) only once their room in the queue is taken.
    private EnqueueResult TryEnqueue(int count, Func<PendingIngest> records, out Task committed)
    {
        ArgumentOutOfRangeException.ThrowIfZero(count);
        committed = Task.CompletedTask;
        if (count > _capacity)
        {
            return EnqueueResult.TooLarge;
        }

        if (Interlocked.Add(ref _depth, count) > _capacity)
        {
            Interlocked.Add(ref _depth, -count);
            return EnqueueResult.Full;
        }

        PendingIngest pending;
        try
        {
            pending = records();
        }
        catch
        {
            Interlocked.Add(ref _depth, -count);
            throw;
        }

        if (!_channel.Writer.TryWrite(pending))
        {
            Interlocked.Add(ref _depth, -count);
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

/// <summary>One request's records (events, spans or metric data points) and the completion its response awaits.</summary>
internal abstract class PendingIngest
{
    private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public abstract int Count { get; }

    public Task Committed => _committed.Task;

    public void Succeed() => _committed.TrySetResult();

    public void Fail(Exception exception) => _committed.TrySetException(exception);
}

internal sealed class PendingEvents(IReadOnlyList<LogEvent> events) : PendingIngest
{
    public IReadOnlyList<LogEvent> Events { get; } = events;

    public override int Count => Events.Count;
}

internal sealed class PendingSpans(IReadOnlyList<Span> spans) : PendingIngest
{
    public IReadOnlyList<Span> Spans { get; } = spans;

    public override int Count => Spans.Count;
}

internal sealed class PendingMetrics(IReadOnlyList<MetricPoint> points) : PendingIngest
{
    public IReadOnlyList<MetricPoint> Points { get; } = points;

    public override int Count => Points.Count;
}
