using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace TellTail.Data.LookupTables;

/// <summary>Serialises changes to lookup tables with saves of the pipelines that use them.</summary>
public static class LookupTableStore
{
    /// <summary>Postgres advisory lock key of <see cref="LockLookupTablesAsync"/> (see Cluster's list of keys).</summary>
    public const long LockKey = 0x5454_4C45_4144_0007;

    // The transactions that hold the lock, so taking it again inside one does nothing.
    private static readonly ConditionalWeakTable<IDbContextTransaction, object> Holders = [];

    /// <summary>
    /// Serialises lookup table uploads and deletes with saves of parsing pipelines (the global one and each key's), also
    /// across nodes sharing the metadata store, so a table's in-use and column checks, and the limits on all tables, can't
    /// race a pipeline save or another upload: take it before reading the tables or pipelines, and commit the change with
    /// <see cref="LookupTableLock.CommitAsync"/>. It opens the transaction the change runs in, which holds a database-wide
    /// lock until it ends (Postgres: a transaction-scoped advisory lock; SQLite: <c>BEGIN IMMEDIATE</c>, the write lock).
    /// Inside a transaction already open, it joins that one; taking it again inside a transaction that holds it does nothing.
    /// </summary>
    public static async Task<LookupTableLock> LockLookupTablesAsync(this MetadataDbContext db, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.HoldsLookupTableLock())
        {
            return new LookupTableLock(null);
        }

        var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        try
        {
            if (db.Database.IsNpgsql())
            {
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
            return new LookupTableLock(transaction);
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

    /// <summary>Whether <paramref name="db"/>'s open transaction holds <see cref="LockLookupTablesAsync"/>.</summary>
    public static bool HoldsLookupTableLock(this MetadataDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Database.CurrentTransaction is { } current && Holders.TryGetValue(current, out _);
    }
}

/// <summary>The held <see cref="LookupTableStore.LockLookupTablesAsync"/>: disposing rolls back what wasn't committed and releases it.</summary>
public sealed class LookupTableLock : IAsyncDisposable
{
    // Null when the lock joined a transaction that was already open.
    private readonly IDbContextTransaction? _transaction;

    internal LookupTableLock(IDbContextTransaction? transaction) => _transaction = transaction;

    /// <summary>Commits the change (when the lock opened the transaction; else the transaction's owner does).</summary>
    public Task CommitAsync(CancellationToken cancellationToken = default) => _transaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => _transaction?.DisposeAsync() ?? ValueTask.CompletedTask;
}
