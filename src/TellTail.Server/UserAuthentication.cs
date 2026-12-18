using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.ApiKeys;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>UI sign-in settings, read once at startup from the <c>Auth</c> configuration section (changes need a restart).</summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>When false, every API is open and the UI skips setup and login (local dev only). Ingest keys are unaffected.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Setup and login attempts allowed per client IP per minute.</summary>
    public int LoginAttemptsPerMinute { get; set; } = 10;

    /// <summary>Take UI and API requests over HTTPS only, and send the sign-in cookies only over HTTPS (<see cref="HttpsRequirement"/>).</summary>
    public bool RequireHttps { get; set; }
}

/// <summary>
/// Cookie sign-in for local users (ASP.NET Core Identity in the metadata store), personal access tokens
/// (<see cref="AccessTokenAuthentication"/>) and role policies. Every endpoint without its own authorization metadata
/// requires <see cref="ViewerPolicy"/>; ingest keeps its API key policy and stays cookie-free. Each request reloads the
/// user, so role changes apply at once and disabled or deleted users' sessions and tokens stop working.
/// </summary>
public static class UserAuthentication
{
    public const string CookieName = "TellTail.Auth";

    /// <summary>
    /// Header every cookie-authenticated state-changing request (and every setup/login/logout) must carry. Browsers
    /// cannot add it cross-origin without a CORS preflight, which the server never grants, so forged requests lack it.
    /// </summary>
    public const string CsrfHeader = "X-TellTail-Csrf";

    /// <summary>Policy for event read APIs: a signed-in user (any role) or an API key with read permission.</summary>
    public const string ReadPolicy = "Read";

    /// <summary>Signed-in user with any role: read events and storage stats. The fallback policy.</summary>
    public const string ViewerPolicy = Role.Viewer;

    /// <summary>Editor or Admin: manage signals, dashboards and alerts.</summary>
    public const string EditorPolicy = Role.Editor;

    /// <summary>Admin only: users, API keys and settings.</summary>
    public const string AdminPolicy = Role.Admin;

    internal const string LoginRateLimit = "Login";

