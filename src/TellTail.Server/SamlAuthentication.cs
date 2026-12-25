using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// SP-initiated SAML 2.0 sign-in (<see cref="SamlServiceProvider"/>). Each identity provider identity (its entity ID +
/// the NameID) maps onto an Identity user through an external login, like OIDC and LDAP, so roles, disabling and
/// sessions work as for local users.
/// <para>
/// The flow: <see cref="LoginPath"/> sends the browser to the identity provider with a sign-in request and sets a
/// state cookie for that request (SameSite=Lax, HttpOnly, protected and time-limited). The identity provider posts the
/// response cross-site to <see cref="AcsPath"/>, where browsers send no Lax cookie: the response is validated there, its
/// assertion ID recorded (no replay) and the validated identity handed, protected and good for two minutes, to
/// <see cref="CompletePath"/> by a redirect: a top-level GET, which does carry the Lax state cookie. Only there, when the
/// state cookie is the one for the request the response answers (<c>InResponseTo</c>), is the user signed in, so a
/// response obtained elsewhere (login CSRF) or for another browser's request can't sign this browser in.
/// </para>
/// </summary>
public static class SamlAuthentication
{
    /// <summary>The sign-in's authentication method (the <c>amr</c> claim).</summary>
    public const string Scheme = "saml";

    public const string BasePath = $"{AuthEndpoints.Path}/saml";

    public const string LoginPath = $"{BasePath}/login";

    /// <summary>The assertion consumer service: the identity provider posts its responses here (HTTP-POST binding).</summary>
    public const string AcsPath = $"{BasePath}/acs";

    public const string CompletePath = $"{BasePath}/complete";

    public const string MetadataPath = $"{BasePath}/metadata";

    /// <summary>Largest assertion consumer request body taken (form-encoded, so the response's base64 may grow).</summary>
    internal const long MaxFormBytes = 3L * SamlServiceProvider.MaxResponseLength;

    /// <summary>
    /// Most sign-ins a browser may have started and not finished (one state cookie each, for parallel tabs). Starting one
    /// more drops the oldest, so repeated clicks can't grow the cookies past the request header limit.
    /// </summary>
    internal const int MaxPendingSignIns = 5;

    /// <summary>
    /// Most bytes the state cookies may add to a request's <c>Cookie</c> header, the new one included; past it, the
    /// oldest are dropped. Far below the 8 KB of headers proxies commonly allow (nginx's default buffer), which a
    /// stuck-at-400 browser couldn't clear by starting over, as that request would be refused too.
    /// </summary>
    internal const int MaxPendingStateBytes = 4000;

    /// <summary>
    /// Longest page to go back to after sign-in, JSON-escaped as the state cookie holds it; a longer one goes to the
    /// default page instead, so each state cookie stays near 1 KB.
    /// </summary>
    internal const int MaxRedirectLength = 512;

    /// <summary>
    /// SAML sign-in's own rate limit (<see cref="ExternalSignIn.ClientLimit"/>), apart from password login's: starting sign-in and the assertion
    /// consumer each take one of <c>3 × Auth:LoginAttemptsPerMinute</c> a minute.
    /// </summary>
    internal const string RateLimit = "Saml";


    /// <summary>External login provider of users linked to the identity provider <paramref name="entityId"/>.</summary>
    public static string LoginProvider(string entityId) => $"saml:{entityId}";

