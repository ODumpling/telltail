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
        BrowserAccess? browser = null,
        CancellationToken cancellationToken = default)
    {
        if (browser is not null && permissions != ApiKeyPermissions.Ingest)
        {
            throw new ArgumentException("A public key only ingests.", nameof(permissions));
        }

        var token = ApiKeyTokens.Generate();
        var key = new ApiKey
        {
            Title = title,
            TokenHash = ApiKeyTokens.Hash(token),
            TokenPrefix = ApiKeyTokens.DisplayPrefix(token),
            MinimumLevel = minimumLevel,
            AppliedProperties = new Dictionary<string, string>(appliedProperties),
            Permissions = permissions,
            IsPublic = browser is not null,
            AllowedOrigins = [.. browser?.AllowedOrigins ?? []],
            RequestsPerMinute = browser?.RequestsPerMinute,
            ClientRequestsPerMinute = browser?.ClientRequestsPerMinute,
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

    /// <summary>
    /// Saves a public key's origins and rate limits: the key and its settings before, null if it doesn't exist. Throws
    /// <see cref="InvalidOperationException"/> for a key that isn't public.
    /// </summary>
    public async Task<(ApiKey Key, BrowserAccess Before)?> SaveBrowserAccessAsync(int id, BrowserAccess browser, CancellationToken cancellationToken = default)
    {
        var key = await db.ApiKeys.FindAsync([id], cancellationToken);
        if (key is null)
        {
            return null;
        }

        if (!key.IsPublic)
        {
            throw new InvalidOperationException("Only a public key has browser settings.");
        }

        var before = BrowserAccess.Of(key);
        key.AllowedOrigins = [.. browser.AllowedOrigins];
        key.RequestsPerMinute = browser.RequestsPerMinute;
        key.ClientRequestsPerMinute = browser.ClientRequestsPerMinute;
        await db.SaveChangesAsync(cancellationToken);
        return (key, before);
    }

    /// <summary>The allowed origins of every active public key, distinct (for CORS preflight, which carries no key).</summary>
    public async Task<IReadOnlyList<string>> ListPublicOriginsAsync(CancellationToken cancellationToken = default)
    {
        var origins = await db.ApiKeys.AsNoTracking()
            .Where(k => k.IsPublic && k.RevokedAt == null)
            .Select(k => k.AllowedOrigins)
            .ToListAsync(cancellationToken);
        return [.. origins.SelectMany(o => o).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Whether the key with this id exists, isn't revoked and has <paramref name="permission"/> (to read, it also mustn't
    /// be public: <see cref="ApiKey.CanRead"/>).
    /// </summary>
    public async Task<bool> IsActiveAsync(int id, ApiKeyPermissions permission, CancellationToken cancellationToken = default)
    {
        var key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.Id == id && k.RevokedAt == null, cancellationToken);
        return key is not null && key.Permissions.HasFlag(permission) && (!permission.HasFlag(ApiKeyPermissions.Read) || key.CanRead);
    }

    /// <summary>The active (non-revoked) key with this token, if any.</summary>
    public Task<ApiKey?> FindActiveAsync(string token, CancellationToken cancellationToken = default)
    {
        var hash = ApiKeyTokens.Hash(token);
        return db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.TokenHash == hash && k.RevokedAt == null, cancellationToken);
    }
}

/// <summary>A public key's browser settings (<see cref="ApiKey.IsPublic"/>): normalized allowed origins and rate limit overrides.</summary>
public sealed record BrowserAccess(IReadOnlyList<string> AllowedOrigins, int? RequestsPerMinute, int? ClientRequestsPerMinute)
{
    public static BrowserAccess Of(ApiKey key) => new([.. key.AllowedOrigins], key.RequestsPerMinute, key.ClientRequestsPerMinute);
}
