using Microsoft.AspNetCore.Identity;

namespace TellTail.Data.Users;

/// <summary>A local or (later) external user. Every user holds exactly one of <see cref="Role.All"/>.</summary>
public sealed class TellTailUser : IdentityUser
{
    /// <summary>
    /// The user name column's length (Identity's default schema). New users are held to it; SQLite doesn't enforce it,
    /// so an older SQLite store may hold longer names (they keep working there, but can't be copied to PostgreSQL).
    /// </summary>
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