    public static void AddSaml(this IHostApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(SamlOptions.SectionName).Get<SamlOptions>() ?? new SamlOptions();
        builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
        if (!options.Enabled)
        {
            return;
        }

        SamlOptions.Validate(options, builder.Environment.ContentRootPath);

        // No retries (the service defaults add them to every client): the fetch timeout is the whole budget, and a
        // failed fetch waits for SamlIdentityProvider.RetryAfterFailure rather than hammering the identity provider.
#pragma warning disable EXTEXP0001 // Experimental, but the documented way to opt one client out of the defaults.
        builder.Services.AddHttpClient(SamlIdentityProvider.HttpClientName).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        builder.Services.AddSingleton<SamlIdentityProvider>();
        builder.Services.AddSingleton<SamlServiceProvider>();
        builder.Services.AddScoped<SamlReplayGuard>();
        builder.Services.AddScoped<SamlSignIn>();
        builder.Services.AddHostedService<SettingsWarnings>();

        var auth = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        var perMinute = 3 * Math.Max(1, auth.LoginAttemptsPerMinute);
        builder.Services.Configure<RateLimiterOptions>(limiter => limiter.AddPolicy(RateLimit, new ExternalSignIn.BrowserRateLimit(RateLimit, perMinute)));
    }

    /// <summary>
    /// Maps the SAML endpoints under <c>/api/auth/saml</c> (only when SAML is on). All are anonymous: they run before
    /// anyone is signed in. The assertion consumer is exempt from the CSRF header (<see cref="IsAssertionConsumer"/>),
    /// since the identity provider's page posts to it cross-site; the state cookie binds it to the browser instead.
    /// </summary>
    internal static void MapSamlEndpoints(this RouteGroupBuilder auth)
    {
        // Anonymous: the browser has no session yet. Under SAML's rate limit, like the assertion consumer: each start
        // costs a request to the identity provider (and, while its metadata is due, a fetch).
        auth.MapGet("/saml/login", Login).WithName("SamlLogin").RequireRateLimiting(RateLimit);

        // Anonymous: the identity provider's page posts the response here from another site; the response's signature
        // and the browser's state cookie (checked at /complete) authenticate it.
        auth.MapPost("/saml/acs", AssertionConsumer).WithName("SamlAssertionConsumer").RequireRateLimiting(RateLimit);

        // Anonymous: completes the sign-in for a validated response, with the browser's state cookie. Not rate limited:
        // it does nothing without a ticket the (rate-limited) assertion consumer issued.
        auth.MapGet("/saml/complete", Complete).WithName("SamlComplete");

        // Anonymous: identity provider admins (and the identity provider itself) read it to register TellTail; it holds
        // only public values (entity ID, assertion consumer URL, public certificate).
        auth.MapGet("/saml/metadata", Metadata).WithName("SamlMetadata");
    }

    /// <summary>
    /// The one request exempt from the CSRF header besides ingest: a POST to the assertion consumer while SAML is on.
    /// It never uses the sign-in cookie, and can't sign a browser in without that browser's state cookie.
    /// </summary>
    internal static bool IsAssertionConsumer(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method)
        && http.Request.Path.Equals(AcsPath, StringComparison.OrdinalIgnoreCase)
        && http.RequestServices.GetService<IOptions<SamlOptions>>()?.Value.Enabled == true;

    /// <summary>Starts SAML sign-in: sets the request's state cookie and redirects to the identity provider.</summary>
    private static async Task<IResult> Login(string? redirect, HttpContext http, SamlServiceProvider saml, CancellationToken cancellationToken)
    {
        NoStore(http);
        try
        {
            var (location, requestId) = await saml.CreateRequestAsync(cancellationToken);
            var name = SamlServiceProvider.StateCookiePrefix + requestId;
            var value = saml.ProtectState(requestId, StateRedirect(redirect));
            DropOldestStates(http, saml, CookieBytes(name, value));

            var options = StateCookie(http);
            options.MaxAge = SamlServiceProvider.StateLifetime;
            http.Response.Cookies.Append(name, value, options);
            return TypedResults.Redirect(location.AbsoluteUri);
        }
        catch (SamlUnavailableException)
        {
            return TypedResults.Redirect("/login?error=failed");
        }
    }

