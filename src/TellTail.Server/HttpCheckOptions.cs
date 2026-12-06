using TellTail.Core.Net;

namespace TellTail.Server;

/// <summary>
/// HTTP check settings (<c>HttpChecks:*</c>), and which addresses checks may reach (<see cref="OutboundAddressPolicy"/>).
/// Checking services on the server's own network is what checks are for, so private networks are allowed by default, as
/// for alert webhooks; loopback needs <see cref="OutboundNetworkOptions.AllowLoopback"/>, and link-local addresses (cloud
/// metadata services) and other reserved ranges are always blocked unless listed in
/// <see cref="OutboundNetworkOptions.AllowedNetworks"/>.
/// </summary>
public sealed class HttpCheckOptions : OutboundNetworkOptions
{
    public const string SectionName = "HttpChecks";

    /// <summary>Longest <see cref="RefreshInterval"/>.</summary>
    public static readonly TimeSpan MaxRefreshInterval = TimeSpan.FromDays(1);

    /// <summary>Methods checks can use (any of them may be allowed by <see cref="AllowedMethods"/>).</summary>
    public static readonly IReadOnlyList<string> SupportedMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "OPTIONS"];

    /// <summary>Runs checks on their schedule (on the cluster leader). Off: checks are kept and can be run by hand.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Most checks running at once; a check that is due while all slots are busy waits for one.</summary>
    public int MaxConcurrency { get; set; } = 16;

    /// <summary>How often the scheduler reads the checks again (changes on other nodes; this node's apply at once); at most 1 day.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Methods Editors may save and run checks with, comma-separated (among <see cref="SupportedMethods"/>). Requests
    /// that only read by default: <c>POST</c>, <c>PUT</c> and <c>PATCH</c> send a body an Editor writes, which is more
    /// than reading a status, so an Admin allows them here.
    /// </summary>
    public string AllowedMethods { get; set; } = "GET, HEAD, OPTIONS";

    /// <summary>
    /// <paramref name="text"/> as a set of methods (upper case), or null unless it lists one or more of
    /// <see cref="SupportedMethods"/> and nothing else.
    /// </summary>
    public static IReadOnlySet<string>? ParseMethods(string? text)
    {
        var methods = (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(m => m.ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);
        return methods.Count > 0 && methods.All(SupportedMethods.Contains) ? methods : null;
    }
}
