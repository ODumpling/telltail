using System.Diagnostics;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Runtime.InteropServices;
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
    /// Finds the one entry for <paramref name="userName"/> (bound as the service account), reads its groups, asks
    /// <paramref name="mayBind"/> whether the entry (by its <see cref="LdapEntry.Id"/>) may sign in at all, then binds as
    /// that entry with <paramref name="password"/>, which is never empty and never holds a NUL (either would bind
    /// anonymously: the client library ends the password at the first NUL). When <paramref name="mayBind"/> says no, the
    /// password is never sent: the outcome is <see cref="LdapOutcome.NotAllowed"/>, with the entry's id. When it throws
    /// (other than cancellation), the password isn't sent either: the outcome is <see cref="LdapOutcome.Unavailable"/>
    /// (<see cref="LdapDirectory.CheckMayBindAsync"/>).
    /// </summary>
    Task<LdapResult> AuthenticateAsync(
        string userName, string password, Func<string, CancellationToken, Task<bool>> mayBind, CancellationToken cancellationToken);

    /// <summary>
    /// Finds the one entry <paramref name="filter"/> matches under <see cref="LdapOptions.SearchBase"/> (bound as the
    /// service account; <c>{0}</c>, <c>{1}</c>, ... are <paramref name="values"/>, escaped) and reads its groups, without
    /// binding as it: for a user another sign-in (Windows) already authenticated. The outcome is
    /// <see cref="LdapOutcome.Success"/> with the entry, <see cref="LdapOutcome.UnknownUser"/>,
    /// <see cref="LdapOutcome.Ambiguous"/> or <see cref="LdapOutcome.Unavailable"/>.
    /// </summary>
    Task<LdapResult> FindAsync(string filter, string[] values, CancellationToken cancellationToken);
}

public enum LdapOutcome
{
    Success,

    /// <summary>No entry matches the user filter.</summary>
    UnknownUser,

    /// <summary>More than one entry matches: refused rather than guessing.</summary>
    Ambiguous,

    /// <summary>
    /// The entry exists and the directory answered invalid credentials (result code 49: a wrong password, and for some
    /// directories an expired, locked or disabled directory account); <see cref="LdapResult.Id"/> is the entry's. Counts
    /// toward the lockout.
    /// </summary>
    WrongPassword,

    /// <summary>
    /// The entry exists but its password wasn't judged: the directory turned the bind down with another result (busy,
    /// unavailable, unwilling to perform, strong authentication required, ...: logged). <see cref="LdapResult.Id"/> is
    /// the entry's. Doesn't count toward the lockout.
    /// </summary>
    Refused,

    /// <summary>
    /// The entry exists but its TellTail user may not sign in (disabled or locked out: <c>mayBind</c> said no), so no
    /// bind was sent. <see cref="LdapResult.Id"/> is the entry's. Doesn't count toward the lockout.
    /// </summary>
    NotAllowed,

    /// <summary>
    /// The directory couldn't be reached in time, refused the service account or the search, or too many sign-ins are
    /// already waiting for it (logged; nothing was decided about the user).
    /// </summary>
    Unavailable,
}

/// <summary>
/// A directory account that signed in. <see cref="Id"/> is stable across renames where the directory has one
/// (<c>objectGUID:</c>, <c>entryUUID:</c>), else the normalized DN (<c>dn:</c>); it keys the user's link.
/// <see cref="UserName"/> is the first value of <see cref="LdapOptions.UserNameAttribute"/>, trimmed (a new user's name);
/// <see cref="UserNameValues"/> are all its values as the directory holds them (linking needs exactly one).
/// <see cref="Groups"/> are group DNs. <see cref="Sid"/> is Active Directory's <c>objectSid</c> (<c>S-1-5-21-...</c>),
/// when the entry has one: Windows sign-in binds a Windows account to its entry by it.
/// </summary>
public sealed record LdapEntry(string DistinguishedName, string Id, string? UserName, string? Email, IReadOnlyList<string> Groups)
{
    public IReadOnlyList<string> UserNameValues { get; init; } = UserName is null ? [] : [UserName];

    public string? Sid { get; init; }
}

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
/// connection per sign-in. The client library is synchronous, and <see cref="LdapConnection.Timeout"/> doesn't bound
/// every step (on Windows not a bind; on Linux only searches, so <see cref="LdapClientTimeouts"/> sets libldap's own), so
/// each sign-in runs on a thread-pool thread, the request stops waiting for it after
/// <see cref="LdapOptions.SignInTimeout"/>, and at most <see cref="LdapOptions.MaxConcurrentSignIns"/> such threads wait
/// for the directory at once: while they all do, further sign-ins are unavailable at once rather than queued.
/// </summary>
internal sealed class LdapDirectory : ILdapDirectory
{
    private const int InvalidCredentials = 49;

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

