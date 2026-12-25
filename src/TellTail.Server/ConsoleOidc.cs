using System.Globalization;
using System.Security.Claims;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// Single sign-on for super-admins at their console (<c>Tenants:Console:Oidc</c>, <see cref="ConsoleOidcOptions"/>): an
/// OpenID Connect provider of the console's own, apart from any tenant's <c>Auth:Oidc</c>, signs people in whose
/// <see cref="ConsoleOidcOptions.GroupClaim"/> holds one of <see cref="ConsoleOidcOptions.SuperAdminGroups"/>, checked at
/// every sign-in. Each identity (issuer + <c>sub</c>) is a <see cref="SuperAdmin"/> of its own, made at its first sign-in
/// and never linked to one with a password. The sign-in ends with the console's own session, as a password's does.
/// </summary>
internal static class ConsoleOidc
{
    public const string Scheme = "console-oidc";

    public const string LoginPath = $"{TenantConsole.ConsolePath}/oidc/login";

    /// <summary>Where the console's pages begin, and a sign-in ends without a page of its own to go back to.</summary>
    public const string Home = "/tenants";

    /// <summary>The Data Protection application of the console: its key ring, in the registry, is no tenant's.</summary>
    public const string ApplicationName = "TellTail/console";

    /// <summary>Actor of the super-admins the provider makes rather than another super-admin.</summary>
    private static readonly AuditActor Provisioning = AuditActor.System("single sign-on");

