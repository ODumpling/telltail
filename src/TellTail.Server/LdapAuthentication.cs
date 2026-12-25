using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>LDAP sign-in settings, the <c>Auth:Ldap</c> configuration section. Turned on by setting <see cref="Url"/>.</summary>
public sealed class LdapOptions
{
    public const string SectionName = "Auth:Ldap";

    /// <summary>
    /// The directory server: <c>ldaps://host[:636]</c>, or <c>ldap://host[:389]</c> with <see cref="StartTls"/> (or, only
    /// with <see cref="AllowUnencrypted"/>, without).
    /// </summary>
    public string? Url { get; set; }

    /// <summary>Upgrade an <c>ldap://</c> connection with StartTLS before binding.</summary>
    public bool StartTls { get; set; }

    /// <summary>Allow <c>ldap://</c> without StartTLS, which sends every password in clear text. For testing only.</summary>
    public bool AllowUnencrypted { get; set; }

    /// <summary>DN of the service account that searches for users. Unset: search anonymously.</summary>
    public string? BindDn { get; set; }

    /// <summary>The service account's password; prefer <see cref="BindPasswordFile"/> or an environment variable.</summary>
    public string? BindPassword { get; set; }

    /// <summary>File holding the service account's password (relative to the content root), read at each sign-in.</summary>
    public string? BindPasswordFile { get; set; }

    /// <summary>Where users are searched for (the whole subtree).</summary>
    public string? SearchBase { get; set; }

    /// <summary>Finds the user's entry; <c>{0}</c> is the user name as typed, escaped.</summary>
    public string UserFilter { get; set; } = "(uid={0})";

    /// <summary>Attribute holding the user name a new TellTail user gets.</summary>
    public string UserNameAttribute { get; set; } = "uid";

    public string EmailAttribute { get; set; } = "mail";

    /// <summary>Attribute on the user's entry listing their groups' DNs, used unless <see cref="GroupSearchBase"/> is set.</summary>
    public string MemberOfAttribute { get; set; } = "memberOf";

    /// <summary>Set: find the user's groups by searching here with <see cref="GroupFilter"/> instead of reading <see cref="MemberOfAttribute"/>.</summary>
    public string? GroupSearchBase { get; set; }

    /// <summary>Finds the user's groups; <c>{0}</c> is the user's DN and <c>{1}</c> their user name, both escaped.</summary>
    public string GroupFilter { get; set; } = "(member={0})";

    /// <summary>
    /// Longest connecting and each search may take (at least 1 ms); a whole sign-in (connect, binds, searches) is given
    /// up after <see cref="SignInTimeout"/>.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Most sign-ins waiting for the directory at once (each holds a thread); beyond it, sign-ins answer 503 at once.
    /// </summary>
    public int MaxConcurrentSignIns { get; set; } = 16;

    /// <summary>Shown on the login page: "Use your TellTail or ... account".</summary>
    public string DisplayName { get; set; } = "directory";

    /// <summary>
    /// Directory accounts sign in with their password on the login form. Off: the directory only serves Windows sign-in's
    /// lookups (<see cref="WindowsSignInOptions.LdapGroups"/>), and the form takes TellTail passwords alone.
    /// </summary>
    public bool PasswordSignIn { get; set; } = true;

    /// <summary>Create unknown users on their first sign-in. Off: only users already linked (or linkable) sign in.</summary>
    public bool AutoProvision { get; set; }

    /// <summary>
    /// Link a local user (one without single sign-on or LDAP, and not an Admin) whose user name equals the directory
    /// account's only <see cref="UserNameAttribute"/> value as is (ignoring case; ASCII only) the first time that account
    /// signs in; the TellTail password is removed. Off: such a user keeps signing in with their password.
    /// </summary>
    public bool LinkLocalUsers { get; set; }

    /// <summary>
    /// Role for new users, and for users whose groups match none of <see cref="Roles"/>; <c>none</c> refuses them
    /// (needs <see cref="Roles"/>).
    /// </summary>
    public string? DefaultRole { get; set; } = Role.Viewer;

    /// <summary>
    /// Role → groups granting it (DNs, or group names: the value of a group's first RDN, wherever the group is; startup
    /// warns about names). When set, the directory owns the role of users who sign in with it: every sign-in applies the
    /// highest matching role, or <see cref="DefaultRole"/> (except demoting the last enabled Admin).
    /// </summary>
    public Dictionary<string, string[]> Roles { get; set; } = [];

