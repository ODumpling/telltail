using Microsoft.EntityFrameworkCore;
using TellTail.Core.Filters;
using TellTail.Data.ApiKeys;

namespace TellTail.Data.IngestFilters;

/// <summary>Reads and saves the global ingest filters and each API key's own filters.</summary>
public sealed class IngestFilterService(MetadataDbContext db)
{
    public async Task<IReadOnlyList<IngestFilter>> GetGlobalAsync(CancellationToken cancellationToken = default) =>
        (await db.IngestFilterSettings.AsNoTracking().SingleAsync(cancellationToken)).Filters;

    /// <summary>Replaces the global filters; returns the previous ones.</summary>
    public async Task<IReadOnlyList<IngestFilter>> SaveGlobalAsync(IReadOnlyList<IngestFilter> filters, CancellationToken cancellationToken = default)
    {
        var settings = await db.IngestFilterSettings.SingleAsync(cancellationToken);
        var before = settings.Filters;
        settings.Filters = [.. filters];
        await db.SaveChangesAsync(cancellationToken);
        return before;
    }

    /// <summary>Replaces a key's filters; returns the key and its previous filters, or null if there is no such key.</summary>
    public async Task<(ApiKey Key, IReadOnlyList<IngestFilter> Before)?> SaveKeyFiltersAsync(
        int keyId, IReadOnlyList<IngestFilter> filters, CancellationToken cancellationToken = default)
    {
        if (await db.ApiKeys.FindAsync([keyId], cancellationToken) is not { } key)
        {
            return null;
        }

        var before = key.IngestFilters;
        key.IngestFilters = [.. filters];
        await db.SaveChangesAsync(cancellationToken);
        return (key, before);
    }
}
