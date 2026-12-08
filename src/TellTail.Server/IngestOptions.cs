namespace TellTail.Server;

/// <summary>Ingest settings, bound from the <c>Ingest</c> configuration section.</summary>
public sealed class IngestOptions
{
    public const string SectionName = "Ingest";

    public const string DefaultOtlpGrpcUrl = "http://*:4317";

    public const int DefaultOtlpMaxExpansion = 20;

    /// <summary>
    /// Where OTLP/gRPC listens (HTTP/2 only, beside the HTTP URLs; read at startup); empty turns it off. Its port must
    /// differ from the HTTP ports.
    /// </summary>
    public string OtlpGrpcUrl { get; set; } = DefaultOtlpGrpcUrl;

    /// <summary>
    /// When false, ingest without a key is accepted (local dev). A key that is sent is always checked.
    /// </summary>
    public bool RequireApiKey { get; set; } = true;

    /// <summary>
    /// Most records (events, spans, metric data points, profile samples) waiting to be stored; a request that would exceed
    /// it gets 429 + <c>Retry-After</c>, and one with more records than this gets 413, refused at the first record past it
    /// as it is built (<see cref="IngestPipeline.MaxIngestRows"/>).
    /// </summary>
    public int QueueCapacity { get; set; } = 50_000;

    /// <summary>
    /// Most an OTLP request may take in memory once parsed, as a multiple of its (decompressed) body, and at least
    /// <see cref="Ingest.Otlp.OtlpParseCost.MinBudget"/> (64 MiB); worked out on its bytes before it is parsed
    /// (<see cref="Ingest.Otlp.OtlpParseCost"/>), a request whose estimate is past it gets 413 (gRPC <c>RESOURCE_EXHAUSTED</c>), counted
    /// in <c>telltail.ingest.requests.too_large_to_parse</c>. SDK telemetry takes 4 to 17 times its size; some shapes with
    /// tiny keys and large profiles, 20 to 30; many tiny nested values, 25 to 80. 0 turns the check off.
    /// </summary>
    public int OtlpMaxExpansion { get; set; } = DefaultOtlpMaxExpansion;

    /// <summary>The batch writer commits once it holds this many events (requests are never split).</summary>
    public int BatchSize { get; set; } = 5_000;

    /// <summary>Longest the batch writer waits for more events before committing a smaller batch (at most 1 minute).</summary>
    public TimeSpan BatchDelay { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Sent as <c>Retry-After</c> (whole seconds, at least 1) when the queue is full.</summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(1);
}
