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
    /// that entry with <paramref name="password"/>, which is never empty and never holds a NUL (either would bind
    /// anonymously: the client library ends the password at the first NUL).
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

    /// <summary>
    /// The entry exists but the directory refused the password (also for an expired, locked or disabled directory
    /// account); <see cref="LdapResult.Id"/> is the entry's.
    /// </summary>
    WrongPassword,

    /// <summary>
    /// The directory couldn't be reached in time, refused the service account or the search, or too many sign-ins are
    /// already waiting for it (logged; nothing was decided about the user).
    /// </summary>
    Unavailable,
}

/// <summary>
/// A directory account that signed in. <see cref="Id"/> is stable across renames where the directory has one
/// (<c>objectGUID:</c>, <c>entryUUID:</c>), else the normalized DN (<c>dn:</c>); it keys the user's link.
/// <see cref="Groups"/> are group DNs.
/// </summary>
public sealed record LdapEntry(string DistinguishedName, string Id, string? UserName, string? Email, IReadOnlyList<string> Groups);

/// <summary>
/// What the directory said: <see cref="Entry"/> on success, and <see cref="Id"/> (the entry's <see cref="LdapEntry.Id"/>)
/// whenever an entry was found, so a wrong password counts against its user whichever name was typed.
/// </summary>
public sealed record LdapResult(LdapOutcome Outcome, LdapEntry? Entry = null, string? Id = null)
{
    public static LdapResult Succeeded(LdapEntry entry) => new(LdapOutcome.Success, entry, entry.Id);
}

/// <summary>
/// <see cref="ILdapDirectory"/> over <c>System.DirectoryServices.Protocols</c> (Windows LDAP on Windows, OpenLDAP's
/// <c>libldap</c> elsewhere): <c>ldaps://</c> or StartTLS with the platform's certificate validation, simple binds, one
/// connection per sign-in. The client library is synchronous (and on Windows a bind isn't bounded by
/// <see cref="LdapConnection.Timeout"/>), so each sign-in runs on a thread-pool thread, the request stops waiting for it
/// after <see cref="LdapOptions.SignInTimeout"/>, and at most <see cref="LdapOptions.MaxConcurrentSignIns"/> such threads
/// wait for the directory at once: while they all do, further sign-ins are unavailable at once rather than queued.
/// </summary>
internal sealed class LdapDirectory : ILdapDirectory
{
    private const int InvalidCredentials = 49;

    /// <summary>Codes from 80 up are the client library's (server down, timeout, connect error, ...), not a server's answer.</summary>
    private const int FirstClientErrorCode = 80;

    private readonly IOptions<LdapOptions> _options;
    private readonly ILogger<LdapDirectory> _logger;
    private readonly SemaphoreSlim _signIns;

    public LdapDirectory(IOptions<LdapOptions> options, ILogger<LdapDirectory> logger)
    {
        _options = options;
        _logger = logger;
        _signIns = new SemaphoreSlim(Math.Max(1, options.Value.MaxConcurrentSignIns));
    }

    private LdapOptions Options => _options.Value;

