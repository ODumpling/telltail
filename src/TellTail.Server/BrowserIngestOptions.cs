namespace TellTail.Server;

/// <summary>
/// Browser ingest with public API keys (<see cref="BrowserIngest"/>), bound from <c>Ingest:Browser</c>. The rate limits
/// are defaults a key can override, counted per server node.
/// </summary>
public sealed class BrowserIngestOptions
{
    public const string SectionName = "Ingest:Browser";

    /// <summary>Highest rate limit a key or a setting may set.</summary>
    public const int MaxRequestsPerMinute = 1_000_000;

    /// <summary>Requests a minute one public key takes from all clients together.</summary>
    public int RequestsPerMinute { get; set; } = 6000;

    /// <summary>Requests a minute one public key takes from one client address (an IPv6 client's whole /64).</summary>
    public int ClientRequestsPerMinute { get; set; } = 120;

    /// <summary>Largest request body (bytes, before decompression) a public key may send; larger gets 413.</summary>
    public long MaxBodyBytes { get; set; } = 1_048_576;

    /// <summary>How long browsers may cache a preflight answer (<c>Access-Control-Max-Age</c>, whole seconds).</summary>
    public TimeSpan PreflightMaxAge { get; set; } = TimeSpan.FromMinutes(10);
}
