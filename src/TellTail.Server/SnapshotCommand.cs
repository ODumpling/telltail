using System.Globalization;
using TellTail.Core.Storage;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// <c>TellTail.Server snapshot list|restore|verify [--from &lt;destination&gt;] [--snapshot &lt;id&gt;] [--repair]</c>: lists
/// the event data snapshots in a destination (default <c>Snapshots:Destination</c>), restores one (default the newest)
/// into the embedded store in <c>Storage:DataPath</c>, which must hold no event data, with the server stopped, or checks
/// a snapshot's files (every snapshot's by default) against their checksums. Object storage is reached with the
/// <c>Storage:Archive</c> connection settings.
/// </summary>
public static class SnapshotCommand
{
    public const string Usage =
        """
        Usage: telltail snapshot list [--from <folder or s3://bucket/prefix>]
               telltail snapshot restore [--from <folder or s3://bucket/prefix>] [--snapshot <id>]
               telltail snapshot verify [--from <folder or s3://bucket/prefix>] [--snapshot <id>] [--repair]
        """;

    public static bool Matches(string[] args) => args is ["snapshot", ..];

    /// <returns>
    /// 0 on success, 1 if the restore failed or was refused or the check found damaged files, 2 for bad arguments.
    /// </returns>
    public static async Task<int> RunAsync(
        string[] args, IConfiguration configuration, string contentRoot, TextWriter output, TextWriter error, CancellationToken cancellationToken,
        SnapshotBucketClient? buckets = null)
    {
        if (!TryParse(args, out var what, out var from, out var id, out var repair, out var problem))
        {
            await error.WriteLineAsync(problem);
            await error.WriteLineAsync(Usage);
            return 2;
        }

        var storage = configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
        var snapshots = configuration.GetSection(SnapshotOptions.SectionName).Get<SnapshotOptions>() ?? new SnapshotOptions();
        if (storage.Provider.Equals(StorageOptions.ClickHouseProvider, StringComparison.OrdinalIgnoreCase))
        {
            await error.WriteLineAsync("Snapshots are for the embedded store, and Storage:Provider is ClickHouse: use ClickHouse's own backups.");
            return 1;
        }

        var dataPath = Path.GetFullPath(storage.DataPath, contentRoot);
        var destination = from ?? snapshots.Destination;
        if (string.IsNullOrWhiteSpace(destination))
        {
            await error.WriteLineAsync("Say where the snapshots are: --from <folder or s3://bucket/prefix> (or set Snapshots:Destination).");
            return 2;
        }

        if (SnapshotDestinations.Check(destination, new ArchiveOptions(), dataPath) is { } invalid)
        {
            await error.WriteLineAsync(invalid.Replace("Snapshots:Destination", "--from", StringComparison.Ordinal));
            return 2;
        }

        buckets ??= bucket => new S3SegmentArchive(SnapshotDestinations.Connection(storage.Archive, bucket));
        var target = SnapshotDestinations.Open(destination, dataPath, buckets);
        try
        {
            return what switch
            {
                "list" => await ListAsync(target, output, error, cancellationToken),
                "verify" => await VerifyAsync(target, id, repair, output, error, cancellationToken),
                _ => await RestoreAsync(target, id, dataPath, storage.Archive, buckets, output, error, cancellationToken),
            };
        }
        finally
        {
            (target as IDisposable)?.Dispose();
        }
    }

    private static async Task<int> ListAsync(ISnapshotTarget target, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        SnapshotListing listing;
        try
        {
            listing = await EventSnapshots.ListAsync(target, cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Can't list {target.Location}: {e.GetBaseException().Message}");
            return 1;
        }

        await output.WriteLineAsync($"Snapshots in {target.Location}:");
        if (listing.Snapshots.Count == 0)
        {
            await output.WriteLineAsync("  (none)");
        }

        foreach (var s in listing.Snapshots)
        {
            await output.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"  {s.Id}  {s.CreatedAt:u}  {(s.Scheduled ? "scheduled" : "on request")}, {s.Segments} segments, {s.HotRows} unsealed rows, {s.Files.Count} files, {s.Bytes} bytes (version {s.ServerVersion ?? "unknown"}, store {s.StoreId})"));
        }

        foreach (var key in listing.Unreadable)
        {
            await error.WriteLineAsync($"  Can't read the manifest {key}.");
        }

