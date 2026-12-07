using Microsoft.EntityFrameworkCore;
using TellTail.Core.Pipelines;
using TellTail.Data.ApiKeys;

namespace TellTail.Data.Pipelines;

/// <summary>Reads and saves the global parsing pipeline and each API key's own pipeline.</summary>
public sealed class PipelineService(MetadataDbContext db)
{
    public async Task<IReadOnlyList<PipelineProcessor>> GetGlobalAsync(CancellationToken cancellationToken = default) =>
        (await db.PipelineSettings.AsNoTracking().SingleAsync(cancellationToken)).Processors;

    /// <summary>Replaces the global pipeline; returns the previous one.</summary>
    public async Task<IReadOnlyList<PipelineProcessor>> SaveGlobalAsync(IReadOnlyList<PipelineProcessor> processors, CancellationToken cancellationToken = default)
    {
        var settings = await db.PipelineSettings.SingleAsync(cancellationToken);
        var before = settings.Processors;
        settings.Processors = [.. processors];
        await db.SaveChangesAsync(cancellationToken);
        return before;
    }

    /// <summary>The keys whose pipeline runs (not revoked, with the ingest permission, a pipeline set), not tracked.</summary>
    public async Task<IReadOnlyList<ApiKey>> GetKeysWithPipelinesAsync(CancellationToken cancellationToken = default) =>
        [.. (await db.ApiKeys.AsNoTracking().Where(k => k.RevokedAt == null).ToListAsync(cancellationToken))
            .Where(k => k.Permissions.HasFlag(ApiKeyPermissions.Ingest) && k.Pipeline.Count > 0)];

    /// <summary>The key (not tracked), or null if there is no such key.</summary>
    public Task<ApiKey?> FindKeyAsync(int keyId, CancellationToken cancellationToken = default) =>
        db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.Id == keyId, cancellationToken);

    /// <summary>Replaces a key's pipeline; returns the key and its previous pipeline, or null if there is no such key.</summary>
    public async Task<(ApiKey Key, IReadOnlyList<PipelineProcessor> Before)?> SaveKeyPipelineAsync(
        int keyId, IReadOnlyList<PipelineProcessor> processors, CancellationToken cancellationToken = default)
    {
        if (await db.ApiKeys.FindAsync([keyId], cancellationToken) is not { } key)
        {
            return null;
        }

        var before = key.Pipeline;
        key.Pipeline = [.. processors];
        await db.SaveChangesAsync(cancellationToken);
        return (key, before);
    }
}
