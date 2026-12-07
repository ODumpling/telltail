using Microsoft.EntityFrameworkCore;
using TellTail.Core.Pipelines;
using TellTail.Data.ApiKeys;

namespace TellTail.Data.LookupTables;

/// <summary>A lookup table without its contents.</summary>
public sealed record LookupTableInfo(string Name, IReadOnlyList<string> Columns, int Rows, long Bytes, Guid Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A lookup processor that uses a table: in which pipeline (<c>null</c> key: the global one) and where.</summary>
public sealed record LookupTableUse(ApiKey? Key, int Index, LookupProcessor Processor);

/// <summary>Reads and saves lookup tables, and finds the pipelines that use them.</summary>
public sealed class LookupTableService(MetadataDbContext db)
{
    /// <summary>Every table, by name, without contents.</summary>
    public async Task<IReadOnlyList<LookupTableInfo>> ListAsync(CancellationToken cancellationToken = default) =>
        [.. (await db.LookupTables.AsNoTracking()
                .Select(t => new { t.Name, t.Columns, t.Rows, t.Bytes, t.Version, t.CreatedAt, t.UpdatedAt })
                .ToListAsync(cancellationToken))
            .Select(t => new LookupTableInfo(t.Name, t.Columns, t.Rows, t.Bytes, t.Version, t.CreatedAt, t.UpdatedAt))
            .OrderBy(t => t.Name, StringComparer.Ordinal)];

    /// <summary>Each table's version, by name (cheap: what nodes compare to know which tables to reload).</summary>
    public async Task<Dictionary<string, Guid>> VersionsAsync(CancellationToken cancellationToken = default) =>
        await db.LookupTables.AsNoTracking().ToDictionaryAsync(t => t.Name, t => t.Version, StringComparer.Ordinal, cancellationToken);

    /// <summary>The table with its contents (not tracked), or null.</summary>
    public Task<LookupTable?> FindAsync(string name, CancellationToken cancellationToken = default) =>
        db.LookupTables.AsNoTracking().SingleOrDefaultAsync(t => t.Name == name, cancellationToken);

    /// <summary>Adds the table, or replaces the one of its name; returns the one it replaced (without contents), or null.</summary>
    public async Task<LookupTableInfo?> SaveAsync(
        string name, IReadOnlyList<string> columns, int rows, string content, long bytes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var table = await db.LookupTables.SingleOrDefaultAsync(t => t.Name == name, cancellationToken);
        var before = table is null ? null : new LookupTableInfo(table.Name, table.Columns, table.Rows, table.Bytes, table.Version, table.CreatedAt, table.UpdatedAt);
        if (table is null)
        {
            table = new LookupTable { Name = name, Content = content, CreatedAt = now };
            db.LookupTables.Add(table);
        }

        table.Columns = [.. columns];
        table.Rows = rows;
        table.Content = content;
        table.Bytes = bytes;
        table.Version = Guid.NewGuid();
        table.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return before;
    }

    /// <summary>Deletes the table; returns it (without contents), or null when there is none of that name.</summary>
    public async Task<LookupTableInfo?> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        if (await db.LookupTables.SingleOrDefaultAsync(t => t.Name == name, cancellationToken) is not { } table)
        {
            return null;
        }

        db.LookupTables.Remove(table);
        await db.SaveChangesAsync(cancellationToken);
        return new LookupTableInfo(table.Name, table.Columns, table.Rows, table.Bytes, table.Version, table.CreatedAt, table.UpdatedAt);
    }

    /// <summary>
    /// The lookup processors that use each table: in the global pipeline, and in every key's that isn't revoked (a key
    /// without the ingest permission may get it back, and its pipeline with it).
    /// </summary>
    public async Task<IReadOnlyList<(string Table, LookupTableUse Use)>> UsesAsync(CancellationToken cancellationToken = default)
    {
        var uses = new List<(string, LookupTableUse)>();
        var global = (await db.PipelineSettings.AsNoTracking().SingleAsync(cancellationToken)).Processors;
        Add(null, global);
        foreach (var key in await db.ApiKeys.AsNoTracking().Where(k => k.RevokedAt == null).OrderBy(k => k.Id).ToListAsync(cancellationToken))
        {
            Add(key, key.Pipeline);
        }

        return uses;

        void Add(ApiKey? key, IReadOnlyList<PipelineProcessor> processors)
        {
            for (var i = 0; i < processors.Count; i++)
            {
                if (processors[i] is LookupProcessor lookup)
                {
                    uses.Add((lookup.Table.Trim(), new LookupTableUse(key, i, lookup)));
                }
            }
        }
    }
}
