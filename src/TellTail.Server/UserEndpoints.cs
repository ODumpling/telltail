using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// User management for Admins: <c>/api/users</c>. Every user has exactly one role. An Admin can't change their own
/// role, disable or delete themselves, and no change may leave no enabled Admin.
/// </summary>
public static class UserEndpoints
{
    public static RouteGroupBuilder MapUserEndpoints(this RouteGroupBuilder api)
    {
        var users = api.MapGroup("/users").RequireAuthorization(UserAuthentication.AdminPolicy);
        users.MapGet("", List).WithName("ListUsers");
        users.MapPost("", Create).WithName("CreateUser");
        users.MapPatch("/{id}", Update).WithName("UpdateUser");
        users.MapPost("/{id}/password", ResetPassword).WithName("ResetUserPassword");
        users.MapDelete("/{id}", Delete).WithName("DeleteUser");
        return api;
    }

    /// <summary>
    /// Creates a user with <paramref name="role"/> and records <paramref name="audit"/>, in the transaction of the
    /// <see cref="UserAuthentication.UserGate"/> the caller holds (and commits); on failure returns a validation problem.
    /// </summary>
    internal static async Task<(TellTailUser? User, IResult? Errors)> CreateUserAsync(
        UserManager<TellTailUser> users,
        string? userName,
        string? password,
        string role,
        Func<TellTailUser, Task> audit)
    {
        var user = new TellTailUser(userName?.Trim() ?? "");
        if (string.IsNullOrEmpty(user.UserName))
        {
            return (null, ValidationProblem(IdentityResult.Failed(new IdentityError { Code = "InvalidUserName", Description = "A user name is required." })));
        }

        // The column's length, which PostgreSQL enforces and SQLite doesn't. Checked here, for new users only: an existing
        // longer name (saved before this check) must still sign in and be managed.
        if (user.UserName.Length > TellTailUser.MaxUserNameLength)
        {
            return (null, ValidationProblem(IdentityResult.Failed(new IdentityError
            {
                Code = "InvalidUserNameLength",
                Description = $"Use a user name of at most {TellTailUser.MaxUserNameLength} characters.",
            })));
        }

        var created = await users.CreateAsync(user, password ?? "");
        if (created.Succeeded)
        {
            created = await users.AddToRoleAsync(user, role);
        }

        if (!created.Succeeded)
        {
            return (null, ValidationProblem(created));
        }

        await audit(user);
        return (user, null);
    }

    private static async Task<IResult> List(MetadataDbContext db, CancellationToken cancellationToken)
    {
        var users = await db.Users.AsNoTracking().OrderBy(u => u.NormalizedUserName).ToListAsync(cancellationToken);
        var roles = await RolesByUserAsync(db, cancellationToken);
        var logins = await db.UserLogins.AsNoTracking().Select(l => new { l.UserId, l.LoginProvider }).ToListAsync(cancellationToken);
        var providers = logins.ToLookup(l => l.UserId, l => l.LoginProvider);
        return TypedResults.Ok(users.Select(u => ToDto(u, roles.GetValueOrDefault(u.Id), SignInsOf(providers[u.Id]))));
    }

    private static async Task<IResult> Create(
        CreateUserRequest request,
        HttpContext http,
        UserManager<TellTailUser> users,
        MetadataDbContext db,
        SignInManager<TellTailUser> signIn,
        IOptions<AuthOptions> options,
        UserAuthentication.UserGate gate,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        // The new user's password signs in (a cookie, which can create tokens): not with a token.
        if (AccessTokenAuthentication.RefuseAccessToken(http.User, "Access tokens can't create users") is { } refused)
        {
            return refused;
        }

        if (Role.Normalize(request.Role) is not { } role)
        {
            return InvalidRole();
        }

        await using var held = await gate.EnterAsync(db, cancellationToken);

        if (!await CallerIsStillAdminAsync(http, signIn, db, options, cancellationToken))
        {
            return TypedResults.Forbid();
        }

        var (user, errors) = await CreateUserAsync(
            users,
            request.UserName,
            request.Password,
            role,
            created => audit.RecordAsync(AuditActions.UserCreate, Target(created), $"Role: {role}", cancellationToken: cancellationToken));
        if (user is null)
        {
            return errors!;
        }

        await held.CommitAsync(cancellationToken);
        return TypedResults.Created((string?)null, ToDto(user, role));
    }

