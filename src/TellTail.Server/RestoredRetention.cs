using TellTail.Core.Rollups;
using TellTail.Data.Retention;

namespace TellTail.Server;

/// <summary>
/// How far retention may have deleted events (<see cref="RetentionSettings.DeletedBefore"/>), carried by event data
/// snapshots (<see cref="RetentionReach"/>) from the server they're taken on into the one they're restored into, where it
/// joins that server's own record. Rollups restored with the events count what it deleted, so late events are never built
/// into them before it, whichever order the snapshot and a metadata backup are restored in (a metadata restore keeps the
/// server's record, adding the backup's).
/// </summary>
public static class RestoredRetention
{
    /// <summary>
    /// For a snapshot whose tables were just exported: this server's record and its policy as of now, with what a snapshot
    /// restored here carried that the record doesn't hold yet, each boundary settled now (nothing deletes the snapshot's
    /// events after).
    /// </summary>
    public static async Task<IReadOnlyList<RetentionReach>> ForSnapshotAsync(
        IServiceScopeFactory scopes, IRollupStore store, TimeProvider time, CancellationToken cancellationToken)
    {
        RetentionSettings settings;
        await using (var scope = scopes.CreateAsyncScope())
        {
            settings = await scope.ServiceProvider.GetRequiredService<RetentionSettingsService>().GetAsync(cancellationToken);
        }

        var restored = (await store.ListRestoredRetentionAsync(cancellationToken)).Select(Boundary);
        var now = time.GetUtcNow();
        return [.. RetentionSettings.Merge(RetentionSettings.DeletedBeforeAfter(settings, now).Concat(restored).Select(b => b.Settle(now)))
            .Select(b => new RetentionReach(b.Filter, b.Before, b.Settled!.Value))];
    }

    /// <summary>
    /// Takes what a snapshot restored here carried into this server's record (merged with it), then forgets it in the
    /// event store; nothing to do when there is none. Run before rollups build anything, and before an event migration's
    /// cutover (the event store it leaves holds it).
    /// </summary>
    /// <returns>Whether there was any.</returns>
    public static async Task<bool> AdoptAsync(IServiceScopeFactory scopes, IRollupStore store, CancellationToken cancellationToken)
    {
        var restored = await store.ListRestoredRetentionAsync(cancellationToken);
        if (restored.Count == 0)
        {
            return false;
        }

        await using (var scope = scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<RetentionSettingsService>().AddDeletedBeforeAsync(restored.Select(Boundary), cancellationToken);
        }

        // Once the record holds it: a failure in between only adds it again (merged, the same).
        await store.ClearRestoredRetentionAsync(cancellationToken);
        return true;
    }

    private static RetentionBoundary Boundary(RetentionReach reach) => new(reach.Filter, reach.Before, reach.Settled);
}
