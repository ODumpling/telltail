using System.DirectoryServices.Protocols;
using System.Net;
using System.Text;
using Microsoft.Extensions.Options;

namespace TellTail.Server;

/// <summary>
/// The directory LDAP sign-in checks passwords against: <see cref="LdapDirectory"/>, or a fake in tests (no directory
/// server is needed to test sign-in itself).
/// </summary>
public interface ILdapDirectory
{
    /// <summary>
    /// Finds the one entry for <paramref name="userName"/> (bound as the service account), reads its groups, then binds as
    /// that entry with <paramref name="password"/>, which is never empty (an empty one would bind anonymously).
    /// </summary>
    Task<LdapResult> AuthenticateAsync(string userName, string password, CancellationToken cancellationToken);
}

public enum LdapOutcome
{
    Success,

    /// <summary>No entry matches the user filter.</summary>
    UnknownUser,

    /// <summary>More than one entry matches: refused rather than guessing.</summary>
    Ambiguous,

    /// <summary>The entry exists but the directory refused the password (also for an expired or disabled directory account).</summary>
    WrongPassword,

    /// <summary>The directory couldn't be reached, refused the service account or the search (logged; nothing was decided about the user).</summary>
    Unavailable,
}

/// <summary>
/// A directory account that signed in. <see cref="Id"/> is stable across renames where the directory has one
/// (<c>objectGUID:</c>, <c>entryUUID:</c>), else the normalized DN (<c>dn:</c>); it keys the user's link.
/// <see cref="Groups"/> are group DNs.
/// </summary>
public sealed record LdapEntry(string DistinguishedName, string Id, string? UserName, string? Email, IReadOnlyList<string> Groups);

public sealed record LdapResult(LdapOutcome Outcome, LdapEntry? Entry = null)
{
    public static LdapResult Succeeded(LdapEntry entry) => new(LdapOutcome.Success, entry);
}

/// <summary>
/// <see cref="ILdapDirectory"/> over <c>System.DirectoryServices.Protocols</c> (Windows LDAP on Windows, OpenLDAP's
/// <c>libldap</c> elsewhere): <c>ldaps://</c> or StartTLS with the platform's certificate validation, simple binds, one
/// connection per sign-in. The client library is synchronous, so each sign-in runs on the thread pool and every call is
/// bounded by <see cref="LdapOptions.Timeout"/>.
/// </summary>
internal sealed class LdapDirectory(IOptions<LdapOptions> options, ILogger<LdapDirectory> logger) : ILdapDirectory
{
    private const int InvalidCredentials = 49;

    private LdapOptions Options => options.Value;

    public Task<LdapResult> AuthenticateAsync(string userName, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);

