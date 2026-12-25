using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Ingest.Errors;
using TellTail.Ingest.Text;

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

    /// <summary>The store holds <c>Storage:MaxBytes</c> already (<see cref="StorageQuota"/>); nothing is accepted until there is room.</summary>
    OverLimit,

    /// <summary>
    /// <see cref="IngestOptions.MaxRecordsPerSecond"/> is used up (<see cref="IngestQueue.Records"/>); retry after its
    /// <see cref="IngestRateLimit.RetryAfter"/>. Handled like <see cref="Full"/>.
    /// </summary>
    Throttled,
}

/// <summary>
/// Bounded hand-off from ingest requests to the <see cref="BatchWriter"/>, shared by every signal. The bound is in
/// records (events, spans, metric data points and profile samples; not requests) and covers them until their batch is committed, so memory stays bounded
/// however clients behave.
/// </summary>
public sealed partial class IngestQueue
{
    // A fingerprint or pattern failure is logged at most this often (each one is counted).
    private static readonly TimeSpan FailureLogInterval = TimeSpan.FromMinutes(1);

    private readonly Channel<PendingIngest> _channel =
        Channel.CreateUnbounded<PendingIngest>(new UnboundedChannelOptions { SingleReader = true });

    private readonly int _capacity;
    private readonly IngestMetrics _metrics;
    private readonly ILogger<IngestQueue> _logger;
    private readonly TimeProvider _time;
    private readonly StorageQuota? _quota;
    private readonly Action<Exception> _eventFingerprintFailed;
    private readonly Action<Exception> _spanFingerprintFailed;
    private readonly Action<Exception> _patternFailed;
    private long _depth;
    private long _nextFingerprintLog = long.MinValue;
    private long _nextPatternLog = long.MinValue;

    public IngestQueue(IOptions<IngestOptions> options, IngestMetrics metrics, ILogger<IngestQueue> logger, TimeProvider time, StorageQuota? quota = null)
    {
        _quota = quota;
        _capacity = options.Value.QueueCapacity;
        _metrics = metrics;
        _logger = logger;
        _time = time;
        Records = options.Value.MaxRecordsPerSecond > 0 ? new IngestRateLimit(options.Value.MaxRecordsPerSecond, time) : null;
        Bytes = options.Value.MaxBytesPerSecond > 0 ? new IngestRateLimit(options.Value.MaxBytesPerSecond, time) : null;
        _eventFingerprintFailed = ex => FingerprintFailed("logs", ex);
        _spanFingerprintFailed = ex => FingerprintFailed("traces", ex);
        _patternFailed = PatternFailed;
        metrics.ObserveQueueDepth(() => Depth);
    }

    /// <summary>Events queued or being committed.</summary>
    public long Depth => Interlocked.Read(ref _depth);

    internal ChannelReader<PendingIngest> Reader => _channel.Reader;

    /// <summary>Most events the queue holds (<see cref="IngestOptions.QueueCapacity"/>).</summary>
    public int Capacity => _capacity;

    /// <summary><see cref="IngestOptions.MaxRecordsPerSecond"/>, checked and taken from by <see cref="TryEnqueue(IReadOnlyList{LogEvent}, out Task)"/>; null when off.</summary>
    public IngestRateLimit? Records { get; }

    /// <summary><see cref="IngestOptions.MaxBytesPerSecond"/>, checked and taken from on the HTTP and gRPC ingest endpoints (<see cref="IngestRateLimits"/>); null when off.</summary>
    public IngestRateLimit? Bytes { get; }

    /// <summary>
    /// <c>Retry-After</c> for a request a rate limit refused: the longer of the two limits' waits, so a client that waits
    /// as told isn't refused again by the other.
    /// </summary>
    internal string RateRetryAfterHeader() =>
        ((int)Math.Max(Records?.RetryAfter().TotalSeconds ?? 0, Bytes?.RetryAfter().TotalSeconds ?? 0)).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Queues <paramref name="events"/> (stored together, all or none) unless the queue is full or closed, the storage
    /// limit is reached or the record rate limit is used up (<see cref="Records"/>, from which accepted ones are taken).
    /// <paramref name="committed"/> completes once they are durably stored, or faults if storing failed. Every ingest path
    /// comes through here, so this is where events get their log pattern (<see cref="EventPatterns"/>) and error group
    /// (<see cref="ErrorFingerprints"/>): once they are accepted, so a request retried while the queue is full isn't worked
    /// on again each time. An event whose pattern or fingerprint can't be worked out is stored without one (counted as
    /// <c>telltail.ingest.pattern.failed</c> or <c>telltail.ingest.fingerprint.failed</c>).
    /// </summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<LogEvent> events, out Task committed) =>
        TryEnqueue(
            events.Count,
            () => new PendingEvents(ErrorFingerprints.Assign(EventPatterns.Assign(events, _patternFailed), _eventFingerprintFailed)),
            out committed);