    /// <summary>
    /// Deletes the browser's state cookies that a new one of <paramref name="adding"/> bytes would take past
    /// <see cref="MaxPendingSignIns"/> or <see cref="MaxPendingStateBytes"/>: unreadable and expired ones first, then
    /// the oldest. So the latest sign-ins (tabs) keep working, and the <c>Cookie</c> header stays bounded.
    /// </summary>
    private static void DropOldestStates(HttpContext http, SamlServiceProvider saml, int adding)
    {
        var pending = http.Request.Cookies
            .Where(c => c.Key.StartsWith(SamlServiceProvider.StateCookiePrefix, StringComparison.Ordinal))
            .Select(c => (c.Key, Bytes: CookieBytes(c.Key, c.Value), Expires: saml.StateExpiry(c.Value)))
            .OrderBy(c => c.Expires ?? DateTimeOffset.MinValue)
            .ToList();
        var count = pending.Count + 1;
        var bytes = pending.Sum(c => c.Bytes) + adding;
        foreach (var (key, size, expires) in pending)
        {
            if (expires is not null && count <= MaxPendingSignIns && bytes <= MaxPendingStateBytes)
            {
                break;
            }

            http.Response.Cookies.Delete(key, StateCookie(http));
            count--;
            bytes -= size;
        }
    }

    /// <summary>What a cookie adds to the <c>Cookie</c> header: <c>name=value; </c>.</summary>
    private static int CookieBytes(string name, string value) => name.Length + value.Length + 3;

    /// <summary>Where to go after sign-in: a same-app path (<see cref="OidcAuthentication.SafeRedirect"/>) of at most <see cref="MaxRedirectLength"/>.</summary>
    internal static string StateRedirect(string? redirect)
    {
        var safe = OidcAuthentication.SafeRedirect(redirect);
        return JsonEncodedText.Encode(safe).EncodedUtf8Bytes.Length <= MaxRedirectLength ? safe : OidcAuthentication.SafeRedirect(null);
    }

    /// <summary>
    /// Validates the identity provider's response and hands the identity to <see cref="CompletePath"/>; refused
    /// responses are audited and go back to the login page.
    /// </summary>
    private static async Task<IResult> AssertionConsumer(
        HttpContext http,
        SamlServiceProvider saml,
        SamlReplayGuard replays,
        IAuditLog audit,
        MetadataDbContext db,
        IOptions<SamlOptions> options,
        ILogger<SamlServiceProvider> logger,
        CancellationToken cancellationToken)
    {
        NoStore(http);
        if (await ReadResponseAsync(http, cancellationToken) is not { } samlResponse)
        {
            return await RefuseAsync(audit, null, "no SAMLResponse, or too large", cancellationToken);
        }

        SamlValidation validation;
        try
        {
            validation = await saml.ValidateAsync(samlResponse, cancellationToken);
        }
        catch (SamlUnavailableException)
        {
            return await RefuseAsync(audit, null, "the identity provider's metadata can't be fetched", cancellationToken);
        }

        if (validation is not { Identity: { } identity, AssertionId: { } assertionId })
        {
            return await RefuseAsync(audit, null, validation.Refusal ?? "invalid response", cancellationToken);
        }

        if (!await replays.TryUseAsync("assertion", identity.Issuer, assertionId, validation.ExpiresAt, cancellationToken))
        {
            logger.LogWarning("SAML response refused: assertion {AssertionId} was used before (replayed)", assertionId);
            return await RefuseAsync(audit, identity, "the assertion was used before (replayed)", cancellationToken);
        }

        if (TicketGroupsLength(identity.Groups) > MaxTicketGroupsLength)
        {
            // Those the role mapping or a policy lists are always carried, the rest as far as they fit.
            var policyGroups = await db.AccessPolicies.AsNoTracking().Select(p => p.Groups).ToListAsync(cancellationToken);
            var kept = TicketGroups(identity.Groups, [.. options.Value.Roles.Values.SelectMany(v => v), .. policyGroups.SelectMany(g => g)]);
            logger.LogWarning(
                "SAML sign-in of {NameId}: {RoleAttribute} has {Count} values, more than the sign-in carries ({Max} characters); kept {Kept}, those the role mapping or an access policy lists first",
                identity.NameId,
                options.Value.RoleAttribute,
                identity.Groups.Length,
                MaxTicketGroupsLength,
                kept.Length);
            identity = identity with { Groups = kept };
        }

        return new SeeOther($"{CompletePath}?ticket={Uri.EscapeDataString(saml.ProtectTicket(identity))}");
    }

