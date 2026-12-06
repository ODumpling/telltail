using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TellTail.Data.ApiKeys;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// API key authentication for ingest: <c>Authorization: Bearer &lt;token&gt;</c>, the compat header, or (ingest
/// endpoints only) the <c>apiKey</c> query parameter for clients that can't set headers.
/// </summary>
public static class ApiKeyAuthentication
{
    public const string Scheme = "ApiKey";

    /// <summary>Policy for ingest endpoints: a key with ingest permission, or none when keys are optional.</summary>
    public const string IngestPolicy = "Ingest";

    /// <summary>Compat header accepted by existing structured-logging clients.</summary>
    public const string CompatHeader = "X-Seq-ApiKey";

    /// <summary>Query parameter accepted on ingest endpoints only; headers win when both are sent.</summary>
    public const string QueryParameter = "apiKey";

    public static IHostApplicationBuilder AddApiKeyAuthentication(this IHostApplicationBuilder builder)
    {
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(Scheme, null);
        builder.Services.AddSingleton<IAuthorizationHandler, IngestAuthorizationHandler>();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(IngestPolicy, policy => policy.AddAuthenticationSchemes(Scheme).AddRequirements(new IngestRequirement()));
        return builder;
    }

    /// <summary>The API key the current request authenticated with, if any.</summary>
    public static ApiKey? GetApiKey(this HttpContext context) => context.Items[typeof(ApiKey)] as ApiKey;

    /// <summary>The id of the API key <paramref name="user"/> authenticated with, if any (also where the request's items are gone, as in a hub).</summary>
    public static int? GetApiKeyId(ClaimsPrincipal user) =>
        user.Identities.FirstOrDefault(i => i.IsAuthenticated && i.AuthenticationType == Scheme)?.FindFirst(ClaimTypes.NameIdentifier)?.Value is { } id
        && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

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
        if (!string.IsNullOrEmpty(token))
        {
            return true;
        }

        // Keys in URLs end up in proxy and access logs, so only ingest endpoints take one.
        token = IsIngestEndpoint(request.HttpContext) ? request.Query[QueryParameter].ToString().Trim() : null;
        return !string.IsNullOrEmpty(token);
    }

    /// <summary>Whether the request's endpoint requires <see cref="IngestPolicy"/>.</summary>
    internal static bool IsIngestEndpoint(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy == IngestPolicy) == true;

    private sealed class ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ApiKeyService keys) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            // An access token (ttu_) is a user's, not a key (AccessTokenAuthentication); ingest still rejects it.
            if (!TryGetToken(Request, out var token) || UserAccessTokenService.IsAccessToken(token))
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
