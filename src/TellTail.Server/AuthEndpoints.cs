using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// First-run setup and cookie sign-in: <c>/api/auth</c>. Setup creates the first Admin and works only while no user
/// exists.
/// </summary>
public static class AuthEndpoints
{
    public const string Path = $"{ApiEndpoints.Prefix}/auth";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup(Path).AllowAnonymous();
        auth.MapGet("/state", GetState).WithName("GetAuthState");
        auth.MapPost("/setup", Setup).WithName("Setup").RequireRateLimiting(UserAuthentication.LoginRateLimit);
        auth.MapPost("/login", Login).WithName("Login").RequireRateLimiting(UserAuthentication.LoginRateLimit);
        auth.MapPost("/logout", Logout).WithName("Logout");
        if (app.ServiceProvider.GetRequiredService<IOptions<OidcOptions>>().Value.Enabled)
        {
            auth.MapGet("/oidc/login", OidcLogin).WithName("OidcLogin");
        }

        if (app.ServiceProvider.GetRequiredService<IOptions<SamlOptions>>().Value.Enabled)
        {
            auth.MapSamlEndpoints();
        }

        if (app.ServiceProvider.GetRequiredService<IOptions<WindowsSignInOptions>>().Value.Enabled)
        {
            auth.MapWindowsEndpoints();
        }

