namespace TellTail.Server;

/// <summary>Ingest settings, bound from the <c>Ingest</c> configuration section.</summary>
public sealed class IngestOptions
{
    public const string SectionName = "Ingest";

    /// <summary>
    /// When false, ingest without a key is accepted (local dev). A key that is sent is always checked.
    /// </summary>
    public bool RequireApiKey { get; set; } = true;

    /// <summary>
    /// Most events waiting to be stored; a request that would exceed it gets 429 + <c>Retry-After</c>,
    /// and one with more events than this gets 413.
    /// </summary>
    public int QueueCapacity { get; set; } = 50_000;

    /// <summary>The batch writer commits once it holds this many events (requests are never split).</summary>
    public int BatchSize { get; set; } = 5_000;

    /// <summary>Longest the batch writer waits for more events before committing a smaller batch (at most 1 minute).</summary>
    public TimeSpan BatchDelay { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Sent as <c>Retry-After</c> (whole seconds, at least 1) when the queue is full.</summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(1);
}
