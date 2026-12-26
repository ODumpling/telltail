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

    /// <summary>Longest <see cref="TwoFactorSecret"/>.</summary>
    public const int MaxTwoFactorSecretLength = 1024;

    public int Id { get; set; }

    public required string UserName { get; set; }

    /// <summary><see cref="UserName"/> in upper case, unique.</summary>
    public required string NormalizedName { get; set; }

    /// <summary>The password hash (ASP.NET Core Identity's format); empty for one who signs in with single sign-on: no password matches it.</summary>
    public required string PasswordHash { get; set; }

    /// <summary>
    /// The identity provider of one made by single sign-on, with <see cref="ExternalSubject"/>: for OIDC its issuer and the
    /// <c>sub</c>, for SAML <c>saml:</c> and its entity ID, and the NameID. Null for one with a password. The pair is unique.
    /// </summary>
    public string? ExternalIssuer { get; set; }

    public string? ExternalSubject { get; set; }

    /// <summary>Signs in with single sign-on, and has no password.</summary>
    public bool External => ExternalSubject is not null;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Wrong passwords since the last right one.</summary>
    public int FailedSignIns { get; set; }

    /// <summary>
    /// Wrong two-factor codes since the last right one: counted apart from wrong passwords, which anyone who knows the name
    /// can make, so that only codes, given after the right password, make lockouts grow (<see cref="TwoFactorLockouts"/>).
    /// </summary>
    public int FailedCodes { get; set; }

    /// <summary>No sign-in until then, after too many wrong passwords or two-factor codes.</summary>
    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>
    /// The key of their authenticator app (TOTP), encrypted with the console's key ring; null without two-factor sign-in.
    /// Only one with a password has one: an identity provider asks for its own second factor.
    /// </summary>
    public string? TwoFactorSecret { get; set; }

    /// <summary>The time step of the last code that was taken: no code of it, or of an earlier one, is taken again.</summary>
    public long TwoFactorLastStep { get; set; }

    /// <summary>
    /// Second factors taken so far (codes of their app, recovery codes), only ever counting up: a sign-in waiting for its
    /// code holds the number, and gets in only while it is still the same, adding one; so it gets in once.
    /// </summary>
    public long TwoFactorUses { get; set; }

    /// <summary>
    /// Lockouts in a row that wrong two-factor codes (<see cref="FailedCodes"/>) caused: each lasts twice as long as the one
    /// before, up to a day, so a stolen password can't try codes at a steady pace for months. Wrong passwords don't add to
    /// it. A right code, a new password or a reset ends the run.
    /// </summary>
    public int TwoFactorLockouts { get; set; }

    /// <summary>Since when they sign in with two factors; null without.</summary>
    public DateTimeOffset? TwoFactorEnabledAt { get; set; }

    /// <summary>
    /// Must set two-factor sign-in up again before anything else, though it may not be required of everyone: they had it,
    /// and it was left behind (a registry moved to PostgreSQL leaves the key ring that encrypted their key). They sign in with
    /// the password and one of the recovery codes they kept (which come along), and can do nothing else until they have set
    /// it up, or it is reset.
    /// </summary>
    public bool MustSetUpTwoFactor { get; set; }

    /// <summary>Signs in with a code from an authenticator app after the password.</summary>
    public bool TwoFactor => TwoFactorSecret is not null;

    public static string Normalize(string name) => name.Trim().ToUpperInvariant();
}

/// <summary>
/// A recovery code of a super-admin with two-factor sign-in (<see cref="SuperAdmin.TwoFactorSecret"/>): signs in once in
/// place of a code from their authenticator app. Only a hash of it is stored.
/// </summary>
public sealed class SuperAdminRecoveryCode
{
    public int Id { get; set; }

    public int SuperAdminId { get; set; }

    /// <summary>Lowercase hex SHA-256 of the code, as typed without dashes and in lower case.</summary>
    public required string CodeHash { get; set; }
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

    /// <summary>
    /// A session that signed in with a second factor (a code, or a recovery code). One without it is refused while its
    /// super-admin has two-factor sign-in: so a session a node made with the password alone (one running a version from
    /// before two-factor sign-in, during an upgrade) doesn't get in. Always false on an access token.
    /// </summary>
    public bool SecondFactor { get; set; }
}
