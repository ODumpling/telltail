using Microsoft.EntityFrameworkCore;

namespace TellTail.Data.Computed;

/// <summary>Reads the computed fields queries use.</summary>
public static class ComputedFieldStore
{
    /// <summary>
    /// Every computed field, for parsing a query (<see cref="TellTail.Query.TqlParser.Parse"/>). Read for each query
    /// rather than cached, so an edit applies on every node at once; the table is small (at most
    /// <see cref="TellTail.Query.ComputedFields.MaxCount"/> rows) and a definition is parsed only when a query uses it.
    /// </summary>
    public static async Task<TellTail.Query.ComputedFields> LoadComputedFieldsAsync(this MetadataDbContext db, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        var fields = await db.ComputedFields.AsNoTracking().ToListAsync(cancellationToken);
        return fields.Count == 0 ? TellTail.Query.ComputedFields.Empty : new(fields.Select(f => (f.Name, f.Definition)));
    }
}
