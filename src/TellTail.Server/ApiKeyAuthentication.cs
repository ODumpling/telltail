using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TellTail.Data.ApiKeys;

namespace TellTail.Server;

/// <summary>Ingest settings, bound from the <c>Ingest</c> configuration section.</summary>
public sealed class IngestOptions
{
    public const string SectionName = "Ingest";

    /// <summary>
    /// When false, ingest without a key is accepted (local dev). A key that is sent is always checked.
    /// </summary>
    public bool RequireApiKey { get; set; } = true;
}

/// <summary>
/// API key authentication for ingest: <c>Authorization: Bearer &lt;token&gt;</c> or the compat header.
/// </summary>
public static class ApiKeyAuthentication
{
    public const string Scheme = "ApiKey";

    /// <summary>Policy for ingest endpoints: a key with ingest permission, or none when keys are optional.</summary>
    public const string IngestPolicy = "Ingest";

    /// <summary>Compat header accepted by existing structured-logging clients.</summary>
    public const string CompatHeader = "X-Seq-ApiKey";

    public static IHostApplicationBuilder AddApiKeyAuthentication(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<IngestOptions>().BindConfiguration(IngestOptions.SectionName);
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(Scheme, null);
        builder.Services.AddSingleton<IAuthorizationHandler, IngestAuthorizationHandler>();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(IngestPolicy, policy => policy.AddAuthenticationSchemes(Scheme).AddRequirements(new IngestRequirement()));
        return builder;
    }

    /// <summary>The API key the current request authenticated with, if any.</summary>
    public static ApiKey? GetApiKey(this HttpContext context) => context.Items[typeof(ApiKey)] as ApiKey;

    internal static bool TryGetToken(HttpRequest request, [NotNullWhen(true)] out string? token)
    {
        token = request.Headers[CompatHeader].ToString().Trim();
        if (token.Length > 0)
        {
            return true;
        }

        var authorization = request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        token = authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ? authorization[bearer.Length..].Trim() : null;
        return !string.IsNullOrEmpty(token);
    }

    private sealed class ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ApiKeyService keys) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!TryGetToken(Request, out var token))
            {
                return AuthenticateResult.NoResult();
            }

            var key = await keys.FindActiveAsync(token, Context.RequestAborted);
            if (key is null)
            {
                return AuthenticateResult.Fail("Invalid or revoked API key.");
            }

            Context.Items[typeof(ApiKey)] = key;
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, key.Id.ToString(CultureInfo.InvariantCulture)), new Claim(ClaimTypes.Name, key.Title)],
                Scheme.Name);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            Response.Headers.WWWAuthenticate = "Bearer";
            return Task.CompletedTask;
        }
    }

    private sealed class IngestRequirement : IAuthorizationRequirement;

    private sealed class IngestAuthorizationHandler(IOptionsMonitor<IngestOptions> options) : AuthorizationHandler<IngestRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, IngestRequirement requirement)
        {
            if (context.Resource is not HttpContext http)
            {
                return Task.CompletedTask;
            }

            var key = http.GetApiKey();
            var allowed = key is not null
                ? key.Permissions.HasFlag(ApiKeyPermissions.Ingest)
                : !options.CurrentValue.RequireApiKey && !TryGetToken(http.Request, out _);
            if (allowed)
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}