    public async Task<LdapResult> AuthenticateAsync(
        string userName, string password, Func<string, CancellationToken, Task<bool>> mayBind, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (password.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("A password holding a NUL character would bind anonymously.", nameof(password));
        }

        return await RunAsync(token => CallAsync(Options.UserFilter, [userName], password, mayBind, token), cancellationToken);
    }

    public Task<LdapResult> FindAsync(string filter, string[] values, CancellationToken cancellationToken) =>
        RunAsync(token => CallAsync(filter, values, password: null, mayBind: null, token), cancellationToken);

    /// <summary>
    /// Runs one directory call on a thread-pool thread, within <see cref="LdapOptions.MaxConcurrentSignIns"/> and
    /// <see cref="LdapOptions.SignInTimeout"/> (else <see cref="LdapOutcome.Unavailable"/>).
    /// </summary>
    private async Task<LdapResult> RunAsync(Func<CancellationToken, Task<LdapResult>> call, CancellationToken cancellationToken)
    {
        if (!_signIns.Wait(0, CancellationToken.None))
        {
            _logger.LogWarning(
                "LDAP sign-in refused: {Count} sign-ins are already waiting for the directory at {Server} ({Setting})",
                Options.MaxConcurrentSignIns,
                Options.Server.Authority,
                $"{LdapOptions.SectionName}:MaxConcurrentSignIns");
            return new LdapResult(LdapOutcome.Unavailable);
        }

        var started = Stopwatch.GetTimestamp();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(Options.SignInTimeout);
        var token = bounded.Token;
        var work = Task.Run(
            async () =>
            {
                // Released when the directory call really ends, not when the request stops waiting for it.
                try
                {
                    return await call(token);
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
            _ = WatchOverrunAsync(work, started);
            return new LdapResult(LdapOutcome.Unavailable);
        }
        catch (OperationCanceledException)
        {
            _ = WatchOverrunAsync(work, started);
            throw;
        }
    }

    /// <summary>
    /// Asks <paramref name="mayBind"/> whether entry <paramref name="id"/> may sign in: null when it may (bind), else
    /// <see cref="LdapOutcome.NotAllowed"/>, or <see cref="LdapOutcome.Unavailable"/> (logged) when the check itself
    /// failed (the metadata store is down, ...), so a failed check is a <c>503</c>, audited, and never sends the password.
    /// Cancellation is thrown.
    /// </summary>
    internal static async Task<LdapOutcome?> CheckMayBindAsync(
        Func<string, CancellationToken, Task<bool>> mayBind, string id, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return await mayBind(id, cancellationToken) ? null : LdapOutcome.NotAllowed;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "LDAP sign-in unavailable: couldn't check whether the TellTail user of directory entry {Id} may sign in", id);
            return LdapOutcome.Unavailable;
        }
    }

    /// <summary>
    /// What a failed bind as the user means. Only the directory's invalid credentials answer, an
    /// <see cref="LdapException"/> with code 49, is a wrong password. The directory's other result codes come as a
    /// <see cref="DirectoryOperationException"/> (busy, unavailable, other, unwilling to perform, strong authentication
    /// required, constraint violation, ...): refused without saying the password is wrong, so they don't count toward the
    /// lockout (or a directory incident would lock every user out). Every other <see cref="LdapException"/> is the client
    /// library's (server down, timeout, connect error, ...: 81 and up on Windows, libldap's negative codes on Linux).
    /// </summary>
    internal static LdapOutcome UserBindFailure(DirectoryException e) => e switch
    {
        LdapException { ErrorCode: InvalidCredentials } => LdapOutcome.WrongPassword,
        DirectoryOperationException => LdapOutcome.Refused,
        _ => LdapOutcome.Unavailable,
    };

    /// <summary>
    /// Logs an error when a directory call the request stopped waiting for is still running after twice
    /// <see cref="LdapOptions.SignInTimeout"/>: it holds one of the <see cref="LdapOptions.MaxConcurrentSignIns"/> slots,
    /// and once they are all held every sign-in is a 503.
    /// </summary>
    private async Task WatchOverrunAsync(Task<LdapResult> work, long started)
    {
        var limit = Options.SignInTimeout * 2;
        try
        {
            var remaining = limit - Stopwatch.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                await work.WaitAsync(remaining);
            }

            if (work.IsCompleted)
            {
                return;
            }
        }
        catch (TimeoutException)
        {
        }
        catch (Exception e)
        {
            _logger.LogError(e, "LDAP sign-in failed after the request stopped waiting for it");
            return;
        }