    /// <summary>
    /// Most characters the groups take (as JSON) in the ticket the assertion consumer hands to <see cref="CompletePath"/>
    /// in its URL, which a server or proxy may cap at 8 KB with the rest of the request line.
    /// </summary>
    internal const int MaxTicketGroupsLength = 3072;

    private static int TicketGroupsLength(IEnumerable<string> groups) => groups.Sum(g => JsonEncodedText.Encode(g).EncodedUtf8Bytes.Length + 3);

    /// <summary>
    /// The groups the ticket carries: all those <paramref name="listed"/> names (the role mapping's values and the groups
    /// policies list), so a policy never stops applying for want of room, then the others as far as they fit in
    /// <see cref="MaxTicketGroupsLength"/>, each kept in the order sent.
    /// </summary>
    internal static string[] TicketGroups(IReadOnlyList<string> groups, IReadOnlyCollection<string> listed)
    {
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var length = 0;
        foreach (var group in groups.Where(g => new PolicyGroups.Stored([g]).NamesAny(listed)))
        {
            if (kept.Add(group))
            {
                length += TicketGroupsLength([group]);
            }
        }

        foreach (var group in groups)
        {
            var size = TicketGroupsLength([group]);
            if (!kept.Contains(group) && length + size <= MaxTicketGroupsLength)
            {
                kept.Add(group);
                length += size;
            }
        }

        return [.. groups.Where(kept.Contains)];
    }

    /// <summary>Signs in the identity of a validated response, when this browser started the sign-in it answers.</summary>
    private static async Task<IResult> Complete(
        string? ticket,
        HttpContext http,
        SamlServiceProvider saml,
        SamlReplayGuard replays,
        SamlSignIn signIn,
        IAuditLog audit,
        TimeProvider time,
        ILogger<SamlServiceProvider> logger,
        CancellationToken cancellationToken)
    {
        NoStore(http);
        if (saml.ReadTicket(ticket) is not { } identity || !SamlServiceProvider.IsRequestId(identity.RequestId))
        {
            logger.LogInformation("SAML sign-in refused: the ticket from the assertion consumer is invalid or expired");
            return TypedResults.Redirect("/login?error=failed");
        }

        var cookie = SamlServiceProvider.StateCookiePrefix + identity.RequestId;
        var redirect = saml.ReadState(http.Request.Cookies[cookie], identity.RequestId);
        if (redirect is null)
        {
            // Another browser's (or nobody's) sign-in: a response someone else obtained can't sign this browser in.
            logger.LogWarning("SAML sign-in refused for {NameId}: this browser didn't start sign-in request {RequestId}", identity.NameId, identity.RequestId);
            return await RefuseAsync(audit, identity, "this browser didn't start the sign-in (no matching state cookie)", cancellationToken);
        }

        http.Response.Cookies.Delete(cookie, StateCookie(http));
        if (!await replays.TryUseAsync("request", identity.Issuer, identity.RequestId, time.GetUtcNow() + SamlServiceProvider.StateLifetime, cancellationToken))
        {
            return await RefuseAsync(audit, identity, "the sign-in request was used before", cancellationToken);
        }

        var signedIn = await signIn.SignInAsync(identity, cancellationToken);
        return TypedResults.Redirect(signedIn ? OidcAuthentication.SafeRedirect(redirect) : "/login?error=denied");
    }

    private static IResult Metadata(HttpContext http, SamlServiceProvider saml)
    {
        http.Response.Headers.CacheControl = "no-cache";
        return TypedResults.Text(saml.Metadata(), "application/samlmetadata+xml", Encoding.UTF8);
    }

