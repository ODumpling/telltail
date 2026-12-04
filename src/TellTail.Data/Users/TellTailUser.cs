using Microsoft.AspNetCore.Identity;

namespace TellTail.Data.Users;

/// <summary>A local or (later) external user. Every user holds exactly one of <see cref="Role.All"/>.</summary>
public sealed class TellTailUser : IdentityUser
{
    /// <summary>The user name column's length (Identity's default schema); enforced by <see cref="UserNameLengthValidator"/>.</summary>
    public const int MaxUserNameLength = 256;

    public TellTailUser()
    {
    }

    public TellTailUser(string userName)
        : base(userName)
    {
    }

    /// <summary>A disabled user can't sign in and their existing sessions stop working.</summary>
    public bool Disabled { get; set; }
}

/// <summary>
/// Rejects user names longer than the column holds. SQLite doesn't enforce the length, PostgreSQL does: an unchecked
/// name would save on one and fail to copy to (or save on) the other.
/// </summary>
public sealed class UserNameLengthValidator : IUserValidator<TellTailUser>
{
    public Task<IdentityResult> ValidateAsync(UserManager<TellTailUser> manager, TellTailUser user) =>
        Task.FromResult(user.UserName is { Length: > TellTailUser.MaxUserNameLength }
            ? IdentityResult.Failed(new IdentityError
            {
                Code = "InvalidUserNameLength",
                Description = $"Use a user name of at most {TellTailUser.MaxUserNameLength} characters.",
            })
            : IdentityResult.Success);
}