        return 0;
    }

    private static async Task<int> VerifyAsync(ISnapshotTarget target, string? id, bool repair, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        await output.WriteLineAsync($"Checking {(id is null ? "every snapshot" : $"snapshot {id}")} in {target.Location} ...");
        SnapshotVerifyResult result;
        try
        {
            result = await EventSnapshots.VerifyAsync(target, id, repair, null, cancellationToken);
        }
        catch (SnapshotException e)
        {
            await error.WriteLineAsync(e.Message);
            return 1;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Can't check {target.Location}: {e.GetBaseException().Message}");
            return 1;
        }

        foreach (var key in result.Unreadable)
        {
            await error.WriteLineAsync($"Can't read the manifest {key}: its snapshot wasn't checked.");
        }

        if (result.Damaged.Count == 0)
        {
            await output.WriteLineAsync($"Checked {result.Checked} files of {result.Snapshots} snapshot(s): all match their SHA-256.");
            return result.Unreadable.Count == 0 ? 0 : 1;
        }

        await error.WriteLineAsync($"{result.Damaged.Count} of {result.Checked} files are damaged or missing:");
        foreach (var key in result.Damaged)
        {
            await error.WriteLineAsync("  " + key);
        }

        await error.WriteLineAsync(repair
            ? $"Deleted {result.Deleted} damaged segment file(s): the next snapshot copies them again while the server still has them, which repairs every snapshot that names them. A damaged table can't be repaired: that snapshot can't be restored."
            : "Run with --repair to delete the damaged segment files, so the next snapshot copies them again.");
        return 1;
    }

    private static async Task<int> RestoreAsync(
        ISnapshotTarget target, string? id, string dataPath, ArchiveOptions archive, SnapshotBucketClient buckets, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        await output.WriteLineAsync($"Restoring {(id is null ? "the newest snapshot" : $"snapshot {id}")} from {target.Location} into {dataPath} ...");
        try
        {
            var progress = new SyncProgress<string>(line => output.WriteLine("  " + line));
            var manifest = await EventSnapshots.RestoreAsync(target, dataPath, new SnapshotRestoreOptions { Id = id, Progress = progress }, cancellationToken);
            await output.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"Restored snapshot {manifest.Id} (taken {manifest.CreatedAt:u}): {manifest.Segments} segments and {manifest.HotRows} unsealed rows, every file checked against its SHA-256."));
            if (manifest.MissingFiles.Count > 0)
            {
                await output.WriteLineAsync($"{manifest.MissingFiles.Count} sidecar file(s) were already missing when it was taken: {string.Join(", ", manifest.MissingFiles)}");
            }

            await WarnAboutArchiveAsync(archive, buckets, error, cancellationToken);
            await output.WriteLineAsync(
                "Start the server on this data folder. Restore the metadata (users, API keys, dashboards, alerts, settings) from a metadata backup "
                + "under Settings > Backup or with `telltail admin backup restore`.");
            return 0;
        }
        catch (SnapshotException e)
        {
            await error.WriteLineAsync($"Not restored: {e.Message}{(e.Error == SnapshotError.Damaged && id is null ? " Name a snapshot with --snapshot <id> (see snapshot list)." : "")}");
            return 1;
        }
        catch (DataFolderInUseException e)
        {
            await error.WriteLineAsync($"{e.Message} Stop the server before restoring.");
            return 1;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Restore failed, nothing was restored: {e.GetBaseException().Message}");
            return 1;
        }
    }

    /// <summary>
    /// A restored store archives its segments under the same keys the store it came from used (the prefix plus the segment's
    /// path): sharing that store's bucket and prefix, each would delete the other's objects. Warns when the prefix already
    /// holds objects.
    /// </summary>
    private static async Task WarnAboutArchiveAsync(ArchiveOptions archive, SnapshotBucketClient buckets, TextWriter error, CancellationToken cancellationToken)
    {
        if (!archive.Enabled || string.IsNullOrWhiteSpace(archive.Bucket))
        {
            return;
        }

        var prefix = DuckDbEventStore.NormalizePrefix(archive.Prefix);
        bool used;
        try
        {
            var bucket = buckets(archive.Bucket.Trim());
            try
            {
                used = await bucket.AnyAsync(prefix, cancellationToken);
            }
            finally
            {
                (bucket as IDisposable)?.Dispose();
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Couldn't check the tiered storage bucket ({e.GetBaseException().Message}).");
            return;
        }

        if (used)
        {
            await error.WriteLineAsync(
                $"WARNING: s3://{archive.Bucket.Trim()}/{prefix} (Storage:Archive) already holds archived segments, likely the original server's. This "
                + "server would archive its segments under the same keys, and each server's retention would then delete the other's objects. "
                + "Unless the original server is gone for good and its objects are no longer needed, set Storage:Archive:Prefix (or Bucket) to one of "
                + "this server's own before starting it.");
        }
    }

    private static bool TryParse(string[] args, out string what, out string? from, out string? id, out bool repair, out string problem)
    {
        what = "";
        from = id = null;
        repair = false;
        problem = "";
        if (args is not ["snapshot", var command, .. var rest] || command is not ("list" or "restore" or "verify"))
        {
            problem = "Say what to do: snapshot list, snapshot restore, or snapshot verify.";
            return false;
        }

        what = command;
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--from" when i + 1 < rest.Length:
                    from = rest[++i];
                    break;
                case "--snapshot" when i + 1 < rest.Length && command != "list":
                    id = rest[++i];
                    break;
                case "--repair" when command == "verify":
                    repair = true;
                    break;
                default:
                    problem = $"Unknown argument: {rest[i]}";
                    return false;
            }
        }

        return true;
    }

    /// <summary>Reports on the calling thread (<see cref="Progress{T}"/> posts to the thread pool, out of order).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        private readonly Lock _gate = new();

        public void Report(T value)
        {
            lock (_gate)
            {
                report(value);
            }
        }
    }
}
