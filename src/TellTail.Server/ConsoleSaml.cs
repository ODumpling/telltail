using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// SAML 2.0 single sign-on for super-admins at their console (<c>Tenants:Console:Saml</c>, <see cref="ConsoleSamlOptions"/>),
/// as <see cref="ConsoleOidc"/> is for OpenID Connect: an identity provider of the console's own, apart from any tenant's
/// <c>Auth:Saml</c>, signs people in whose <see cref="ConsoleSamlOptions.GroupAttribute"/> holds one of
/// <see cref="ConsoleSamlOptions.SuperAdminGroups"/>, checked at every sign-in. Each identity (the identity provider's entity
/// ID + the NameID) is a <see cref="SuperAdmin"/> of its own, made at its first sign-in and never linked to one with a
/// password; it has no password, so no access tokens and no two-factor sign-in of the console's either: the identity
/// provider asks for its own second factor. The sign-in ends with the console's own session, as a password's does.
/// <para>
/// The flow is the tenants' (<see cref="SamlAuthentication"/>), on the console's host and endpoints: the response is checked
/// against the console's identity provider alone, for the console's entity ID (audience) and assertion consumer (recipient
/// and destination), so an assertion a tenant's service provider was sent is refused here. The browser's state cookie and
/// the ticket to <see cref="CompletePath"/> are protected with the console's key ring (in the registry); the assertions and
/// requests used are recorded in the registry (<see cref="ConsoleSamlMessage"/>), so none is used twice on any node.
/// </para>
/// </summary>
internal static class ConsoleSaml
{
    public const string BasePath = $"{TenantConsole.ConsolePath}/saml";

    public const string LoginPath = $"{BasePath}/login";

    /// <summary>The assertion consumer service: the identity provider posts its responses here (HTTP-POST binding).</summary>
    public const string AcsPath = $"{BasePath}/acs";

    public const string CompletePath = $"{BasePath}/complete";

    public const string MetadataPath = $"{BasePath}/metadata";

    /// <summary>
    /// Its own rate limit, as the tenants' SAML sign-in has: starting sign-in and the assertion consumer each take one of
    /// <c>3 × Auth:LoginAttemptsPerMinute</c> a minute; over it, the browser goes back to the sign-in page to say so.
    /// </summary>
    internal const string RateLimit = "ConsoleSaml";

    /// <summary>What the console's audit log says a SAML sign-in, or a super-admin it made, came from.</summary>
    private const string Method = "SAML single sign-on";

    /// <summary>Actor of the super-admins the identity provider makes rather than another super-admin.</summary>
    private static readonly AuditActor Provisioning = AuditActor.System(Method);

    /// <summary>The super-admin's issuer of a SAML identity: never the same as an OIDC issuer, even of the same provider.</summary>
    internal static string IssuerOf(string entityId) => $"saml:{entityId}";

    public static void Add(WebApplicationBuilder builder, ConsoleSamlOptions options, AuthOptions auth)
    {
        if (options.Protocol is not { } protocol)
        {
            return;
        }

        builder.Services.AddSingleton(Options.Create(protocol));

        // As the tenants' (SamlAuthentication.AddSaml): the fetch timeout is the whole budget of a metadata fetch.
#pragma warning disable EXTEXP0001 // Experimental, but the documented way to opt one client out of the defaults.
        builder.Services.AddHttpClient(SamlIdentityProvider.HttpClientName).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        builder.Services.AddSingleton<SamlIdentityProvider>();
        builder.Services.AddSingleton<SamlServiceProvider>();
        builder.Services.AddScoped<SignIn>();
        builder.Services.AddHostedService<SamlAuthentication.SettingsWarnings>();

        var perMinute = 3 * Math.Max(1, auth.LoginAttemptsPerMinute);
        builder.Services.Configure<RateLimiterOptions>(limiter => limiter.AddPolicy(RateLimit, new ExternalSignIn.BrowserRateLimit(RateLimit, perMinute)));
    }

