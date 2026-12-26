using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using QRCoder;
using TellTail.Data.ApiKeys;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>How a second factor went (<see cref="ConsoleTwoFactor.VerifyAsync"/>).</summary>
internal enum SecondFactor
{
    /// <summary>A code of their authenticator app.</summary>
    App,

    /// <summary>One of their recovery codes, which is used up now.</summary>
    RecoveryCode,

    /// <summary>Neither: counted toward the lockout.</summary>
    Wrong,

    /// <summary>A code of their app that was taken already (or of an earlier time step): counted toward the lockout.</summary>
    Replayed,

    /// <summary>
    /// A code of an app, from one who has none here: theirs was left behind by a moved registry
    /// (<see cref="SuperAdmin.MustSetUpTwoFactor"/>), so only a recovery code gets them in. Not counted: no such code can.
    /// </summary>
    NoApp,

    /// <summary>Locked out: no code is checked.</summary>
    LockedOut,

    /// <summary>Their key can't be decrypted (the console's key ring lost it): nobody gets in with it, until it is reset.</summary>
    Unreadable,
}

/// <summary>
/// Two-factor sign-in of super-admins with a password (TOTP, <see cref="Totp"/>): the key of their authenticator app,
/// encrypted with the console's key ring (<see cref="ConsoleOidc.ApplicationName"/>, in the registry), and recovery codes,
/// of which only hashes are kept. What a browser holds between two steps (the key being set up, a sign-in waiting for its
/// code) is protected with the key ring too, for a while, rather than kept in the registry: any node takes the next step.
/// </summary>
internal sealed class ConsoleTwoFactor(IDataProtectionProvider protection, TenantRegistry registry, TenantOptions options, TimeProvider time, ILogger<ConsoleTwoFactor> logger)
{
    /// <summary>How many recovery codes a super-admin gets.</summary>
    public const int RecoveryCodeCount = 10;

    /// <summary>How long after the password its code may be given.</summary>
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long a key being set up waits for its first code.</summary>
    public static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(15);

    // 10 random bytes: 16 Base32 characters, 80 bits; too many to try, so a fast hash of them is enough.
    private const int RecoveryCodeBytes = 10;

    private readonly IDataProtector _keys = protection.CreateProtector("TellTail.Console.TwoFactor.Key");
    private readonly IDataProtector _setups = protection.CreateProtector("TellTail.Console.TwoFactor.Setup");
    private readonly IDataProtector _challenges = protection.CreateProtector("TellTail.Console.TwoFactor.SignIn");

    /// <summary>A new key for <paramref name="admin"/>'s app, and what sets it up: until its first code is given, it is kept nowhere but in <see cref="Setup.Token"/>.</summary>
    public Setup NewSetup(SuperAdmin admin)
    {
        var key = Totp.NewKey();
        var issuer = $"TellTail {Tenant.ConsoleSlug}.{TenantOptions.NormalizeHost(options.BaseDomain)}";
        var uri = Totp.Uri(issuer, admin.UserName, key);
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        var qrCode = new SvgQRCode(data).GetGraphic(4, "#000000", "#ffffff", drawQuietZones: true, SvgQRCode.SizingMode.ViewBoxAttribute);
        var token = Protect(_setups, string.Create(CultureInfo.InvariantCulture, $"{admin.Id}:{Convert.ToBase64String(key)}"), SetupLifetime);
        return new Setup(token, Group(Totp.ToBase32(key)), uri, qrCode);
    }

    /// <summary>The key a <see cref="Setup.Token"/> of <paramref name="adminId"/>'s sets up; null when it ran out, or isn't theirs.</summary>
    public byte[]? ReadSetup(string? token, int adminId) =>
        Unprotect(_setups, token) is { } payload && payload.Split(':') is [var id, var key] && id == adminId.ToString(CultureInfo.InvariantCulture)
            ? Convert.FromBase64String(key)
            : null;

    /// <summary>The key, as the registry keeps it.</summary>
    public string Protect(byte[] key) => _keys.Protect(Convert.ToBase64String(key));

    /// <summary>
    /// Whether <paramref name="admin"/>'s right password asks for a second factor: they have two-factor sign-in, or must set
    /// it up again (<see cref="SuperAdmin.MustSetUpTwoFactor"/>), which one of the recovery codes they kept lets them do.
    /// </summary>
    public static bool AsksForCode(SuperAdmin admin) => admin.TwoFactor || admin.MustSetUpTwoFactor;

    /// <summary>
    /// What the browser sends back with the code, after <paramref name="admin"/>'s right password: whose sign-in it is, until
    /// <see cref="ChallengeLifetime"/> from now, while their password and key are as they are now, and until a second
    /// factor is taken (<see cref="SuperAdmin.TwoFactorUses"/>): it signs in once.
    /// </summary>
    public string Challenge(SuperAdmin admin) =>
        Protect(_challenges, string.Create(CultureInfo.InvariantCulture, $"{admin.Id}:{Stamp(admin)}"), ChallengeLifetime);

