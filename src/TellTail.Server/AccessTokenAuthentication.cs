using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// Personal access tokens (<see cref="UserAccessToken"/>): <c>Authorization: Bearer ttu_…</c> signs a request in as the
/// token's user, with the same claims (and so the same role policies) as their sign-in cookie. Each request reloads the
/// user and their role, so disabling the user or changing their role applies at once. On the live tail hub only, the
/// token may come as the <c>access_token</c> query parameter (browser WebSockets can't send headers).
/// <para>
/// <see cref="UserScheme"/> is the default scheme and the one the user policies authenticate with: the access token when
/// the request carries one, otherwise the cookie. Token requests need no CSRF header unless they also carry the cookie.
/// </para>
/// </summary>
public static class AccessTokenAuthentication
{
    public const string Scheme = "AccessToken";

    /// <summary>Forwards to <see cref="Scheme"/> when the request carries an access token, else to the sign-in cookie.</summary>
    public const string UserScheme = "User";

    /// <summary>Claim holding the id of the access token a request signed in with.</summary>
    public const string TokenIdClaim = "telltail:access_token";

    /// <summary>Claim holding the name of the access token a request signed in with (for the audit log).</summary>
    public const string TokenNameClaim = "telltail:access_token_name";

    /// <summary>Query parameter the live tail hub takes an access token in.</summary>
    public const string QueryParameter = "access_token";

    internal static void AddAccessTokens(this AuthenticationBuilder authentication)
    {
        authentication.AddPolicyScheme(UserScheme, null, options => options.ForwardDefaultSelector =
            http => TryGetToken(http.Request, out _) ? Scheme : IdentityConstants.ApplicationScheme);
        authentication.AddScheme<AuthenticationSchemeOptions, AccessTokenAuthenticationHandler>(Scheme, null);
    }

    /// <summary>The id of the access token the user signed in with, or null (cookie, API key, anonymous).</summary>
    public static int? GetAccessTokenId(this ClaimsPrincipal user) =>
        user.FindFirstValue(TokenIdClaim) is { } id && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>The name of the access token the user signed in with, or null.</summary>
    public static string? GetAccessTokenName(this ClaimsPrincipal user) => user.FindFirstValue(TokenNameClaim);

    /// <summary>
    /// <c>403</c> when <paramref name="user"/> signed in with an access token, else null. Guards what only a password or
    /// single sign-on sign-in may do (create tokens, set passwords, create users, enable users or raise a role), so a
    /// leaked token can't be turned into a password, a sign-in cookie or a longer-lived token.
    /// </summary>
    internal static IResult? RefuseAccessToken(ClaimsPrincipal user, string title) =>
        user.GetAccessTokenId() is null
            ? null
            : TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: title,
                detail: "Sign in with your password (or single sign-on) to do this: an access token can't create tokens, set passwords, create users, enable users or raise a user's role.");

    /// <summary>The request's access token: a <c>ttu_</c> bearer token, or on the live tail hub the <see cref="QueryParameter"/>.</summary>
    internal static bool TryGetToken(HttpRequest request, [NotNullWhen(true)] out string? token)
    {
        var authorization = request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        token = authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ? authorization[bearer.Length..].Trim() : null;
        if (UserAccessTokenService.IsAccessToken(token))
        {
            return true;
        }

        token = request.Path.StartsWithSegments(TailHub.Path) ? request.Query[QueryParameter].ToString().Trim() : null;
        return UserAccessTokenService.IsAccessToken(token);
    }

    private sealed class AccessTokenAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        UserAccessTokenService tokens,
        UserManager<TellTailUser> users,
        IUserClaimsPrincipalFactory<TellTailUser> claims) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!TryGetToken(Request, out var secret))
            {
                return AuthenticateResult.NoResult();
            }

            var token = await tokens.FindActiveAsync(secret, Context.RequestAborted);
            var user = token is null ? null : await users.FindByIdAsync(token.UserId);
            if (token is null || user is null || user.Disabled)
            {
                return AuthenticateResult.Fail("Invalid, expired or revoked access token.");
            }

            // The cookie's claims (id, name, security stamp, role), under this scheme, plus the token's id.
            var cookieIdentity = (ClaimsIdentity)(await claims.CreateAsync(user)).Identity!;
            var identity = new ClaimsIdentity(cookieIdentity.Claims, Scheme.Name, cookieIdentity.NameClaimType, cookieIdentity.RoleClaimType);
            identity.AddClaim(new Claim(TokenIdClaim, token.Id.ToString(CultureInfo.InvariantCulture)));
            identity.AddClaim(new Claim(TokenNameClaim, token.Name));
            var properties = new AuthenticationProperties { IssuedUtc = token.CreatedAt, ExpiresUtc = token.ExpiresAt };
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), properties, Scheme.Name));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            Response.Headers.WWWAuthenticate = "Bearer";
            return Task.CompletedTask;
        }
    }
}
