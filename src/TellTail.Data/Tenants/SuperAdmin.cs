namespace TellTail.Data.Tenants;

/// <summary>
/// An account that manages the tenants, and nothing else: it isn't a user of any of them (the default one included), so no
/// tenant's Admin can make, change or restore one.
/// </summary>
public sealed class SuperAdmin
{
    public const int MaxNameLength = 100;

    /// <summary>Longest <see cref="ExternalIssuer"/> and <see cref="ExternalSubject"/>.</summary>
    public const int MaxExternalLength = 256;

    public int Id { get; set; }

    public required string UserName { get; set; }

    /// <summary><see cref="UserName"/> in upper case, unique.</summary>
    public required string NormalizedName { get; set; }

    /// <summary>The password hash (ASP.NET Core Identity's format); empty for one who signs in with single sign-on: no password matches it.</summary>
    public required string PasswordHash { get; set; }

    /// <summary>
    /// The identity provider (its issuer) of one made by single sign-on, with <see cref="ExternalSubject"/> (its <c>sub</c>);
    /// null for one with a password. The pair is unique.
    /// </summary>
    public string? ExternalIssuer { get; set; }

    public string? ExternalSubject { get; set; }

    /// <summary>Signs in with single sign-on, and has no password.</summary>
    public bool External => ExternalSubject is not null;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Wrong passwords since the last right one.</summary>
    public int FailedSignIns { get; set; }

    /// <summary>No sign-in until then, after too many wrong passwords.</summary>
    public DateTimeOffset? LockedUntil { get; set; }

    public static string Normalize(string name) => name.Trim().ToUpperInvariant();
}

public enum SuperAdminTokenKind
{
    /// <summary>A browser's sign-in: sent as a cookie.</summary>
    Session,

    /// <summary>A token for scripts and the command-line client: sent as <c>Authorization: Bearer tts_…</c>.</summary>
    Access,
}

/// <summary>What signs a <see cref="SuperAdmin"/> in on each request. Only a hash of it is stored.</summary>
public sealed class SuperAdminToken
{
    public const int MaxNameLength = 200;

    /// <summary>What every access token starts with, so it can't be mistaken for a tenant user's (<c>ttu_</c>) or an API key (<c>tt_</c>).</summary>
    public const string Prefix = "tts_";

    public const int DefaultLifetimeDays = 90;
    public const int MaxLifetimeDays = 365;

    public int Id { get; set; }

    public int SuperAdminId { get; set; }

    public SuperAdmin? SuperAdmin { get; set; }

    public SuperAdminTokenKind Kind { get; set; }

    /// <summary>What an access token is for; empty for a session.</summary>
    public required string Name { get; set; }

    /// <summary>Lowercase hex SHA-256 of the token.</summary>
    public required string TokenHash { get; set; }

    /// <summary>Leading characters of an access token, so they can be told apart; empty for a session.</summary>
    public required string TokenPrefix { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}
