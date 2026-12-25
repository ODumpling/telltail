using System.Text;

namespace TellTail.Core.Access;

/// <summary>
/// Distinguished names (RFC 4514) as group mapping and access policies compare them: a whole DN ignoring case, escaping
/// and spaces around the separators, or a bare group name against a DN's first RDN value.
/// </summary>
public static class DistinguishedNames
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// True when a configured group (<c>Auth:Ldap:Roles</c> value) names <paramref name="groupDn"/>: its whole DN
    /// (case, escaping and spaces around <c>,</c> and <c>=</c> ignored), or, for a value without <c>=</c>, the group's
    /// own name (the value of its first RDN, such as its <c>cn</c>).
    /// </summary>
    public static bool GroupMatches(string configured, string groupDn)
    {
        configured = configured.Trim();
        if (configured.Length == 0)
        {
            return false;
        }

        return IsDn(configured)
            ? NormalizeDn(configured) == NormalizeDn(groupDn)
            : RdnParts(groupDn) is [var first, ..] && string.Equals(Decode(first.Value), configured, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The value of <paramref name="dn"/>'s first RDN, unescaped (a group's own name, such as its <c>cn</c>); null when it has none.</summary>
    public static string? FirstRdnValue(string dn) => RdnParts(dn) is [var first, ..] ? Decode(first.Value) : null;

    /// <summary>True when a configured group is a DN (has <c>=</c>) rather than a group name.</summary>
    public static bool IsDn(string configured) => configured.Contains('=');

    /// <summary>
    /// One spelling per DN: lower case, without spaces around the separators, and each value's escapes in one form
    /// (<c>CN=Smith\2C Ops, DC=Example</c> and <c>cn=smith\, ops,dc=example</c> → <c>cn=smith\, ops,dc=example</c>).
    /// A multi-valued RDN (<c>+</c>) is compared as written.
    /// </summary>
    public static string NormalizeDn(string dn) =>
        string.Join(',', RdnParts(dn).Select(p => $"{p.Type}={EscapeDnValue(Decode(p.Value))}")).ToLowerInvariant();

    /// <summary>
    /// The DNS domain a DN's <c>DC=</c> parts spell (<c>CN=alice,OU=Staff,DC=corp,DC=example,DC=com</c> →
    /// <c>corp.example.com</c>, as written), or null when it has none.
    /// </summary>
    public static string? DnsDomainOf(string dn)
    {
        var labels = RdnParts(dn).Where(p => p.Type.Equals("dc", StringComparison.OrdinalIgnoreCase)).Select(p => Decode(p.Value)).ToList();
        // A label holding a dot once unescaped (DC=corp\2Eexample) would spell a domain its parts don't: none, failing closed.
        return labels.Count == 0 || labels.Any(l => l.Length == 0 || l.Contains('.', StringComparison.Ordinal)) ? null : string.Join('.', labels);
    }

    /// <summary>The RDNs of <paramref name="dn"/> as (type, value), split on unescaped <c>,</c> and the first unescaped <c>=</c>.</summary>
    private static List<(string Type, string Value)> RdnParts(string dn)
    {
        var parts = new List<(string, string)>();
        var current = new StringBuilder();
        var escaped = false;
        foreach (var c in dn)
        {
            if (!escaped && c is ',' or ';')
            {
                Add();
                continue;
            }

            escaped = !escaped && c == '\\';
            current.Append(c);
        }

        Add();
        return parts;

        void Add()
        {
            var rdn = current.ToString();
            current.Clear();
            var equals = FirstUnescaped(rdn, '=');
            if (rdn.Trim().Length > 0)
            {
                parts.Add(equals < 0 ? ("", rdn.Trim()) : (rdn[..equals].Trim(), TrimValue(rdn[(equals + 1)..])));
            }
        }
    }

    private static int FirstUnescaped(string value, char target)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\')
            {
                i++;
            }
            else if (value[i] == target)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Trims spaces, keeping an escaped trailing space: one after an odd number of backslashes (<c>\ </c>), not after an
    /// escaped backslash (<c>\\ </c>).
    /// </summary>
    public static string TrimValue(string value)
    {
        var trimmed = value.TrimStart();
        var end = trimmed.Length;
        while (end > 0 && trimmed[end - 1] == ' ')
        {
            var backslashes = 0;
            while (end - 2 - backslashes >= 0 && trimmed[end - 2 - backslashes] == '\\')
            {
                backslashes++;
            }

            if (backslashes % 2 == 1)
            {
                break;
            }

            end--;
        }

        return trimmed[..end];
    }

    /// <summary>
    /// An attribute value as written in a DN, unescaped (RFC 4514): <c>\,</c> → <c>,</c>, and hex escapes (<c>\2C</c>,
    /// <c>\C3\A9</c>) as UTF-8 bytes. A run of hex escapes that isn't valid UTF-8 is kept as written rather than decoded
    /// to U+FFFD, which would make different invalid values compare equal.
    /// </summary>
    public static string Decode(string value)
    {
        var plain = new StringBuilder(value.Length);
        var bytes = new List<byte>();
        var escapes = new StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 2 < value.Length && Uri.IsHexDigit(value[i + 1]) && Uri.IsHexDigit(value[i + 2]))
            {
                bytes.Add(Convert.ToByte(value.Substring(i + 1, 2), 16));
                escapes.Append(value, i, 3);
                i += 2;
                continue;
            }

            Flush();
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
            }

            plain.Append(value[i]);
        }

        Flush();
        return plain.ToString();

        void Flush()
        {
            if (bytes.Count > 0)
            {
                try
                {
                    plain.Append(StrictUtf8.GetString([.. bytes]));
                }
                catch (DecoderFallbackException)
                {
                    plain.Append(escapes);
                }

                bytes.Clear();
                escapes.Clear();
            }
        }
    }

    /// <summary>A decoded value escaped one way: the RFC 4514 specials with a backslash, a leading <c>#</c> or space and a trailing space too.</summary>
    private static string EscapeDnValue(string value)
    {
        var escaped = new StringBuilder(value.Length + 4);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=' || (i == 0 && c is '#' or ' ') || (i == value.Length - 1 && c == ' '))
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
        }

        return escaped.ToString();
    }
}
