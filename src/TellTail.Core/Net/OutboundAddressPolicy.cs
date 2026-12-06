using System.Net;
using System.Net.Sockets;

namespace TellTail.Core.Net;

/// <summary>
/// Which addresses a request the server makes on a user's behalf may reach (alert webhooks, HTTP checks). The server
/// is inside the network, so these settings keep a saved URL from reaching what only the server should: cloud metadata
/// services, link-local and reserved ranges, and by choice loopback and private networks.
/// </summary>
public class OutboundNetworkOptions
{
    /// <summary>Allow 127.0.0.0/8 and ::1 (e.g. a service on the same host).</summary>
    public bool AllowLoopback { get; set; }

    /// <summary>Allow private ranges: 10/8, 172.16/12, 192.168/16, 100.64/10 (CGNAT), fc00::/7.</summary>
    public bool AllowPrivateNetworks { get; set; } = true;

    /// <summary>CIDRs always allowed, even in otherwise blocked ranges (e.g. <c>169.254.10.0/24</c>).</summary>
    public string[]? AllowedNetworks { get; set; }

    /// <summary>CIDRs always blocked, unless also in <see cref="AllowedNetworks"/>.</summary>
    public string[]? DeniedNetworks { get; set; }
}

/// <summary>
/// Which IP addresses outgoing requests may connect to (see <see cref="OutboundNetworkOptions"/>). Checked on the
/// addresses a host actually resolves to, at connect time (<see cref="OutboundConnection"/>), so a name can't be pointed
/// somewhere else after the URL was saved.
/// Order: <see cref="OutboundNetworkOptions.AllowedNetworks"/> allow; <see cref="OutboundNetworkOptions.DeniedNetworks"/>
/// deny; always-blocked ranges (unspecified, link-local incl. cloud metadata, multicast, reserved, broadcast) deny;
/// loopback and private ranges follow their switches; everything else is allowed.
/// IPv6 addresses that embed an IPv4 address (mapped, NAT64, 6to4) are judged by that IPv4 address (the network
/// lists match either form).
/// </summary>
public sealed class OutboundAddressPolicy
{
    private static readonly IPNetwork[] Blocked =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("100.100.100.200/32"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("fec0::/10"),
        IPNetwork.Parse("ff00::/8"),
        IPNetwork.Parse("fd00:ec2::254/128"),
        IPNetwork.Parse("fd20:ce::254/128"),
    ];

    private static readonly IPNetwork[] LocalNetworks =
    [
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("fc00::/7"),
    ];

    private static readonly IPNetwork[] Loopback = [IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("::1/128")];

    private static readonly IPNetwork[] Private =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("fc00::/7"),
    ];

    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork Ipv4Compatible = IPNetwork.Parse("::/96");

    private readonly OutboundNetworkOptions _options;
    private readonly string _section;
    private readonly string _what;
    private readonly IPNetwork[] _allowed;
    private readonly IPNetwork[] _denied;

    /// <param name="section">The settings' section, named in messages (e.g. <c>Alerts:Webhook</c>).</param>
    /// <param name="what">What makes the requests, plural, for messages (e.g. <c>webhooks</c>).</param>
    public OutboundAddressPolicy(OutboundNetworkOptions options, string section, string what)
    {
        _options = options;
        _section = section;
        _what = what;
        _allowed = ParseAll(options.AllowedNetworks, $"{section}:AllowedNetworks");
        _denied = ParseAll(options.DeniedNetworks, $"{section}:DeniedNetworks");
    }

    /// <summary>Null if requests may connect to <paramref name="address"/>, else why not.</summary>
    public string? Check(IPAddress address)
    {
        var ip = Normalize(address);
        if (_allowed.Any(n => n.Contains(ip) || n.Contains(address)))
        {
            return null;
        }

        if (_denied.Any(n => n.Contains(ip) || n.Contains(address)))
        {
            return $"{ip} is in a blocked network ({_section}:DeniedNetworks).";
        }

        if (Blocked.Any(n => n.Contains(ip)) || IPAddress.Broadcast.Equals(ip))
        {
            return $"{ip} is a link-local, metadata or reserved address, which {_what} can't reach.";
        }

        if (Loopback.Any(n => n.Contains(ip)))
        {
            return _options.AllowLoopback ? null : $"{ip} is a loopback address; set {_section}:AllowLoopback to allow it.";
        }

        if (Private.Any(n => n.Contains(ip)))
        {
            return _options.AllowPrivateNetworks ? null : $"{ip} is a private address; set {_section}:AllowPrivateNetworks to allow it.";
        }

        return null;
    }

    /// <summary>
    /// Null if <paramref name="uri"/>'s host is a name (checked when connecting) or an IP address the policy allows,
    /// else why not.
    /// </summary>
    public string? CheckHost(Uri uri) => IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) ? Check(ip) : null;

    /// <summary>
    /// Whether <paramref name="address"/> is on the server's own network, for sending to over plain http: loopback
    /// (127.0.0.0/8, ::1), RFC 1918 (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16) or unique local (fc00::/7), as written
    /// (an IPv4 address in its IPv4-mapped IPv6 form too). Stricter than the policy's private ranges: no shared address
    /// space (100.64.0.0/10) and no IPv4 address embedded in 6to4, NAT64 or IPv4-compatible IPv6 addresses, which route
    /// elsewhere.
    /// </summary>
    public static bool IsLocalNetwork(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return LocalNetworks.Any(n => n.Contains(ip));
    }

    /// <summary>The IPv4 address an IPv6 address stands for, if any; else the address itself.</summary>
    public static IPAddress Normalize(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (Nat64.Contains(address) || (Ipv4Compatible.Contains(address) && !IPAddress.IPv6Loopback.Equals(address) && !IPAddress.IPv6Any.Equals(address)))
        {
            return new IPAddress(bytes.AsSpan(12, 4));
        }

        if (SixToFour.Contains(address))
        {
            return new IPAddress(bytes.AsSpan(2, 4));
        }

        // Scope ids (fe80::1%2) don't matter for range checks.
        return address.ScopeId == 0 ? address : new IPAddress(bytes);
    }

    private static IPNetwork[] ParseAll(string[]? networks, string setting) =>
        [.. (networks ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => IPNetwork.TryParse(n.Trim(), out var network)
            ? network
            : throw new InvalidOperationException($"{setting}: '{n}' is not a CIDR such as 10.1.0.0/16."))];
}
