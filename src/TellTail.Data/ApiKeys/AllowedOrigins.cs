using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TellTail.Data.ApiKeys;

/// <summary>
/// The browser origins a public API key may be used from: <c>scheme://host[:port]</c> (http or https), the host exact or
/// <c>*.</c> and a domain of two or more labels for any subdomain of it (at any depth, not the domain itself; not a
/// domain shared by different owners, such as <c>github.io</c> or <c>co.uk</c>). Stored
/// normalized: lower case, the host in its ASCII (punycode) form, no default port, no trailing slash. Never a bare
/// <c>*</c>, a path, a query or <c>null</c>.
/// </summary>
public static class AllowedOrigins
{
    /// <summary>Most origins one key allows.</summary>
    public const int MaxCount = 50;

    /// <summary>Longest origin (normalized).</summary>
    public const int MaxLength = 300;

    private const string WildcardPrefix = "*.";

    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true };

    /// <summary>
    /// Domains whose subdomains belong to different owners: well-known shared hosting, and common two-label public
    /// suffixes. A wildcard directly on one is refused (an exact origin on it is fine). Not exhaustive.
    /// </summary>
    private static readonly FrozenSet<string> SharedSuffixes = FrozenSet.Create(
        StringComparer.Ordinal,
        "github.io", "gitlab.io", "vercel.app", "netlify.app", "pages.dev", "workers.dev", "web.app", "firebaseapp.com",
        "appspot.com", "herokuapp.com", "azurewebsites.net", "azurestaticapps.net", "cloudfront.net", "onrender.com",
        "fly.dev", "amplifyapp.com", "glitch.me", "ngrok.io", "ngrok-free.app", "s3.amazonaws.com", "blogspot.com",
        "app.github.dev", "r2.dev", "trycloudflare.com", "azureedge.net", "web.core.windows.net", "surge.sh", "myshopify.com",
        "wixsite.com", "webflow.io", "replit.app",
        "co.uk", "org.uk", "ac.uk", "gov.uk", "com.au", "net.au", "org.au", "co.nz", "co.jp", "com.br", "com.cn", "co.in",
        "co.za", "com.mx", "com.sg", "com.hk", "com.tw", "com.tr", "co.kr", "co.il");

    /// <summary>
    /// <paramref name="pattern"/> normalized, or why it isn't an allowed origin. A single trailing slash is dropped (a
    /// copied page URL's root); any other path isn't.
    /// </summary>
    public static bool TryNormalize(string? pattern, [NotNullWhen(true)] out string? normalized, [NotNullWhen(false)] out string? error)
    {
        normalized = null;
        var text = pattern?.Trim() ?? "";
        if (text.EndsWith('/') && !text.EndsWith("//", StringComparison.Ordinal))
        {
            text = text[..^1];
        }

        if (text.Length == 0)
        {
            error = "An origin can't be empty.";
            return false;
        }

        if (text is "*" or "null" || (text.EndsWith("://*", StringComparison.Ordinal) || text.Contains("://*:", StringComparison.Ordinal)))
        {
            error = $"'{text}': name the origins; a bare * (any origin) isn't allowed.";
            return false;
        }

        if (!TryParse(text, allowWildcard: true, out var origin))
        {
            error = $"'{text}' isn't an origin: expected scheme://host[:port] (http or https, no path), such as https://app.example.com or https://*.example.com.";
            return false;
        }

        if (origin.Wildcard && (origin.Host.StartsWith('[') || IPAddress.TryParse(origin.Host, out _) || !origin.Host.Contains('.')))
        {
            error = $"'{text}': a wildcard needs a domain of at least two labels after *. (such as *.example.com), not an address or a top-level domain.";
            return false;
        }

        if (origin.Wildcard && SharedSuffixes.Contains(origin.Host))
        {
            error = $"'{text}': {origin.Host} is shared by sites of different owners, so a wildcard on it would let any of them use the key. Name the page's exact origin, such as {origin.Scheme}://yours.{origin.Host}.";
            return false;
        }

        normalized = origin.ToString();
        if (normalized.Length > MaxLength)
        {
            error = $"'{text}' is longer than {MaxLength} characters.";
            normalized = null;
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Whether the request origin <paramref name="origin"/> (an <c>Origin</c> header, as a browser sends it) is one of
    /// <paramref name="allowed"/> (normalized patterns). An opaque origin (<c>null</c>) or anything else that isn't
    /// <c>scheme://host[:port]</c> never is.
    /// </summary>
    public static bool Allows(IEnumerable<string> allowed, string? origin) => Matcher.Create(allowed).Allows(origin);

    // A wildcard matches a subdomain: a host ending with ".<domain>" (so evil-example.com never matches *.example.com, nor
    // does example.com itself).
    private static bool Matches(Origin pattern, Origin request) =>
        pattern.Scheme == request.Scheme
        && pattern.Port == request.Port
        && (pattern.Wildcard
            ? request.Host.Length > pattern.Host.Length + 1
                && request.Host.EndsWith(pattern.Host, StringComparison.Ordinal)
                && request.Host[request.Host.Length - pattern.Host.Length - 1] == '.'
            : request.Host == pattern.Host);

    private static bool TryParse(string text, bool allowWildcard, out Origin origin)
    {
        origin = default;
        var separator = text.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0)
        {
            return false;
        }

        var scheme = text[..separator].ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            return false;
        }

        var authority = text[(separator + 3)..];
        if (authority.Length == 0 || authority.IndexOfAny(['/', '?', '#', '@', '\\', ' ', '\t', '%']) >= 0)
        {
            return false;
        }

        var wildcard = false;
        if (authority.StartsWith(WildcardPrefix, StringComparison.Ordinal))
        {
            if (!allowWildcard)
            {
                return false;
            }

            wildcard = true;
            authority = authority[WildcardPrefix.Length..];
        }

        // Host and port: [v6]:port, or name:port.
        string host;
        string? portText = null;
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                return false;
            }

            host = authority[..(close + 1)];
            var rest = authority[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                {
                    return false;
                }

                portText = rest[1..];
            }

            if (!IPAddress.TryParse(host[1..^1], out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }

            host = $"[{v6}]";
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            host = colon < 0 ? authority : authority[..colon];
            portText = colon < 0 ? null : authority[(colon + 1)..];
            if (!TryHost(host, out host))
            {
                return false;
            }
        }

        var defaultPort = scheme == "https" ? 443 : 80;
        var port = defaultPort;
        if (portText is not null
            && (portText.Length is 0 or > 5
                || !portText.All(char.IsAsciiDigit)
                || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535))
        {
            return false;
        }

        origin = new Origin(scheme, wildcard, host, port, port == defaultPort);
        return true;
    }

    /// <summary>A DNS name (to ASCII, lower case) or an IPv4 address.</summary>
    private static bool TryHost(string host, out string normalized)
    {
        normalized = host;
        if (host.Length == 0 || host.EndsWith('.'))
        {
            return false;
        }

        if (!Ascii.IsValid(host))
        {
            try
            {
                host = Idn.GetAscii(host);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        host = host.ToLowerInvariant();
        var labels = host.Split('.');
        if (host.Length > 253 || labels.Any(l => l.Length is 0 or > 63 || l[0] == '-' || l[^1] == '-' || !l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            return false;
        }

        // All-numeric labels are only an IPv4 address (a browser serializes 0x7f.1 as 127.0.0.1).
        if (labels.All(l => l.All(char.IsAsciiDigit)))
        {
            if (labels.Length != 4 || !IPAddress.TryParse(host, out var v4) || v4.ToString() != host)
            {
                return false;
            }
        }

        normalized = host;
        return true;
    }

    /// <summary>Normalized patterns parsed once, to check many request origins against (<see cref="AllowedOrigins.Allows"/>).</summary>
    public sealed class Matcher
    {
        private readonly Origin[] _patterns;

        private Matcher(Origin[] patterns) => _patterns = patterns;

        /// <summary>A matcher for <paramref name="allowed"/> (normalized patterns; any that don't parse match nothing).</summary>
        public static Matcher Create(IEnumerable<string> allowed) =>
            new([.. allowed.Select(p => TryParse(p, allowWildcard: true, out var o) ? (Origin?)o : null).OfType<Origin>()]);

        /// <summary>Whether the request origin <paramref name="origin"/> matches one of the patterns.</summary>
        public bool Allows(string? origin)
        {
            if (string.IsNullOrEmpty(origin) || !TryParse(origin.Trim(), allowWildcard: false, out var request))
            {
                return false;
            }

            foreach (var pattern in _patterns)
            {
                if (Matches(pattern, request))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private readonly record struct Origin(string Scheme, bool Wildcard, string Host, int Port, bool DefaultPort)
    {
        public override string ToString() =>
            $"{Scheme}://{(Wildcard ? WildcardPrefix : "")}{Host}{(DefaultPort ? "" : $":{Port.ToString(CultureInfo.InvariantCulture)}")}";
    }
}