        // A call the directory never answers ends at the timeout; the request doesn't wait for it once cancelled.
        return Task.Run(() => Authenticate(userName, password, cancellationToken), cancellationToken).WaitAsync(cancellationToken);
    }

    /// <summary>A connection configured from <paramref name="options"/>, not yet connected (connecting happens on the first bind or StartTLS).</summary>
    internal static LdapConnection Create(LdapOptions options)
    {
        var server = options.Server;
        var connection = new LdapConnection(new LdapDirectoryIdentifier(server.DnsSafeHost, LdapOptions.PortOf(server), fullyQualifiedDnsHostName: true, connectionless: false))
        {
            AuthType = AuthType.Basic,
            Timeout = options.Timeout,
        };
        connection.SessionOptions.ProtocolVersion = 3;
        connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
        if (LdapOptions.IsLdaps(server))
        {
            connection.SessionOptions.SecureSocketLayer = true;
        }

        return connection;
    }

    private LdapResult Authenticate(string userName, string password, CancellationToken cancellationToken)
    {
        var o = Options;
        var step = "connect";
        try
        {
            using var connection = Create(o);
            if (o.StartTls)
            {
                step = "start TLS";
                connection.SessionOptions.StartTransportLayerSecurity(null);
            }

            step = "bind as the service account";
            if (string.IsNullOrEmpty(o.BindDn))
            {
                connection.AuthType = AuthType.Anonymous;
                connection.Bind();
            }
            else
            {
                connection.Bind(new NetworkCredential(o.BindDn, o.ReadBindPassword()));
            }

            cancellationToken.ThrowIfCancellationRequested();
            step = "search for the user";
            var (found, outcome) = FindUser(connection, o, userName);
            if (found is null)
            {
                return new LdapResult(outcome);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var name = Single(found, o.UserNameAttribute);
            IReadOnlyList<string> groups;
            if (string.IsNullOrEmpty(o.GroupSearchBase))
            {
                groups = Strings(found, o.MemberOfAttribute);
            }
            else
            {
                step = "search for the user's groups";
                groups = FindGroups(connection, o, found.DistinguishedName, name ?? userName);
            }

            cancellationToken.ThrowIfCancellationRequested();
            step = "bind as the user";
            connection.AuthType = AuthType.Basic;
            try
            {
                connection.Bind(new NetworkCredential(found.DistinguishedName, password));
            }
            catch (LdapException e) when (e.ErrorCode == InvalidCredentials)
            {
                return new LdapResult(LdapOutcome.WrongPassword);
            }

            return LdapResult.Succeeded(new LdapEntry(found.DistinguishedName, IdOf(found), name, Single(found, o.EmailAttribute), groups));
        }
        catch (LdapException e)
        {
            logger.LogWarning(
                "LDAP sign-in failed to {Step} at {Server}: {Code} {Message} {ServerMessage}",
                step,
                o.Server.Authority,
                e.ErrorCode,
                e.Message,
                e.ServerErrorMessage);
            return new LdapResult(LdapOutcome.Unavailable);
        }
        catch (DirectoryException e)
        {
            logger.LogWarning(
                "LDAP sign-in failed to {Step} at {Server}: {Result} {Message}",
                step,
                o.Server.Authority,
                (e as DirectoryOperationException)?.Response?.ResultCode,
                e.Message);
            return new LdapResult(LdapOutcome.Unavailable);
        }
        catch (IOException e)
        {
            // The bind password file couldn't be read.
            logger.LogWarning("LDAP sign-in failed to {Step}: {Message}", step, e.Message);
            return new LdapResult(LdapOutcome.Unavailable);
        }
    }

    private static (SearchResultEntry? Entry, LdapOutcome Outcome) FindUser(LdapConnection connection, LdapOptions o, string userName)
    {
        List<string> attributes = ["objectGUID", "entryUUID", o.UserNameAttribute, o.EmailAttribute];
        if (string.IsNullOrEmpty(o.GroupSearchBase))
        {
            attributes.Add(o.MemberOfAttribute);
        }

        var request = new SearchRequest(o.SearchBase, LdapFilter.Format(o.UserFilter, userName), SearchScope.Subtree, [.. attributes])
        {
            SizeLimit = 2,
            TimeLimit = o.Timeout,
        };
        SearchResponse response;
        try
        {
            response = (SearchResponse)connection.SendRequest(request, o.Timeout);
        }
        catch (DirectoryOperationException e) when (e.Response?.ResultCode == ResultCode.SizeLimitExceeded)
        {
            return (null, LdapOutcome.Ambiguous);
        }

        return response.Entries.Count switch
        {
            0 => (null, LdapOutcome.UnknownUser),
            1 when response.ResultCode != ResultCode.SizeLimitExceeded => (response.Entries[0], LdapOutcome.Success),
            _ => (null, LdapOutcome.Ambiguous),
        };
    }

    private List<string> FindGroups(LdapConnection connection, LdapOptions o, string userDn, string userName)
    {
        // "1.1": no attributes, only the groups' DNs.
        var request = new SearchRequest(o.GroupSearchBase, LdapFilter.Format(o.GroupFilter, userDn, userName), SearchScope.Subtree, "1.1")
        {
            TimeLimit = o.Timeout,
        };
        SearchResponse response;
        try
        {
            response = (SearchResponse)connection.SendRequest(request, o.Timeout);
        }
        catch (DirectoryOperationException e) when (e.Response is SearchResponse { ResultCode: ResultCode.SizeLimitExceeded } partial)
        {
            logger.LogWarning("LDAP group search for {UserDn} hit the directory's size limit; roles are mapped from the first {Count} groups", userDn, partial.Entries.Count);
            response = partial;
        }

        return [.. response.Entries.Cast<SearchResultEntry>().Select(e => e.DistinguishedName)];
    }

    /// <summary>The directory's stable id for the entry, else its normalized DN (a rename then looks like a new account).</summary>
    private static string IdOf(SearchResultEntry entry)
    {
        if (entry.Attributes["objectGUID"]?.GetValues(typeof(byte[])) is [byte[] { Length: 16 } guid, ..])
        {
            return $"objectGUID:{new Guid(guid)}";
        }

        return Single(entry, "entryUUID") is { Length: > 0 } uuid
            ? $"entryUUID:{uuid.ToLowerInvariant()}"
            : $"dn:{LdapFilter.NormalizeDn(entry.DistinguishedName)}";
    }

    private static string? Single(SearchResultEntry entry, string attribute) =>
        Strings(entry, attribute) is [var value, ..] && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string[] Strings(SearchResultEntry entry, string attribute) =>
        entry.Attributes[attribute]?.GetValues(typeof(string)).Cast<string>().ToArray() ?? [];
}