    private static async Task<IResult> Update(
        string id,
        UpdateUserRequest request,
        HttpContext http,
        UserManager<TellTailUser> users,
        MetadataDbContext db,
        SignInManager<TellTailUser> signIn,
        IOptions<AuthOptions> options,
        UserAuthentication.UserGate gate,
        IAuditLog audit,
        UserAccessTokenService tokens,
        CancellationToken cancellationToken)
    {
        string? newRole = null;
        if (request.Role is not null && (newRole = Role.Normalize(request.Role)) is null)
        {
            return InvalidRole();
        }

        await using var held = await gate.EnterAsync(db, cancellationToken);

        if (!await CallerIsStillAdminAsync(http, signIn, db, options, cancellationToken))
        {
            return TypedResults.Forbid();
        }

        if (await users.FindByIdAsync(id) is not { } user)
        {
            return TypedResults.NotFound();
        }

        var signIns = SignInsOf(await db.UserLogins.Where(l => l.UserId == user.Id).Select(l => l.LoginProvider).ToListAsync(cancellationToken));
        var currentRoles = await users.GetRolesAsync(user);
        var currentRole = Role.All.FirstOrDefault(currentRoles.Contains);
        newRole ??= currentRole;
        var disabled = request.Disabled ?? user.Disabled;
        if (newRole == currentRole && disabled == user.Disabled)
        {
            return TypedResults.Ok(ToDto(user, currentRole, signIns));
        }

        if (id == http.User.GetUserId())
        {
            return Conflict("You can't change your own role or disable yourself.");
        }

        // Enabling a user or raising their role gives an account's password (or single sign-on) more access, which a
        // leaked token mustn't do; demoting and disabling stay allowed, to contain an incident.
        if (((user.Disabled && !disabled) || RoleRank(newRole) < RoleRank(currentRole))
            && AccessTokenAuthentication.RefuseAccessToken(http.User, "Access tokens can't enable users or raise roles") is { } refused)
        {
            return refused;
        }

        if (await RemovesLastAdminAsync(db, user, currentRole, cancellationToken) && (newRole != Role.Admin || disabled))
        {
            return Conflict("At least one enabled Admin must remain.");
        }

        if (newRole != currentRole)
        {
            var changed = await users.RemoveFromRolesAsync(user, currentRoles);
            if (changed.Succeeded)
            {
                changed = await users.AddToRoleAsync(user, newRole!);
            }

            if (!changed.Succeeded)
            {
                return ValidationProblem(changed);
            }

            await audit.RecordAsync(
                AuditActions.UserRoleChange, Target(user), $"Role: {currentRole ?? "none"} → {newRole}", cancellationToken: cancellationToken);
        }

        if (disabled != user.Disabled)
        {
            user.Disabled = disabled;

            // A new stamp also ends the user's existing sessions.
            var changed = await users.UpdateSecurityStampAsync(user);
            if (!changed.Succeeded)
            {
                return ValidationProblem(changed);
            }

            // Disabling also deletes the user's access tokens (re-enabling doesn't bring them back).
            var revoked = disabled ? await tokens.DeleteAllAsync(user.Id, cancellationToken) : 0;
            await audit.RecordAsync(
                disabled ? AuditActions.UserDisable : AuditActions.UserEnable, Target(user), RevokedTokens(revoked), cancellationToken: cancellationToken);
        }

        await held.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(user, newRole, signIns));
    }

    /// <summary>Position in <see cref="Role.All"/> (0 = Admin, the highest); no role ranks below every role.</summary>
    private static int RoleRank(string? role)
    {
        for (var rank = 0; rank < Role.All.Count; rank++)
        {
            if (Role.All[rank] == role)
            {
                return rank;
            }
        }

        return Role.All.Count;
    }

    private static async Task<IResult> ResetPassword(
        string id,
        PasswordRequest request,
        HttpContext http,
        UserManager<TellTailUser> users,
        SignInManager<TellTailUser> signIn,
        MetadataDbContext db,
        IOptions<AuthOptions> options,
        IOptions<LdapOptions> ldap,
        UserAuthentication.UserGate gate,
        IAuditLog audit,
        UserAccessTokenService tokens,
        CancellationToken cancellationToken)
    {
        // A password (anyone's) signs in: a cookie, which can create tokens. Not with a token.
        if (AccessTokenAuthentication.RefuseAccessToken(http.User, "Access tokens can't set passwords") is { } refused)
        {
            return refused;
        }

        await using var held = await gate.EnterAsync(db, cancellationToken);

        if (!await CallerIsStillAdminAsync(http, signIn, db, options, cancellationToken))
        {
            return TypedResults.Forbid();
        }

        if (await users.FindByIdAsync(id) is not { } user)
        {
            return TypedResults.NotFound();
        }

        // The directory checks this user's password while LDAP password sign-in is on: a TellTail one would never be used.
        // With it off (the directory only serves Windows sign-in), a TellTail password is the user's way in besides Windows.
        if (ldap.Value.Enabled && ldap.Value.PasswordSignIn && await IsLdapUserAsync(db, user, cancellationToken))
        {
            return Conflict($"{user.UserName} signs in with a directory account: change the password in the directory.");
        }

        var password = request.Password ?? "";
        var errors = new List<IdentityError>();
        foreach (var validator in users.PasswordValidators)
        {
            errors.AddRange((await validator.ValidateAsync(users, user, password)).Errors);
        }

        if (errors.Count > 0)
        {
            return ValidationProblem(IdentityResult.Failed([.. errors]));
        }

        // New hash, lockout cleared, new security stamp (ends the user's sessions) in one save.
        user.PasswordHash = users.PasswordHasher.HashPassword(user, password);
        user.AccessFailedCount = 0;
        user.LockoutEnd = null;
        var updated = await users.UpdateSecurityStampAsync(user);
        if (!updated.Succeeded)
        {
            return ValidationProblem(updated);
        }

        // Like the sessions, the user's access tokens end.
        var revoked = await tokens.DeleteAllAsync(user.Id, cancellationToken);
        await audit.RecordAsync(
            AuditActions.UserPasswordReset,
            Target(user),
            revoked > 0 ? $"Sessions ended, lockout cleared, {RevokedTokens(revoked)}" : "Sessions ended, lockout cleared",
            cancellationToken: cancellationToken);
        await held.CommitAsync(cancellationToken);

        if (id == http.User.GetUserId() && http.User.GetAccessTokenId() is null)
        {
            // Keep the Admin who reset their own password signed in (by cookie; never for a token, refused above anyway).
            await signIn.SignInAsync(user, isPersistent: false);
        }

        return TypedResults.NoContent();
    }

    private static async Task<IResult> Delete(
        string id,
        HttpContext http,
        UserManager<TellTailUser> users,
        MetadataDbContext db,
        SignInManager<TellTailUser> signIn,
        IOptions<AuthOptions> options,
        UserAuthentication.UserGate gate,
        AlertAccess alerts,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        await using var held = await gate.EnterAsync(db, cancellationToken);

        if (!await CallerIsStillAdminAsync(http, signIn, db, options, cancellationToken))
        {
            return TypedResults.Forbid();
        }

        if (await users.FindByIdAsync(id) is not { } user)
        {
            return TypedResults.NotFound();
        }

        if (id == http.User.GetUserId())
        {
            return Conflict("You can't delete yourself.");
        }

        var role = Role.All.FirstOrDefault((await users.GetRolesAsync(user)).Contains);
        if (await RemovesLastAdminAsync(db, user, role, cancellationToken))
        {
            return Conflict("At least one enabled Admin must remain.");
        }

        var stopped = await alerts.UserDeletingAsync(id, cancellationToken);
        var deleted = await users.DeleteAsync(user);
        if (!deleted.Succeeded)
        {
            return ValidationProblem(deleted);
        }

        var details = new[] { role is null ? null : $"Role: {role}", stopped.Count == 0 ? null : $"Alert rules stopped: {string.Join(", ", stopped)}" }.OfType<string>().ToList();
        await audit.RecordAsync(AuditActions.UserDelete, Target(user), details.Count == 0 ? null : string.Join("; ", details), cancellationToken: cancellationToken);
        await held.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Re-checks, holding the gate, that the caller is still an enabled Admin with a current session: a change queued
    /// behind their own demotion, disabling or password reset must not run. Reads the database directly, not the
    /// caller entity cookie validation already loaded (and tracked) earlier in this request.
    /// </summary>
    private static async Task<bool> CallerIsStillAdminAsync(
        HttpContext http, SignInManager<TellTailUser> signIn, MetadataDbContext db, IOptions<AuthOptions> options, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return true;
        }

        var id = http.User.GetUserId();
        var stamp = http.User.FindFirstValue(signIn.Options.ClaimsIdentity.SecurityStampClaimType);
        var adminId = Role.Id(Role.Admin);
        return id is not null && stamp is not null && await db.Users.AsNoTracking().AnyAsync(
            u => u.Id == id && !u.Disabled && u.SecurityStamp == stamp && db.UserRoles.Any(ur => ur.UserId == u.Id && ur.RoleId == adminId),
            cancellationToken);
    }

    /// <summary>True when <paramref name="user"/> is the only enabled Admin.</summary>
    internal static async Task<bool> RemovesLastAdminAsync(MetadataDbContext db, TellTailUser user, string? role, CancellationToken cancellationToken)
    {
        if (role != Role.Admin || user.Disabled)
        {
            return false;
        }

        var adminId = Role.Id(Role.Admin);
        return !await db.UserRoles.AnyAsync(
            ur => ur.RoleId == adminId && ur.UserId != user.Id && db.Users.Any(u => u.Id == ur.UserId && !u.Disabled),
            cancellationToken);
    }

    private static async Task<Dictionary<string, string>> RolesByUserAsync(MetadataDbContext db, CancellationToken cancellationToken)
    {
        var assignments = await db.UserRoles.AsNoTracking().ToListAsync(cancellationToken);
        return assignments
            .Select(a => (a.UserId, Role: Role.All.FirstOrDefault(r => Role.Id(r) == a.RoleId)))
            .Where(a => a.Role is not null)
            .GroupBy(a => a.UserId)
            .ToDictionary(g => g.Key, g => Role.All.First(r => g.Any(a => a.Role == r)));
    }

    private static string? RevokedTokens(int count) => count switch
    {
        0 => null,
        1 => "1 access token revoked",
        _ => $"{count} access tokens revoked",
    };

    /// <summary>Audit target for <paramref name="user"/> (id and a snapshot of the user name).</summary>
    internal static AuditTarget Target(TellTailUser user) => new(AuditTargets.User, user.Id, user.UserName);

    /// <summary>Audit actor for <paramref name="user"/>, when it isn't (yet) the request's signed-in user.</summary>
    internal static AuditActor Actor(TellTailUser user) => new(AuditActorType.User, user.Id, user.UserName);

    private static UserSummary ToDto(TellTailUser user, string? role, SignIns signIns = default) =>
        new(user.Id, user.UserName!, role, user.Disabled, signIns.Sso, signIns.Ldap, signIns.Windows, user.Groups, user.GroupsUpdatedAt, user.GroupsProvider);

    /// <summary>Which kinds of sign-in a user's external logins (by provider) are.</summary>
    private static SignIns SignInsOf(IEnumerable<string> providers)
    {
        var signIns = default(SignIns);
        foreach (var provider in providers)
        {
            signIns = provider switch
            {
                LdapAuthentication.LoginProvider => signIns with { Ldap = true },
                WindowsAuthentication.LoginProvider => signIns with { Windows = true },
                _ => signIns with { Sso = true },
            };
        }

        return signIns;
    }

    private readonly record struct SignIns(bool Sso, bool Ldap, bool Windows);

    private static Task<bool> IsLdapUserAsync(MetadataDbContext db, TellTailUser user, CancellationToken cancellationToken) =>
        db.UserLogins.AnyAsync(l => l.UserId == user.Id && l.LoginProvider == LdapAuthentication.LoginProvider, cancellationToken);

    private static IResult InvalidRole() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["role"] = [$"Expected one of {string.Join(", ", Role.All)}."] });

    private static IResult Conflict(string title) => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: title);

    private static IResult ValidationProblem(IdentityResult result) =>
        TypedResults.ValidationProblem(result.Errors
            .GroupBy(e => e.Code.StartsWith("Password", StringComparison.Ordinal) ? "password" : "userName")
            .ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));

    /// <summary>
    /// <see cref="Sso"/>: the user signs in through an OIDC or SAML identity provider; <see cref="Ldap"/>: with a directory
    /// account; <see cref="Windows"/>: with Windows integrated sign-in. <see cref="Groups"/>: the groups their last such
    /// sign-in (<see cref="GroupsProvider"/>, at <see cref="GroupsUpdatedAt"/>) said they are in, which access policies match.
    /// </summary>
    public sealed record UserSummary(
        string Id,
        string UserName,
        string? Role,
        bool Disabled,
        bool Sso,
        bool Ldap,
        bool Windows,
        IReadOnlyList<string> Groups,
        DateTimeOffset? GroupsUpdatedAt,
        string? GroupsProvider);

    public sealed record CreateUserRequest(string? UserName, string? Password, string? Role);

    /// <summary>Omitted fields stay as they are.</summary>
    public sealed record UpdateUserRequest(string? Role, bool? Disabled);

    public sealed record PasswordRequest(string? Password);
}