    public bool Enabled => !string.IsNullOrWhiteSpace(Url);

    /// <summary>How long a whole directory sign-in may take before it answers 503: three <see cref="Timeout"/>s.</summary>
    internal TimeSpan SignInTimeout => Timeout * 3;

    /// <summary><see cref="Url"/>, parsed and checked at startup.</summary>
    internal Uri Server { get; set; } = null!;

    /// <summary><see cref="BindPasswordFile"/> resolved against the content root.</summary>
    internal string? BindPasswordPath { get; set; }

    internal static bool IsLdaps(Uri server) => server.Scheme == "ldaps";

    internal static int PortOf(Uri server) => server.IsDefaultPort || server.Port <= 0 ? (IsLdaps(server) ? 636 : 389) : server.Port;

    /// <summary>The service account's password, from the file (re-read each time, so it can be rotated) or the setting.</summary>
    internal string ReadBindPassword() =>
        BindPasswordPath is { } path ? File.ReadAllText(path).TrimEnd('\r', '\n') : BindPassword ?? "";
}

/// <summary>
/// Sign-in with a directory account (bind and search): <c>POST /api/auth/login</c> asks the directory when the user name
/// isn't a local user's, or belongs to a user linked to the directory, or (with <see cref="LdapOptions.LinkLocalUsers"/>)
/// to a local user who can still be linked; otherwise the TellTail password is checked as usual. Each directory account
/// maps onto an Identity user through an external login (provider <see cref="LoginProvider"/>), like OIDC, so roles,
/// disabling, lockout and sessions work as for local users.
/// </summary>
public static class LdapAuthentication
{
    /// <summary>External login provider of users linked to the directory.</summary>
    public const string LoginProvider = "ldap";

    /// <summary>The sign-in's authentication method (the <c>amr</c> claim).</summary>
    public const string Scheme = "ldap";

    public static void AddLdap(this IHostApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(LdapOptions.SectionName).Get<LdapOptions>() ?? new LdapOptions();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        if (!options.Enabled)
        {
            return;
        }

        Validate(options, builder.Environment.ContentRootPath);
        ProbeClientLibrary(options);
        builder.Services.TryAddSingleton<ILdapDirectory, LdapDirectory>();
        if (options.PasswordSignIn)
        {
            builder.Services.AddScoped<LdapSignIn>();
        }

        builder.Services.AddHostedService<SettingsWarnings>();
    }

    /// <summary>
    /// The roles mapped from a group name rather than a DN, highest first: a name matches a group of that name anywhere
    /// the user's groups come from, so anyone able to create a group there (and join it) could claim the role.
    /// </summary>
    internal static List<string> RolesMappedByName(LdapOptions options) =>
        [.. Role.All.Where(role => options.Roles
            .Where(m => Role.Normalize(m.Key) == role)
            .Any(m => m.Value.Any(group => !string.IsNullOrWhiteSpace(group) && !LdapFilter.IsDn(group))))];

    /// <summary>At startup, sets libldap's timeouts (Linux) and logs the settings that work but are risky.</summary>
    private sealed class SettingsWarnings(IOptions<LdapOptions> options, IOptions<WindowsSignInOptions> windows, ILogger<SettingsWarnings> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!options.Value.PasswordSignIn && !(windows.Value.Enabled && windows.Value.LdapGroups))
            {
                logger.LogWarning(
                    "{Setting}=false and Windows sign-in doesn't read the directory ({Windows}=true): the directory at {Server} is used for nothing",
                    $"{LdapOptions.SectionName}:PasswordSignIn",
                    $"{WindowsSignInOptions.SectionName}:LdapGroups",
                    options.Value.Server.Authority);
            }

            if (LdapClientTimeouts.Apply(options.Value.Timeout) is { } problem)
            {
                logger.LogWarning(
                    "Can't set the LDAP client library's timeouts ({Problem}): connecting, StartTLS and binds aren't bounded by {Setting}"
                    + " (a sign-in still answers 503 after three times it, but its thread may wait longer). Set the LDAPNETWORK_TIMEOUT and"
                    + " LDAPTIMEOUT environment variables (seconds) instead",
                    problem,
                    $"{LdapOptions.SectionName}:Timeout");
            }