/// <summary>LDAP filter escaping (RFC 4515) and the DN comparisons group mapping uses.</summary>
public static class LdapFilter
{
    /// <summary>
    /// Fills <c>{0}</c>, <c>{1}</c>, ... in <paramref name="template"/> with <paramref name="values"/>, each escaped, in one
    /// pass (a value containing <c>{1}</c> is never filled in again). Other braces are kept as written.
    /// </summary>
    public static string Format(string template, params string[] values)
    {
        var filter = new StringBuilder(template.Length + 32);
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] == '{' && i + 2 < template.Length && char.IsAsciiDigit(template[i + 1]) && template[i + 2] == '}'
                && template[i + 1] - '0' is var index && index < values.Length)
            {
                filter.Append(Escape(values[index]));
                i += 2;
            }
            else
            {
                filter.Append(template[i]);
            }
        }

        return filter.ToString();
    }

    /// <summary>
    /// Escapes an assertion value: <c>\ * ( )</c> and NUL as <c>\XX</c> (RFC 4515), and other control characters too,
    /// so user input never changes the filter's structure or adds wildcards.
    /// </summary>
    public static string Escape(string value)
    {
        var escaped = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '\\' or '*' or '(' or ')' or '\0' || char.IsControl(c) && c < 0x80)
            {
                escaped.Append('\\').Append(((int)c).ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                escaped.Append(c);
            }
        }

        return escaped.ToString();
    }

    /// <summary>
    /// True when a configured group (<c>Auth:Ldap:Roles</c> value) names <paramref name="groupDn"/>: its whole DN
    /// (case and spaces around <c>,</c> and <c>=</c> ignored), or, for a value without <c>=</c>, the group's own name
    /// (the value of its first RDN, such as its <c>cn</c>).
    /// </summary>
    public static bool GroupMatches(string configured, string groupDn)
    {
        configured = configured.Trim();
        if (configured.Length == 0)
        {
            return false;
        }

        return configured.Contains('=')
            ? NormalizeDn(configured) == NormalizeDn(groupDn)
            : RdnParts(groupDn) is [var first, ..] && string.Equals(Unescape(first.Value), configured, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Lower case, without spaces around the separators: <c>CN=Ops, DC=Example</c> → <c>cn=ops,dc=example</c>.</summary>
    public static string NormalizeDn(string dn) =>
        string.Join(',', RdnParts(dn).Select(p => $"{p.Type}={p.Value}")).ToLowerInvariant();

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

    /// <summary>Trims spaces, keeping an escaped trailing space (<c>\ </c>).</summary>
    private static string TrimValue(string value)
    {
        var trimmed = value.TrimStart();
        var end = trimmed.Length;
        while (end > 0 && trimmed[end - 1] == ' ' && !(end > 1 && trimmed[end - 2] == '\\'))
        {
            end--;
        }

        return trimmed[..end];
    }

    /// <summary>Drops the backslash of single-character escapes (<c>\,</c> → <c>,</c>); hex escapes are kept as written.</summary>
    private static string Unescape(string value)
    {
        var plain = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length && !Uri.IsHexDigit(value[i + 1]))
            {
                i++;
            }

            plain.Append(value[i]);
        }

        return plain.ToString();
    }
}
