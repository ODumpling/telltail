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

    /// <summary>Runs checks on their schedule (on the cluster leader). Off: checks are kept and can be run by hand.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Most checks running at once; a check that is due while all slots are busy waits for one.</summary>
    public int MaxConcurrency { get; set; } = 16;

    /// <summary>How often the scheduler reads the checks again (changes on other nodes; this node's apply at once).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(10);
}
