using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.ApiKeys;

namespace TellTail.Server;

/// <summary>UI sign-in settings, read once at startup from the <c>Auth</c> configuration section (changes need a restart).</summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>When false, every API is open and the UI skips setup and login (local dev only). Ingest keys are unaffected.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Setup and login attempts allowed per client IP per minute.</summary>
    public int LoginAttemptsPerMinute { get; set; } = 10;
}

/// <summary>
/// Cookie sign-in for local users (ASP.NET Core Identity in the metadata store). Every endpoint without its own
/// authorization metadata requires a signed-in user; ingest keeps its API key policy and stays cookie-free.
/// </summary>
public static class UserAuthentication
{
    public const string CookieName = "TellTail.Auth";

    /// <summary>
    /// Header every cookie-authenticated state-changing request (and every setup/login/logout) must carry. Browsers
    /// cannot add it cross-origin without a CORS preflight, which the server never grants, so forged requests lack it.
    /// </summary>
    public const string CsrfHeader = "X-TellTail-Csrf";

    /// <summary>Policy for read APIs: a signed-in user or an API key with read permission.</summary>
    public const string ReadPolicy = "Read";

    internal const string LoginRateLimit = "Login";

    public static IHostApplicationBuilder AddUserAuthentication(this IHostApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions();
        builder.Services.AddSingleton(Options.Create(options));

        builder.Services.AddIdentityCore<IdentityUser>(identity =>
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
            .AddEntityFrameworkStores<MetadataDbContext>()
            .AddSignInManager();

        builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
        builder.Services.ConfigureApplicationCookie(cookie =>
        {
            cookie.Cookie.Name = CookieName;
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SameSite = SameSiteMode.Strict;
            cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            cookie.ExpireTimeSpan = TimeSpan.FromDays(7);
            cookie.SlidingExpiration = true;
            cookie.Events = new CookieAuthenticationEvents
            {
                OnRedirectToLogin = context => SetStatus(context, StatusCodes.Status401Unauthorized),
                OnRedirectToAccessDenied = context => SetStatus(context, StatusCodes.Status403Forbidden),
            };
        });

        // Keep cookie keys in the data folder so sign-ins survive restarts and container rebuilds.
        builder.Services.AddDataProtection().SetApplicationName("TellTail");
        builder.Services.AddOptions<KeyManagementOptions>().Configure<IServiceProvider>((keys, sp) =>
            keys.XmlRepository = new FileSystemXmlRepository(
                new DirectoryInfo(Path.Combine(EventStorage.ResolveDataPath(sp), "keys")),
                sp.GetRequiredService<ILoggerFactory>()));

        builder.Services.AddSingleton<IAuthorizationHandler, ReadAuthorizationHandler>();
        var authorization = builder.Services.AddAuthorizationBuilder()
            .AddPolicy(ReadPolicy, policy => policy
                .AddAuthenticationSchemes(IdentityConstants.ApplicationScheme, ApiKeyAuthentication.Scheme)
                .AddRequirements(new ReadRequirement()));
        if (options.Enabled)
        {
            authorization.SetFallbackPolicy(new AuthorizationPolicyBuilder(IdentityConstants.ApplicationScheme)
                .RequireAuthenticatedUser()
                .Build());
        }

        builder.Services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(LoginRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, options.LoginAttemptsPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                }));
        });

        builder.Services.AddSingleton<SetupGate>();
        return builder;
    }

    /// <summary>
    /// Rejects state-changing requests that carry the sign-in cookie, or target <c>/api/auth</c>, without
    /// <see cref="CsrfHeader"/>. Ingest endpoints are exempt: they never authenticate by cookie.
    /// </summary>
    public static WebApplication UseCsrfProtection(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var request = http.Request;
            var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method);
            if (!safe
                && http.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy == ApiKeyAuthentication.IngestPolicy) != true
                && (request.Cookies.ContainsKey(CookieName) || request.Path.StartsWithSegments(AuthEndpoints.Path))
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

    /// <summary>Serializes first-run setup so only one admin can ever be created by it.</summary>
    internal sealed class SetupGate
    {
        public SemaphoreSlim Lock { get; } = new(1, 1);
    }

    private sealed class ReadRequirement : IAuthorizationRequirement;

    private sealed class ReadAuthorizationHandler(IOptions<AuthOptions> options) : AuthorizationHandler<ReadRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ReadRequirement requirement)
        {
            var signedIn = context.User.Identities.Any(i => i.IsAuthenticated && i.AuthenticationType == IdentityConstants.ApplicationScheme);
            var readKey = context.Resource is HttpContext http && http.GetApiKey() is { } key && key.Permissions.HasFlag(ApiKeyPermissions.Read);
            if (!options.Value.Enabled || signedIn || readKey)
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}
