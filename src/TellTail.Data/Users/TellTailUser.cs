using Microsoft.AspNetCore.Identity;

namespace TellTail.Data.Users;

/// <summary>A local or (later) external user. Every user holds exactly one of <see cref="Role.All"/>.</summary>
public sealed class TellTailUser : IdentityUser
{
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