        _logger.LogError(
            "An LDAP directory call to {Server} is still running after {Elapsed} (twice the sign-in timeout); {Held} of {Max} sign-in slots ({Setting}) are held",
            Options.Server.Authority,
            limit,
            Options.MaxConcurrentSignIns - _signIns.CurrentCount,
            Options.MaxConcurrentSignIns,
            $"{LdapOptions.SectionName}:MaxConcurrentSignIns");
    }

    /// <summary>
    /// A connection configured from <paramref name="options"/>, not yet connected (connecting happens on the first bind or
    /// request, never on StartTLS: see <see cref="Connect"/>). It never binds by itself: every bind is explicit.
    /// </summary>
    internal static LdapConnection Create(LdapOptions options)
    {
        var server = options.Server;
        var connection = new LdapConnection(new LdapDirectoryIdentifier(server.DnsSafeHost, LdapOptions.PortOf(server), fullyQualifiedDnsHostName: true, connectionless: false))
        {
            AuthType = AuthType.Basic,
            AutoBind = false,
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

    /// <summary>
    /// Finds the one entry <paramref name="filter"/> (filled with <paramref name="values"/>; the first also stands in for
    /// the user name in the group filter) matches and reads its groups; then, given a <paramref name="password"/>, asks
    /// <paramref name="mayBind"/> and binds as the entry with it. Without one (a lookup), it never binds as the entry.
    /// </summary>
    private async Task<LdapResult> CallAsync(
        string filter, string[] values, string? password, Func<string, CancellationToken, Task<bool>>? mayBind, CancellationToken cancellationToken)
    {
        var o = Options;
        var userName = values is [var typed, ..] ? typed : "";
        var step = "connect";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = Create(o);
            if (o.StartTls)
            {
                Connect(connection, o);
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
            var (found, outcome) = FindUser(connection, o, LdapFilter.Format(filter, values));
            if (found is null)
            {
                return new LdapResult(outcome);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var id = IdOf(found);
            var names = Strings(found, o.UserNameAttribute);
            var name = names is [var first, ..] && !string.IsNullOrWhiteSpace(first) ? first.Trim() : null;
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

            var entry = new LdapEntry(found.DistinguishedName, id, name, Single(found, o.EmailAttribute), groups) { UserNameValues = names, Sid = SidOf(found) };
            if (password is null || mayBind is null)
            {
                return LdapResult.Succeeded(entry);
            }

            // Whichever of the entry's names was typed, a disabled or locked-out user's password is never sent to the
            // directory (and the answer's timing doesn't depend on whether it is right).
            cancellationToken.ThrowIfCancellationRequested();
            step = "check the user may sign in";
            if (await CheckMayBindAsync(mayBind, id, _logger, cancellationToken) is { } notBound)
            {
                return notBound == LdapOutcome.Unavailable ? new LdapResult(notBound) : new LdapResult(notBound, Id: id);
            }

            cancellationToken.ThrowIfCancellationRequested();
            step = "bind as the user";
            connection.AuthType = AuthType.Basic;
            try
            {
                connection.Bind(new NetworkCredential(found.DistinguishedName, password));
            }
            catch (DirectoryException e) when (UserBindFailure(e) is var failure and not LdapOutcome.Unavailable)
            {
                // The client library's failures fall through to unavailable, below.
                if (failure == LdapOutcome.Refused)
                {
                    // A Warning per refusal: the login rate limit (Auth:LoginAttemptsPerMinute) bounds how many.
                    _logger.LogWarning("LDAP sign-in refused for {Dn}: the directory turned the bind down: {Message}", found.DistinguishedName, e.Message);
                }

                return new LdapResult(failure, Id: id);
            }

            return LdapResult.Succeeded(entry);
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

    /// <summary>
    /// Connects to the configured server, without credentials, by reading its root DSE. StartTLS needs this first: on
    /// Linux the client creates its handle without a server (<c>ldap_initialize(&amp;ld, NULL)</c>) and sets the URL only
    /// when a bind or request connects, which StartTLS doesn't, so <c>ldap_start_tls_s</c> would go to libldap's default
    /// server (<c>ldap.conf</c> <c>URI</c>, <c>LDAPURI</c> or <c>ldap://localhost</c>) and later binds would reuse that
    /// connection. Whatever the directory answers (some refuse anonymous reads), the connection is then open.
    /// </summary>
    private static void Connect(LdapConnection connection, LdapOptions o)
    {
        try
        {
            connection.SendRequest(new SearchRequest("", "(objectClass=*)", SearchScope.Base, "1.1") { SizeLimit = 1, TimeLimit = TimeLimitOf(o) }, o.Timeout);
        }
        catch (DirectoryOperationException)
        {
            // The directory answered: connected.
        }
    }

    private static (SearchResultEntry? Entry, LdapOutcome Outcome) FindUser(LdapConnection connection, LdapOptions o, string filter)
    {
        List<string> attributes = ["objectGUID", "entryUUID", "objectSid", o.UserNameAttribute, o.EmailAttribute];
        if (string.IsNullOrEmpty(o.GroupSearchBase))
        {
            attributes.Add(o.MemberOfAttribute);
        }

        var request = new SearchRequest(o.SearchBase, filter, SearchScope.Subtree, [.. attributes])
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

    /// <summary>The entry's <c>objectSid</c> (Active Directory), as text; null when it has none, or several, or a malformed one.</summary>
    private static string? SidOf(SearchResultEntry entry) =>
        entry.Attributes["objectSid"]?.GetValues(typeof(byte[])) is [byte[] sid] ? SecurityIdentifiers.FromBinary(sid) : null;

    private static string? Single(SearchResultEntry entry, string attribute) =>
        Strings(entry, attribute) is [var value, ..] && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string[] Strings(SearchResultEntry entry, string attribute) =>
        entry.Attributes[attribute]?.GetValues(typeof(string)).Cast<string>().ToArray() ?? [];
}

/// <summary>LDAP filter escaping (RFC 4515), filter checks, and the DN comparisons group mapping uses.</summary>
public static class LdapFilter
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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
    internal static string TrimValue(string value)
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
    internal static string Decode(string value)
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

/// <summary>
/// libldap's process-wide timeouts, on Linux. There the client applies <see cref="LdapConnection.Timeout"/> to searches
/// only: connecting, StartTLS and binds wait as long as libldap does, by default forever, each holding a sign-in slot.
/// Setting <c>LDAP_OPT_NETWORK_TIMEOUT</c> (connecting, the TLS handshake) and <c>LDAP_OPT_TIMEOUT</c> (each synchronous
/// operation: binds, StartTLS) on libldap's global options, which every new handle copies, bounds them. Without it (it
/// failed: logged), <c>LDAPNETWORK_TIMEOUT</c> and <c>LDAPTIMEOUT</c> in the environment, or <c>ldap.conf</c>, do the same.
/// </summary>
internal static class LdapClientTimeouts
{
    private const int NetworkTimeoutOption = 0x5005;
    private const int TimeoutOption = 0x5002;

    private static readonly Lock Gate = new();
    private static TimeSpan? applied;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetTimeValOption(nint ld, int option, ref TimeVal value);

    /// <summary>
    /// Sets both timeouts to <paramref name="timeout"/> (or keeps a shorter one already set: several servers in one
    /// process, as in tests, share libldap). They are process-wide: the shortest one set applies to every LDAP connection
    /// in the process, including those of other test classes running in parallel. Null when done or not needed (Windows,
    /// whose client doesn't use libldap); else why not (also on macOS, whose client uses libldap but isn't handled here).
    /// </summary>
    public static string? Apply(TimeSpan timeout)
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        if (!OperatingSystem.IsLinux())
        {
            return "only set on Linux";
        }

        lock (Gate)
        {
            if (applied <= timeout)
            {
                return null;
            }

            // struct timeval is two longs on the 64-bit platforms TellTail ships for.
            if (!Environment.Is64BitProcess)
            {
                return "not a 64-bit process";
            }

            // The library the client loads: the name its DllImport uses (libldap.so.2), searched for as that DllImport
            // searches (from the client's assembly), then the names its fallback resolver tries.
            nint library = 0;
            var client = typeof(LdapConnection).Assembly;
            if (!new[] { "libldap.so.2", "libldap-2.6.so.0", "libldap-2.5.so.0", "libldap-2.4.so.2" }
                .Any(name => NativeLibrary.TryLoad(name, client, null, out library)))
            {
                return "libldap not found";
            }

            if (!NativeLibrary.TryGetExport(library, "ldap_set_option", out var export))
            {
                return "libldap has no ldap_set_option";
            }

            var set = Marshal.GetDelegateForFunctionPointer<SetTimeValOption>(export);

            // Never all zero, which libldap doesn't take as the timeout meant: startup requires a Timeout of at least 1 ms.
            var value = new TimeVal
            {
                Seconds = timeout.Ticks / TimeSpan.TicksPerSecond,
                Microseconds = timeout.Ticks % TimeSpan.TicksPerSecond / TimeSpan.TicksPerMicrosecond,
            };
            foreach (var option in (int[])[NetworkTimeoutOption, TimeoutOption])
            {
                if (set(0, option, ref value) is var code and not 0)
                {
                    return $"ldap_set_option(0x{option:x}) returned {code}";
                }
            }

            applied = timeout;
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeVal
    {
        public long Seconds;
        public long Microseconds;
    }
}
