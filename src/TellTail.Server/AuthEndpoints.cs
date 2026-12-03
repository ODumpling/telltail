using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace TellTail.Server;

/// <summary>
/// First-run setup and cookie sign-in: <c>/api/auth</c>. Setup creates the admin and works only while no user exists.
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
        return app;
    }

    private static async Task<IResult> GetState(
        HttpContext http, UserManager<IdentityUser> users, IOptions<AuthOptions> options, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return TypedResults.Ok(new AuthState(Enabled: false, SetupRequired: false, User: null));
        }

        var signedIn = http.User.Identity is { IsAuthenticated: true, Name: { } name } ? new UserDto(name) : null;
        var setupRequired = signedIn is null && !await users.Users.AnyAsync(cancellationToken);
        return TypedResults.Ok(new AuthState(Enabled: true, setupRequired, signedIn));
    }

    private static async Task<IResult> Setup(
        Credentials request,
        UserManager<IdentityUser> users,
        SignInManager<IdentityUser> signIn,
        UserAuthentication.SetupGate gate,
        CancellationToken cancellationToken)
    {
        await gate.Lock.WaitAsync(cancellationToken);
        try
        {
            if (await users.Users.AnyAsync(cancellationToken))
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Setup is already complete");
            }

            var user = new IdentityUser(request.UserName?.Trim() ?? "");
            var created = string.IsNullOrEmpty(user.UserName)
                ? IdentityResult.Failed(new IdentityError { Code = "InvalidUserName", Description = "A user name is required." })
                : await users.CreateAsync(user, request.Password ?? "");
            if (!created.Succeeded)
            {
                return TypedResults.ValidationProblem(created.Errors
                    .GroupBy(e => e.Code.StartsWith("Password", StringComparison.Ordinal) ? "password" : "userName")
                    .ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));
            }

            await signIn.SignInAsync(user, isPersistent: false);
            return TypedResults.Ok(new UserDto(user.UserName!));
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    private static async Task<IResult> Login(Credentials request, SignInManager<IdentityUser> signIn)
    {
        var userName = request.UserName?.Trim() ?? "";
        var result = userName.Length == 0 || string.IsNullOrEmpty(request.Password)
            ? Microsoft.AspNetCore.Identity.SignInResult.Failed
            : await signIn.PasswordSignInAsync(userName, request.Password, isPersistent: false, lockoutOnFailure: true);
        if (result.Succeeded)
        {
            var user = await signIn.UserManager.FindByNameAsync(userName);
            return TypedResults.Ok(new UserDto(user?.UserName ?? userName));
        }

        return TypedResults.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: result.IsLockedOut ? "Too many failed sign-in attempts. Try again in a few minutes." : "Invalid user name or password.");
    }

    private static async Task<IResult> Logout(SignInManager<IdentityUser> signIn)
    {
        await signIn.SignOutAsync();
        return TypedResults.NoContent();
    }

    public sealed record Credentials(string? UserName, string? Password);

    public sealed record UserDto(string UserName);

    public sealed record AuthState(bool Enabled, bool SetupRequired, UserDto? User);
}
