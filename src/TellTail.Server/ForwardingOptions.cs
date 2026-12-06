namespace TellTail.Server;

/// <summary>Event forwarding settings (<see cref="EventForwarder"/>), bound from the <c>Forwarding</c> configuration section.</summary>
public sealed class ForwardingOptions
{
    public const string SectionName = "Forwarding";

    /// <summary>Whether this node forwards events to the outputs set up in Settings; off, outputs are kept but nothing is sent.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Smallest <see cref="MaxQueueBytes"/>: from it up, a segment is an eighth of the limit (at least 64 KiB).</summary>
    public const long MinQueueBytes = 1024 * 1024;

    /// <summary>
    /// Most disk space each output's queue on this node takes (bytes, at least <see cref="MinQueueBytes"/>); beyond it the
    /// oldest queued events are dropped and counted, never ingest slowed. Whole segment files are dropped after each write, so
    /// the queue can exceed it by about one segment (an eighth of it, at most 16 MiB) plus one write.
    /// </summary>
    public long MaxQueueBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>Most events in one request to an output.</summary>
    public int MaxBatchEvents { get; set; } = 1_000;

    /// <summary>Most event bytes (as queued) in one request to an output; a single larger event is still sent alone.</summary>
    public long MaxBatchBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>How long one request may take before it is abandoned and retried.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Wait (positive) before the first retry of a failed request; it doubles per failure (with jitter) up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest wait between retries, also for a longer <c>Retry-After</c>.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);
}
