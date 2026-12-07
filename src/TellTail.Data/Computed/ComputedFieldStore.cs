using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace TellTail.Data.Computed;

/// <summary>Reads the computed fields queries use, and serialises changes to them with saves of what uses them.</summary>
public static class ComputedFieldStore
{
    /// <summary>Postgres advisory lock key of <see cref="LockComputedFieldsAsync"/> (see Cluster's list of keys).</summary>
    public const long LockKey = 0x5454_4C45_4144_0006;

    // The transactions that hold the lock, so taking it again inside one does nothing.
    private static readonly ConditionalWeakTable<IDbContextTransaction, object> Holders = [];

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

    /// <summary>Whether any of <paramref name="queries"/> names a computed field (<c>$name</c>), so its save takes <see cref="LockComputedFieldsAsync"/>.</summary>
    public static bool UseComputedFields(params IEnumerable<string?> queries) =>
        queries.Any(q => q is not null && q.Contains('$', StringComparison.Ordinal) && TellTail.Query.TqlParser.ComputedFieldReferences(q).Count > 0);

    /// <summary>
    /// Serialises computed field changes (create, rename, redefine, delete) with saves of signals, alert rules and
    /// dashboards that use computed fields, also across nodes sharing the metadata store, so a field's in-use check and
    /// its count limit can't race them: take it before reading the fields, and commit the change with
    /// <see cref="ComputedFieldLock.CommitAsync"/>. It opens the transaction the change runs in, which holds a
    /// database-wide lock until it ends (Postgres: a transaction-scoped advisory lock; SQLite: <c>BEGIN IMMEDIATE</c>,
    /// the write lock). Inside a transaction already open (a template import), it joins that one: the lock is then held,
    /// and the change committed, with it. Taking it again inside a transaction that holds it does nothing: a template
    /// import takes it before its first write, and the saves it makes join it (taken only at the first save that uses
    /// <c>$name</c>, with row locks from earlier saves held, it could deadlock with a change holding it that waits for
    /// one of those rows).
    /// </summary>
    public static async Task<ComputedFieldLock> LockComputedFieldsAsync(this MetadataDbContext db, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.HoldsComputedFieldLock())
        {
            return new ComputedFieldLock(null);
        }

        var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            if (db.Database.IsNpgsql())
            {
                // Waits as long as the holder takes (an import can take a while), not the command timeout.
                var timeout = db.Database.GetCommandTimeout();
                db.Database.SetCommandTimeout(0);
                try
                {
                    await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({LockKey})", cancellationToken);
                }
                finally
                {
                    db.Database.SetCommandTimeout(timeout);
                }
            }

            Holders.AddOrUpdate(db.Database.CurrentTransaction!, new());
            return new ComputedFieldLock(transaction);
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }

            throw;
        }
    }

    /// <summary>Whether <paramref name="db"/>'s open transaction holds <see cref="LockComputedFieldsAsync"/>.</summary>
    public static bool HoldsComputedFieldLock(this MetadataDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Database.CurrentTransaction is { } current && Holders.TryGetValue(current, out _);
    }
}

/// <summary>The held <see cref="ComputedFieldStore.LockComputedFieldsAsync"/>: disposing rolls back what wasn't committed and releases it.</summary>
public sealed class ComputedFieldLock : IAsyncDisposable
{
    // Null when the lock joined a transaction that was already open.
    private readonly IDbContextTransaction? _transaction;

    internal ComputedFieldLock(IDbContextTransaction? transaction) => _transaction = transaction;

    /// <summary>Commits the change (when the lock opened the transaction; else the transaction's owner does).</summary>
    public Task CommitAsync(CancellationToken cancellationToken = default) => _transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => _transaction?.DisposeAsync() ?? ValueTask.CompletedTask;
}