    /// <summary>Queues <paramref name="spans"/> like <see cref="TryEnqueue(IReadOnlyList{LogEvent}, out Task)"/>.</summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<Span> spans, out Task committed) =>
        TryEnqueue(spans.Count, () => new PendingSpans(ErrorFingerprints.Assign(spans, _spanFingerprintFailed)), out committed);

    /// <summary>Queues metric data <paramref name="points"/> like <see cref="TryEnqueue(IReadOnlyList{LogEvent}, out Task)"/>.</summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<MetricPoint> points, out Task committed) =>
        TryEnqueue(points.Count, () => new PendingMetrics(points), out committed);

    /// <summary>Queues profile <paramref name="samples"/> like <see cref="TryEnqueue(IReadOnlyList{LogEvent}, out Task)"/> (they have no error group).</summary>
    public EnqueueResult TryEnqueue(IReadOnlyList<ProfileSample> samples, out Task committed) =>
        TryEnqueue(samples.Count, () => new PendingProfiles(samples), out committed);

    // The records are made (given patterns, fingerprinted) only once their room in the queue is taken.
    private EnqueueResult TryEnqueue(int count, Func<PendingIngest> records, out Task committed)
    {
        ArgumentOutOfRangeException.ThrowIfZero(count);
        committed = Task.CompletedTask;
        if (count > _capacity)
        {
            return EnqueueResult.TooLarge;
        }

        if (_quota is { Reached: true })
        {
            return EnqueueResult.OverLimit;
        }

        // Shutting down: closed, not throttled, so inputs stop rather than wait.
        if (_completed)
        {
            return EnqueueResult.Closed;
        }

        // Taken in one step with the check (TryTake), so requests arriving together can't all get in on one small
        // balance, and given back if the queue doesn't take them after all.
        if (Records is { } rate && !rate.TryTake(count))
        {
            return EnqueueResult.Throttled;
        }

        if (Interlocked.Add(ref _depth, count) > _capacity)
        {
            Interlocked.Add(ref _depth, -count);
            Records?.Refund(count);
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
            Records?.Refund(count);
            throw;
        }

        if (!_channel.Writer.TryWrite(pending))
        {
            Interlocked.Add(ref _depth, -count);
            Records?.Refund(count);
            return EnqueueResult.Closed;
        }

        committed = pending.Committed;
        return EnqueueResult.Accepted;
    }

    /// <summary>Stops accepting events; the writer drains what is queued, then stops.</summary>
    internal void Complete()
    {
        _completed = true;
        _channel.Writer.TryComplete();
    }

    private volatile bool _completed;

    /// <summary>Called by the writer once a batch's events are done with (stored or failed).</summary>
    internal void Release(int events) => Interlocked.Add(ref _depth, -events);

    // Counted every time, logged at most once per FailureLogInterval (a bad record type could fail on every one).
    private void FingerprintFailed(string signal, Exception exception)
    {
        _metrics.FingerprintFailed(signal);
        if (TimeToLog(ref _nextFingerprintLog))
        {
            LogFingerprintFailed(_logger, exception, signal);
        }
    }

    // Like FingerprintFailed: an event whose message the masker can't handle is stored without a pattern.
    private void PatternFailed(Exception exception)
    {
        _metrics.PatternFailed();
        if (TimeToLog(ref _nextPatternLog))
        {
            LogPatternFailed(_logger, exception);
        }
    }

    // Whether this caller logs now: true at most once per FailureLogInterval for each next-log slot.
    private bool TimeToLog(ref long nextLog)
    {
        var now = _time.GetTimestamp();
        var next = Interlocked.Read(ref nextLog);
        return now >= next
            && Interlocked.CompareExchange(ref nextLog, now + (long)(FailureLogInterval.TotalSeconds * _time.TimestampFrequency), next) == next;
    }

    [LoggerMessage(LogLevel.Warning, "Working out an error fingerprint failed: the {Signal} record is stored without an error group (logged at most once a minute; telltail.ingest.fingerprint.failed counts them)")]
    private static partial void LogFingerprintFailed(ILogger logger, Exception exception, string signal);

    [LoggerMessage(LogLevel.Warning, "Working out a log pattern failed: the event is stored without a pattern (logged at most once a minute; telltail.ingest.pattern.failed counts them)")]
    private static partial void LogPatternFailed(ILogger logger, Exception exception);
}

/// <summary>One request's records (events, spans, metric data points or profile samples) and the completion its response awaits.</summary>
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

internal sealed class PendingProfiles(IReadOnlyList<ProfileSample> samples) : PendingIngest
{
    public IReadOnlyList<ProfileSample> Samples { get; } = samples;

    public override int Count => Samples.Count;
}
