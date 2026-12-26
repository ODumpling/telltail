using System.Runtime.InteropServices;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// A Windows account the Negotiate handshake authenticated: <see cref="Name"/> as the server saw it (<c>CORP\alice</c> on
/// Windows, the Kerberos principal <c>alice@CORP.EXAMPLE.COM</c> elsewhere), the <see cref="Protocol"/> that did it
/// (<c>Kerberos</c> or <c>NTLM</c>), and on Windows the account's <see cref="Sid"/> and its groups' SIDs (from the token,
/// nested groups included).
/// </summary>
internal sealed record WindowsAccount(string Name, string Protocol, string? Sid, IReadOnlyCollection<string> GroupSids)
{
    /// <summary>The well-known SID of anonymous logons (an NTLM null session).</summary>
    private const string AnonymousSid = "S-1-5-7";

    /// <summary>The well-known SID of the built-in Guests group (<c>BUILTIN\Guests</c>).</summary>
    private const string GuestsSid = "S-1-5-32-546";

    /// <summary>Whether the account is a Windows account with a SID (a server on Windows), not a bare Kerberos principal.</summary>
    public bool HasSid => Sid is { Length: > 0 };

    /// <summary>The account name: <c>alice</c>.</summary>
    public string AccountName => Split().Account;

    /// <summary>The account's domain or realm (<c>CORP</c>, <c>CORP.EXAMPLE.COM</c>), if the name has one.</summary>
    public string? Domain => Split().Domain;

    /// <summary>
    /// What links the account to its TellTail user (<see cref="UserLoginInfo.ProviderKey"/>): the SID, which Windows never
    /// reuses, else (no SID: a server off Windows) the principal name, ignoring case as Active Directory does.
    /// </summary>
    public string Key => HasSid ? $"sid:{Sid!.ToUpperInvariant()}" : $"name:{Name.ToLowerInvariant()}";

    /// <summary>
    /// Why the account may never sign in, whatever the settings: anonymous, a guest (the Guest account, or a member of
    /// <c>BUILTIN\Guests</c> or of its domain's Domain Guests), a computer or managed service account, a service principal
    /// (<c>HTTP/host@REALM</c>), or a Kerberos principal whose name holds an escaped character (<c>\</c>) or <c>@</c>
    /// (an enterprise principal, or a name built to read as another realm's: <c>CORP\\alice@EVIL</c>).
    /// </summary>
    public string? Unusable =>
        AccountName.Length == 0 ? "the account has no name"
        : !HasSid && (AccountName.IndexOfAny(['\\', '@']) >= 0 || Domain?.Contains('\\', StringComparison.Ordinal) == true)
            ? "the principal name holds an escaped character or '@'"
        : string.Equals(Sid, AnonymousSid, StringComparison.OrdinalIgnoreCase) ? "anonymous logon"
        : DomainSid is not null && Sid!.EndsWith("-501", StringComparison.Ordinal) ? "a guest account"
        : GroupSids.Contains(GuestsSid, StringComparer.OrdinalIgnoreCase) ? "a guest account"
        : DomainSid is { } own && GroupSids.Contains($"{own}-514", StringComparer.OrdinalIgnoreCase) ? "a guest account"
        : AccountName.EndsWith('$') ? "a computer or managed service account"
        : AccountName.Contains('/', StringComparison.Ordinal) ? "a service principal"
        : null;

    /// <summary>
    /// The SID of the domain (or computer) the account is in (<c>S-1-5-21-a-b-c</c>), or null when its SID isn't such an
    /// account's.
    /// </summary>
    private string? DomainSid =>
        Sid is { } sid && sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) && sid.LastIndexOf('-') is var last && last > "S-1-5-21".Length
            ? sid[..last]
            : null;

    /// <summary>The name per <paramref name="format"/>, before characters user names can't hold are dropped.</summary>
    public string UserName(WindowsUserNameFormat format) =>
        format == WindowsUserNameFormat.Qualified && Domain is { } domain ? $"{AccountName}@{domain}" : AccountName;

    /// <summary>
    /// The account behind a principal the Negotiate handler (or a test's) produced: on Windows a
    /// <see cref="WindowsIdentity"/>, whose claims carry the SIDs; elsewhere a Kerberos principal name. The identity's
    /// authentication type is the protocol (<c>NegotiateAuthentication.Package</c>).
    /// </summary>
    public static WindowsAccount From(ClaimsPrincipal principal)
    {
        var identity = principal.Identity!;
        var groups = principal.FindAll(ClaimTypes.GroupSid).Concat(principal.FindAll(ClaimTypes.PrimaryGroupSid))
            .Select(c => c.Value)
            .Where(v => v.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new WindowsAccount(identity.Name?.Trim() ?? "", identity.AuthenticationType ?? "", principal.FindFirst(ClaimTypes.PrimarySid)?.Value, groups);
    }

    private (string Account, string? Domain) Split()
    {
        if (HasSid)
        {
            // Windows: DOMAIN\name (the domain's NetBIOS name).
            var backslash = Name.IndexOf('\\', StringComparison.Ordinal);
            if (backslash >= 0)
            {
                return (Name[(backslash + 1)..], Name[..backslash]);
            }

            var at = Name.LastIndexOf('@');
            return at >= 0 ? (Name[..at], Name[(at + 1)..]) : (Name, null);
        }

        // A Kerberos principal as GSSAPI displays it (RFC 1964 2.1.1): the realm follows the last '@' no '\' escapes.
        var realmAt = -1;
        for (var i = 0; i < Name.Length; i++)
        {
            if (Name[i] == '\\')
            {
                i++;
            }
            else if (Name[i] == '@')
            {
                realmAt = i;
            }
        }

        return realmAt >= 0 ? (Name[..realmAt], Name[(realmAt + 1)..]) : (Name, null);
    }
}

