using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace TellTail.Data;

/// <summary>Postgres advisory locks taken with the metadata context's open transaction (the gates' cross-node locks).</summary>
public static class AdvisoryLocks
{
    /// <summary>
    /// Takes the transaction-scoped advisory lock <paramref name="key"/> (Postgres only; does nothing on other providers),
    /// waiting as long as its holder takes (a template import or restore can take a while), not the command timeout. Only
    /// <paramref name="cancellationToken"/> (the request's) ends the wait: Postgres cancels the waiting statement. The
    /// timeout is restored afterwards, so later commands in the transaction keep it.
    /// </summary>
    public static async Task WaitForTransactionLockAsync(this DatabaseFacade database, long key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        if (!database.IsNpgsql())
        {
            return;
        }

        await database.WithoutCommandTimeoutAsync(
            () => database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({key})", cancellationToken));
    }

    /// <summary>
    /// Runs <paramref name="command"/> with no command timeout (0: unlimited), then restores the one set before. Only for
    /// lock waits that the caller's cancellation can end: anything else keeps the timeout.
    /// </summary>
    internal static async Task WithoutCommandTimeoutAsync(this DatabaseFacade database, Func<Task> command)
    {
        var timeout = database.GetCommandTimeout();
        database.SetCommandTimeout(0);
        try
        {
            await command();
        }
        finally
        {
            database.SetCommandTimeout(timeout);
        }
    }
}
