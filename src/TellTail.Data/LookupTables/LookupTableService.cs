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

    /// <summary>Each table's version, by name (cheap, never the contents: what nodes compare to know which tables to reload).</summary>
    public async Task<Dictionary<string, Guid>> VersionsAsync(CancellationToken cancellationToken = default) =>
        await db.LookupTables.AsNoTracking().Select(t => new { t.Name, t.Version })
            .ToDictionaryAsync(t => t.Name, t => t.Version, StringComparer.Ordinal, cancellationToken);

    /// <summary>The table without its contents, or null.</summary>
    public async Task<LookupTableInfo?> FindInfoAsync(string name, CancellationToken cancellationToken = default) =>
        (await InfoAsync(name, cancellationToken))?.Info;

    /// <summary>The table with its contents (not tracked), or null.</summary>
    public Task<LookupTable?> FindAsync(string name, CancellationToken cancellationToken = default) =>
        db.LookupTables.AsNoTracking().SingleOrDefaultAsync(t => t.Name == name, cancellationToken);

    /// <summary>
    /// Adds the table, or replaces the one of its name; returns the one it replaced (without contents), or null. The old
    /// contents are never read.
    /// </summary>
    public async Task<LookupTableInfo?> SaveAsync(
        string name, IReadOnlyList<string> columns, int rows, string content, long bytes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var existing = await InfoAsync(name, cancellationToken);
        var table = new LookupTable
        {
            Id = existing?.Id ?? 0,
            Name = name,
            Columns = [.. columns],
            Rows = rows,
            Content = content,
            Bytes = bytes,
            Version = Guid.NewGuid(),
            CreatedAt = existing?.Info.CreatedAt ?? now,
            UpdatedAt = now,
        };
        if (existing is null)
        {
            db.LookupTables.Add(table);
        }
        else
        {
            // Updated in place, without loading the row (and its contents) first.
            var entry = db.LookupTables.Attach(table);
            foreach (var property in new[] { nameof(LookupTable.Columns), nameof(LookupTable.Rows), nameof(LookupTable.Content), nameof(LookupTable.Bytes), nameof(LookupTable.Version), nameof(LookupTable.UpdatedAt) })
            {
                entry.Property(property).IsModified = true;
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.Entry(table).State = EntityState.Detached;
        }

        return existing?.Info;
    }

    /// <summary>Deletes the table; returns it (without contents), or null when there is none of that name.</summary>
    public async Task<LookupTableInfo?> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        if (await InfoAsync(name, cancellationToken) is not { } existing)
        {
            return null;
        }

        await db.LookupTables.Where(t => t.Id == existing.Id).ExecuteDeleteAsync(cancellationToken);
        return existing.Info;
    }

    /// <summary>
    /// The tables the lookup processors of the global pipeline and every key's that isn't revoked use, with the key
    /// column and case setting each looks up by (what each node holds in memory, and indexes).
    /// </summary>
    public async Task<IReadOnlyList<(string Table, string KeyColumn, bool IgnoreCase)>> ReferencesAsync(CancellationToken cancellationToken = default)
    {
        var pipelines = new List<IReadOnlyList<PipelineProcessor>> { await db.PipelineSettings.AsNoTracking().Select(p => p.Processors).SingleAsync(cancellationToken) };
        pipelines.AddRange(await db.ApiKeys.AsNoTracking().Where(k => k.RevokedAt == null).Select(k => k.Pipeline).ToListAsync(cancellationToken));
        return
        [
            .. pipelines.SelectMany(p => p).OfType<LookupProcessor>()
                .Select(l => (l.Table.Trim(), l.KeyColumn.Trim(), l.IgnoreCase))
                .Distinct(),
        ];
    }

    /// <summary>The table's id and description (never its contents), or null.</summary>
    private async Task<(int Id, LookupTableInfo Info)?> InfoAsync(string name, CancellationToken cancellationToken)
    {
        var found = await db.LookupTables.AsNoTracking().Where(t => t.Name == name)
            .Select(t => new { t.Id, t.Name, t.Columns, t.Rows, t.Bytes, t.Version, t.CreatedAt, t.UpdatedAt })
            .SingleOrDefaultAsync(cancellationToken);
        return found is null ? null : (found.Id, new LookupTableInfo(found.Name, found.Columns, found.Rows, found.Bytes, found.Version, found.CreatedAt, found.UpdatedAt));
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