/// <summary>How a <see cref="WindowsSignInOptions.Roles"/> value names a group.</summary>
internal enum WindowsGroupKind
{
    Invalid,

    /// <summary><c>S-1-5-21-...</c>: from the Windows token.</summary>
    Sid,

    /// <summary><c>DOMAIN\Group</c>: translated to its SID, matched against the Windows token.</summary>
    AccountName,

    /// <summary>A DN: from the directory (<see cref="WindowsSignInOptions.LdapGroups"/>).</summary>
    DirectoryDn,

    /// <summary>A bare group name: a directory group's first RDN value, in any OU.</summary>
    DirectoryName,
}

/// <summary>
/// The groups a Windows sign-in maps roles from: token SIDs (Windows), the SIDs of the <c>DOMAIN\Group</c> names that
/// <see cref="WindowsSignInOptions.Roles"/> maps (<see cref="NameSids"/>), and directory group DNs.
/// </summary>
internal sealed partial record WindowsGroups(IReadOnlyCollection<string> Sids, IReadOnlyDictionary<string, string> NameSids, IReadOnlyList<string> Dns)
{
    /// <summary>
    /// Whether <paramref name="sid"/> is one a token holds for how this logon happened rather than for who the user is:
    /// the authentication package (<c>S-1-5-64-*</c>: NTLM, SChannel, Digest), asserted identity (<c>S-1-18-*</c>), the
    /// logon session (<c>S-1-5-5-*</c>), the integrity level (<c>S-1-16-*</c>), or the logon type (<c>S-1-5-2</c> network,
    /// <c>-3</c> batch, <c>-4</c> interactive, <c>-6</c> service, <c>-14</c> remote interactive), a certificate logon
    /// (<c>S-1-5-65-1</c>), or Kerberos claims (<c>S-1-5-21-0-0-0-496</c> compounded authentication, <c>-497</c> claims valid). Not recorded as the
    /// user's groups (#363): they would change between a Kerberos and an NTLM sign-in.
    /// </summary>
    public static bool DescribesTheLogon(string sid)
    {
        var value = sid.Trim().ToUpperInvariant();
        return value.StartsWith("S-1-5-64-", StringComparison.Ordinal)
            || value.StartsWith("S-1-18-", StringComparison.Ordinal)
            || value.StartsWith("S-1-5-5-", StringComparison.Ordinal)
            || value.StartsWith("S-1-16-", StringComparison.Ordinal)
            || value is "S-1-5-2" or "S-1-5-3" or "S-1-5-4" or "S-1-5-6" or "S-1-5-14" or "S-1-5-65-1" or "S-1-5-21-0-0-0-496" or "S-1-5-21-0-0-0-497";
    }

    public static WindowsGroupKind KindOf(string configured)
    {
        var value = configured.Trim();
        if (value.Length == 0)
        {
            return WindowsGroupKind.Invalid;
        }

        if (value.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            return SidPattern().IsMatch(value) ? WindowsGroupKind.Sid : WindowsGroupKind.Invalid;
        }

        if (value.Contains('\\', StringComparison.Ordinal) && !LdapFilter.IsDn(value))
        {
            var backslash = value.IndexOf('\\', StringComparison.Ordinal);
            return backslash > 0 && backslash < value.Length - 1 && value.IndexOf('\\', backslash + 1) < 0
                ? WindowsGroupKind.AccountName
                : WindowsGroupKind.Invalid;
        }

        return LdapFilter.IsDn(value) ? WindowsGroupKind.DirectoryDn : WindowsGroupKind.DirectoryName;
    }

    /// <summary>Whether the user is in the group <paramref name="configured"/> names (SIDs and names ignoring case).</summary>
    public bool Contains(string configured)
    {
        var value = configured.Trim();
        return KindOf(value) switch
        {
            WindowsGroupKind.Sid => Sids.Contains(value, StringComparer.OrdinalIgnoreCase),
            WindowsGroupKind.AccountName => NameSids.TryGetValue(value, out var sid) && Sids.Contains(sid, StringComparer.OrdinalIgnoreCase),
            WindowsGroupKind.DirectoryDn or WindowsGroupKind.DirectoryName => Dns.Any(dn => LdapFilter.GroupMatches(value, dn)),
            _ => false,
        };
    }

