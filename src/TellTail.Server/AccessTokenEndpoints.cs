using System.Globalization;
using Microsoft.AspNetCore.Identity;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// Personal access tokens (<see cref="AccessTokenAuthentication"/>): any signed-in user manages their own at
/// <c>/api/auth/tokens</c>; Admins list and revoke anyone's at <c>/api/users/{id}/tokens</c>. Creating a token needs the
/// sign-in cookie, not a token, so a leaked token can't mint longer-lived ones. The secret is returned only by create.
/// </summary>
public static class AccessTokenEndpoints
{
    public static IEndpointRouteBuilder MapAccessTokenEndpoints(this IEndpointRouteBuilder app)
    {
        var own = app.MapGroup($"{AuthEndpoints.Path}/tokens").RequireAuthorization(UserAuthentication.ViewerPolicy);
        own.MapGet("", ListOwn).WithName("ListAccessTokens");
        own.MapPost("", Create).WithName("CreateAccessToken");
        own.MapDelete("/{id:int}", RevokeOwn).WithName("RevokeAccessToken");

        var users = app.MapGroup($"{ApiEndpoints.Prefix}/users/{{id}}/tokens").RequireAuthorization(UserAuthentication.AdminPolicy);
        users.MapGet("", ListUser).WithName("ListUserAccessTokens");
        users.MapDelete("/{tokenId:int}", RevokeUser).WithName("RevokeUserAccessToken");
        return app;
    }

    private static async Task<IResult> ListOwn(HttpContext http, UserManager<TellTailUser> users, UserAccessTokenService tokens, CancellationToken cancellationToken) =>
        users.GetUserId(http.User) is { } userId
            ? TypedResults.Ok((await tokens.ListAsync(userId, cancellationToken)).Select(ToDto))
            : SignInOff();

    private static async Task<IResult> Create(
        CreateTokenRequest request,
        HttpContext http,
        UserManager<TellTailUser> users,
        UserAccessTokenService tokens,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (users.GetUserId(http.User) is not { } userId)
        {
            return SignInOff();
        }

        if (http.User.GetAccessTokenId() is not null)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Access tokens can't create access tokens",
                detail: "Sign in with your password (or single sign-on) to create one.");
        }

        var errors = new Dictionary<string, string[]>();
        var name = request.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > UserAccessToken.MaxNameLength || name.Contains('\0'))
        {
            errors["name"] = [$"A name of 1–{UserAccessToken.MaxNameLength} characters is required."];
        }

        var days = request.ExpiresInDays ?? UserAccessToken.DefaultLifetimeDays;
        if (days is < 1 or > UserAccessToken.MaxLifetimeDays)
        {
            errors["expiresInDays"] = [$"Expected 1–{UserAccessToken.MaxLifetimeDays} days."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var (token, secret) = await tokens.CreateAsync(userId, name, TimeSpan.FromDays(days), cancellationToken);
        await audit.RecordAsync(
            AuditActions.AccessTokenCreate,
            Target(token),
            $"Expires {token.ExpiresAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            cancellationToken: cancellationToken);
        return TypedResults.Created((string?)null, new CreatedToken(ToDto(token), secret));
    }

    private static async Task<IResult> RevokeOwn(
        int id, HttpContext http, UserManager<TellTailUser> users, UserAccessTokenService tokens, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (users.GetUserId(http.User) is not { } userId)
        {
            return SignInOff();
        }

        if (await tokens.DeleteAsync(userId, id, cancellationToken) is not { } token)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AccessTokenRevoke, Target(token), cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ListUser(string id, UserManager<TellTailUser> users, UserAccessTokenService tokens, CancellationToken cancellationToken) =>
        await users.FindByIdAsync(id) is null
            ? TypedResults.NotFound()
            : TypedResults.Ok((await tokens.ListAsync(id, cancellationToken)).Select(ToDto));

    private static async Task<IResult> RevokeUser(
        string id, int tokenId, UserManager<TellTailUser> users, UserAccessTokenService tokens, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await users.FindByIdAsync(id) is not { } user || await tokens.DeleteAsync(id, tokenId, cancellationToken) is not { } token)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AccessTokenRevoke, Target(token), $"Owner: {user.UserName}", cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>With sign-in off there are no users, so no tokens (and none needed).</summary>
    private static IResult SignInOff() => TypedResults.Problem(
        statusCode: StatusCodes.Status400BadRequest,
        title: "Sign-in is off",
        detail: "Access tokens belong to users; with Auth:Enabled=false no token is needed.");

    private static AuditTarget Target(UserAccessToken token) =>
        new(AuditTargets.AccessToken, token.Id.ToString(CultureInfo.InvariantCulture), token.Name);

    private static TokenDto ToDto(UserAccessToken token) =>
        new(token.Id, token.Name, token.TokenPrefix, token.CreatedAt, token.ExpiresAt, token.LastUsedAt);

    /// <param name="ExpiresInDays">1–365; default 90.</param>
    public sealed record CreateTokenRequest(string? Name, int? ExpiresInDays);

    public sealed record TokenDto(int Id, string Name, string Prefix, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? LastUsedAt);

    /// <summary><see cref="Token"/> is the secret, shown only here.</summary>
    public sealed record CreatedToken(TokenDto AccessToken, string Token);
}