    /// <summary>
    /// Maps the endpoints under <c>/api/console/saml</c> (only when it is on). All are anonymous: they run before anyone is
    /// signed in. The assertion consumer is exempt from the CSRF header (<see cref="IsAssertionConsumer"/>), since the identity
    /// provider's page posts to it cross-site; the state cookie binds it to the browser instead.
    /// </summary>
    public static void Map(RouteGroupBuilder console)
    {
        console.MapGet("/saml/login", Login).WithName("SuperAdminSamlLogin").AllowAnonymous().RequireRateLimiting(RateLimit);
        console.MapPost("/saml/acs", AssertionConsumer).WithName("SuperAdminSamlAssertionConsumer").AllowAnonymous().RequireRateLimiting(RateLimit);

        // Not rate limited: it does nothing without a ticket the (rate-limited) assertion consumer issued.
        console.MapGet("/saml/complete", Complete).WithName("SuperAdminSamlComplete").AllowAnonymous();

        // Public values only (entity ID, assertion consumer URL, the console's public certificate), for the identity provider.
        console.MapGet("/saml/metadata", Metadata).WithName("SuperAdminSamlMetadata").AllowAnonymous();
    }

    /// <summary>
    /// The one request to the console exempt from the CSRF header: a POST to the assertion consumer while the console's SAML
    /// is on. It never uses the session cookie, and can't sign a browser in without that browser's state cookie.
    /// </summary>
    internal static bool IsAssertionConsumer(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method)
        && http.Request.Path.Equals(AcsPath, StringComparison.OrdinalIgnoreCase)
        && http.RequestServices.GetRequiredService<TenantOptions>().Console.Saml.Protocol is not null;

    /// <summary>Starts sign-in: sets the request's state cookie and sends the browser to the identity provider.</summary>
    private static Task<IResult> Login(string? returnUrl, HttpContext http, SamlServiceProvider saml, ILogger<SamlServiceProvider> logger, CancellationToken cancellationToken) =>
        GuardedAsync(http, logger, async () =>
        {
            try
            {
                var (location, requestId) = await saml.CreateRequestAsync(cancellationToken);
                var name = SamlServiceProvider.StateCookiePrefix + requestId;
                var value = saml.ProtectState(requestId, StateRedirect(returnUrl));
                SamlAuthentication.DropOldestStates(http, saml, SamlAuthentication.CookieBytes(name, value), BasePath);

                var options = SamlAuthentication.StateCookie(http, BasePath);
                options.MaxAge = SamlServiceProvider.StateLifetime;
                http.Response.Cookies.Append(name, value, options);
                return TypedResults.Redirect(location.AbsoluteUri);
            }
            catch (SamlUnavailableException)
            {
                return TypedResults.Redirect(Failed);
            }
        });

    /// <summary>Where to go after sign-in: one of the console's pages (<see cref="ConsoleOidc.SafeRedirect"/>), short enough for the state cookie.</summary>
    internal static string StateRedirect(string? returnUrl)
    {
        var safe = ConsoleOidc.SafeRedirect(returnUrl);
        return JsonEncodedText.Encode(safe).EncodedUtf8Bytes.Length <= SamlAuthentication.MaxRedirectLength ? safe : ConsoleOidc.Home;
    }

    /// <summary>
    /// Validates the identity provider's response, records its assertion as used, and hands the identity to
    /// <see cref="CompletePath"/>; refused responses are audited and go back to the sign-in page.
    /// </summary>
    private static Task<IResult> AssertionConsumer(
        HttpContext http,
        SamlServiceProvider saml,
        TenantRegistry registry,
        SuperAdminAudit audit,
        TenantOptions tenants,
        ILogger<SamlServiceProvider> logger,
        CancellationToken cancellationToken) =>
        GuardedAsync(http, logger, async () =>
        {
            if (await SamlAuthentication.ReadResponseAsync(http, cancellationToken) is not { } samlResponse)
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

            if (!await registry.UseSamlMessageAsync(SamlReplayGuard.Key("assertion", identity.Issuer, assertionId), validation.ExpiresAt, cancellationToken))
            {
                logger.LogWarning("Super-admin SAML response refused: assertion {AssertionId} was used before (replayed)", assertionId);
                return await RefuseAsync(audit, identity, "the assertion was used before (replayed)", cancellationToken);
            }

            // The ticket keeps the super-admin groups alone: all a sign-in here asks of the groups, and few enough for its URL.
            var groups = tenants.Console.Saml.Groups;
            var ticketed = identity with { Groups = [.. identity.Groups.Where(groups.Contains)] };
            return new SamlAuthentication.SeeOther($"{CompletePath}?ticket={Uri.EscapeDataString(saml.ProtectTicket(ticketed))}");
        });

