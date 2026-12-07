using TellTail.Core.Net;

namespace TellTail.Server;

/// <summary>
/// Limits for the natural-language assistant (<c>Assistant:*</c>, read at startup); the endpoint itself is set by Admins
/// in Settings › Assistant. The server calls the endpoint, so it is guarded like alert webhooks
/// (<see cref="OutboundAddressPolicy"/>): private networks are allowed, loopback needs
/// <see cref="OutboundNetworkOptions.AllowLoopback"/> (a model server on the same host), and link-local and reserved
/// addresses (cloud metadata services) are always blocked unless listed in <see cref="OutboundNetworkOptions.AllowedNetworks"/>.
/// </summary>
public sealed class AssistantOptions : OutboundNetworkOptions
{
    public const string SectionName = "Assistant";

    /// <summary>Most <see cref="MaxOutputTokens"/>.</summary>
    public const int MaxOutputTokensLimit = 64_000;

    /// <summary>
    /// How long a user's request to the assistant may take: one deadline (<see cref="AssistantDeadline"/>) for every call it
    /// makes to the endpoint, retries and asking again included.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The most tokens the model may write per answer (its reasoning included, where the model reasons first).</summary>
    public int MaxOutputTokens { get; set; } = 8192;

    /// <summary>How many requests each user may make to the assistant per hour (asking, explaining); 0 turns the limit off.</summary>
    public int RequestsPerHour { get; set; } = 60;

    /// <summary>
    /// The most characters of an event or trace sent to be explained (after redaction): longer values are shortened and
    /// a large trace sends its first spans, errors first.
    /// </summary>
    public int MaxExplainCharacters { get; set; } = 30_000;

    /// <summary>The most property names sent with a question (the most common first).</summary>
    public int MaxPropertyNames { get; set; } = 200;
}
