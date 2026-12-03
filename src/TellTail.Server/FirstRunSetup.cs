using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Users;

namespace TellTail.Server;

/// <summary>
/// The setup token: first-run setup needs it, so whoever reaches a fresh install first can't just claim it. It is
/// <c>Auth:SetupToken</c> when set, else generated once into the metadata store (all nodes share it) and logged at
/// every startup while no user exists.
/// </summary>
public static class FirstRunSetup
{
    /// <summary>No look-alike characters; 24 of them ≈ 119 bits.</summary>
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>While sign-in is on and no user exists: ensures there is a token and logs it (or where it comes from).</summary>
    public static async Task InitializeSetupTokenAsync(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;
        if (!options.Enabled)
        {
            return;
        }

        // Under the user gate, so a node starting while another completes setup sees either the users or the token.
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        await using var held = await scope.ServiceProvider.GetRequiredService<UserAuthentication.UserGate>().EnterAsync(db, CancellationToken.None);
        if (await db.Users.AnyAsync())
        {
            return;
        }

        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(FirstRunSetup));
        if (Configured(options) is not null)
        {
            logger.LogWarning("TellTail isn't set up yet: open it in a browser and create the admin with the setup token from Auth:SetupToken");
            return;
        }

        if (await db.SetupTokens.AsNoTracking().SingleOrDefaultAsync() is not { } token)
        {
            token = new SetupToken { Token = RandomNumberGenerator.GetString(Alphabet, 24), CreatedAt = DateTimeOffset.UtcNow };
            db.SetupTokens.Add(token);
            await db.SaveChangesAsync();
            await held.CommitAsync(CancellationToken.None);
        }

        // Warning: the Windows Event Log and default container logs show it.
        logger.LogWarning(
            "TellTail isn't set up yet: open it in a browser and create the admin. Setup token: {SetupToken}", token.Token);
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is the setup token. Call holding the <see cref="UserAuthentication.UserGate"/>,
    /// whose transaction then deletes the stored token, so it works once.
    /// </summary>
    internal static async Task<bool> RedeemAsync(MetadataDbContext db, AuthOptions options, string? candidate, CancellationToken cancellationToken)
    {
        var stored = await db.SetupTokens.SingleOrDefaultAsync(cancellationToken);
        var expected = Configured(options) ?? stored?.Token;
        var given = candidate?.Trim().ToUpperInvariant() ?? "";
        if (expected is null || !CryptographicOperations.FixedTimeEquals(Hash(given), Hash(expected.ToUpperInvariant())))
        {
            return false;
        }

        if (stored is not null)
        {
            db.SetupTokens.Remove(stored);
            await db.SaveChangesAsync(cancellationToken);
        }

        return true;
    }

    private static string? Configured(AuthOptions options) => string.IsNullOrWhiteSpace(options.SetupToken) ? null : options.SetupToken.Trim();

    // Fixed-length inputs for the constant-time comparison.
    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}
