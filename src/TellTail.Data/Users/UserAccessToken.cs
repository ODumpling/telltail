namespace TellTail.Data.Users;

/// <summary>
/// A personal access token: signs scripts and the command-line client in as its user (<c>Authorization: Bearer ttu_…</c>),
/// with the user's current role. Only a hash of the token is stored; the token itself is shown once, on creation. Deleting
/// the user deletes their tokens; so do disabling the user and resetting their password (both end the user's sessions).
/// </summary>
public sealed class UserAccessToken
{
    public const int MaxNameLength = 200;

    /// <summary>Lifetime when the request names none.</summary>
    public const int DefaultLifetimeDays = 90;

    /// <summary>Longest lifetime a token can have: tokens always expire.</summary>
    public const int MaxLifetimeDays = 365;

    /// <summary>How stale <see cref="LastUsedAt"/> may get before a use updates it, so busy scripts don't write on every request.</summary>
    public static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(5);

    public int Id { get; set; }

    public required string UserId { get; set; }

    /// <summary>What the token is for, such as <c>cli on build-01</c>.</summary>
    public required string Name { get; set; }

    /// <summary>Lowercase hex SHA-256 of the token.</summary>
    public required string TokenHash { get; set; }

    /// <summary>Leading characters of the token, safe to display so tokens can be told apart.</summary>
    public required string TokenPrefix { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When the token last signed a request in, to within <see cref="LastUsedPrecision"/>; null if never.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }
}
