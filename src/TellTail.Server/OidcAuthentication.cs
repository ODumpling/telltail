using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>OIDC sign-in settings, the <c>Auth:Oidc</c> configuration section. Turned on by setting <see cref="Authority"/>.</summary>
public sealed class OidcOptions
{
    public const string SectionName = "Auth:Oidc";

    /// <summary>Issuer URL of the identity provider (its discovery document lives below it).</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>Optional: public clients rely on PKCE alone.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Space-separated scopes requested.</summary>
    public string Scope { get; set; } = "openid profile email";

    /// <summary>Redirect URI path registered at the provider.</summary>
    public string CallbackPath { get; set; } = "/api/auth/oidc/callback";

    /// <summary>Shown on the login page as "Sign in with ...".</summary>
    public string DisplayName { get; set; } = "single sign-on";

    /// <summary>Only for a provider on plain HTTP in local testing.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;

    /// <summary>Create unknown users on their first sign-in, with the mapped role or <see cref="DefaultRole"/>. Off: only existing (or linked) users sign in.</summary>
    public bool AutoProvision { get; set; }

    public string DefaultRole { get; set; } = Role.Viewer;

    /// <summary>Claim holding the user's groups or roles, matched against <see cref="Roles"/>.</summary>
    public string RoleClaim { get; set; } = "groups";

    /// <summary>
    /// Role → claim values granting it, e.g. <c>Admin: ["telltail-admins"]</c>. When set, the provider owns the role of
    /// users who sign in with it: every sign-in applies the highest matching role, or <see cref="DefaultRole"/> if none
    /// matches (except demoting the last enabled Admin).
    /// </summary>
    public Dictionary<string, string[]> Roles { get; set; } = [];

    public bool Enabled => !string.IsNullOrWhiteSpace(Authority);
}

/// <summary>
/// Sign-in with an OpenID Connect provider (authorization code + PKCE). Each provider identity (issuer + <c>sub</c>) maps
/// onto an Identity user through an external login, so roles, disabling and sessions work as for local users. An unknown
/// identity is linked to a local user (one without an external login yet) whose email or user name equals its
/// <em>verified</em> email, otherwise created if allowed, otherwise refused.
/// </summary>
public static class OidcAuthentication
{
    public const string Scheme = "oidc";

    public const string LoginPath = $"{AuthEndpoints.Path}/oidc/login";

    public static void AddOidc(this AuthenticationBuilder authentication, IConfiguration configuration, IServiceCollection services)
    {
        var options = configuration.GetSection(OidcOptions.SectionName).Get<OidcOptions>() ?? new OidcOptions();
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        if (!options.Enabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(options.ClientId))
        {
            throw new InvalidOperationException($"{OidcOptions.SectionName}:ClientId is required when {OidcOptions.SectionName}:Authority is set.");
        }

        if (Role.Normalize(options.DefaultRole) is not { } defaultRole)
        {
            throw new InvalidOperationException($"{OidcOptions.SectionName}:DefaultRole must be one of {string.Join(", ", Role.All)}.");
        }

        options.DefaultRole = defaultRole;
        ExternalSignIn.ValidateRoles(OidcOptions.SectionName, options.Roles);

        services.AddScoped<OidcSignIn>();
        var secure = HttpsRequirement.RequiresHttps(configuration) ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        authentication.AddOpenIdConnect(Scheme, options.DisplayName, oidc =>
        {
            oidc.Authority = options.Authority;
            oidc.ClientId = options.ClientId;
            oidc.ClientSecret = string.IsNullOrEmpty(options.ClientSecret) ? null : options.ClientSecret;
            oidc.CallbackPath = options.CallbackPath;

            // No provider-initiated sign-out: don't reserve its paths.
            oidc.RemoteSignOutPath = default;
            oidc.SignedOutCallbackPath = default;
            oidc.RequireHttpsMetadata = options.RequireHttpsMetadata;
            oidc.ResponseType = OpenIdConnectResponseType.Code;
            oidc.UsePkce = true;

            // The provider redirects back with a top-level GET, which carries SameSite=Lax cookies (a form POST would
            // need SameSite=None). The sign-in cookie itself stays Strict: the callback only sets it.
            oidc.ResponseMode = OpenIdConnectResponseMode.Query;
            oidc.CorrelationCookie.SameSite = SameSiteMode.Lax;
            oidc.CorrelationCookie.SecurePolicy = secure;
            oidc.NonceCookie.SameSite = SameSiteMode.Lax;
            oidc.NonceCookie.SecurePolicy = secure;

            oidc.Scope.Clear();
            foreach (var scope in options.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                oidc.Scope.Add(scope);
            }

            oidc.MapInboundClaims = false;
            oidc.SaveTokens = false;

            // Required by the handler; unused because sign-in completes in OnTicketReceived.
            oidc.SignInScheme = IdentityConstants.ExternalScheme;
            oidc.Events = new OpenIdConnectEvents
            {
                OnTicketReceived = async context =>
                {
                    var signIn = context.HttpContext.RequestServices.GetRequiredService<OidcSignIn>();
                    var signedIn = await signIn.SignInAsync(context.Principal!, context.HttpContext.RequestAborted);
                    context.HandleResponse();
                    context.Response.Redirect(signedIn ? SafeRedirect(context.ReturnUri) : "/login?error=denied");
                },
                OnRemoteFailure = context =>
                {
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(typeof(OidcAuthentication))
                        .LogWarning(context.Failure, "OIDC sign-in failed");
                    context.HandleResponse();
                    context.Response.Redirect("/login?error=failed");
                    return Task.CompletedTask;
                },
            };
        });
    }