        return app;
    }

    private static async Task<IResult> GetState(
        HttpContext http,
        UserManager<TellTailUser> users,
        IOptions<AuthOptions> options,
        IOptions<OidcOptions> oidc,
        IOptions<LdapOptions> ldap,
        IOptions<SamlOptions> saml,
        IOptions<WindowsSignInOptions> windows,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return TypedResults.Ok(new AuthState(Enabled: false, SetupRequired: false, User: null, Oidc: null, Ldap: null, Saml: null, Windows: null));
        }

        var signedIn = http.User.Identity is { IsAuthenticated: true, Name: { } name } ? new UserDto(name, http.User.GetRole()) : null;
        var setupRequired = signedIn is null && !await users.Users.AnyAsync(cancellationToken);
        var provider = oidc.Value.Enabled ? new OidcProvider(oidc.Value.DisplayName) : null;
        var directory = ldap.Value.Enabled && ldap.Value.PasswordSignIn ? new LdapProvider(ldap.Value.DisplayName) : null;
        var samlProvider = saml.Value.Enabled ? new SamlProvider(saml.Value.DisplayName) : null;
        var windowsProvider = windows.Value.Enabled ? new WindowsProvider(windows.Value.DisplayName, windows.Value.AutoSignIn) : null;
        return TypedResults.Ok(new AuthState(Enabled: true, setupRequired, signedIn, provider, directory, samlProvider, windowsProvider));
    }

    /// <summary>Starts OIDC sign-in; the provider redirects back to the callback, which signs in and goes to <paramref name="redirect"/>.</summary>
    private static IResult OidcLogin(string? redirect) =>
        TypedResults.Challenge(
            new AuthenticationProperties { RedirectUri = OidcAuthentication.SafeRedirect(redirect) },
            [OidcAuthentication.Scheme]);

    private static async Task<IResult> Setup(
        Credentials request,
        UserManager<TellTailUser> users,
        SignInManager<TellTailUser> signIn,
        MetadataDbContext db,
        UserAuthentication.UserGate gate,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        await using var held = await gate.EnterAsync(db, cancellationToken);
        if (await users.Users.AnyAsync(cancellationToken))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Setup is already complete");
        }

        var (user, errors) = await UserEndpoints.CreateUserAsync(
            users,
            request.UserName,
            request.Password,
            Role.Admin,
            created => audit.RecordAsync(
                AuditActions.Setup, UserEndpoints.Target(created), "Created the first Admin", actor: UserEndpoints.Actor(created), cancellationToken: cancellationToken));
        if (user is null)
        {
            return errors!;
        }

        await held.CommitAsync(cancellationToken);
        await signIn.SignInAsync(user, isPersistent: false);
        return TypedResults.Ok(new UserDto(user.UserName!, Role.Admin));
    }

    /// <summary>
    /// Password sign-in: with the directory (<see cref="LdapAuthentication"/>) when LDAP password sign-in is on and the
    /// user name is a directory user's, else with the TellTail password.
    /// </summary>
    private static async Task<IResult> Login(
        Credentials request, HttpContext http, SignInManager<TellTailUser> signIn, MetadataDbContext db, IAuditLog audit, CancellationToken cancellationToken)
    {
        var userName = request.UserName?.Trim() ?? "";
        if (http.RequestServices.GetService<LdapAuthentication.LdapSignIn>() is { } ldap
            && await ldap.TrySignInAsync(userName, request.Password ?? "", cancellationToken) is { } directoryResult)
        {
            return directoryResult;
        }

        var user = userName.Length == 0 ? null : await signIn.UserManager.FindByNameAsync(userName);
        var hasPassword = user is not null && await signIn.UserManager.HasPasswordAsync(user);
        var result = Microsoft.AspNetCore.Identity.SignInResult.Failed;
        if (!string.IsNullOrEmpty(request.Password))
        {
            if (hasPassword)
            {
                result = await signIn.PasswordSignInAsync(user!, request.Password, isPersistent: false, lockoutOnFailure: true);
            }
            else
            {
                // An unknown user, or one without a TellTail password (Windows, single sign-on, directory): no password can
                // be right, so nothing counts toward the lockout, which would also refuse their own sign-in (anyone could
                // lock them out). Checked against a stand-in hash all the same, so the answer takes as long as a wrong one.
                VerifyStandInHash(signIn.UserManager, request.Password);
            }
        }

        var actor = user is null ? new AuditActor(AuditActorType.Anonymous, null, userName.Length == 0 ? null : userName) : UserEndpoints.Actor(user);
        if (result.Succeeded && user is not null)
        {
            await audit.RecordAsync(AuditActions.Login, details: "Password", actor: actor, cancellationToken: cancellationToken);
            var role = Role.All.FirstOrDefault((await signIn.UserManager.GetRolesAsync(user)).Contains);
            return TypedResults.Ok(new UserDto(user.UserName!, role));
        }

        var reason = user is null ? "Unknown user name"
            : string.IsNullOrEmpty(request.Password) ? "No password"
            : !hasPassword ? "The user has no TellTail password"
            : result.IsLockedOut ? "Locked out after too many failed attempts"
            : result.IsNotAllowed ? "The user is disabled"
            : "Wrong password";

        // A failed attempt may leave a rejected (concurrent) lockout counter update tracked; don't let the audit save retry it.
        db.ChangeTracker.Clear();
        await audit.RecordAsync(AuditActions.Login, details: reason, outcome: AuditOutcome.Failure, actor: actor, cancellationToken: cancellationToken);

        // A disabled account (NotAllowed) gets the same answer as a wrong password, so it can't be probed.
        return TypedResults.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: result.IsLockedOut ? "Too many failed sign-in attempts. Try again in a few minutes." : "Invalid user name or password.");
    }

    /// <summary>A hash of a random password, made once by the server's password hasher.</summary>
    private static string? standInHash;

    /// <summary>Checks <paramref name="password"/> against <see cref="standInHash"/>: the work of a wrong password, for none.</summary>
    private static void VerifyStandInHash(UserManager<TellTailUser> users, string password)
    {
        var user = new TellTailUser();
        var hash = standInHash ??= users.PasswordHasher.HashPassword(user, Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
        users.PasswordHasher.VerifyHashedPassword(user, hash, password);
    }

    private static async Task<IResult> Logout(HttpContext http, SignInManager<TellTailUser> signIn, IAuditLog audit, CancellationToken cancellationToken)
    {
        // With an access token nothing is signed in to sign out (revoke the token instead), so nothing is recorded either.
        if (http.User.GetAccessTokenId() is not null)
        {
            return TypedResults.NoContent();
        }

        if (http.User.GetRole() is not null)
        {
            await audit.RecordAsync(AuditActions.Logout, cancellationToken: cancellationToken);
        }

        await signIn.SignOutAsync();
        return TypedResults.NoContent();
    }

    public sealed record Credentials(string? UserName, string? Password);


    /// <summary>The signed-in user; <see cref="Role"/> is one of <see cref="Data.Users.Role.All"/>.</summary>
    public sealed record UserDto(string UserName, string? Role);

    /// <summary>
    /// <see cref="Oidc"/> is set when OIDC sign-in is configured, <see cref="Ldap"/> when LDAP sign-in is, <see cref="Saml"/>
    /// when SAML is, <see cref="Windows"/> when Windows integrated sign-in is.
    /// </summary>
    public sealed record AuthState(
        bool Enabled, bool SetupRequired, UserDto? User, OidcProvider? Oidc, LdapProvider? Ldap, SamlProvider? Saml, WindowsProvider? Windows);

    public sealed record OidcProvider(string DisplayName);

    /// <summary>SAML sign-in starts at <c>/api/auth/saml/login</c>, like OIDC's button.</summary>
    public sealed record SamlProvider(string DisplayName);

    /// <summary>Directory accounts sign in with the same user name and password form.</summary>
    public sealed record LdapProvider(string DisplayName);

    /// <summary>
    /// Windows sign-in starts at <c>/api/auth/windows/login</c>; with <see cref="AutoSignIn"/> the login page goes there on
    /// its own (once).
    /// </summary>
    public sealed record WindowsProvider(string DisplayName, bool AutoSignIn);
}