    /// <summary>
    /// The console's key ring, in the registry, which every node reads; encrypted at rest as <c>DataProtection:*</c> says,
    /// like a tenant's. The single sign-on's correlation and nonce cookies need it.
    /// </summary>
    public static void AddKeyRing(WebApplicationBuilder builder, TenantRegistry registry)
    {
        builder.Services.AddDataProtection().SetApplicationName(ApplicationName).ProtectKeys(builder, cluster: registry.Shared);
        builder.Services.Configure<KeyManagementOptions>(keys => keys.XmlRepository = new KeyRing(registry));

        // Before every other hosted service, Data Protection's too: it would make the first key without the startup turn.
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(services => new FirstKey(
            services.GetRequiredService<IDataProtectionProvider>(), registry, services.GetRequiredService<TimeProvider>())));
    }

    public static void Add(WebApplicationBuilder builder, AuthenticationBuilder authentication, ConsoleOidcOptions options)
    {
        if (!options.Enabled)
        {
            return;
        }

        builder.Services.AddScoped<SignIn>();
        var secure = HttpsRequirement.RequiresHttps(builder.Configuration) ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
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

            // The provider redirects back with a top-level GET, which carries SameSite=Lax cookies; the console's session
            // cookie itself stays Strict: the callback only sets it.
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

            // Required by the handler; never used, as sign-in completes in OnTicketReceived with a session of the registry's.
            oidc.SignInScheme = SuperAdminAuthentication.SchemeName;
            oidc.Events = new OpenIdConnectEvents
            {
                OnTicketReceived = async context =>
                {
                    var http = context.HttpContext;
                    string to;
                    try
                    {
                        var signedIn = await http.RequestServices.GetRequiredService<SignIn>().SignInAsync(http, context.Principal!, http.RequestAborted);
                        to = signedIn ? SafeRedirect(context.ReturnUri) : "/login?error=denied";
                    }
                    catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested)
                    {
                        // The registry can't be reached, say: the sign-in page says so, not a bare error page.
                        http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ConsoleOidc))
                            .LogError(ex, "Super-admin single sign-on couldn't be completed");
                        to = "/login?error=failed";
                    }

                    context.HandleResponse();
                    context.Response.Redirect(to);
                },
                OnRemoteFailure = context =>
                {
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(typeof(ConsoleOidc))
                        .LogWarning(context.Failure, "Super-admin single sign-on failed");
                    context.HandleResponse();
                    context.Response.Redirect("/login?error=failed");
                    return Task.CompletedTask;
                },
            };
        });
    }

    /// <summary>Starts single sign-on; the provider redirects back to the callback, which signs in and goes to <paramref name="returnUrl"/>.</summary>
    public static IResult Login(string? returnUrl) =>
        TypedResults.Challenge(new AuthenticationProperties { RedirectUri = SafeRedirect(returnUrl) }, [Scheme]);

    /// <summary>Only the console's own pages are gone back to after sign-in; anything else goes to <see cref="Home"/>.</summary>
    public static string SafeRedirect(string? target) =>
        target is not null
        && RedirectHttpResult.IsLocalUrl(target)
        && target.StartsWith(Home, StringComparison.Ordinal)
        && (target.Length == Home.Length || target[Home.Length] is '/' or '?' or '#')
        && StaysPut(target)
            ? target
            : Home;

    /// <summary>
    /// Whether the browser resolves <paramref name="target"/>'s path as written: no <c>\</c>, and no <c>.</c> or <c>..</c>
    /// segment (<c>%2e</c> too), which would take <c>/tenants/../events</c> out of the console's pages.
    /// </summary>
    private static bool StaysPut(string target)
    {
        var path = target.Split('?', '#')[0];
        return !path.Contains('\\', StringComparison.Ordinal)
            && !path.Split('/').Select(segment => Uri.UnescapeDataString(segment)).Any(segment => segment is "." or "..");
    }

    /// <summary>Finds or makes the super-admin of a validated identity, if a super-admin group has them, and signs them in.</summary>
    internal sealed class SignIn(TenantRegistry registry, SuperAdminAudit audit, TenantOptions tenants, Microsoft.Extensions.Options.IOptions<AuthOptions> auth, ILogger<SignIn> logger)
    {
        private ConsoleOidcOptions Options => tenants.Console.Oidc;

        /// <summary>Signs in, recording it, or why not; false when refused.</summary>
        public async Task<bool> SignInAsync(HttpContext http, ClaimsPrincipal principal, CancellationToken cancellationToken)
        {
            var name = NameOf(principal);
            if (principal.FindFirst("sub") is not { Value.Length: > 0 and <= SuperAdmin.MaxExternalLength } sub || sub.Issuer.Length > SuperAdmin.MaxExternalLength)
            {
                logger.LogWarning("Super-admin single sign-on refused: the ID token has no usable sub claim");
                await RefuseAsync(Anonymous(name), "the ID token has no sub claim", cancellationToken);
                return false;
            }

            var groups = Options.Groups;
            var member = principal.FindAll(Options.GroupClaim).Any(c => groups.Contains(c.Value));
            if (!member)
            {
                // Whoever was let in before, and has left the groups since, is let out now.
                var known = await registry.FindExternalAsync(sub.Issuer, sub.Value, cancellationToken);
                if (known is not null)
                {
                    await registry.EndSessionsAsync(known.Id, cancellationToken);
                }

                logger.LogInformation("Super-admin single sign-on refused for {Subject}: not in a super-admin group", sub.Value);
                await RefuseAsync(known is null ? Anonymous(name) : ActorOf(known), "not in a super-admin group", cancellationToken);
                return false;
            }

            var (admin, created) = await registry.FindOrAddExternalAsync(sub.Issuer, sub.Value, name ?? sub.Value, cancellationToken);
            if (created)
            {
                logger.LogInformation("Added the super-admin {UserName} for single sign-on identity {Subject}", admin.UserName, sub.Value);
                await audit.RecordAsync(
                    TenantAuditActions.SuperAdminCreate, TenantConsole.TargetOf(admin), "Single sign-on", actor: Provisioning, cancellationToken: cancellationToken);
            }

            if (await registry.CreateSessionAsync(admin, cancellationToken) is not { } secret)
            {
                // Removed meanwhile.
                await RefuseAsync(ActorOf(admin), "the super-admin was removed meanwhile", cancellationToken);
                return false;
            }

            await audit.RecordAsync(TenantAuditActions.SignIn, details: "Single sign-on", actor: ActorOf(admin), cancellationToken: cancellationToken);
            http.Response.Cookies.Append(SuperAdminAuthentication.CookieName, secret, TenantConsole.SessionCookie(http, auth.Value, TenantRegistry.SessionLifetime));
            return true;
        }

        private Task RefuseAsync(AuditActor actor, string reason, CancellationToken cancellationToken) =>
            audit.RecordAsync(TenantAuditActions.SignIn, details: $"Single sign-on refused: {reason}", outcome: AuditOutcome.Failure, actor: actor, cancellationToken: cancellationToken);

        /// <summary>What to call them: <c>preferred_username</c>, else <c>email</c>, else null (their <c>sub</c>).</summary>
        private static string? NameOf(ClaimsPrincipal principal) =>
            new[] { "preferred_username", "email" }.Select(t => principal.FindFirst(t)?.Value?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));

        private static AuditActor Anonymous(string? name) => new(AuditActorType.Anonymous, null, name);

        private static AuditActor ActorOf(SuperAdmin admin) => new(AuditActorType.User, admin.Id.ToString(CultureInfo.InvariantCulture), admin.UserName);
    }

    /// <summary>
    /// Makes the key ring's first key while no other node is, before Data Protection's own hosted service would (it makes
    /// one at start for a ring with no key it can use): two nodes each making one would refuse each other's sign-ins until
    /// they next read the ring. Inserted first among the console's hosted services (<see cref="AddKeyRing"/>).
    /// </summary>
    internal sealed class FirstKey(IDataProtectionProvider protection, TenantRegistry registry, TimeProvider time) : IHostedService
    {
        /// <summary>
        /// How long before a key expires Data Protection makes the next one, ahead, while running (its propagation window):
        /// a ring whose keys all expire sooner is as good as empty at start.
        /// </summary>
        private static readonly TimeSpan Renewal = TimeSpan.FromDays(2);

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // With a key that lasts, nodes have nothing to race for (Data Protection reads the ring again for a key it
            // doesn't know), and a start needn't wait for another node's turn, such as its migrations. Not so for a ring
            // of only expired keys (every node down past a key's lifetime, or an old backup restored).
            if (Lasts(registry.ConsoleKeys(), time.GetUtcNow()))
            {
                return;
            }

            await using var turn = await registry.TakeStartupTurnAsync(cancellationToken);
            protection.CreateProtector("TellTail.Console.Startup").Protect([0]);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>Whether one of <paramref name="keys"/> (the ring's XML) is a key that expires after the renewal window.</summary>
        internal static bool Lasts(IEnumerable<string> keys, DateTimeOffset now) =>
            keys.Any(xml => XElement.Parse(xml) is { Name.LocalName: "key" } key
                && key.Element("expirationDate")?.Value is { } expires
                && DateTimeOffset.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                && at > now + Renewal);
    }

    /// <summary>The console's keys in the registry (<see cref="TenantRegistry.ConsoleKeys"/>).</summary>
    private sealed class KeyRing(TenantRegistry registry) : IXmlRepository
    {
        public IReadOnlyCollection<XElement> GetAllElements() => [.. registry.ConsoleKeys().Select(xml => XElement.Parse(xml))];

        public void StoreElement(XElement element, string friendlyName) => registry.AddConsoleKey(friendlyName, element.ToString(SaveOptions.DisableFormatting));
    }
}