            var byName = RolesMappedByName(options.Value);
            if (byName.Count > 0)
            {
                logger.LogWarning(
                    "{Section}:Roles maps {Roles} from group names, which match a group of that name in any OU"
                    + "{Scope}: anyone who can create a group there can claim the role. Use group DNs, at least for Admin",
                    LdapOptions.SectionName,
                    string.Join(", ", byName),
                    string.IsNullOrWhiteSpace(options.Value.GroupSearchBase) ? " the user is a member of" : $" under {options.Value.GroupSearchBase}");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Checks the settings, failing startup with what to fix; fills in <see cref="LdapOptions.Server"/> and the bind password path.</summary>
    internal static void Validate(LdapOptions options, string contentRoot)
    {
        const string section = LdapOptions.SectionName;
        if (!Uri.TryCreate(options.Url!.Trim(), UriKind.Absolute, out var server) || server.Scheme is not ("ldap" or "ldaps") || server.Host.Length == 0)
        {
            throw new InvalidOperationException($"{section}:Url must be ldaps://host[:port] or ldap://host[:port], not '{options.Url}'.");
        }

        options.Server = server;
        if (LdapOptions.IsLdaps(server) && options.StartTls)
        {
            throw new InvalidOperationException($"{section}:StartTls is for ldap:// URLs; ldaps:// is already encrypted.");
        }

        if (!LdapOptions.IsLdaps(server) && !options.StartTls && !options.AllowUnencrypted)
        {
            throw new InvalidOperationException(
                $"{section}:Url is ldap:// without StartTLS, which would send passwords in clear text. Use ldaps://, set {section}:StartTls=true, "
                + $"or (for testing only) {section}:AllowUnencrypted=true.");
        }

        if (string.IsNullOrWhiteSpace(options.SearchBase))
        {
            throw new InvalidOperationException($"{section}:SearchBase is required when {section}:Url is set.");
        }

        // Trimmed here so the filters sent are the ones checked.
        options.UserFilter = options.UserFilter.Trim();
        options.GroupFilter = options.GroupFilter.Trim();
        if (!options.UserFilter.Contains("{0}", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{section}:UserFilter must contain {{0}}, the user name.");
        }

        if (LdapFilter.Problem(options.UserFilter) is { } userFilterProblem)
        {
            throw new InvalidOperationException($"{section}:UserFilter '{options.UserFilter}' {userFilterProblem}.");
        }

        if (!string.IsNullOrWhiteSpace(options.GroupSearchBase))
        {
            if (!options.GroupFilter.Contains("{0}", StringComparison.Ordinal) && !options.GroupFilter.Contains("{1}", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{section}:GroupFilter must contain {{0}} (the user's DN) or {{1}} (the user name).");
            }

            if (LdapFilter.Problem(options.GroupFilter) is { } groupFilterProblem)
            {
                throw new InvalidOperationException($"{section}:GroupFilter '{options.GroupFilter}' {groupFilterProblem}.");
            }
        }

        if (string.IsNullOrWhiteSpace(options.UserNameAttribute))
        {
            throw new InvalidOperationException($"{section}:UserNameAttribute is required.");
        }

        if (!string.IsNullOrEmpty(options.BindPassword) && !string.IsNullOrEmpty(options.BindPasswordFile))
        {
            throw new InvalidOperationException($"Set {section}:BindPassword or {section}:BindPasswordFile, not both.");
        }

        if (!string.IsNullOrEmpty(options.BindPasswordFile))
        {
            options.BindPasswordPath = Path.GetFullPath(options.BindPasswordFile, contentRoot);
            if (!File.Exists(options.BindPasswordPath))
            {
                throw new InvalidOperationException($"{section}:BindPasswordFile {options.BindPasswordPath} doesn't exist.");
            }
        }

        // A DN with an empty password is an unauthenticated bind, which directories accept as anonymous.
        if (!string.IsNullOrWhiteSpace(options.BindDn) && string.IsNullOrEmpty(options.BindPassword) && options.BindPasswordPath is null)
        {
            throw new InvalidOperationException($"{section}:BindDn needs {section}:BindPassword or {section}:BindPasswordFile.");
        }

        // At least 1 ms: the client library's timeouts are set in whole microseconds, and a zero one isn't a timeout.
        if (options.Timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new InvalidOperationException($"{section}:Timeout must be at least 1 millisecond.");
        }

        if (options.MaxConcurrentSignIns < 1)
        {
            throw new InvalidOperationException($"{section}:MaxConcurrentSignIns must be at least 1.");
        }

        ExternalSignIn.ValidateRoles(section, options.Roles);
        if (string.IsNullOrWhiteSpace(options.DefaultRole) || string.Equals(options.DefaultRole.Trim(), "none", StringComparison.OrdinalIgnoreCase))
        {
            if (options.Roles.Count == 0)
            {
                throw new InvalidOperationException($"{section}:DefaultRole none refuses users no group maps to a role: set {section}:Roles too.");
            }

            options.DefaultRole = null;
        }
        else
        {
            options.DefaultRole = Role.Normalize(options.DefaultRole.Trim())
                ?? throw new InvalidOperationException($"{section}:DefaultRole must be one of {string.Join(", ", Role.All)} or none.");
        }
    }

    /// <summary>Fails startup, not the first sign-in, where the OpenLDAP client library (<c>libldap</c>) is missing.</summary>
    private static void ProbeClientLibrary(LdapOptions options)
    {
        try
        {
            LdapDirectory.Create(options).Dispose();
        }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException(
                $"{LdapOptions.SectionName}:Url is set but the LDAP client library can't be loaded: install OpenLDAP's libldap "
                + "(Debian and Ubuntu: libldap2 or libldap-2.5-0; RHEL: openldap).",
                e);
        }
    }

    /// <summary>Checks a user name and password against the directory and signs the matching user in, linking or creating them.</summary>
    internal sealed class LdapSignIn(
        UserManager<TellTailUser> users,
        SignInManager<TellTailUser> signIn,
        MetadataDbContext db,
        UserAuthentication.UserGate gate,
        IAuditLog audit,
        ILdapDirectory directory,
        IServiceScopeFactory scopes,
        IOptions<LdapOptions> options,
        AccessPolicyService policies,
        TimeProvider time,
        ILogger<LdapSignIn> logger)
    {
        /// <summary>Actor of changes the directory drives (provisioning, linking, role mapping) rather than an Admin.</summary>
        private static readonly AuditActor Mapping = AuditActor.System("LDAP");

        private LdapOptions Options => options.Value;

        /// <summary>
        /// Signs in with the directory, or returns null when the TellTail password decides instead: an empty user name or
        /// password, a local user who isn't (and can't be) linked, a linkable one the directory turned down, setup not done.
        /// </summary>
        public async Task<IResult?> TrySignInAsync(string userName, string password, CancellationToken cancellationToken)
        {
            if (userName.Length == 0 || password.Length == 0)
            {
                return null;
            }

            var local = await users.FindByNameAsync(userName);
            var logins = local is null ? [] : await users.GetLoginsAsync(local);
            var linked = logins.Any(l => l.LoginProvider == LoginProvider);
            var linkable = local is not null && await IsLinkableAsync(local, logins);
            if (local is not null ? !linked && !linkable : !await users.Users.AnyAsync(cancellationToken))
            {
                return null;
            }

            if (local is not null)
            {
                // As for a TellTail password: a disabled or locked-out user's password isn't even checked.
                if (!await signIn.CanSignInAsync(local))
                {
                    return await RefuseAsync(new Refusal(local, "the user is disabled", InvalidCredentials()), userName, cancellationToken);
                }

                if (await users.IsLockedOutAsync(local))
                {
                    return await RefuseAsync(new Refusal(local, "locked out after too many failed attempts", LockedOut()), userName, cancellationToken);
                }
            }

            // The client library ends a password at its first NUL: "\0x" would be an empty password, which a directory
            // takes as an anonymous bind (a success) under the user's DN. Such a password is simply wrong.
            var holdsNul = password.Contains('\0', StringComparison.Ordinal);
            var result = holdsNul
                ? new LdapResult(LdapOutcome.WrongPassword)
                : await directory.AuthenticateAsync(userName, password, MayBindAsync, cancellationToken);

            // The user the entry is linked to, which another of its names (mail, ...) than the one typed may have found.
            // The directory didn't send the password for a disabled or locked-out one (MayBindAsync: NotAllowed); checked
            // here like the typed name's user above, whatever the outcome, so the answer is the same for a right and a
            // wrong password. Before the linkable fallback below on purpose: a linkable user's name whose entry is
            // linked to such a user is refused rather than left to the TellTail password, which fails safe.
            var mapped = result.Id is { } id ? await users.FindByLoginAsync(LoginProvider, id) : null;
            if (mapped is not null && mapped.Id != local?.Id)
            {
                if (!await signIn.CanSignInAsync(mapped))
                {
                    return await RefuseAsync(new Refusal(mapped, "the user is disabled", InvalidCredentials()), userName, cancellationToken);
                }

                if (await users.IsLockedOutAsync(mapped))
                {
                    return await RefuseAsync(new Refusal(mapped, "locked out after too many failed attempts", LockedOut()), userName, cancellationToken);
                }
            }

            if (result is { Outcome: LdapOutcome.Success, Entry: { } entry })
            {
                var (signedIn, refusal) = await CompleteAsync(userName, entry, cancellationToken);
                return signedIn ?? await RefuseAsync(refusal!, userName, cancellationToken);
            }

            // Not linked yet: the user still has their TellTail password.
            if (linkable)
            {
                return null;
            }

            if (result.Outcome == LdapOutcome.Unavailable)
            {
                var unavailable = TypedResults.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable, title: "Can’t reach the directory to check the password. Try again later.");
                return await RefuseAsync(new Refusal(local, "the directory is unavailable", unavailable), userName, cancellationToken);
            }

            // The password wasn't judged (the directory was busy, unwilling, ...): answered as a wrong one, but not counted
            // toward the lockout, or a directory incident would lock every user out.
            if (result.Outcome == LdapOutcome.Refused)
            {
                return await RefuseAsync(new Refusal(mapped ?? local, "the directory refused the bind", InvalidCredentials()), userName, cancellationToken);
            }

            // MayBindAsync said no, so no bind was sent: the user was disabled or locked out while the directory searched
            // (else the checks above would have refused them). Not counted either.
            if (result.Outcome == LdapOutcome.NotAllowed)
            {
                return await RefuseAsync(
                    new Refusal(mapped ?? local, "the user may not sign in (checked before the bind)", InvalidCredentials()), userName, cancellationToken);
            }

            var reason = result.Outcome switch
            {
                _ when holdsNul => "password holds a NUL character",
                LdapOutcome.UnknownUser => "unknown user",
                LdapOutcome.Ambiguous => "several directory entries match the user name",
                _ => "wrong password",
            };

            // Failed attempts lock a linked user out as they would a local one (before the directory locks its account):
            // the user the entry is linked to, whichever of its names (uid, mail, ...) was typed.
            var failing = mapped ?? (linked ? local : null);
            if (failing is not null)
            {
                if (!await users.IsLockedOutAsync(failing))
                {
                    ExternalSignIn.Succeeded(logger, "LDAP", await users.AccessFailedAsync(failing), "count a failed attempt of");
                }

                if (await users.IsLockedOutAsync(failing))
                {
                    return await RefuseAsync(new Refusal(failing, $"{reason}; locked out after too many failed attempts", LockedOut()), userName, cancellationToken);
                }
            }

            return await RefuseAsync(new Refusal(failing ?? local, reason, InvalidCredentials()), userName, cancellationToken);
        }

        /// <summary>
        /// Whether the directory may check the password of entry <paramref name="id"/>: not when it is linked to a
        /// disabled or locked-out user. The directory calls this on its own thread, which can outlive the request (after
        /// a timeout or cancellation), so it uses a scope of its own and never the request's DbContext.
        /// </summary>
        private async Task<bool> MayBindAsync(string id, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var scopedUsers = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
            var scopedSignIn = scope.ServiceProvider.GetRequiredService<SignInManager<TellTailUser>>();
            var user = await scopedUsers.FindByLoginAsync(LoginProvider, id);
            return user is null || (await scopedSignIn.CanSignInAsync(user) && !await scopedUsers.IsLockedOutAsync(user));
        }

        /// <summary>
        /// Finds, links or creates the user for a directory account that signed in, applies the mapped role and signs in;
        /// or why not (with every change rolled back).
        /// </summary>
        private async Task<(IResult? SignedIn, Refusal? Refusal)> CompleteAsync(string userName, LdapEntry entry, CancellationToken cancellationToken)
        {
            var login = new UserLoginInfo(LoginProvider, entry.Id, "LDAP");
            var mappedRole = Options.Roles.Count == 0
                ? null
                : ExternalSignIn.HighestRole(Options.Roles, group => entry.Groups.Any(dn => LdapFilter.GroupMatches(group, dn))) ?? Options.DefaultRole;

            await using var held = await gate.EnterAsync(db, cancellationToken);

            var user = await users.FindByLoginAsync(LoginProvider, entry.Id);
            if (user is null)
            {
                // Sanitized for a new user's name only: linking compares the directory's own user name as is, or ADMIN$
                // (a computer account) would link to the local admin.
                var name = ExternalSignIn.UserNameFrom(users, entry.UserName ?? userName);
                user = await users.FindByNameAsync(name);
                if (user is not null)
                {
                    if (!NamesMatch(entry, user) || !await IsLinkableAsync(user, await users.GetLoginsAsync(user)))
                    {
                        logger.LogWarning(
                            "LDAP sign-in refused for {Dn} ({DirectoryUserName}): TellTail user {UserName} exists and isn't linked to that directory account"
                            + " (only a user with the same name, no other sign-in, not an Admin, and with {Setting}=true is linked)",
                            entry.DistinguishedName,
                            entry.UserName,
                            user.UserName,
                            $"{LdapOptions.SectionName}:LinkLocalUsers");
                        return (null, new Refusal(user, "a user with that name exists and isn't linked to this directory account", NoAccess()));
                    }

                    if (!await LinkAsync(user, login, cancellationToken))
                    {
                        return (null, new Refusal(user, "couldn't link the user", NoAccess()));
                    }
                }
                else if (!Options.AutoProvision)
                {
                    logger.LogInformation("LDAP sign-in refused for {Dn}: unknown user and auto-provisioning is off", entry.DistinguishedName);
                    return (null, new Refusal(null, "unknown user and auto-provisioning is off", NoAccess()));
                }
                else if (mappedRole is null && Options.Roles.Count > 0)
                {
                    logger.LogInformation("LDAP sign-in refused for {Dn}: no group grants a role", entry.DistinguishedName);
                    return (null, new Refusal(null, "no group grants a role", NoAccess()));
                }
                else
                {
                    var role = mappedRole ?? Options.DefaultRole!;
                    user = await CreateAsync(name, entry, login, role);
                    if (user is null)
                    {
                        return (null, new Refusal(null, "couldn't create the user", NoAccess()));
                    }

                    await audit.RecordAsync(
                        AuditActions.UserCreate, UserEndpoints.Target(user), $"Role: {role}; auto-provisioned", actor: Mapping, cancellationToken: cancellationToken);
                }
            }

            // Checked before (as the typed name's user or the entry's), unless it changed since.
            if (!await signIn.CanSignInAsync(user))
            {
                return (null, new Refusal(user, "the user is disabled", InvalidCredentials()));
            }

            if (await users.IsLockedOutAsync(user))
            {
                return (null, new Refusal(user, "locked out after too many failed attempts", LockedOut()));
            }

            if (Options.Roles.Count > 0)
            {
                if (mappedRole is null)
                {
                    logger.LogInformation("LDAP sign-in refused for {UserName}: no group grants a role", user.UserName);
                    return (null, new Refusal(user, "no group grants a role", NoAccess()));
                }

                if (!await ExternalSignIn.ApplyRoleAsync(users, db, audit, logger, Mapping, "LDAP", user, mappedRole, cancellationToken))
                {
                    return (null, new Refusal(user, "couldn't apply the mapped role", NoAccess()));
                }
            }

            // A user Windows sign-in (with LdapGroups) shares keeps the SIDs it recorded: the directory doesn't list them.
            await ExternalSignIn.ApplyGroupsAsync(
                db, audit, logger, time, Mapping, "LDAP", user, entry.Groups, Options.Roles.Values.SelectMany(v => v), cancellationToken, keep: PolicyGroups.IsSid);

            if (user.AccessFailedCount > 0
                && !ExternalSignIn.Succeeded(logger, "LDAP", await users.ResetAccessFailedCountAsync(user), "reset the failed attempts of"))
            {
                return (null, new Refusal(user, "couldn't update the user", NoAccess()));
            }

            await audit.RecordAsync(AuditActions.Login, details: "LDAP", actor: UserEndpoints.Actor(user), cancellationToken: cancellationToken);
            await held.CommitAsync(cancellationToken);
            await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: Scheme);
            var current = Role.All.FirstOrDefault((await users.GetRolesAsync(user)).Contains);
            return (TypedResults.Ok(await AuthEndpoints.SignedInAsync(user, current, policies, cancellationToken)), null);
        }

        /// <summary>
        /// Whether the directory account's user name is the local user's, for linking: its only value of
        /// <see cref="LdapOptions.UserNameAttribute"/> (an entry with <c>uid: alice</c> and <c>uid: mallory</c> is neither),
        /// untrimmed, equal ignoring case.
        /// </summary>
        private static bool NamesMatch(LdapEntry entry, TellTailUser user)
        {
            // ASCII only: ignoring case folds some other letters onto ASCII ones (the dotless ı upper-cases to I), so
            // "admın" would match "admin" whatever characters user names may otherwise hold.
            return entry.UserNameValues is [var only]
                && Ascii.IsValid(only)
                && string.Equals(only, user.UserName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Whether <see cref="LdapOptions.LinkLocalUsers"/> may link this local user (with these external logins) to a
        /// directory account of the same name: not one with single sign-on or LDAP already, and never an Admin, whom a
        /// directory account would otherwise take over.
        /// </summary>
        private async Task<bool> IsLinkableAsync(TellTailUser user, IList<UserLoginInfo> logins) =>
            Options.LinkLocalUsers && logins.Count == 0 && !await users.IsInRoleAsync(user, Role.Admin);

        /// <summary>Links a local user to the directory account and removes their TellTail password.</summary>
        private async Task<bool> LinkAsync(TellTailUser user, UserLoginInfo login, CancellationToken cancellationToken)
        {
            if (!ExternalSignIn.Succeeded(logger, "LDAP", await users.AddLoginAsync(user, login), "link")
                || (await users.HasPasswordAsync(user) && !ExternalSignIn.Succeeded(logger, "LDAP", await users.RemovePasswordAsync(user), "link")))
            {
                return false;
            }

            logger.LogInformation("Linked directory account {Id} to user {UserName} by user name", login.ProviderKey, user.UserName);
            await audit.RecordAsync(
                AuditActions.UserLink,
                UserEndpoints.Target(user),
                "Linked to a directory account by user name; password removed",
                actor: Mapping,
                cancellationToken: cancellationToken);
            return true;
        }

        private async Task<TellTailUser?> CreateAsync(string name, LdapEntry entry, UserLoginInfo login, string role)
        {
            var user = new TellTailUser(name) { Email = entry.Email };
            var ok = ExternalSignIn.Succeeded(logger, "LDAP", await users.CreateAsync(user), "create")
                && ExternalSignIn.Succeeded(logger, "LDAP", await users.AddToRoleAsync(user, role), "create")
                && ExternalSignIn.Succeeded(logger, "LDAP", await users.AddLoginAsync(user, login), "create");
            if (ok)
            {
                logger.LogInformation("Created user {UserName} ({Role}) for directory account {Dn}", user.UserName, role, entry.DistinguishedName);
            }

            return ok ? user : null;
        }

        /// <summary>Records a refused sign-in (once whatever it changed was rolled back) and returns its response.</summary>
        private async Task<IResult> RefuseAsync(Refusal refusal, string userName, CancellationToken cancellationToken)
        {
            // Don't let the audit save write what a refused attempt left tracked.
            db.ChangeTracker.Clear();
            var actor = refusal.User is { } user ? UserEndpoints.Actor(user) : new AuditActor(AuditActorType.Anonymous, null, userName);
            await audit.RecordAsync(
                AuditActions.Login, details: $"LDAP: {refusal.Reason}", outcome: AuditOutcome.Failure, actor: actor, cancellationToken: cancellationToken);
            return refusal.Response;
        }

        private static IResult InvalidCredentials() =>
            TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid user name or password.");

        private static IResult LockedOut() =>
            TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Too many failed sign-in attempts. Try again in a few minutes.");

        /// <summary>The directory accepted the password but TellTail doesn't let the account in.</summary>
        private static IResult NoAccess() =>
            TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Your account can’t sign in to TellTail. Ask an admin for access.");

        /// <summary>Why a sign-in was refused, the user it concerned (if known) and the response.</summary>
        private sealed record Refusal(TellTailUser? User, string Reason, IResult Response);
    }
}
