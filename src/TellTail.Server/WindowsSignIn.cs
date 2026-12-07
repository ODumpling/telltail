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

    /// <summary>The account name: <c>alice</c>.</summary>
    public string AccountName => Split().Account;

    /// <summary>The account's domain or realm (<c>CORP</c>, <c>CORP.EXAMPLE.COM</c>), if the name has one.</summary>
    public string? Domain => Split().Domain;

    /// <summary>
    /// What links the account to its TellTail user (<see cref="UserLoginInfo.ProviderKey"/>): the SID, which Windows never
    /// reuses, else (no SID: a server off Windows) the principal name, ignoring case as Active Directory does.
    /// </summary>
    public string Key => Sid is { Length: > 0 } sid ? $"sid:{sid.ToUpperInvariant()}" : $"name:{Name.ToLowerInvariant()}";

    /// <summary>Why the account may never sign in, whatever the settings: anonymous, a guest, or a computer or service account.</summary>
    public string? Unusable =>
        AccountName.Length == 0 ? "the account has no name"
        : string.Equals(Sid, AnonymousSid, StringComparison.OrdinalIgnoreCase) ? "anonymous logon"
        : Sid is { } sid && sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) && sid.EndsWith("-501", StringComparison.Ordinal) ? "a guest account"
        : AccountName.EndsWith('$') ? "a computer or managed service account"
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
        var backslash = Name.IndexOf('\\', StringComparison.Ordinal);
        if (backslash >= 0)
        {
            return (Name[(backslash + 1)..], Name[..backslash]);
        }

        var at = Name.LastIndexOf('@');
        return at >= 0 ? (Name[..at], Name[(at + 1)..]) : (Name, null);
    }
}

/// <summary>How a <see cref="WindowsSignInOptions.Roles"/> value names a group.</summary>
internal enum WindowsGroupKind
{
    Invalid,

    /// <summary><c>S-1-5-21-...</c>: from the Windows token.</summary>
    Sid,

    /// <summary><c>DOMAIN\Group</c>: from the Windows token, its SIDs translated to names.</summary>
    AccountName,

    /// <summary>A DN: from the directory (<see cref="WindowsSignInOptions.LdapGroups"/>).</summary>
    DirectoryDn,

    /// <summary>A bare group name: a directory group's first RDN value, in any OU.</summary>
    DirectoryName,
}