    /// <summary>
    /// The super-admin whose sign-in <paramref name="challenge"/> goes on; null when it ran out, their password or key
    /// changed since, or a second factor was taken since. <see cref="VerifyAsync"/> takes one only while none was taken
    /// meanwhile, either: of two at once with the same challenge, one gets in.
    /// </summary>
    public async Task<SuperAdmin?> ReadChallengeAsync(string? challenge, CancellationToken cancellationToken) =>
        Unprotect(_challenges, challenge) is { } payload
        && payload.Split(':') is [var id, var stamp]
        && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var adminId)
        && await registry.FindSuperAdminAsync(adminId, cancellationToken) is { } admin
        && AsksForCode(admin)
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Stamp(admin)), Encoding.ASCII.GetBytes(stamp))
            ? admin
            : null;

    /// <summary>
    /// Checks a second factor of <paramref name="admin"/>, as read just before: a code of their app, or a recovery code,
    /// which is used up; either only while no other was taken since (<see cref="SuperAdmin.TwoFactorUses"/>). Each counts
    /// toward the lockout before it is checked (<see cref="TenantRegistry.AdmitCodeAsync"/>), as wrong passwords do, and
    /// while it lasts none is checked. A right one ends the count.
    /// </summary>
    public async Task<SecondFactor> VerifyAsync(SuperAdmin admin, string? code, CancellationToken cancellationToken)
    {
        var typed = new string([.. (code ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-')]).ToLowerInvariant();
        var appCode = typed.Length == Totp.Digits && typed.All(char.IsAsciiDigit);
        if (appCode && admin.TwoFactorSecret is null)
        {
            return SecondFactor.NoApp;
        }

        if (!await registry.AdmitCodeAsync(admin.Id, admin.TwoFactorLockouts, cancellationToken))
        {
            return SecondFactor.LockedOut;
        }

        var result = SecondFactor.Wrong;
        if (appCode)
        {
            if (Unprotect(admin.TwoFactorSecret) is not { } key)
            {
                return SecondFactor.Unreadable;
            }

            if (Totp.Match(key, typed, time.GetUtcNow()) is { } step)
            {
                result = await registry.UseTwoFactorStepAsync(admin.Id, admin.TwoFactorSecret!, step, admin.TwoFactorUses, cancellationToken)
                    ? SecondFactor.App
                    : SecondFactor.Replayed;
            }
        }
        else if (typed.Length > 0 && await registry.UseRecoveryCodeAsync(admin.Id, ApiKeyTokens.Hash(typed), admin.TwoFactorUses, cancellationToken))
        {
            result = SecondFactor.RecoveryCode;
        }

        if (result is SecondFactor.App or SecondFactor.RecoveryCode)
        {
            await registry.ResetFailedSignInsAsync(admin.Id, cancellationToken);
        }

        return result;
    }

    /// <summary>The time step of <paramref name="code"/> for a key being set up; null when it isn't one of its codes now.</summary>
    public long? Match(byte[] key, string? code)
    {
        var typed = new string([.. (code ?? "").Where(char.IsAsciiDigit)]);
        return typed.Length == Totp.Digits ? Totp.Match(key, typed, time.GetUtcNow()) : null;
    }

    /// <summary>New recovery codes, as shown once (<c>xxxx-xxxx-xxxx-xxxx</c>), and the hashes the registry keeps.</summary>
    public static (IReadOnlyList<string> Codes, IReadOnlyList<string> Hashes) NewRecoveryCodes()
    {
        var codes = Enumerable.Range(0, RecoveryCodeCount).Select(_ => Totp.ToBase32(RandomNumberGenerator.GetBytes(RecoveryCodeBytes)).ToLowerInvariant()).ToList();
        return ([.. codes.Select(Group)], [.. codes.Select(ApiKeyTokens.Hash)]);
    }

    /// <summary>
    /// What a pending sign-in of <paramref name="admin"/> holds of their password and key, so that a change to either ends
    /// it, and of the second factors taken (<see cref="SuperAdmin.TwoFactorUses"/>, which only counts up), so that taking one does too.
    /// </summary>
    private static string Stamp(SuperAdmin admin) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{admin.PasswordHash}\n{admin.TwoFactorSecret}\n{admin.TwoFactorUses}"))))[..32];

    /// <summary>Groups of four, as a key is typed in and recovery codes are read.</summary>
    private static string Group(string text) => string.Join('-', text.Chunk(4).Select(chunk => new string(chunk)));

    private byte[]? Unprotect(string? secret)
    {
        if (secret is null)
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(_keys.Unprotect(secret));
        }
        catch (CryptographicException ex)
        {
            // Never the key itself: only that it can't be read.
            logger.LogError(ex, "A super-admin's two-factor key can't be decrypted with the console's key ring; reset their two-factor sign-in");
            return null;
        }
    }

    /// <summary>
    /// <paramref name="payload"/> for the browser to hold until <paramref name="lifetime"/> from now, by this server's clock
    /// (<see cref="TimeProvider"/>), which nodes share closely enough for minutes.
    /// </summary>
    private string Protect(IDataProtector protector, string payload, TimeSpan lifetime) =>
        protector.Protect(string.Create(CultureInfo.InvariantCulture, $"{(time.GetUtcNow() + lifetime).ToUnixTimeSeconds()}:{payload}"));

    /// <summary>What <see cref="Protect(IDataProtector, string, TimeSpan)"/> protected, while it lasts; else null.</summary>
    private string? Unprotect(IDataProtector protector, string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText))
        {
            return null;
        }

        try
        {
            var text = protector.Unprotect(protectedText);
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            return colon > 0
                && long.TryParse(text.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var expires)
                && time.GetUtcNow().ToUnixTimeSeconds() < expires
                    ? text[(colon + 1)..]
                    : null;
        }
        catch (CryptographicException)
        {
            // Not one of the console's (or of a key it lost).
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// A key being set up: <see cref="Token"/> is sent back with its first code; <see cref="Key"/> is typed into an app that
    /// can't read <see cref="QrCode"/> (an SVG image of <see cref="Uri"/>).
    /// </summary>
    internal sealed record Setup(string Token, string Key, string Uri, string QrCode);
}