    public static IHostApplicationBuilder AddUserAuthentication(this IHostApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        builder.Services.AddSingleton(Options.Create(options));

        builder.Services.AddIdentityCore<TellTailUser>(identity =>
            {
                identity.Password.RequiredLength = 12;
                identity.Password.RequireDigit = false;
                identity.Password.RequireLowercase = false;
                identity.Password.RequireUppercase = false;
                identity.Password.RequireNonAlphanumeric = false;
                identity.Lockout.AllowedForNewUsers = true;
                identity.Lockout.MaxFailedAccessAttempts = 5;
                identity.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            })
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<MetadataDbContext>()
            .AddSignInManager<TellTailSignInManager>();

        // Re-check the security stamp (and reload roles) on every request.
        builder.Services.Configure<SecurityStampValidatorOptions>(stamp => stamp.ValidationInterval = TimeSpan.Zero);

        var authentication = builder.Services.AddAuthentication(AccessTokenAuthentication.UserScheme);
        authentication.AddIdentityCookies();
        authentication.AddAccessTokens();
        if (options.Enabled)
        {
            authentication.AddOidc(builder.Configuration, builder.Services);
            builder.AddLdap();
            authentication.AddWindows(builder);
            builder.AddSaml();
        }
        else
        {
            builder.Services.AddSingleton(Options.Create(new OidcOptions()));
            builder.Services.AddSingleton(Options.Create(new LdapOptions()));
            builder.Services.AddSingleton(Options.Create(new WindowsSignInOptions()));
            builder.Services.AddSingleton(Options.Create(new SamlOptions()));
        }

        builder.Services.ConfigureApplicationCookie(cookie =>
        {
            cookie.Cookie.Name = CookieName;
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SameSite = SameSiteMode.Strict;
            cookie.Cookie.SecurePolicy = options.RequireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            cookie.ExpireTimeSpan = TimeSpan.FromDays(7);
            cookie.SlidingExpiration = true;
            cookie.Events = new CookieAuthenticationEvents
            {
                OnValidatePrincipal = SecurityStampValidator.ValidatePrincipalAsync,
                OnRedirectToLogin = context => SetStatus(context, StatusCodes.Status401Unauthorized),
                OnRedirectToAccessDenied = context => SetStatus(context, StatusCodes.Status403Forbidden),
            };
        });

        // Keep cookie keys in the data folder so sign-ins survive restarts and container rebuilds (scaled mode: in the
        // metadata database, see Cluster.AddCluster).
        // Encrypted at rest when possible (KeyProtection).
        var cluster = ClusterOptions.From(builder.Configuration).Enabled;
        // A tenant's has a key ring of its own, and its own name in what the keys protect.
        var application = builder.Tenant() is { } tenant ? $"TellTail/{tenant.Id:N}" : "TellTail";
        builder.Services.AddDataProtection().SetApplicationName(application).ProtectKeys(builder, cluster);
        if (!cluster)
        {
            builder.Services.AddOptions<KeyManagementOptions>().Configure<IServiceProvider>((keys, sp) =>
                keys.XmlRepository = new FileSystemXmlRepository(
                    new DirectoryInfo(Path.Combine(EventStorage.ResolveDataPath(sp), "keys")),
                    sp.GetRequiredService<ILoggerFactory>()));
        }

        builder.Services.AddSingleton<IAuthorizationHandler, ReadAuthorizationHandler>();
        builder.Services.AddSingleton<IAuthorizationHandler, RoleAuthorizationHandler>();
        var viewer = RolePolicy(Role.Viewer);
        var authorization = builder.Services.AddAuthorizationBuilder()
            .AddPolicy(ReadPolicy, policy => policy
                .AddAuthenticationSchemes(AccessTokenAuthentication.UserScheme, ApiKeyAuthentication.Scheme)
                .AddRequirements(new ReadRequirement()))
            .AddPolicy(ViewerPolicy, viewer)
            .AddPolicy(EditorPolicy, RolePolicy(Role.Editor))
            .AddPolicy(AdminPolicy, RolePolicy(Role.Admin));
        if (options.Enabled)
        {
            authorization.SetFallbackPolicy(viewer);
        }

        builder.Services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(LoginRateLimit, http => ExternalSignIn.ClientLimit(http, LoginRateLimit, Math.Max(1, options.LoginAttemptsPerMinute)));
        });
        builder.Services.AddSingleton<ExternalSignIn.NetworkLimits>();
        builder.Services.AddSingleton<StandInPassword>();

        builder.Services.AddSingleton<UserGate>();
        return builder;
    }

    /// <summary>
    /// Rejects state-changing requests that carry the sign-in cookie, or target <c>/api/auth</c> without an access token,
    /// without <see cref="CsrfHeader"/>. Ingest endpoints are exempt: they never authenticate by cookie. So are requests
    /// with an access token and no cookie: a browser can't add the <c>Authorization</c> header cross-origin either. And so
    /// is the SAML assertion consumer (<see cref="SamlAuthentication.IsAssertionConsumer"/>), which the identity provider's
    /// page posts to cross-site: it never uses the sign-in cookie, and SAML's own state cookie binds it to the browser.
    /// </summary>
    public static WebApplication UseCsrfProtection(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var request = http.Request;
            var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method);
            if (!safe
                && !ApiKeyAuthentication.IsIngestEndpoint(http)
                && !SamlAuthentication.IsAssertionConsumer(http)
                && (request.Cookies.ContainsKey(CookieName)
                    || (request.Path.StartsWithSegments(AuthEndpoints.Path) && !AccessTokenAuthentication.TryGetToken(request, out _)))
                && string.IsNullOrEmpty(request.Headers[CsrfHeader]))
            {
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Missing CSRF header",
                    detail: $"Requests from the browser must send the {CsrfHeader} header.").ExecuteAsync(http);
                return;
            }

            await next(http);
        });
        return app;
    }

    private static Task SetStatus<T>(Microsoft.AspNetCore.Authentication.RedirectContext<T> context, int status)
        where T : Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }

    /// <summary>The signed-in user's role (from the cookie or access token identity), or null.</summary>
    public static string? GetRole(this ClaimsPrincipal user) =>
        UserIdentity(user) is { } identity ? Role.All.FirstOrDefault(role => identity.HasClaim(identity.RoleClaimType, role)) : null;

    /// <summary>
    /// The signed-in user's id, from the identity <see cref="GetRole"/> reads, or null. Never the principal's first
    /// <see cref="ClaimTypes.NameIdentifier"/>: a request that also carries an API key has the key's id as one too.
    /// </summary>
    public static string? GetUserId(this ClaimsPrincipal user) => UserIdentity(user)?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

    /// <summary>The signed-in user's name, from the identity <see cref="GetRole"/> reads, or null (an API key's title is never one).</summary>
    public static string? GetUserName(this ClaimsPrincipal user) => UserIdentity(user)?.Name;

    private static ClaimsIdentity? UserIdentity(ClaimsPrincipal user) =>
        user.Identities.FirstOrDefault(i => i.IsAuthenticated
            && (i.AuthenticationType == IdentityConstants.ApplicationScheme || i.AuthenticationType == AccessTokenAuthentication.Scheme));

    private static bool HasRole(ClaimsPrincipal user, string minimum) => user.GetRole() is { } role && Role.AtLeast(minimum).Contains(role);

    private static AuthorizationPolicy RolePolicy(string minimum) =>
        new AuthorizationPolicyBuilder(AccessTokenAuthentication.UserScheme)
            .AddRequirements(new RoleRequirement(minimum))
            .Build();

    /// <summary>
    /// Serializes user changes (setup, user management, single sign-on) so "no user yet" and "another active admin is
    /// left" checks can't race, also across nodes sharing the metadata store: <see cref="EnterAsync"/> takes this
    /// process's lock, then opens the metadata transaction the change runs in and checks under, which holds a
    /// database-wide lock (Postgres: a transaction-scoped advisory lock; SQLite: <c>BEGIN IMMEDIATE</c>, the write lock).
    /// </summary>
    public sealed class UserGate
    {
        internal const long LockKey = 0x5454_4C45_4144_0003;

        public SemaphoreSlim Lock { get; } = new(1, 1);

        /// <summary>Holds the gate until the result is disposed; changes count once <see cref="Held.CommitAsync"/> ran.</summary>
        public async Task<Held> EnterAsync(MetadataDbContext db, CancellationToken cancellationToken)
        {
            await Lock.WaitAsync(cancellationToken);
            IDbContextTransaction? transaction = null;
            try
            {
                transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                // Waits however long another node holds the gate (a restore, a slow change), not the command timeout.
                await db.Database.WaitForTransactionLockAsync(LockKey, cancellationToken);
                return new Held(this, transaction);
            }
            catch
            {
                try
                {
                    if (transaction is not null)
                    {
                        await transaction.DisposeAsync();
                    }
                }
                finally
                {
                    Lock.Release();
                }

                throw;
            }
        }

        /// <summary>The held gate: disposing rolls back what wasn't committed and releases the locks.</summary>
        public sealed class Held(UserGate gate, IDbContextTransaction transaction) : IAsyncDisposable
        {
            public Task CommitAsync(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await transaction.DisposeAsync();
                }
                finally
                {
                    gate.Lock.Release();
                }
            }
        }
    }

    /// <summary>Rejects disabled users at sign-in and on every request (their cookie stops working).</summary>
    internal sealed class TellTailSignInManager(
        UserManager<TellTailUser> userManager,
        IHttpContextAccessor contextAccessor,
        IUserClaimsPrincipalFactory<TellTailUser> claimsFactory,
        IOptions<IdentityOptions> optionsAccessor,
        ILogger<SignInManager<TellTailUser>> logger,
        IAuthenticationSchemeProvider schemes,
        IUserConfirmation<TellTailUser> confirmation)
        : SignInManager<TellTailUser>(userManager, contextAccessor, claimsFactory, optionsAccessor, logger, schemes, confirmation)
    {
        public override async Task<bool> CanSignInAsync(TellTailUser user) => !user.Disabled && await base.CanSignInAsync(user);

        public override async Task<bool> ValidateSecurityStampAsync(TellTailUser? user, string? securityStamp) =>
            user is { Disabled: false } && await base.ValidateSecurityStampAsync(user, securityStamp);
    }

    private sealed record RoleRequirement(string Minimum) : IAuthorizationRequirement;

    private sealed class RoleAuthorizationHandler(IOptions<AuthOptions> options) : AuthorizationHandler<RoleRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, RoleRequirement requirement)
        {
            if (!options.Value.Enabled || HasRole(context.User, requirement.Minimum))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ReadRequirement : IAuthorizationRequirement;

    private sealed class ReadAuthorizationHandler(IOptions<AuthOptions> options) : AuthorizationHandler<ReadRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ReadRequirement requirement)
        {
            var signedIn = HasRole(context.User, Role.Viewer);
            var readKey = context.Resource is HttpContext http && http.GetApiKey() is { CanRead: true };
            if (!options.Value.Enabled || signedIn || readKey)
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}
