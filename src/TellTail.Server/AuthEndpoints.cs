using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// First-run setup and cookie sign-in: <c>/api/auth</c>. Setup creates the first Admin and works only while no user exists.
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

        return app;
    }

    private static async Task<IResult> GetState(
        HttpContext http,
        UserManager<TellTailUser> users,
        IOptions<AuthOptions> options,
        IOptions<OidcOptions> oidc,
        CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return TypedResults.Ok(new AuthState(Enabled: false, SetupRequired: false, User: null, Oidc: null));
        }

        var signedIn = http.User.Identity is { IsAuthenticated: true, Name: { } name } ? new UserDto(name, http.User.GetRole()) : null;
        var setupRequired = signedIn is null && !await users.Users.AnyAsync(cancellationToken);
        var provider = oidc.Value.Enabled ? new OidcProvider(oidc.Value.DisplayName) : null;
        return TypedResults.Ok(new AuthState(Enabled: true, setupRequired, signedIn, provider));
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
        CancellationToken cancellationToken)
    {
        await gate.Lock.WaitAsync(cancellationToken);
        try
        {
            if (await users.Users.AnyAsync(cancellationToken))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Setup is already complete");
            }

            var (user, errors) = await UserEndpoints.CreateUserAsync(users, db, request.UserName, request.Password, Role.Admin, cancellationToken);
            if (user is null)
            {
                return errors!;
            }

            await signIn.SignInAsync(user, isPersistent: false);
            return TypedResults.Ok(new UserDto(user.UserName!, Role.Admin));
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    private static async Task<IResult> Login(Credentials request, SignInManager<TellTailUser> signIn)
    {
        var userName = request.UserName?.Trim() ?? "";
        var result = userName.Length == 0 || string.IsNullOrEmpty(request.Password)
            ? Microsoft.AspNetCore.Identity.SignInResult.Failed
            : await signIn.PasswordSignInAsync(userName, request.Password, isPersistent: false, lockoutOnFailure: true);
        if (result.Succeeded && await signIn.UserManager.FindByNameAsync(userName) is { } user)
        {
            var role = Role.All.FirstOrDefault((await signIn.UserManager.GetRolesAsync(user)).Contains);
            return TypedResults.Ok(new UserDto(user.UserName!, role));
        }

        // A disabled account (NotAllowed) gets the same answer as a wrong password, so it can't be probed.
        return TypedResults.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: result.IsLockedOut ? "Too many failed sign-in attempts. Try again in a few minutes." : "Invalid user name or password.");
    }

    private static async Task<IResult> Logout(SignInManager<TellTailUser> signIn)
    {
        await signIn.SignOutAsync();
        return TypedResults.NoContent();
    }

    public sealed record Credentials(string? UserName, string? Password);

    /// <summary>The signed-in user; <see cref="Role"/> is one of <see cref="Data.Users.Role.All"/>.</summary>
    public sealed record UserDto(string UserName, string? Role);

    /// <summary><see cref="Oidc"/> is set when OIDC sign-in is configured.</summary>
    public sealed record AuthState(bool Enabled, bool SetupRequired, UserDto? User, OidcProvider? Oidc);

    public sealed record OidcProvider(string DisplayName);
}