    /// <summary>Signs in the identity of a validated response, when this browser started the sign-in it answers.</summary>
    private static Task<IResult> Complete(
        string? ticket,
        HttpContext http,
        SamlServiceProvider saml,
        TenantRegistry registry,
        SignIn signIn,
        SuperAdminAudit audit,
        TimeProvider time,
        ILogger<SamlServiceProvider> logger,
        CancellationToken cancellationToken) =>
        GuardedAsync(http, logger, async () =>
        {
            if (saml.ReadTicket(ticket) is not { } identity || !SamlServiceProvider.IsRequestId(identity.RequestId))
            {
                logger.LogInformation("Super-admin SAML sign-in refused: the ticket from the assertion consumer is invalid or expired");
                return TypedResults.Redirect(Failed);
            }

            var cookie = SamlServiceProvider.StateCookiePrefix + identity.RequestId;
            var redirect = saml.ReadState(http.Request.Cookies[cookie], identity.RequestId);
            if (redirect is null)
            {
                // Another browser's (or nobody's) sign-in: a response someone else obtained can't sign this browser in.
                logger.LogWarning("Super-admin SAML sign-in refused for {NameId}: this browser didn't start sign-in request {RequestId}", identity.NameId, identity.RequestId);
                return await RefuseAsync(audit, identity, "this browser didn't start the sign-in (no matching state cookie)", cancellationToken);
            }

            http.Response.Cookies.Delete(cookie, SamlAuthentication.StateCookie(http, BasePath));
            var key = SamlReplayGuard.Key("request", identity.Issuer, identity.RequestId);
            if (!await registry.UseSamlMessageAsync(key, time.GetUtcNow() + SamlServiceProvider.StateLifetime, cancellationToken))
            {
                return await RefuseAsync(audit, identity, "the sign-in request was used before", cancellationToken);
            }

            var signedIn = await signIn.SignInAsync(http, identity, cancellationToken);
            return TypedResults.Redirect(signedIn ? ConsoleOidc.SafeRedirect(redirect) : "/login?error=denied");
        });

    private static IResult Metadata(HttpContext http, SamlServiceProvider saml)
    {
        http.Response.Headers.CacheControl = "no-cache";
        return TypedResults.Text(saml.Metadata(), "application/samlmetadata+xml", Encoding.UTF8);
    }

    private const string Failed = "/login?error=failed";

    /// <summary>
    /// Runs a step of the sign-in, never cached; one that can't be done (the registry can't be reached, say) goes back to the
    /// sign-in page to say so, not to a bare error page.
    /// </summary>
    private static async Task<IResult> GuardedAsync(HttpContext http, ILogger logger, Func<Task<IResult>> step)
    {
        SamlAuthentication.NoStore(http);
        try
        {
            return await step();
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(ex, "Super-admin SAML sign-in couldn't be completed");
            return TypedResults.Redirect(Failed);
        }
    }

    /// <summary>Records a refused response or sign-in and sends the browser back to the sign-in page.</summary>
    private static async Task<IResult> RefuseAsync(SuperAdminAudit audit, SamlIdentity? identity, string reason, CancellationToken cancellationToken)
    {
        await audit.RecordAsync(
            TenantAuditActions.SignIn,
            details: $"{Method} refused: {reason}",
            outcome: AuditOutcome.Failure,
            actor: new AuditActor(AuditActorType.Anonymous, null, identity?.UserName ?? identity?.NameId),
            cancellationToken: cancellationToken);
        return TypedResults.Redirect(Failed);
    }

