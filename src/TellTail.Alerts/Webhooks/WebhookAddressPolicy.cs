using System.Net;
using System.Net.Sockets;

namespace TellTail.Alerts.Webhooks;

/// <summary>
/// Which IP addresses webhooks may connect to (see <see cref="WebhookOptions"/>). Checked on the addresses a host
/// actually resolves to, at connect time, so a name can't be pointed somewhere else after the URL was saved.
/// Order: <see cref="WebhookOptions.AllowedNetworks"/> allow; <see cref="WebhookOptions.DeniedNetworks"/> deny;
/// always-blocked ranges (unspecified, link-local incl. cloud metadata, multicast, reserved, broadcast) deny;
/// loopback and private ranges follow their switches; everything else is allowed.
/// IPv6 addresses that embed an IPv4 address (mapped, NAT64, 6to4) are judged by that IPv4 address (the network
/// lists match either form).
/// </summary>
public sealed class WebhookAddressPolicy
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

    private readonly WebhookOptions _options;
    private readonly IPNetwork[] _allowed;
    private readonly IPNetwork[] _denied;

    public WebhookAddressPolicy(WebhookOptions options)
    {
        _options = options;
        _allowed = ParseAll(options.AllowedNetworks, "Alerts:Webhook:AllowedNetworks");
        _denied = ParseAll(options.DeniedNetworks, "Alerts:Webhook:DeniedNetworks");
    }

    /// <summary>Null if webhooks may connect to <paramref name="address"/>, else why not.</summary>
    public string? Check(IPAddress address)
    {
        var ip = Normalize(address);
        if (_allowed.Any(n => n.Contains(ip) || n.Contains(address)))
        {
            return null;
        }

        if (_denied.Any(n => n.Contains(ip) || n.Contains(address)))
        {
            return $"{ip} is in a blocked network (Alerts:Webhook:DeniedNetworks).";
        }

        if (Blocked.Any(n => n.Contains(ip)) || IPAddress.Broadcast.Equals(ip))
        {
            return $"{ip} is a link-local, metadata or reserved address, which webhooks can't reach.";
        }

        if (Loopback.Any(n => n.Contains(ip)))
        {
            return _options.AllowLoopback ? null : $"{ip} is a loopback address; set Alerts:Webhook:AllowLoopback to allow it.";
        }

        if (Private.Any(n => n.Contains(ip)))
        {
            return _options.AllowPrivateNetworks ? null : $"{ip} is a private address; set Alerts:Webhook:AllowPrivateNetworks to allow it.";
        }

        return null;
    }

    /// <summary>The IPv4 address an IPv6 address stands for, if any; else the address itself.</summary>
    internal static IPAddress Normalize(IPAddress address)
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