    [GeneratedRegex(@"^S-1-\d+(-\d+)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SidPattern();
}

/// <summary>Looks up the SID of a <c>DOMAIN\Group</c> name (Windows; a fake in tests).</summary>
public interface IWindowsGroupLookup
{
    /// <summary>
    /// The SID of the group (or account) named <paramref name="name"/>, or null when nothing has that name; throws when
    /// the lookup itself fails (no domain controller, ...).
    /// </summary>
    string? FindSid(string name);

    /// <summary>
    /// The SID of the account named <paramref name="name"/> and whether it is a group (a domain or local group, an alias
    /// such as <c>BUILTIN\Users</c>, or a well-known group), not a user's or computer's; null when nothing has that name.
    /// Throws as <see cref="FindSid"/> does.
    /// </summary>
    WindowsAccountSid? FindAccount(string name) => FindSid(name) is { } sid ? new WindowsAccountSid(sid, IsGroup: true) : null;

    /// <summary>Whether names can be looked up here at all (the real lookup: only on Windows).</summary>
    bool Available => true;
}

/// <summary>What <see cref="IWindowsGroupLookup.FindAccount"/> found: a SID, and whether a group has it.</summary>
public sealed record WindowsAccountSid(string Sid, bool IsGroup);

/// <summary>
/// <see cref="IWindowsGroupLookup"/> through the local security authority (which may ask a domain controller). Off
/// Windows there is no token to match a SID against, and nothing is looked up.
/// </summary>
internal sealed class WindowsGroupLookup : IWindowsGroupLookup
{
    private const int NoneMapped = 1332;
    private const int InsufficientBuffer = 122;

    public bool Available => OperatingSystem.IsWindows();

    public string? FindSid(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DOMAIN\\Group names are looked up only on Windows.");
        }

        try
        {
            return new NTAccount(name).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (IdentityNotMappedException)
        {
            return null;
        }
    }

    public WindowsAccountSid? FindAccount(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DOMAIN\\Group names are looked up only on Windows.");
        }

        // First the sizes of the SID and of the domain's name, then the account.
        uint sidSize = 0;
        uint domainSize = 0;
        if (!LookupAccountName(null, name, null, ref sidSize, null, ref domainSize, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == NoneMapped)
            {
                return null;
            }

            if (error != InsufficientBuffer)
            {
                throw new System.ComponentModel.Win32Exception(error);
            }
        }

        var sid = new byte[sidSize];
        var domain = new char[domainSize];
        if (!LookupAccountName(null, name, sid, ref sidSize, domain, ref domainSize, out var use))
        {
            var error = Marshal.GetLastPInvokeError();
            return error == NoneMapped ? null : throw new System.ComponentModel.Win32Exception(error);
        }

        // SID_NAME_USE: SidTypeGroup (2), SidTypeAlias (4), SidTypeWellKnownGroup (5); users, computers, domains are others.
        return new WindowsAccountSid(new SecurityIdentifier(sid, 0).Value, IsGroup: use is 2 or 4 or 5);
    }

#pragma warning disable SYSLIB1054 // Strings and arrays the classic marshaller copies: DllImport needs no generated marshalling (or unsafe code).
    [DllImport("advapi32.dll", EntryPoint = "LookupAccountNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupAccountName(
        string? systemName, string accountName, byte[]? sid, ref uint sidSize, char[]? domain, ref uint domainSize, out int use);
#pragma warning restore SYSLIB1054
}

/// <summary>
/// The SIDs of the <c>DOMAIN\Group</c> names <see cref="WindowsSignInOptions.Roles"/> maps (and access policies list, when
/// saved: <see cref="PolicyWindowsGroups"/>), each looked up once per
/// <see cref="Lifetime"/> rather than at every sign-in. The lookup blocks (it may ask a domain controller), so it runs on
/// a thread-pool thread, one at a time per name (sign-ins meanwhile wait for that one), and is given up after
/// <see cref="WindowsSignInOptions.GroupLookupTimeout"/>. A name that can't be looked up (unknown, failed, timed out)
/// fails sign-ins for <see cref="FailureBackoff"/> without asking again, so a domain controller that doesn't answer isn't
/// asked once per sign-in, nor holds a thread per sign-in.
/// </summary>
internal sealed class WindowsGroupSids(
    IWindowsGroupLookup lookup, TimeProvider time, IOptions<WindowsSignInOptions> options, ILogger<WindowsGroupSids>? logger = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(30);

    /// <summary>Most policy lookups (<see cref="FindForPolicyAsync"/>) holding a thread at once.</summary>
    internal const int PolicyLookups = 4;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Lookup> _lookups = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _policySlots = new(PolicyLookups);
    private readonly Dictionary<string, PolicyLookup> _policyLookups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The group's SID, or null when no group has that name; throws <see cref="WindowsGroupLookupException"/> when the
    /// lookup failed or timed out (or did, less than <see cref="FailureBackoff"/> ago).
    /// </summary>
    public async Task<string?> FindAsync(string name, CancellationToken cancellationToken)
    {
        Task<Found> found;
        lock (_lock)
        {
            if (!_lookups.TryGetValue(name, out var current) || current.Until <= time.GetUtcNow())
            {
                current = new Lookup();
                _lookups[name] = current;
                current.Found = RunAsync(name, current);
            }

            found = current.Found!;
        }

        // A sign-in that gives up waiting leaves the lookup to the others.
        var (sid, failure) = await found.WaitAsync(cancellationToken);
        return failure is null ? sid : throw new WindowsGroupLookupException($"couldn't look up the SID of {name}", failure);
    }

    /// <summary>
    /// The account named <paramref name="name"/>, looked up for an access policy being saved (#403): afresh, and apart from
    /// what sign-ins keep (<see cref="FindAsync"/>), so a save never replaces an answer they rely on, nor makes them wait for
    /// a domain controller or refuses them when it fails. At most <see cref="PolicyLookups"/> run at once, each holding its
    /// slot until its thread returns, and a name is never asked again while an earlier lookup of it still runs (a save meanwhile
    /// waits for that one). A lookup is given up <see cref="WindowsSignInOptions.GroupLookupTimeout"/> after it started, so
    /// time waiting for a slot doesn't count, though that wait is bounded too (as long as the most names a policy lists take,
    /// <see cref="PolicyLookups"/> at a time). Null when nothing has the name; throws <see cref="WindowsGroupLookupException"/>
    /// when the lookup failed or timed out.
    /// </summary>
    public async Task<WindowsAccountSid?> FindForPolicyAsync(string name, CancellationToken cancellationToken)
    {
        var timeout = options.Value.GroupLookupTimeout;
        PolicyLookup running;
        lock (_lock)
        {
            // One given up (its saves left, or its wait for a slot ran out) but not yet forgotten, its catch still waiting
            // for a thread: gone all the same, so this save gets a lookup and a wait of its own rather than its timeout.
            if (!_policyLookups.TryGetValue(name, out running!)
                || (running.GiveUp.IsCancellationRequested && !running.Started.Task.IsCompleted))
            {
                running = new PolicyLookup(new CancellationTokenSource(SlotWait(timeout), time));
                _policyLookups[name] = running;
                running.Found = RunForPolicyAsync(name, running);
            }

            running.Waiting++;
        }

        try
        {
            DateTimeOffset started;
            try
            {
                started = await running.Started.Task.WaitAsync(SlotWait(timeout), time, cancellationToken);
            }
            catch (Exception)
            {
                Leave(running);
                throw;
            }

            var left = started + timeout - time.GetUtcNow();
            try
            {
                // Joined after its time was up: only an answer already there counts.
                return left > TimeSpan.Zero || running.Found.IsCompleted
                    ? await running.Found.WaitAsync(left > TimeSpan.Zero ? left : Timeout.InfiniteTimeSpan, time, cancellationToken)
                    : throw new TimeoutException();
            }
            catch (TimeoutException)
            {
                throw new TimeoutException($"no answer within {timeout.TotalSeconds:0.###} s ({WindowsSignInOptions.SectionName}:GroupLookupTimeout)");
            }
        }
        catch (TimeoutException e) when (!running.Started.Task.IsCompletedSuccessfully)
        {
            throw new WindowsGroupLookupException(
                $"couldn't look up the SID of {name}",
                new TimeoutException($"no lookup could start within {SlotWait(timeout).TotalSeconds:0.###} s: earlier ones are still waiting for an answer", e));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new WindowsGroupLookupException($"couldn't look up the SID of {name}", e);
        }
    }

    /// <summary>
    /// A save stopped waiting for a lookup that hasn't started: the last one to leave (timed out or cancelled, the request cut
    /// off by a proxy, say) stops its wait for a slot, so no lookup runs that nobody waits for, and a later save of the name
    /// starts one of its own rather than queueing behind it.
    /// </summary>
    private void Leave(PolicyLookup state)
    {
        lock (_lock)
        {
            if (--state.Waiting == 0 && !state.Started.Task.IsCompleted)
            {
                state.GiveUp.Cancel();
            }
        }
    }

    /// <summary>
    /// Waits for a slot, says when it started, looks the name up, and forgets it once its thread returned. Stops waiting for a
    /// slot when the saves waiting for it have left (<see cref="Leave"/>), or when the one that started it would have
    /// (<see cref="SlotWait"/>).
    /// </summary>
    private async Task<WindowsAccountSid?> RunForPolicyAsync(string name, PolicyLookup state)
    {
        bool slot;
        try
        {
            // A slot can still come after the cancel, released before the cancelled wait's continuation ran.
            await _policySlots.WaitAsync(state.GiveUp.Token);
            slot = true;
        }
        catch (OperationCanceledException)
        {
            slot = false;
        }

        // Runs on the thread pool after a cancel, not inside Leave's lock (a save meanwhile replaces this lookup, and Forget
        // then leaves that one be). Disposed under the lock, as Leave cancels only under it and while Started is pending:
        // never cancelled once disposed. A lookup given up never starts, slot or not: its waiters see the timeout through
        // Started, and Found is read only once that succeeded.
        bool givenUp;
        lock (_lock)
        {
            givenUp = !slot || state.GiveUp.IsCancellationRequested;
            if (givenUp)
            {
                Forget(name, state);
                state.Started.TrySetException(new TimeoutException());
            }
            else
            {
                state.Started.TrySetResult(time.GetUtcNow());
            }

            state.GiveUp.Dispose();
        }

        if (givenUp)
        {
            if (slot)
            {
                _policySlots.Release();
            }

            return null;
        }

        try
        {
            return await Task.Run(() => lookup.FindAccount(name));
        }
        catch (Exception e)
        {
            // Also when every save waiting for it gave up: what went wrong is in the log all the same.
            logger?.LogWarning(e, "Couldn't look up the SID of Windows group {Group} for an access policy", name);
            throw;
        }
        finally
        {
            _policySlots.Release();
            Forget(name, state);
        }
    }

    private void Forget(string name, PolicyLookup state)
    {
        lock (_lock)
        {
            if (_policyLookups.TryGetValue(name, out var current) && current == state)
            {
                _policyLookups.Remove(name);
            }
        }
    }

    /// <summary>
    /// How long a policy lookup may wait for a slot: as long as the most names a policy lists take, <see cref="PolicyLookups"/>
    /// at a time (at most 25 days: the timeout is at most a day).
    /// </summary>
    private static TimeSpan SlotWait(TimeSpan timeout) => timeout * (Data.Access.AccessPolicy.MaxGroups / PolicyLookups);

    /// <summary>
    /// One name's policy lookup: when it got a slot, and what it found (done once its thread returned). The saves still
    /// waiting for it to start, and what stops its wait for a slot, both under the lock.
    /// </summary>
    private sealed class PolicyLookup(CancellationTokenSource giveUp)
    {
        public TaskCompletionSource<DateTimeOffset> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WindowsAccountSid?> Found { get; set; } = null!;

        public CancellationTokenSource GiveUp { get; } = giveUp;

        public int Waiting { get; set; }
    }

    /// <summary>Looks the name up, and keeps the answer for <see cref="Lifetime"/> (a SID) or <see cref="FailureBackoff"/>.</summary>
    private async Task<Found> RunAsync(string name, Lookup state)
    {
        var found = new Found(null, null);
        try
        {
            var timeout = options.Value.GroupLookupTimeout;
            found = found with { Sid = await Task.Run(() => lookup.FindSid(name)).WaitAsync(timeout, time) };
        }
        catch (TimeoutException)
        {
            found = found with { Failure = new TimeoutException($"no answer within {options.Value.GroupLookupTimeout.TotalSeconds:0.###} s ({WindowsSignInOptions.SectionName}:GroupLookupTimeout)") };
        }
        catch (Exception e)
        {
            found = found with { Failure = e };
        }
        finally
        {
            lock (_lock)
            {
                state.Until = time.GetUtcNow() + (found.Sid is not null ? Lifetime : FailureBackoff);
            }
        }

        return found;
    }

    /// <summary>One name's lookup, running or done, and until when its answer stands (running: until it is done).</summary>
    private sealed class Lookup
    {
        public Task<Found>? Found { get; set; }

        public DateTimeOffset Until { get; set; } = DateTimeOffset.MaxValue;
    }

    private sealed record Found(string? Sid, Exception? Failure);
}

/// <summary>Looking up a <c>DOMAIN\Group</c> name's SID failed or timed out (<see cref="WindowsGroupSids"/>).</summary>
internal sealed class WindowsGroupLookupException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Matches, links or creates the user behind a Windows account the Negotiate handshake authenticated, applies the
/// mapped role and signs in; or records why not. Follows LDAP sign-in's rules (<see cref="LdapAuthentication"/>):
/// linking local users by name only when <see cref="WindowsSignInOptions.LinkLocalUsers"/> allows, never an Admin or a
/// user with another sign-in, and role mapping that never demotes the last enabled Admin.
/// </summary>
internal sealed class WindowsSignIn(
    UserManager<TellTailUser> users,
    SignInManager<TellTailUser> signIn,
    MetadataDbContext db,
    UserAuthentication.UserGate gate,
    IAuditLog audit,
    WindowsGroupSids groupSids,
    IServiceProvider services,
    IOptions<WindowsSignInOptions> options,
    TimeProvider time,
    ILogger<WindowsSignIn> logger)
{
    /// <summary>Actor of changes the sign-in drives (provisioning, linking, role mapping) rather than an Admin.</summary>
    private static readonly AuditActor Mapping = AuditActor.System("Windows sign-in");

    private WindowsSignInOptions Options => options.Value;

    /// <summary>Signs in, auditing the sign-in and any user changes it made, or why it was refused.</summary>
    public async Task<WindowsOutcome> SignInAsync(WindowsAccount account, CancellationToken cancellationToken)
    {
        var (user, refusal) = await SignInCoreAsync(account, cancellationToken);
        if (refusal is null)
        {
            return WindowsOutcome.SignedIn;
        }

        // Whatever a refused attempt left tracked was rolled back; don't let the audit save write it.
        db.ChangeTracker.Clear();
        var actor = user is not null ? UserEndpoints.Actor(user) : new AuditActor(AuditActorType.Anonymous, null, account.Name.Length > 0 ? account.Name : null);
        await audit.RecordAsync(
            AuditActions.Login, details: $"Windows: {refusal.Reason}", outcome: AuditOutcome.Failure, actor: actor, cancellationToken: cancellationToken);
        return refusal.Outcome;
    }

    /// <summary>
    /// Records a sign-in refused before its handshake because, while <see cref="WindowsSignInOptions.AllowNtlm"/> is off,
    /// the browser's token wasn't Kerberos (<paramref name="offered"/>: NTLM, bare or in SPNEGO, or malformed). The
    /// account isn't known yet.
    /// </summary>
    public async Task RefuseTokenAsync(NegotiateTokenKind offered, CancellationToken cancellationToken)
    {
        string reason;
        if (offered == NegotiateTokenKind.NotKerberos)
        {
            logger.LogInformation(
                "Windows sign-in refused: the browser offered NTLM (or another mechanism than Kerberos), which {Setting} doesn't allow"
                + " (Kerberos needs an SPN for TellTail's host name)",
                $"{WindowsSignInOptions.SectionName}:AllowNtlm");
            reason = NtlmRefused;
        }
        else
        {
            logger.LogInformation("Windows sign-in refused: the browser's Negotiate token is malformed");
            reason = "the browser's token is malformed";
        }

        await audit.RecordAsync(
            AuditActions.Login,
            details: $"Windows: {reason}",
            outcome: AuditOutcome.Failure,
            actor: new AuditActor(AuditActorType.Anonymous, null, null),
            cancellationToken: cancellationToken);
    }

    private const string NtlmRefused = $"NTLM isn't allowed ({WindowsSignInOptions.SectionName}:AllowNtlm)";

    private async Task<(TellTailUser? User, Refusal? Refusal)> SignInCoreAsync(WindowsAccount account, CancellationToken cancellationToken)
    {
        if (account.Unusable is { } unusable)
        {
            logger.LogInformation("Windows sign-in refused for {Name}: {Reason}", account.Name, unusable);
            return (null, Denied(unusable));
        }

        // Only the configured realms: a trusted realm's alice is not this one's (nor its directory entry's).
        if (!Options.AcceptsRealm(account.Domain, account.HasSid))
        {
            logger.LogWarning(
                "Windows sign-in refused for {Name}: its realm isn't one of {Setting} ({Realms})",
                account.Name,
                $"{WindowsSignInOptions.SectionName}:Realms",
                string.Join(", ", Options.AcceptedRealms));
            return (null, Denied(account.Domain is null ? "the account has no realm" : $"realm {account.Domain} isn't accepted"));
        }

        // Only an allowlist of protocols: whatever else Negotiate may come up with is refused too.
        var kerberos = string.Equals(account.Protocol, "Kerberos", StringComparison.OrdinalIgnoreCase);
        var ntlm = string.Equals(account.Protocol, "NTLM", StringComparison.OrdinalIgnoreCase);
        if (ntlm && !Options.AllowNtlm)
        {
            logger.LogInformation(
                "Windows sign-in refused for {Name}: the browser used NTLM, which {Setting} doesn't allow (Kerberos needs an SPN for TellTail's host name)",
                account.Name,
                $"{WindowsSignInOptions.SectionName}:AllowNtlm");
            return (null, new Refusal(NtlmRefused, WindowsOutcome.Ntlm));
        }

        if (!kerberos && !ntlm)
        {
            logger.LogWarning("Windows sign-in refused for {Name}: unsupported protocol '{Protocol}'", account.Name, account.Protocol);
            return (null, Denied($"unsupported protocol '{account.Protocol}'"));
        }

        // Group lookups go to a domain controller or directory: before taking the gate, which serializes user changes.
        var (groups, entry, groupsRefusal) = await GroupsAsync(account, cancellationToken);
        if (groupsRefusal is not null)
        {
            return (null, groupsRefusal);
        }

        var mappedRole = Options.Roles.Count == 0 ? null : ExternalSignIn.HighestRole(Options.Roles, groups!.Contains) ?? Options.DefaultRole;

        await using var held = await gate.EnterAsync(db, cancellationToken);

        if (!await users.Users.AnyAsync(cancellationToken))
        {
            logger.LogWarning("Windows sign-in refused: finish setup (create the first admin) first");
            return (null, Denied("setup isn't complete"));
        }

        // With a directory entry, the account is that entry's, as LDAP sign-in keys it (by its objectGUID or entryUUID):
        // one user for both sign-ins, and a recreated account (a new entry) is never the old one's user.
        var login = entry is not null
            ? new UserLoginInfo(LdapAuthentication.LoginProvider, entry.Id, "LDAP")
            : new UserLoginInfo(WindowsAuthentication.LoginProvider, account.Key, "Windows");
        var user = await users.FindByLoginAsync(login.LoginProvider, login.ProviderKey);
        if (user is null && entry is not null)
        {
            // Signed in with Windows before LdapGroups was on (linked by SID or principal name): now the entry's user too.
            user = await users.FindByLoginAsync(WindowsAuthentication.LoginProvider, account.Key);
            if (user is not null && !await LinkEntryAsync(user, login, account, entry, cancellationToken))
            {
                return (user, Denied("couldn't link the user"));
            }
        }

        if (user is null)
        {
            // Sanitized for a new user's name only: linking compares the account's own name as is.
            var rawName = account.UserName(Options.UserNameFormat);
            var name = ExternalSignIn.UserNameFrom(users, rawName);
            user = await users.FindByNameAsync(name);
            if (user is not null)
            {
                if (!NamesMatch(rawName, user) || !await IsLinkableAsync(user))
                {
                    logger.LogWarning(
                        "Windows sign-in refused for {Name}: TellTail user {UserName} exists and isn't linked to that Windows account"
                        + " (only a user with the same name, no other sign-in, not an Admin, and with {Setting}=true is linked)",
                        account.Name,
                        user.UserName,
                        $"{WindowsSignInOptions.SectionName}:LinkLocalUsers");
                    return (user, Denied("a user with that name exists and isn't linked to this Windows account"));
                }

                if (!await LinkAsync(user, login, account, cancellationToken))
                {
                    return (user, Denied("couldn't link the user"));
                }
            }
            else if (!Options.AutoProvision)
            {
                logger.LogInformation("Windows sign-in refused for {Name}: unknown user and auto-provisioning is off", account.Name);
                return (null, Denied("unknown user and auto-provisioning is off"));
            }
            else if (mappedRole is null && Options.Roles.Count > 0)
            {
                logger.LogInformation("Windows sign-in refused for {Name}: no group grants a role", account.Name);
                return (null, Denied("no group grants a role"));
            }
            else
            {
                var role = mappedRole ?? Options.DefaultRole!;
                user = await CreateAsync(name, account, login, role);
                if (user is null)
                {
                    return (null, Denied("couldn't create the user"));
                }

                await audit.RecordAsync(
                    AuditActions.UserCreate, UserEndpoints.Target(user), $"Role: {role}; auto-provisioned", actor: Mapping, cancellationToken: cancellationToken);
            }
        }

        if (!await signIn.CanSignInAsync(user))
        {
            logger.LogInformation("Windows sign-in refused for {UserName}: the user is disabled", user.UserName);
            return (user, Denied("the user is disabled"));
        }

        // The password lockout isn't checked: a Kerberos ticket isn't a password guess, and anyone can send wrong passwords
        // on the form (for a directory-linked user, to the directory), so honouring it would let them refuse the user's
        // Windows sign-in, again and again. The lockout still holds on the password form.

        if (Options.Roles.Count > 0)
        {
            if (mappedRole is null)
            {
                logger.LogInformation("Windows sign-in refused for {UserName}: no group grants a role", user.UserName);
                return (user, Denied("no group grants a role"));
            }

            if (!await ExternalSignIn.ApplyRoleAsync(users, db, audit, logger, Mapping, "Windows", user, mappedRole, cancellationToken))
            {
                return (user, Denied("couldn't apply the mapped role"));
            }
        }

        // Token SIDs (but those of how they logged on), and with LdapGroups the directory's group DNs; a DOMAIN\Group the
        // role mapping names counts as its SID.
        await ExternalSignIn.ApplyGroupsAsync(
            db,
            audit,
            logger,
            time,
            Mapping,
            "Windows",
            user,
            groups!.Sids.Where(sid => !WindowsGroups.DescribesTheLogon(sid)).Concat(groups.Dns),
            Options.Roles.Values.SelectMany(v => v).Concat(groups.NameSids.Values),
            cancellationToken);

        await audit.RecordAsync(
            AuditActions.Login, details: $"Windows ({(kerberos ? "Kerberos" : "NTLM")})", actor: UserEndpoints.Actor(user), cancellationToken: cancellationToken);
        await held.CommitAsync(cancellationToken);
        await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: WindowsAuthentication.Scheme);
        return (user, null);
    }

    /// <summary>
    /// The account's groups that <see cref="WindowsSignInOptions.Roles"/> can name: token SIDs, the SIDs of the
    /// <c>DOMAIN\Group</c> names it maps (for a Windows token only) and, with <see cref="WindowsSignInOptions.LdapGroups"/>,
    /// the account's directory entry and its groups; or why they couldn't be read.
    /// </summary>
    private async Task<(WindowsGroups? Groups, LdapEntry? Entry, Refusal? Refusal)> GroupsAsync(WindowsAccount account, CancellationToken cancellationToken)
    {
        var nameSids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (account.Sid is not null)
        {
            var names = Options.Roles.Values.SelectMany(groups => groups)
                .Select(g => g.Trim())
                .Where(g => WindowsGroups.KindOf(g) == WindowsGroupKind.AccountName)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
            {
                // A name that can't be looked up could demote the user (or refuse them) if skipped: nothing is decided instead.
                string? sid;
                try
                {
                    sid = await groupSids.FindAsync(name, cancellationToken);
                }
                catch (WindowsGroupLookupException e)
                {
                    logger.LogError(e, "Windows sign-in unavailable for {Name}: couldn't look up the SID of group {Group}", account.Name, name);
                    return (null, null, new Refusal($"couldn't look up group {name}", WindowsOutcome.Unavailable));
                }

                if (sid is null)
                {
                    logger.LogError(
                        "Windows sign-in unavailable for {Name}: no group is named {Group} ({Setting}), or a domain controller couldn't be asked",
                        account.Name,
                        name,
                        $"{WindowsSignInOptions.SectionName}:Roles");
                    return (null, null, new Refusal($"couldn't look up group {name}", WindowsOutcome.Unavailable));
                }

                nameSids[name] = sid;
            }
        }

        if (!Options.LdapGroups)
        {
            return (new WindowsGroups(account.GroupSids, nameSids, []), null, null);
        }

        var directory = services.GetRequiredService<ILdapDirectory>();
        var result = await directory.FindAsync(Options.LdapUserFilter, [account.AccountName, account.Name], cancellationToken);
        switch (result.Outcome)
        {
            case LdapOutcome.Success:
                break;
            case LdapOutcome.UnknownUser:
                logger.LogWarning("Windows sign-in refused for {Name}: no directory entry matches {Setting}", account.Name, $"{WindowsSignInOptions.SectionName}:LdapUserFilter");
                return (null, null, Denied("no directory entry matches the account"));
            case LdapOutcome.Ambiguous:
                logger.LogWarning("Windows sign-in refused for {Name}: several directory entries match {Setting}", account.Name, $"{WindowsSignInOptions.SectionName}:LdapUserFilter");
                return (null, null, Denied("several directory entries match the account"));
            default:
                return (null, null, new Refusal("the directory is unavailable", WindowsOutcome.Unavailable));
        }

        // The filter finds the entry by name alone: it must be shown to be the account's before its groups (or its user) are.
        var entry = result.Entry!;
        if (NotTheAccounts(account, entry) is { } mismatch)
        {
            logger.LogWarning("Windows sign-in refused for {Name}: the directory entry found, {Dn}, {Mismatch}", account.Name, entry.DistinguishedName, mismatch);
            return (null, null, Denied($"the directory entry found {mismatch}"));
        }

        return (new WindowsGroups(account.GroupSids, nameSids, entry.Groups), entry, null);
    }

    /// <summary>
    /// Why the directory entry found for the account isn't shown to be the account's, or null when it is. A Windows account
    /// (with a SID): the entry's <c>objectSid</c> must be the account's SID, which binds the two whatever their names and
    /// domains (Windows names accounts by NetBIOS domain, which a DN doesn't spell). A Kerberos principal (no SID): the
    /// entry's DN must be in the DNS domain the realm names (its <c>DC=</c> parts, ignoring case: <c>CORP.EXAMPLE.COM</c>
    /// is <c>DC=corp,DC=example,DC=com</c>); a DN without <c>DC=</c> parts (<c>o=corp</c>) can't be shown to be, and is
    /// refused.
    /// </summary>
    internal static string? NotTheAccounts(WindowsAccount account, LdapEntry entry)
    {
        if (account.HasSid)
        {
            return entry.Sid is null ? "has no objectSid to match the account's SID against"
                : !string.Equals(entry.Sid, account.Sid, StringComparison.OrdinalIgnoreCase) ? "is another account (its objectSid isn't the account's SID)"
                : null;
        }

        return LdapFilter.DnsDomainOf(entry.DistinguishedName) is not { } domain ? "has no DC= parts to match the realm against"
            : !string.Equals(domain, account.Domain, StringComparison.OrdinalIgnoreCase) ? "is in another domain"
            : null;
    }

    /// <summary>
    /// Whether the Windows account's name (per <see cref="WindowsSignInOptions.UserNameFormat"/>, untrimmed) is the local
    /// user's, ignoring case: ASCII only, since ignoring case folds some other letters onto ASCII ones (the dotless ı
    /// upper-cases to I), so <c>admın</c> would match <c>admin</c>.
    /// </summary>
    private static bool NamesMatch(string rawName, TellTailUser user) =>
        Ascii.IsValid(rawName) && string.Equals(rawName, user.UserName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <see cref="WindowsSignInOptions.LinkLocalUsers"/> may link this local user: not one with single sign-on,
    /// LDAP or Windows sign-in already, and never an Admin, whom a Windows account would otherwise take over.
    /// </summary>
    private async Task<bool> IsLinkableAsync(TellTailUser user) =>
        Options.LinkLocalUsers && (await users.GetLoginsAsync(user)).Count == 0 && !await users.IsInRoleAsync(user, Role.Admin);

    /// <summary>Links a local user to the Windows account and removes their TellTail password.</summary>
    private async Task<bool> LinkAsync(TellTailUser user, UserLoginInfo login, WindowsAccount account, CancellationToken cancellationToken)
    {
        if (!Succeeded(await users.AddLoginAsync(user, login), "link")
            || (await users.HasPasswordAsync(user) && !Succeeded(await users.RemovePasswordAsync(user), "link")))
        {
            return false;
        }

        logger.LogInformation("Linked Windows account {Name} to user {UserName} by user name", account.Name, user.UserName);
        await audit.RecordAsync(
            AuditActions.UserLink,
            UserEndpoints.Target(user),
            $"Linked to Windows account {account.Name} by user name; password removed",
            actor: Mapping,
            cancellationToken: cancellationToken);
        return true;
    }

    /// <summary>
    /// Links a user who signed in with Windows before <see cref="WindowsSignInOptions.LdapGroups"/> was on to the
    /// account's directory entry: only one shown to be the account's (<see cref="NotTheAccounts"/>), and never a user
    /// already linked to an entry (signed in with LDAP before, or relinked): that one is the old entry's, and this one, the
    /// same name's, may be an account deleted and created again.
    /// </summary>
    private async Task<bool> LinkEntryAsync(TellTailUser user, UserLoginInfo login, WindowsAccount account, LdapEntry entry, CancellationToken cancellationToken)
    {
        if (NotTheAccounts(account, entry) is { } mismatch)
        {
            logger.LogWarning("Windows sign-in refused for {UserName}: the directory entry found, {Dn}, {Mismatch}", user.UserName, entry.DistinguishedName, mismatch);
            return false;
        }

        if ((await users.GetLoginsAsync(user)).Any(l => l.LoginProvider == LdapAuthentication.LoginProvider))
        {
            logger.LogWarning(
                "Windows sign-in refused for {UserName}: the user is linked to another directory account than {Dn}", user.UserName, entry.DistinguishedName);
            return false;
        }

        if (!Succeeded(await users.AddLoginAsync(user, login), "link"))
        {
            return false;
        }

        logger.LogInformation("Linked user {UserName} to directory account {Dn}, found for their Windows account", user.UserName, entry.DistinguishedName);
        await audit.RecordAsync(
            AuditActions.UserLink,
            UserEndpoints.Target(user),
            $"Linked to directory account {entry.DistinguishedName}, found for their Windows account",
            actor: Mapping,
            cancellationToken: cancellationToken);
        return true;
    }

    private async Task<TellTailUser?> CreateAsync(string name, WindowsAccount account, UserLoginInfo login, string role)
    {
        var user = new TellTailUser(name);
        var ok = Succeeded(await users.CreateAsync(user), "create")
            && Succeeded(await users.AddToRoleAsync(user, role), "create")
            && Succeeded(await users.AddLoginAsync(user, login), "create");
        if (ok)
        {
            logger.LogInformation("Created user {UserName} ({Role}) for Windows account {Name}", user.UserName, role, account.Name);
        }

        return ok ? user : null;
    }

    private bool Succeeded(IdentityResult result, string action) => ExternalSignIn.Succeeded(logger, "Windows", result, action);

    private static Refusal Denied(string reason) => new(reason, WindowsOutcome.Denied);

    /// <summary>Why a sign-in was refused, and what the login page says.</summary>
    private sealed record Refusal(string Reason, WindowsOutcome Outcome);
}