    /// <summary>Only same-app paths are followed after sign-in; anything else goes to Events.</summary>
    public static string SafeRedirect(string? target) =>
        target is ['/', _, ..] && RedirectHttpResult.IsLocalUrl(target) && !target.StartsWith(AuthEndpoints.Path, StringComparison.OrdinalIgnoreCase)
            ? target
            : "/events";

    /// <summary>Matches, links or creates the user behind a validated provider identity and signs them in.</summary>
    internal sealed class OidcSignIn(
        UserManager<TellTailUser> users,
        SignInManager<TellTailUser> signIn,
        MetadataDbContext db,
        UserAuthentication.UserGate gate,
        IAuditLog audit,
        Microsoft.Extensions.Options.IOptions<OidcOptions> options,
        TimeProvider time,
        ILogger<OidcSignIn> logger)
    {
        /// <summary>Actor of changes the provider drives (provisioning, linking, role mapping) rather than an Admin.</summary>
        private static readonly AuditActor Mapping = AuditActor.System("single sign-on");

        private OidcOptions Options => options.Value;

        /// <summary>Signs in, auditing the sign-in and any user changes it made, or why it was refused.</summary>
        public async Task<bool> SignInAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
        {
            var (user, refusal) = await SignInCoreAsync(principal, cancellationToken);
            if (refusal is null)
            {
                return true;
            }

            // Whatever a refused attempt left tracked was rolled back; don't let the audit save write it.
            db.ChangeTracker.Clear();
            var actor = user is not null
                ? UserEndpoints.Actor(user)
                : new AuditActor(AuditActorType.Anonymous, null, VerifiedEmail(principal) ?? principal.FindFirst("preferred_username")?.Value ?? principal.FindFirst("sub")?.Value);
            await audit.RecordAsync(
                AuditActions.Login, details: $"Single sign-on refused: {refusal}", outcome: AuditOutcome.Failure, actor: actor, cancellationToken: cancellationToken);
            return false;
        }

        /// <summary>The signed-in user and null, or the refusal reason (and the matched user, if any).</summary>
        private async Task<(TellTailUser? User, string? Refusal)> SignInCoreAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
        {
            if (principal.FindFirst("sub") is not { Value.Length: > 0 } sub)
            {
                logger.LogWarning("OIDC sign-in refused: the ID token has no sub claim");
                return (null, "the ID token has no sub claim");
            }

            // The issuer scopes sub: the same sub from another provider is another person.
            var login = new UserLoginInfo(sub.Issuer, sub.Value, Options.DisplayName);
            var mappedRole = Options.Roles.Count == 0 ? null : MapRole(principal) ?? Options.DefaultRole;

            await using var held = await gate.EnterAsync(db, cancellationToken);

            if (!await users.Users.AnyAsync(cancellationToken))
            {
                logger.LogWarning("OIDC sign-in refused: finish setup (create the first admin) first");
                return (null, "setup isn't complete");
            }

            var user = await users.FindByLoginAsync(login.LoginProvider, login.ProviderKey);
            var linked = user is not null;
            if (user is null && VerifiedEmail(principal) is { } email && await FindLinkableAsync(email, cancellationToken) is { } local)
            {
                user = local;
            }

            if (user is not null && (!await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user)))
            {
                logger.LogInformation("OIDC sign-in refused for {UserName}: the user is disabled or locked out", user.UserName);
                return (user, "the user is disabled or locked out");
            }

            if (user is null)
            {
                if (!Options.AutoProvision)
                {
                    logger.LogInformation("OIDC sign-in refused for {Subject}: unknown user and auto-provisioning is off", sub.Value);
                    return (null, "unknown user and auto-provisioning is off");
                }

                var role = mappedRole ?? Options.DefaultRole;
                user = await CreateAsync(principal, login, role);
                if (user is null)
                {
                    return (null, "couldn't create the user");
                }

                await audit.RecordAsync(
                    AuditActions.UserCreate, UserEndpoints.Target(user), $"Role: {role}; auto-provisioned", actor: Mapping, cancellationToken: cancellationToken);
            }
            else
            {
                if (!linked && !Succeeded(await users.AddLoginAsync(user, login), "link"))
                {
                    return (user, "couldn't link the identity");
                }

                if (!linked)
                {
                    logger.LogInformation("Linked OIDC identity {Subject} to user {UserName} by verified email", sub.Value, user.UserName);
                    await audit.RecordAsync(
                        AuditActions.UserLink, UserEndpoints.Target(user), "Linked by verified email", actor: Mapping, cancellationToken: cancellationToken);
                }

                if (mappedRole is not null && !await ApplyRoleAsync(user, mappedRole, cancellationToken))
                {
                    return (user, "couldn't apply the mapped role");
                }
            }

            // Every value of the role claim, mapped or not: access policies may list any of them. Not when the provider
            // left them out (too many to put in the token): the groups of the sign-in before stay, as known as they were.
            if (GroupsOmitted(principal))
            {
                logger.LogWarning(
                    "OIDC sign-in of {UserName}: the identity provider left the {Claim} claim out of the token (too many groups) and points elsewhere for them;"
                    + " the user's groups stay as recorded before (none yet: while an access policy lists groups, they read nothing). Have it send only the groups TellTail needs",
                    user.UserName,
                    Options.RoleClaim);
            }
            else
            {
                await ExternalSignIn.ApplyGroupsAsync(
                    db,
                    audit,
                    logger,
                    time,
                    Mapping,
                    "OIDC",
                    user,
                    principal.FindAll(Options.RoleClaim).Select(c => c.Value),
                    Options.Roles.Values.SelectMany(v => v),
                    cancellationToken);
            }

            await audit.RecordAsync(AuditActions.Login, details: "Single sign-on", actor: UserEndpoints.Actor(user), cancellationToken: cancellationToken);
            await held.CommitAsync(cancellationToken);
            await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: Scheme);
            return (user, null);
        }

        /// <summary>The highest role whose configured claim values the principal carries, or null.</summary>
        private string? MapRole(ClaimsPrincipal principal)
        {
            var values = principal.FindAll(Options.RoleClaim).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
            return values.Count == 0 ? null : ExternalSignIn.HighestRole(Options.Roles, values.Contains);
        }

        /// <summary>
        /// Whether the provider left the role claim out of the token for having too many values (group overage): a
        /// distributed claim for it (<c>_claim_names</c>), or, when it is the <c>groups</c> claim, Microsoft Entra ID's
        /// <c>hasgroups</c> or <c>groups.link</c> (which say nothing of another, such as <c>roles</c>).
        /// </summary>
        private bool GroupsOmitted(ClaimsPrincipal principal)
        {
            if (Options.RoleClaim == "groups"
                && principal.HasClaim(c => c.Type is "hasgroups" or "groups.link" || c.Type.EndsWith("/claims/groups.link", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (principal.FindFirst("_claim_names")?.Value is not { Length: > 0 } names)
            {
                return false;
            }

            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(names);
                return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && json.RootElement.TryGetProperty(Options.RoleClaim, out _);
            }
            catch (System.Text.Json.JsonException)
            {
                // Unreadable: assume the worst rather than record no groups.
                return true;
            }
        }

        private static string? VerifiedEmail(ClaimsPrincipal principal) =>
            principal.FindFirst("email")?.Value is { Length: > 0 } email
            && string.Equals(principal.FindFirst("email_verified")?.Value, "true", StringComparison.OrdinalIgnoreCase)
                ? email.Trim()
                : null;

        /// <summary>The single local user (no external login) whose email or user name is <paramref name="email"/>.</summary>
        private async Task<TellTailUser?> FindLinkableAsync(string email, CancellationToken cancellationToken)
        {
            var normalized = users.NormalizeEmail(email);
            var normalizedName = users.NormalizeName(email);
            var matches = await db.Users
                .Where(u => (u.NormalizedEmail == normalized || u.NormalizedUserName == normalizedName) && !db.UserLogins.Any(l => l.UserId == u.Id))
                .OrderBy(u => u.Id)
                .Take(2)
                .ToListAsync(cancellationToken);
            return matches.Count == 1 ? matches[0] : null;
        }

        private async Task<TellTailUser?> CreateAsync(ClaimsPrincipal principal, UserLoginInfo login, string role)
        {
            var email = VerifiedEmail(principal);
            var baseName = ExternalSignIn.UserNameFrom(users, email ?? principal.FindFirst("preferred_username")?.Value ?? login.ProviderKey);
            var userName = baseName;
            for (var suffix = 2; await users.FindByNameAsync(userName) is not null; suffix++)
            {
                userName = $"{baseName}-{suffix}";
            }

            var user = new TellTailUser(userName) { Email = email, EmailConfirmed = email is not null };
            var ok = Succeeded(await users.CreateAsync(user), "create")
                && Succeeded(await users.AddToRoleAsync(user, role), "create")
                && Succeeded(await users.AddLoginAsync(user, login), "create");
            if (ok)
            {
                logger.LogInformation("Created user {UserName} ({Role}) for OIDC identity {Subject}", user.UserName, role, login.ProviderKey);
            }

            return ok ? user : null;
        }

        private Task<bool> ApplyRoleAsync(TellTailUser user, string role, CancellationToken cancellationToken) =>
            ExternalSignIn.ApplyRoleAsync(users, db, audit, logger, Mapping, "OIDC", user, role, cancellationToken);

        private bool Succeeded(IdentityResult result, string action) => ExternalSignIn.Succeeded(logger, "OIDC", result, action);
    }
}
