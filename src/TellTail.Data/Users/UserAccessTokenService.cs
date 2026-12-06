using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using TellTail.Data.ApiKeys;

namespace TellTail.Data.Users;

/// <summary>Creates, lists, deletes and resolves <see cref="UserAccessToken"/>s.</summary>
public sealed class UserAccessTokenService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>What every access token starts with, so it can't be mistaken for an API key (<c>tt_</c>).</summary>
    public const string Prefix = "ttu_";

    private const int DisplayPrefixLength = 12;

    /// <summary>Whether <paramref name="token"/> looks like an access token (rather than an API key).</summary>
    public static bool IsAccessToken([NotNullWhen(true)] string? token) => token is not null && token.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Stores a new token for <paramref name="userId"/> and returns it with its secret, which cannot be recovered later.</summary>
    public async Task<(UserAccessToken Token, string Secret)> CreateAsync(
        string userId, string name, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        var secret = Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        var token = new UserAccessToken
        {
            UserId = userId,
            Name = name,
            TokenHash = ApiKeyTokens.Hash(secret),
            TokenPrefix = secret[..DisplayPrefixLength],
            CreatedAt = now,
            ExpiresAt = now + lifetime,
        };
        db.UserAccessTokens.Add(token);
        await db.SaveChangesAsync(cancellationToken);
        return (token, secret);
    }

    /// <summary>The user's tokens, expired ones included, newest first.</summary>
    public async Task<IReadOnlyList<UserAccessToken>> ListAsync(string userId, CancellationToken cancellationToken = default) =>
        await db.UserAccessTokens.AsNoTracking().Where(t => t.UserId == userId).OrderByDescending(t => t.Id).ToListAsync(cancellationToken);

    /// <summary>Deletes one of the user's tokens; null if the user has no such token.</summary>
    public async Task<UserAccessToken?> DeleteAsync(string userId, int id, CancellationToken cancellationToken = default)
    {
        var token = await db.UserAccessTokens.SingleOrDefaultAsync(t => t.Id == id && t.UserId == userId, cancellationToken);
        if (token is null)
        {
            return null;
        }

        db.UserAccessTokens.Remove(token);
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    /// <summary>Deletes every token of the user (in the caller's transaction, if any); returns how many there were.</summary>
    public Task<int> DeleteAllAsync(string userId, CancellationToken cancellationToken = default) =>
        db.UserAccessTokens.Where(t => t.UserId == userId).ExecuteDeleteAsync(cancellationToken);

    /// <summary>
    /// The unexpired token with this secret, if any, noting the use (at most every <see cref="UserAccessToken.LastUsedPrecision"/>).
    /// Doesn't check the user: the caller does.
    /// </summary>
    public async Task<UserAccessToken?> FindActiveAsync(string secret, CancellationToken cancellationToken = default)
    {
        var hash = ApiKeyTokens.Hash(secret);
        var token = await db.UserAccessTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
        var now = time.GetUtcNow();
        if (token is null || token.ExpiresAt <= now)
        {
            return null;
        }

        if (token.LastUsedAt is not { } used || now - used >= UserAccessToken.LastUsedPrecision)
        {
            await db.UserAccessTokens.Where(t => t.Id == token.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, now), cancellationToken);
            token.LastUsedAt = now;
        }

        return token;
    }

    /// <summary>Whether the token with this id still exists and hasn't expired.</summary>
    public async Task<bool> IsActiveAsync(int id, CancellationToken cancellationToken = default)
    {
        var token = await db.UserAccessTokens.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);
        return token is not null && token.ExpiresAt > time.GetUtcNow();
    }
}
