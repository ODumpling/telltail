using Microsoft.EntityFrameworkCore;

namespace TellTail.Data.ApiKeys;

/// <summary>Creates, lists, revokes and resolves API keys.</summary>
public sealed class ApiKeyService(MetadataDbContext db, TimeProvider time)
{
    /// <summary>Stores a new key and returns it with its token; the token cannot be recovered later.</summary>
    public async Task<(ApiKey Key, string Token)> CreateAsync(
        string title,
        string? minimumLevel,
        IReadOnlyDictionary<string, string> appliedProperties,
        ApiKeyPermissions permissions,
        CancellationToken cancellationToken = default)
    {
        var token = ApiKeyTokens.Generate();
        var key = new ApiKey
        {
            Title = title,
            TokenHash = ApiKeyTokens.Hash(token),
            TokenPrefix = ApiKeyTokens.DisplayPrefix(token),
            MinimumLevel = minimumLevel,
            AppliedProperties = new Dictionary<string, string>(appliedProperties),
            Permissions = permissions,
            CreatedAt = time.GetUtcNow(),
        };
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(cancellationToken);
        return (key, token);
    }

    /// <summary>All keys, revoked ones included, newest first.</summary>
    public async Task<IReadOnlyList<ApiKey>> ListAsync(CancellationToken cancellationToken = default) =>
        await db.ApiKeys.AsNoTracking().OrderByDescending(k => k.Id).ToListAsync(cancellationToken);

    /// <summary>
    /// Revokes a key; null if it does not exist. Revoking twice keeps the first revocation time
    /// (<c>Changed</c> is false the second time).
    /// </summary>
    public async Task<(ApiKey Key, bool Changed)?> RevokeAsync(int id, CancellationToken cancellationToken = default)
    {
        var key = await db.ApiKeys.FindAsync([id], cancellationToken);
        if (key is null)
        {
            return null;
        }

        var changed = key.RevokedAt is null;
        key.RevokedAt ??= time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return (key, changed);
    }

    /// <summary>Whether the key with this id exists, isn't revoked and has <paramref name="permission"/>.</summary>
    public async Task<bool> IsActiveAsync(int id, ApiKeyPermissions permission, CancellationToken cancellationToken = default)
    {
        var key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.Id == id && k.RevokedAt == null, cancellationToken);
        return key is not null && key.Permissions.HasFlag(permission);
    }

    /// <summary>The active (non-revoked) key with this token, if any.</summary>
    public Task<ApiKey?> FindActiveAsync(string token, CancellationToken cancellationToken = default)
    {
        var hash = ApiKeyTokens.Hash(token);
        return db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.TokenHash == hash && k.RevokedAt == null, cancellationToken);
    }
}