/// <summary>The groups a Windows sign-in maps roles from: token SIDs and their names (Windows), and directory group DNs.</summary>
internal sealed partial record WindowsGroups(IReadOnlyCollection<string> Sids, IReadOnlyCollection<string> Names, IReadOnlyList<string> Dns)
{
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
            WindowsGroupKind.AccountName => Names.Contains(value, StringComparer.OrdinalIgnoreCase),
            WindowsGroupKind.DirectoryDn or WindowsGroupKind.DirectoryName => Dns.Any(dn => LdapFilter.GroupMatches(value, dn)),
            _ => false,
        };
    }

    [GeneratedRegex(@"^S-1-\d+(-\d+)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SidPattern();
}

/// <summary>Translates group SIDs to <c>DOMAIN\Group</c> names (Windows; a fake in tests).</summary>
public interface IWindowsGroupNames
{
    /// <summary>The names of the SIDs that have one; throws when the lookup itself fails (no domain controller, ...).</summary>
    IReadOnlyCollection<string> Translate(IReadOnlyCollection<string> sids);
}

/// <summary>
/// <see cref="IWindowsGroupNames"/> through the local security authority (which asks a domain controller, and caches).
/// Off Windows there is no token and nothing to translate.
/// </summary>
internal sealed class WindowsGroupNames : IWindowsGroupNames
{
    public IReadOnlyCollection<string> Translate(IReadOnlyCollection<string> sids)
    {
        return OperatingSystem.IsWindows() && sids.Count > 0 ? TranslateOnWindows(sids) : [];
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static List<string> TranslateOnWindows(IReadOnlyCollection<string> sids)
    {
        var references = new IdentityReferenceCollection(sids.Count);
        foreach (var sid in sids)
        {
            try
            {
                references.Add(new SecurityIdentifier(sid));
            }
            catch (ArgumentException)
            {
                // Not a SID: nothing to translate.
            }
        }

        // forceSuccess: false keeps the SIDs with no name (a deleted group, a logon SID) as they are, skipped below.
        return [.. references.Translate(typeof(NTAccount), forceSuccess: false).OfType<NTAccount>().Select(n => n.Value)];
    }
}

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
    IWindowsGroupNames groupNames,
    IServiceProvider services,
    IOptions<WindowsSignInOptions> options,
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

    private async Task<(TellTailUser? User, Refusal? Refusal)> SignInCoreAsync(WindowsAccount account, CancellationToken cancellationToken)
    {
        if (account.Unusable is { } unusable)
        {
            logger.LogInformation("Windows sign-in refused for {Name}: {Reason}", account.Name, unusable);
            return (null, Denied(unusable));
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
            return (null, new Refusal($"NTLM isn't allowed ({WindowsSignInOptions.SectionName}:AllowNtlm)", WindowsOutcome.Ntlm));
        }

        if (!kerberos && !ntlm)
        {
            logger.LogWarning("Windows sign-in refused for {Name}: unsupported protocol '{Protocol}'", account.Name, account.Protocol);
            return (null, Denied($"unsupported protocol '{account.Protocol}'"));
        }

        // Group lookups go to a domain controller or directory: before taking the gate, which serializes user changes.
        var (groups, groupsRefusal) = await GroupsAsync(account, cancellationToken);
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

        var login = new UserLoginInfo(WindowsAuthentication.LoginProvider, account.Key, "Windows");
        var user = await users.FindByLoginAsync(login.LoginProvider, login.ProviderKey);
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

        if (await users.IsLockedOutAsync(user))
        {
            logger.LogInformation("Windows sign-in refused for {UserName}: locked out", user.UserName);
            return (user, Denied("locked out after too many failed attempts"));
        }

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

        await audit.RecordAsync(
            AuditActions.Login, details: $"Windows ({(kerberos ? "Kerberos" : "NTLM")})", actor: UserEndpoints.Actor(user), cancellationToken: cancellationToken);
        await held.CommitAsync(cancellationToken);
        await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: WindowsAuthentication.Scheme);
        return (user, null);
    }

    /// <summary>
    /// The account's groups that <see cref="WindowsSignInOptions.Roles"/> can name: token SIDs, their names (only when a
    /// role is mapped by name: each lookup may ask a domain controller) and directory groups (with
    /// <see cref="WindowsSignInOptions.LdapGroups"/>); or why they couldn't be read.
    /// </summary>
    private async Task<(WindowsGroups? Groups, Refusal? Refusal)> GroupsAsync(WindowsAccount account, CancellationToken cancellationToken)
    {
        IReadOnlyCollection<string> names = [];
        if (Options.Roles.Values.Any(groups => groups.Any(g => WindowsGroups.KindOf(g) == WindowsGroupKind.AccountName)))
        {
            try
            {
                names = groupNames.Translate(account.GroupSids);
            }
            catch (SystemException e)
            {
                // Mapping without the names could demote the user (or refuse them): nothing is decided instead.
                logger.LogError(e, "Windows sign-in unavailable for {Name}: couldn't look up the names of the account's groups", account.Name);
                return (null, new Refusal("couldn't look up the names of the account's groups", WindowsOutcome.Unavailable));
            }
        }

        IReadOnlyList<string> dns = [];
        if (Options.LdapGroups)
        {
            var directory = services.GetRequiredService<ILdapDirectory>();
            var result = await directory.FindAsync(Options.LdapUserFilter, [account.AccountName, account.Name], cancellationToken);
            switch (result.Outcome)
            {
                case LdapOutcome.Success:
                    dns = result.Entry!.Groups;
                    break;
                case LdapOutcome.UnknownUser:
                    logger.LogWarning("Windows sign-in refused for {Name}: no directory entry matches {Setting}", account.Name, $"{WindowsSignInOptions.SectionName}:LdapUserFilter");
                    return (null, Denied("no directory entry matches the account"));
                case LdapOutcome.Ambiguous:
                    logger.LogWarning("Windows sign-in refused for {Name}: several directory entries match {Setting}", account.Name, $"{WindowsSignInOptions.SectionName}:LdapUserFilter");
                    return (null, Denied("several directory entries match the account"));
                default:
                    return (null, new Refusal("the directory is unavailable", WindowsOutcome.Unavailable));
            }
        }

        return (new WindowsGroups(account.GroupSids, names, dns), null);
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
