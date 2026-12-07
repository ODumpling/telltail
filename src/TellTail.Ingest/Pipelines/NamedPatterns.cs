using System.Text;
using System.Text.RegularExpressions;

namespace TellTail.Ingest.Pipelines;

/// <summary>
/// The built-in named patterns of extraction processors, written <c>%{name}</c> (match only), <c>%{name:field}</c>
/// (capture into a field) or <c>%{name:field:type}</c> (<c>type</c> is <c>string</c> or <c>number</c>). Names ignore case.
/// Every pattern runs on the linear-time regex engine, so none uses lookarounds or backreferences.
/// </summary>
public static partial class NamedPatterns
{
    private const string Ipv4Octet = "(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])";
    private const string Ipv4 = Ipv4Octet + @"(?:\." + Ipv4Octet + "){3}";

    // Loose: two to seven colon-separated groups (:: included), optionally ending in an IPv4 address.
    private const string Ipv6 = @"(?:[0-9A-Fa-f]{0,4}:){2,7}(?:" + Ipv4 + "|[0-9A-Fa-f]{0,4})";
    private const string HostLabel = "[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?";
    private const string Hostname = HostLabel + @"(?:\." + HostLabel + ")*";

    /// <summary>Name → (regular expression, whether a capture is a number by default, what it matches).</summary>
    public static IReadOnlyDictionary<string, NamedPattern> All { get; } = new[]
    {
        new NamedPattern("int", "[+-]?[0-9]+", true, "An integer: 42, -7"),
        new NamedPattern("number", @"[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?", true, "A decimal number: 3.14, -2, 1e6"),
        new NamedPattern("word", @"\w+", false, "Letters, digits and _"),
        new NamedPattern("notspace", @"\S+", false, "Anything up to white space"),
        new NamedPattern("space", @"\s*", false, "Optional white space"),
        new NamedPattern("data", ".*?", false, "Anything, as little as possible"),
        new NamedPattern("greedy", ".*", false, "Anything, as much as possible (the rest of the text)"),
        new NamedPattern("quoted", @"""(?:[^""\\]|\\.)*""", false, "A double-quoted string, quotes included"),
        new NamedPattern("ipv4", Ipv4, false, "An IPv4 address"),
        new NamedPattern("ipv6", Ipv6, false, "An IPv6 address (loosely)"),
        new NamedPattern("ip", $"(?:{Ipv6}|{Ipv4})", false, "An IPv4 or IPv6 address"),
        new NamedPattern("hostname", Hostname, false, "A host name: api.example.com"),
        new NamedPattern("host", $"(?:{Ipv6}|{Ipv4}|{Hostname})", false, "An IP address or host name"),
        new NamedPattern("uuid", "[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}", false, "A UUID"),
        new NamedPattern("hex", "(?:0[xX])?[0-9A-Fa-f]+", false, "Hex digits, optionally after 0x"),
        new NamedPattern("mac", "[0-9A-Fa-f]{2}(?:[:-][0-9A-Fa-f]{2}){5}", false, "A MAC address"),
        new NamedPattern("email", "[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+", false, "An email address"),
        new NamedPattern("path", @"(?:[A-Za-z]:)?[\\/][^\s]*", false, "An absolute Unix or Windows path"),
        new NamedPattern("uri", @"[A-Za-z][A-Za-z0-9+.-]*://[^\s]+", false, "A URI with a scheme: https://example.com/a?b=1"),
        new NamedPattern("uripath", @"/[^\s?#]*(?:\?[^\s#]*)?", false, "A URI path and its query: /orders?id=7"),
        new NamedPattern(
            "level",
            "(?i:information|info|inf|warning|warn|wrn|error|err|eror|critical|crit|fatal|ftl|debug|dbg|verbose|vrb|trace|trc|notice|emergency|emerg|alert)",
            false,
            "A log level word: INFO, warn, Error, ..."),
        new NamedPattern(
            "iso8601",
            "[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt ][0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:[.,][0-9]+)?)?(?:[Zz]|[+-][0-9]{2}(?::?[0-9]{2})?)?",
            false,
            "An ISO 8601 date and time: 2026-12-07T10:30:00.123Z"),
        new NamedPattern(
            "httpdate", "[0-9]{2}/[A-Za-z]{3}/[0-9]{4}:[0-9]{2}:[0-9]{2}:[0-9]{2} [+-][0-9]{4}", false, "A web access log time: 07/Dec/2026:10:30:00 +0000"),
        new NamedPattern("syslogtime", "[A-Za-z]{3} +[0-9]{1,2} [0-9]{2}:[0-9]{2}:[0-9]{2}", false, "A BSD syslog time: Dec  7 10:30:00"),
    }.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>The prefix of the group names <see cref="Expand"/> gives named patterns; user groups can't start with it.</summary>
    internal const string GroupPrefix = "_np";

    /// <summary>
    /// Replaces each <c>%{...}</c> in <paramref name="pattern"/> with its expression, a named group when it captures;
    /// <paramref name="captures"/> maps those groups to their field and whether the value is a number.
    /// </summary>
    /// <exception cref="ArgumentException">An unknown name, a malformed reference, or a reserved group name.</exception>
    public static string Expand(string pattern, out IReadOnlyDictionary<string, (string Field, bool Number)> captures)
    {
        if (ReservedGroup().IsMatch(pattern))
        {
            throw new ArgumentException($"Group names can't start with {GroupPrefix}.");
        }

        var map = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
        var output = new StringBuilder(pattern.Length * 2);
        var last = 0;
        foreach (Match m in Reference().Matches(pattern))
        {
            // %{ after an odd number of backslashes is literal text.
            var slashes = 0;
            for (var i = m.Index - 1; i >= 0 && pattern[i] == '\\'; i--)
            {
                slashes++;
            }

            if (slashes % 2 == 1)
            {
                continue;
            }

            output.Append(pattern, last, m.Index - last);
            last = m.Index + m.Length;
            var parts = m.Groups[1].Value.Split(':');
            if (parts.Length > 3 || !All.TryGetValue(parts[0].Trim(), out var named))
            {
                throw new ArgumentException($"Unknown named pattern %{{{m.Groups[1].Value}}}. Known: {string.Join(", ", All.Keys)}.");
            }

            var field = parts.Length > 1 ? parts[1].Trim() : "";
            var number = named.Number;
            if (parts.Length == 3)
            {
                number = parts[2].Trim().ToLowerInvariant() switch
                {
                    "number" => true,
                    "string" => false,
                    _ => throw new ArgumentException($"%{{{m.Groups[1].Value}}}: the type must be number or string."),
                };
            }

            if (field.Length == 0)
            {
                output.Append("(?:").Append(named.Expression).Append(')');
                continue;
            }

            var group = GroupPrefix + map.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            map[group] = (field, number);
            output.Append("(?<").Append(group).Append('>').Append(named.Expression).Append(')');
        }

        output.Append(pattern, last, pattern.Length - last);
        captures = map;
        return output.ToString();
    }

    [GeneratedRegex(@"%\{([^{}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    [GeneratedRegex(@"\(\?(?:<|')" + GroupPrefix, RegexOptions.CultureInvariant)]
    private static partial Regex ReservedGroup();
}

/// <param name="Name">How a pattern names it: <c>%{Name:field}</c>.</param>
/// <param name="Expression">The regular expression it stands for.</param>
/// <param name="Number">Whether a capture is stored as a number by default (when it reads as one).</param>
/// <param name="Description">What it matches.</param>
public sealed record NamedPattern(string Name, string Expression, bool Number, string Description);
