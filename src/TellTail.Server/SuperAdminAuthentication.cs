using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// Signs super-admins in to their console (<see cref="TenantConsole"/>), the only place that has this scheme: with the
/// session cookie a password sign-in sets, or <c>Authorization: Bearer tts_…</c>. Both are random secrets looked up in the
/// registry on every request, so signing out, revoking one or removing the super-admin ends them at once; no tenant's keys
/// are involved.
/// </summary>
internal sealed class SuperAdminAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, TenantRegistry registry, TenantOptions tenants)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "SuperAdmin";
    public const string CookieName = "TellTail.SuperAdmin";

    /// <summary>Claim holding the id of the session or token a request signed in with.</summary>
    private const string TokenIdClaim = "telltail:super_admin_token";

    /// <summary>Claim holding the access token's name; a session has none.</summary>
    private const string TokenNameClaim = "telltail:super_admin_token_name";

    /// <summary>Claim present when the super-admin was made by single sign-on.</summary>
    private const string ExternalClaim = "telltail:super_admin_external";

    /// <summary>Claim present when the super-admin signs in with two factors.</summary>
    private const string TwoFactorClaim = "telltail:super_admin_two_factor";

    /// <summary>
    /// Claim present on a session that must set two factors up before anything else (<see cref="ConsoleOptions.RequireTwoFactor"/>,
    /// or <see cref="SuperAdmin.MustSetUpTwoFactor"/>):
    /// decided on every request, so a session from before the setting was turned on owes it too. On an access token too,
    /// which can't set anything up: one made with the password alone (before it was required) waits for its super-admin.
    /// </summary>
    private const string SetupRequiredClaim = "telltail:super_admin_two_factor_setup";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        SuperAdminTokenKind kind;
        if (TryGetToken(Request, out var secret))
        {
            kind = SuperAdminTokenKind.Access;
        }
        else if (Request.Cookies.TryGetValue(CookieName, out secret) && !string.IsNullOrEmpty(secret))
        {
            kind = SuperAdminTokenKind.Session;
        }
        else
        {
            return AuthenticateResult.NoResult();
        }

        if (await registry.FindTokenAsync(secret, kind, Context.RequestAborted) is not { SuperAdmin: { } admin } token)
        {
            return AuthenticateResult.Fail("Invalid, expired or revoked sign-in.");
        }

        // A session of one with two-factor sign-in proved it, whichever node (and version) made it.
        if (kind == SuperAdminTokenKind.Session && admin.TwoFactor && !token.SecondFactor)
        {
            return AuthenticateResult.Fail("A session without the second factor.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, admin.Id.ToString(CultureInfo.InvariantCulture)),
                new Claim(ClaimTypes.Name, admin.UserName),
                new Claim(TokenIdClaim, token.Id.ToString(CultureInfo.InvariantCulture)),
            ],
            Scheme.Name);
        if (kind == SuperAdminTokenKind.Access)
        {
            identity.AddClaim(new Claim(TokenNameClaim, token.Name));
        }

        if (admin.External)
        {
            identity.AddClaim(new Claim(ExternalClaim, "true"));
        }

        if (admin.TwoFactor)
        {
            identity.AddClaim(new Claim(TwoFactorClaim, "true"));
        }
        else if (!admin.External && (tenants.Console.RequireTwoFactor || admin.MustSetUpTwoFactor))
        {
            identity.AddClaim(new Claim(SetupRequiredClaim, "true"));
        }

        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }

    /// <summary>The request's access token: one a browser can't add to a request another site makes.</summary>
    public static bool TryGetToken(HttpRequest request, [NotNullWhen(true)] out string? token)
    {
        var authorization = request.Headers.Authorization.ToString();
        const string bearer = "Bearer ";
        token = authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase) ? authorization[bearer.Length..].Trim() : null;
        return token is not null && token.StartsWith(SuperAdminToken.Prefix, StringComparison.Ordinal);
    }

    /// <summary>The signed-in super-admin's id.</summary>
    public static int IdOf(ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);

    /// <summary>The id of the session the request signed in with; null with an access token.</summary>
    public static int? SessionIdOf(ClaimsPrincipal user) =>
        user.HasClaim(c => c.Type == TokenNameClaim) || user.FindFirstValue(TokenIdClaim) is not { } id ? null : int.Parse(id, CultureInfo.InvariantCulture);

    /// <summary>Whether the super-admin signs in with single sign-on (and so has no password).</summary>
    public static bool IsExternal(ClaimsPrincipal user) => user.HasClaim(c => c.Type == ExternalClaim);

    /// <summary>Whether the super-admin signs in with a code of an authenticator app too.</summary>
    public static bool HasTwoFactor(ClaimsPrincipal user) => user.HasClaim(c => c.Type == TwoFactorClaim);

    /// <summary>Whether the session can only set two factors up (or sign out) until they have.</summary>
    public static bool MustSetUpTwoFactor(ClaimsPrincipal user) => user.HasClaim(c => c.Type == SetupRequiredClaim);

    /// <summary>The access token's name; null with a session.</summary>
    public static string? TokenNameOf(ClaimsPrincipal user) => user.FindFirstValue(TokenNameClaim);
}
