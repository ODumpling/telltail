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

    /// <summary>Most groups stored for one user (<see cref="Groups"/>).</summary>
    public const int MaxGroups = 1000;

    /// <summary>Longest group stored (<see cref="Groups"/>); a longer one is left out.</summary>
    public const int MaxGroupLength = 512;

    /// <summary>
    /// The groups their last single sign-on or directory sign-in said they are in (#363), as the provider sent them: OIDC
    /// role claim values, SAML role attribute values, LDAP group DNs, Windows token SIDs (and directory DNs). Replaced at
    /// every such sign-in; a password sign-in leaves them alone. Access policies that list groups match against these.
    /// </summary>
    public List<string> Groups { get; set; } = [];

    /// <summary>When <see cref="Groups"/> was last recorded; null when never (no external sign-in since groups were kept).</summary>
    public DateTimeOffset? GroupsUpdatedAt { get; set; }

    /// <summary>The sign-in that recorded <see cref="Groups"/> (<c>OIDC</c>, <c>SAML</c>, <c>LDAP</c>, <c>Windows</c>).</summary>
    public string? GroupsProvider { get; set; }
}