    /// <summary>The posted <c>SAMLResponse</c>, or null when there is none (or one only), or it's larger than allowed.</summary>
    private static async Task<string?> ReadResponseAsync(HttpContext http, CancellationToken cancellationToken)
    {
        if (!http.Request.HasFormContentType || http.Request.ContentLength > MaxFormBytes)
        {
            return null;
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = MaxFormBytes;
        }

        try
        {
            var form = await http.Request.ReadFormAsync(
                new FormOptions
                {
                    ValueCountLimit = 8,
                    KeyLengthLimit = 64,
                    ValueLengthLimit = (int)MaxFormBytes,
                    MultipartBodyLengthLimit = MaxFormBytes,
                    BufferBodyLengthLimit = MaxFormBytes,
                },
                cancellationToken);
            return form["SAMLResponse"] is [{ Length: > 0 and <= SamlServiceProvider.MaxResponseLength } value] ? value : null;
        }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException or IOException)
        {
            return null;
        }
    }

    /// <summary>Records a refused SAML response or sign-in and sends the browser back to the login page.</summary>
    private static async Task<IResult> RefuseAsync(IAuditLog audit, SamlIdentity? identity, string reason, CancellationToken cancellationToken)
    {
        await audit.RecordAsync(
            AuditActions.Login,
            details: $"SAML refused: {reason}",
            outcome: AuditOutcome.Failure,
            actor: new AuditActor(AuditActorType.Anonymous, null, identity?.UserName ?? identity?.NameId),
            cancellationToken: cancellationToken);
        return TypedResults.Redirect("/login?error=failed");
    }

    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    /// <summary>Options of a sign-in's state cookie, the same when it is set and deleted.</summary>
    private static CookieOptions StateCookie(HttpContext http) => new()
    {
        Path = BasePath,
        HttpOnly = true,
        Secure = HttpsRequirement.RequiresHttps(http.RequestServices.GetRequiredService<IConfiguration>()) || http.Request.IsHttps,

        // Sent on the top-level GET to /complete after the identity provider's cross-site POST (Strict wouldn't be).
        SameSite = SameSiteMode.Lax,
        IsEssential = true,
    };

    /// <summary>303: the browser follows a POST's answer with a GET.</summary>
    private sealed class SeeOther(string location) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
            httpContext.Response.Headers.Location = location;
            return Task.CompletedTask;
        }
    }

    /// <summary>At startup, logs the settings that work but are risky.</summary>
    private sealed class SettingsWarnings(IOptions<SamlOptions> options, ILogger<SettingsWarnings> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            var saml = options.Value;
            if (!saml.AcsUrl.StartsWith("https://", StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "{Setting} is http://: SAML responses (and the sign-in cookie) cross the network unencrypted. Use https:// beyond local testing",
                    $"{SamlOptions.SectionName}:BaseUrl");
            }

            if (saml.AllowSha1)
            {
                logger.LogWarning("{Setting} is on: SAML responses signed with SHA-1, which can be forged with enough effort, are accepted", $"{SamlOptions.SectionName}:AllowSha1");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Matches, links or creates the user behind a validated SAML identity and signs them in.</summary>
    internal sealed class SamlSignIn(
        UserManager<TellTailUser> users,
        SignInManager<TellTailUser> signIn,
        MetadataDbContext db,
        UserAuthentication.UserGate gate,
        IAuditLog audit,
        IOptions<SamlOptions> options,
        TimeProvider time,
        ILogger<SamlSignIn> logger)
    {
        /// <summary>Actor of changes the identity provider drives (provisioning, linking, role mapping) rather than an Admin.</summary>
        private static readonly AuditActor Mapping = AuditActor.System("SAML");

        private SamlOptions Options => options.Value;

        /// <summary>Signs in, auditing the sign-in and any user changes it made, or why it was refused.</summary>
        public async Task<bool> SignInAsync(SamlIdentity identity, CancellationToken cancellationToken)
        {
            var (user, refusal) = await SignInCoreAsync(identity, cancellationToken);
            if (refusal is null)
            {
                return true;
            }

            // Whatever a refused attempt left tracked was rolled back; don't let the audit save write it.
            db.ChangeTracker.Clear();
            var actor = user is not null ? UserEndpoints.Actor(user) : new AuditActor(AuditActorType.Anonymous, null, identity.UserName ?? identity.NameId);
            await audit.RecordAsync(
                AuditActions.Login, details: $"SAML refused: {refusal}", outcome: AuditOutcome.Failure, actor: actor, cancellationToken: cancellationToken);
            return false;
        }

        /// <summary>The signed-in user and null, or the refusal reason (and the matched user, if any).</summary>
        private async Task<(TellTailUser? User, string? Refusal)> SignInCoreAsync(SamlIdentity identity, CancellationToken cancellationToken)
        {
            // The entity ID scopes the NameID: the same NameID from another identity provider is another person.
            var login = new UserLoginInfo(LoginProvider(identity.Issuer), identity.NameId, Options.DisplayName);
            var mappedRole = Options.Roles.Count == 0
                ? null
                : ExternalSignIn.HighestRole(Options.Roles, identity.Groups.Contains) ?? Options.DefaultRole;

            await using var held = await gate.EnterAsync(db, cancellationToken);

            if (!await users.Users.AnyAsync(cancellationToken))
            {
                logger.LogWarning("SAML sign-in refused: finish setup (create the first admin) first");
                return (null, "setup isn't complete");
            }

            var user = await users.FindByLoginAsync(login.LoginProvider, login.ProviderKey);
            var linked = user is not null;
            if (user is null && Options.LinkLocalUsers && identity.UserName is { } name)
            {
                user = await FindLinkableAsync(name, cancellationToken);
            }

            if (user is not null && (!await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user)))
            {
                logger.LogInformation("SAML sign-in refused for {UserName}: the user is disabled or locked out", user.UserName);
                return (user, "the user is disabled or locked out");
            }

            if (user is not null && !linked && !await LinkAsync(user, login, cancellationToken))
            {
                return (user, "couldn't link the user");
            }

            if (user is null)
            {
                if (!Options.AutoProvision)
                {
                    logger.LogInformation("SAML sign-in refused for {NameId}: unknown user and auto-provisioning is off", identity.NameId);
                    return (null, "unknown user and auto-provisioning is off");
                }

                if (mappedRole is null && Options.Roles.Count > 0)
                {
                    logger.LogInformation("SAML sign-in refused for {NameId}: no {Attribute} value grants a role", identity.NameId, Options.RoleAttribute);
                    return (null, "no attribute value grants a role");
                }

                var role = mappedRole ?? Options.DefaultRole!;
                user = await CreateAsync(identity, login, role);
                if (user is null)
                {
                    return (null, "couldn't create the user");
                }

                await audit.RecordAsync(
                    AuditActions.UserCreate, UserEndpoints.Target(user), $"Role: {role}; auto-provisioned", actor: Mapping, cancellationToken: cancellationToken);
            }
            else if (Options.Roles.Count > 0)
            {
                if (mappedRole is null)
                {
                    logger.LogInformation("SAML sign-in refused for {UserName}: no {Attribute} value grants a role", user.UserName, Options.RoleAttribute);
                    return (user, "no attribute value grants a role");
                }

                if (!await ExternalSignIn.ApplyRoleAsync(users, db, audit, logger, Mapping, "SAML", user, mappedRole, cancellationToken))
                {
                    return (user, "couldn't apply the mapped role");
                }
            }

            if (identity.GroupsOmitted)
            {
                logger.LogWarning(
                    "SAML sign-in of {UserName}: the identity provider left {Attribute} out of the assertion (too many groups) and points elsewhere for them;"
                    + " the user's groups stay as recorded before. Have it send only the groups TellTail needs",
                    user.UserName,
                    Options.RoleAttribute);
            }
            else
            {
                await ExternalSignIn.ApplyGroupsAsync(
                    db, audit, logger, time, Mapping, "SAML", user, identity.Groups, Options.Roles.Values.SelectMany(v => v), cancellationToken);
            }

            await audit.RecordAsync(AuditActions.Login, details: "SAML", actor: UserEndpoints.Actor(user), cancellationToken: cancellationToken);
            await held.CommitAsync(cancellationToken);
            await signIn.SignInAsync(user, isPersistent: false, authenticationMethod: Scheme);
            return (user, null);
        }

        /// <summary>
        /// The local user <see cref="SamlOptions.LinkLocalUsers"/> may link to an identity named <paramref name="name"/>:
        /// the one whose user name equals it exactly (ignoring ASCII case; ASCII only, nothing trimmed or dropped), with no
        /// single sign-on or LDAP login yet, and never an Admin, whom an identity provider account would otherwise take over.
        /// </summary>
        private async Task<TellTailUser?> FindLinkableAsync(string name, CancellationToken cancellationToken)
        {
            // ASCII only: ignoring case folds some other letters onto ASCII ones (the dotless ı upper-cases to I).
            if (!Ascii.IsValid(name) || await users.FindByNameAsync(name) is not { } user
                || !string.Equals(user.UserName, name, StringComparison.OrdinalIgnoreCase)
                || await db.UserLogins.AnyAsync(l => l.UserId == user.Id, cancellationToken)
                || await users.IsInRoleAsync(user, Role.Admin))
            {
                return null;
            }

            return user;
        }

        /// <summary>Links a local user to the identity and removes their TellTail password (as LDAP does): the identity provider is then their only way in.</summary>
        private async Task<bool> LinkAsync(TellTailUser user, UserLoginInfo login, CancellationToken cancellationToken)
        {
            if (!ExternalSignIn.Succeeded(logger, "SAML", await users.AddLoginAsync(user, login), "link")
                || (await users.HasPasswordAsync(user) && !ExternalSignIn.Succeeded(logger, "SAML", await users.RemovePasswordAsync(user), "link")))
            {
                return false;
            }

            logger.LogInformation("Linked SAML identity {NameId} to user {UserName} by user name", login.ProviderKey, user.UserName);
            await audit.RecordAsync(
                AuditActions.UserLink, UserEndpoints.Target(user), "Linked to a SAML identity by user name; password removed", actor: Mapping, cancellationToken: cancellationToken);
            return true;
        }

        private async Task<TellTailUser?> CreateAsync(SamlIdentity identity, UserLoginInfo login, string role)
        {
            // Named by the user name attribute when there is one, else the email (NameIDs are often opaque), else the NameID.
            var attributeName = string.IsNullOrEmpty(Options.UserNameAttribute) ? null : identity.UserName;
            var baseName = ExternalSignIn.UserNameFrom(users, attributeName ?? identity.Email ?? identity.NameId);
            var userName = baseName;
            for (var suffix = 2; await users.FindByNameAsync(userName) is not null; suffix++)
            {
                userName = $"{baseName}-{suffix}";
            }

            // The identity provider vouches for the email as much as for the rest of the assertion.
            var user = new TellTailUser(userName) { Email = identity.Email, EmailConfirmed = identity.Email is not null };
            var ok = ExternalSignIn.Succeeded(logger, "SAML", await users.CreateAsync(user), "create")
                && ExternalSignIn.Succeeded(logger, "SAML", await users.AddToRoleAsync(user, role), "create")
                && ExternalSignIn.Succeeded(logger, "SAML", await users.AddLoginAsync(user, login), "create");
            if (ok)
            {
                logger.LogInformation("Created user {UserName} ({Role}) for SAML identity {NameId}", user.UserName, role, identity.NameId);
            }

            return ok ? user : null;
        }
    }
}