    /// <summary>Finds or makes the super-admin of a validated identity, if a super-admin group has them, and signs them in.</summary>
    internal sealed class SignIn(TenantRegistry registry, SuperAdminAudit audit, TenantOptions tenants, IOptions<AuthOptions> auth, ILogger<SignIn> logger)
    {
        private ConsoleSamlOptions Options => tenants.Console.Saml;

        /// <summary>Signs in, recording it, or why not; false when refused.</summary>
        public async Task<bool> SignInAsync(HttpContext http, SamlIdentity identity, CancellationToken cancellationToken)
        {
            var name = NameOf(identity);
            var issuer = IssuerOf(identity.Issuer);
            if (issuer.Length > SuperAdmin.MaxExternalLength || identity.NameId.Length > SuperAdmin.MaxExternalLength)
            {
                logger.LogWarning("Super-admin SAML sign-in refused: the NameID or the identity provider's entity ID is longer than {Max} characters", SuperAdmin.MaxExternalLength);
                await RefuseAsync(Anonymous(name), "the NameID or the identity provider's entity ID is too long", cancellationToken);
                return false;
            }

            // The ticket kept only the super-admin groups the assertion had (ConsoleSaml.AssertionConsumer).
            var groups = Options.Groups;
            if (identity.GroupsOmitted || !identity.Groups.Any(groups.Contains))
            {
                // Whoever was let in before, and has left the groups since, is let out now.
                var known = await registry.FindExternalAsync(issuer, identity.NameId, cancellationToken);
                if (known is not null)
                {
                    await registry.EndSessionsAsync(known.Id, cancellationToken);
                }

                var reason = identity.GroupsOmitted
                    ? "the identity provider left the groups out (too many): have it send only the groups TellTail needs"
                    : "not in a super-admin group";
                logger.LogInformation("Super-admin SAML sign-in refused for {NameId}: {Reason}", identity.NameId, reason);
                await RefuseAsync(known is null ? Anonymous(name) : ActorOf(known), reason, cancellationToken);
                return false;
            }

            var (admin, created) = await registry.FindOrAddExternalAsync(issuer, identity.NameId, name, cancellationToken);
            if (created)
            {
                logger.LogInformation("Added the super-admin {UserName} for SAML identity {NameId}", admin.UserName, identity.NameId);
                await audit.RecordAsync(
                    TenantAuditActions.SuperAdminCreate, TenantConsole.TargetOf(admin), Method, actor: Provisioning, cancellationToken: cancellationToken);
            }

            if (await registry.CreateSessionAsync(admin, cancellationToken) is not { } secret)
            {
                // Removed meanwhile.
                await RefuseAsync(ActorOf(admin), "the super-admin was removed meanwhile", cancellationToken);
                return false;
            }

            await ConsoleSignIn.StartSessionAsync(http, admin, secret, Method, auth.Value, audit, cancellationToken);
            return true;
        }

        private Task RefuseAsync(AuditActor actor, string reason, CancellationToken cancellationToken) =>
            audit.RecordAsync(TenantAuditActions.SignIn, details: $"{Method} refused: {reason}", outcome: AuditOutcome.Failure, actor: actor, cancellationToken: cancellationToken);

        /// <summary>
        /// What to call a new one: <see cref="ConsoleSamlOptions.UserNameAttribute"/>'s only value when it is set, else their
        /// email, else the NameID. Only a name: an account is found by its identity alone.
        /// </summary>
        private string NameOf(SamlIdentity identity) =>
            (string.IsNullOrWhiteSpace(Options.UserNameAttribute) ? null : identity.UserName) ?? identity.Email ?? identity.NameId;

        private static AuditActor Anonymous(string? name) => new(AuditActorType.Anonymous, null, name);

        private static AuditActor ActorOf(SuperAdmin admin) => new(AuditActorType.User, admin.Id.ToString(CultureInfo.InvariantCulture), admin.UserName);
    }
}