    public async Task<LdapResult> AuthenticateAsync(string userName, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (password.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("A password holding a NUL character would bind anonymously.", nameof(password));
        }

        if (!_signIns.Wait(0, CancellationToken.None))
        {
            _logger.LogWarning(
                "LDAP sign-in refused: {Count} sign-ins are already waiting for the directory at {Server} ({Setting})",
                Options.MaxConcurrentSignIns,
                Options.Server.Authority,
                $"{LdapOptions.SectionName}:MaxConcurrentSignIns");
            return new LdapResult(LdapOutcome.Unavailable);
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(Options.SignInTimeout);
        var token = bounded.Token;
        var work = Task.Run(
            () =>
            {
                // Released when the directory call really ends, not when the request stops waiting for it.
                try
                {
                    return Authenticate(userName, password, token);
                }
                finally
                {
                    _signIns.Release();
                }
            },
            CancellationToken.None);
        try
        {
            return await work.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "LDAP sign-in gave up after {Timeout}: the directory at {Server} didn't answer in time", Options.SignInTimeout, Options.Server.Authority);
            return new LdapResult(LdapOutcome.Unavailable);
        }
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
            if (string.IsNullOrWhiteSpace(o.BindDn))
            {
                connection.AuthType = AuthType.Anonymous;
                connection.Bind();
            }
            else
            {
                // An empty password (say, an emptied password file) would be an anonymous bind instead.
                var bindPassword = o.ReadBindPassword();
                if (bindPassword.Length == 0 || bindPassword.Contains('\0', StringComparison.Ordinal))
                {
                    _logger.LogError(
                        "LDAP sign-in unavailable: the service account's password ({Source}) is empty or holds a NUL character",
                        o.BindPasswordPath ?? $"{LdapOptions.SectionName}:BindPassword");
                    return new LdapResult(LdapOutcome.Unavailable);
                }

                connection.Bind(new NetworkCredential(o.BindDn, bindPassword));
            }

            cancellationToken.ThrowIfCancellationRequested();
            step = "search for the user";
            var (found, outcome) = FindUser(connection, o, userName);
            if (found is null)
            {
                return new LdapResult(outcome);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var id = IdOf(found);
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
            catch (LdapException e) when (e.ErrorCode < FirstClientErrorCode)
            {
                // The directory answered and turned the bind down: 49 is a wrong password; others (unwilling to perform,
                // constraint violation, ...) are account policies, such as a locked or expired directory account.
                if (e.ErrorCode != InvalidCredentials)
                {
                    _logger.LogInformation(
                        "LDAP sign-in refused for {Dn}: the directory turned the bind down with {Code} {Message} {ServerMessage}",
                        found.DistinguishedName,
                        e.ErrorCode,
                        e.Message,
                        e.ServerErrorMessage);
                }

                return new LdapResult(LdapOutcome.WrongPassword, Id: id);
            }

            return LdapResult.Succeeded(new LdapEntry(found.DistinguishedName, id, name, Single(found, o.EmailAttribute), groups));
        }
        catch (OperationCanceledException)
        {
            // The request ended or gave up waiting: nobody reads this result.
            return new LdapResult(LdapOutcome.Unavailable);
        }
        catch (LdapException e)
        {
            _logger.LogWarning(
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
            _logger.LogWarning(
                "LDAP sign-in failed to {Step} at {Server}: {Result} {Message}",
                step,
                o.Server.Authority,
                (e as DirectoryOperationException)?.Response?.ResultCode,
                e.Message);
            return new LdapResult(LdapOutcome.Unavailable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The bind password file couldn't be read.
            _logger.LogError("LDAP sign-in failed to {Step}: can't read the service account's password file: {Message}", step, e.Message);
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
            TimeLimit = TimeLimitOf(o),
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
            TimeLimit = TimeLimitOf(o),
        };
        SearchResponse response;
        try
        {
            response = (SearchResponse)connection.SendRequest(request, o.Timeout);
        }
        catch (DirectoryOperationException e) when (e.Response is SearchResponse { ResultCode: ResultCode.SizeLimitExceeded } partial)
        {
            _logger.LogWarning("LDAP group search for {UserDn} hit the directory's size limit; roles are mapped from the first {Count} groups", userDn, partial.Entries.Count);
            response = partial;
        }

        return [.. response.Entries.Cast<SearchResultEntry>().Select(e => e.DistinguishedName)];
    }

    /// <summary>The server's search time limit: whole seconds, at least one (zero would be no limit).</summary>
    private static TimeSpan TimeLimitOf(LdapOptions o) => o.Timeout < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : o.Timeout;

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

/// <summary>LDAP filter escaping (RFC 4515), filter checks, and the DN comparisons group mapping uses.</summary>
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
    /// Why <paramref name="filter"/> (a filter template) isn't one LDAP filter, or null: it must be wrapped in parentheses
    /// that balance (a literal parenthesis in a value is written <c>\28</c> or <c>\29</c>).
    /// </summary>
    public static string? Problem(string filter)
    {
        filter = filter.Trim();
        if (filter.Length < 2 || filter[0] != '(' || filter[^1] != ')')
        {
            return "must be wrapped in parentheses";
        }

        var depth = 0;
        for (var i = 0; i < filter.Length; i++)
        {
            depth += filter[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth < 0 || depth == 0 && i < filter.Length - 1)
            {
                return "has a ')' without its '(' or more than one top-level filter";
            }
        }

        return depth == 0 ? null : "has a '(' without its ')'";
    }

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

    /// <summary>True when a configured group is a DN (has <c>=</c>) rather than a group name.</summary>
    public static bool IsDn(string configured) => configured.Contains('=');

    /// <summary>
    /// One spelling per DN: lower case, without spaces around the separators, and each value's escapes in one form
    /// (<c>CN=Smith\2C Ops, DC=Example</c> and <c>cn=smith\, ops,dc=example</c> → <c>cn=smith\, ops,dc=example</c>).
    /// A multi-valued RDN (<c>+</c>) is compared as written.
    /// </summary>
    public static string NormalizeDn(string dn) =>
        string.Join(',', RdnParts(dn).Select(p => $"{p.Type}={EscapeDnValue(Decode(p.Value))}")).ToLowerInvariant();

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

    /// <summary>
    /// An attribute value as written in a DN, unescaped (RFC 4514): <c>\,</c> → <c>,</c>, and hex escapes (<c>\2C</c>,
    /// <c>\C3\A9</c>) as UTF-8 bytes.
    /// </summary>
    private static string Decode(string value)
    {
        var plain = new StringBuilder(value.Length);
        var bytes = new List<byte>();
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 2 < value.Length && Uri.IsHexDigit(value[i + 1]) && Uri.IsHexDigit(value[i + 2]))
            {
                bytes.Add(Convert.ToByte(value.Substring(i + 1, 2), 16));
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
                plain.Append(Encoding.UTF8.GetString([.. bytes]));
                bytes.Clear();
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
