using System.Globalization;
using TellTail.Core.Storage;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// <c>TellTail.Server snapshot list|restore [--from &lt;destination&gt;] [--snapshot &lt;id&gt;]</c>: lists the event data
/// snapshots in a destination (default <c>Snapshots:Destination</c>), or restores one (default the newest) into the
/// embedded store in <c>Storage:DataPath</c>, which must hold no event data, with the server stopped. Object storage is
/// reached with the <c>Storage:Archive</c> connection settings.
/// </summary>
public static class SnapshotCommand
{
    public const string Usage =
        """
        Usage: telltail snapshot list [--from <folder or s3://bucket/prefix>]
               telltail snapshot restore [--from <folder or s3://bucket/prefix>] [--snapshot <id>]
        """;

    public static bool Matches(string[] args) => args is ["snapshot", ..];

    /// <returns>0 on success, 1 if the restore failed or was refused, 2 for bad arguments.</returns>
    public static async Task<int> RunAsync(
        string[] args, IConfiguration configuration, string contentRoot, TextWriter output, TextWriter error, CancellationToken cancellationToken,
        SnapshotBucketClient? buckets = null)
    {
        if (!TryParse(args, out var what, out var from, out var id, out var problem))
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
        if (SnapshotDestinations.Check(destination, new ArchiveOptions()) is { } invalid)
        {
            await error.WriteLineAsync(invalid.Replace("Snapshots:Destination", "--from", StringComparison.Ordinal));
            return 2;
        }

        buckets ??= bucket => new S3SegmentArchive(SnapshotDestinations.Connection(storage.Archive, bucket));
        var target = SnapshotDestinations.Open(destination, dataPath, buckets);
        try
        {
            return what == "list"
                ? await ListAsync(target, output, error, cancellationToken)
                : await RestoreAsync(target, id, dataPath, output, error, cancellationToken);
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
                $"  {s.Id}  {s.CreatedAt:u}  {s.Segments} segments, {s.HotRows} unsealed rows, {s.Files.Count} files, {s.Bytes} bytes (version {s.ServerVersion ?? "unknown"})"));
        }

        foreach (var key in listing.Unreadable)
        {
            await error.WriteLineAsync($"  Can't read the manifest {key}.");
        }

        return 0;
    }

    private static async Task<int> RestoreAsync(
        ISnapshotTarget target, string? id, string dataPath, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        await output.WriteLineAsync($"Restoring {(id is null ? "the newest snapshot" : $"snapshot {id}")} from {target.Location} into {dataPath} ...");
        try
        {
            var progress = new SyncProgress<string>(line => output.WriteLine("  " + line));
            var manifest = await EventSnapshots.RestoreAsync(target, id, dataPath, progress, cancellationToken);
            await output.WriteLineAsync(string.Create(
                CultureInfo.InvariantCulture,
                $"Restored snapshot {manifest.Id} (taken {manifest.CreatedAt:u}): {manifest.Segments} segments and {manifest.HotRows} unsealed rows, every file checked against its SHA-256."));
            if (manifest.MissingFiles.Count > 0)
            {
                await output.WriteLineAsync($"{manifest.MissingFiles.Count} sidecar file(s) were already missing when it was taken: {string.Join(", ", manifest.MissingFiles)}");
            }

            await output.WriteLineAsync(
                "Start the server on this data folder. Restore the metadata (users, API keys, dashboards, alerts, settings) from a metadata backup "
                + "under Settings > Backup or with `telltail admin backup restore`.");
            return 0;
        }
        catch (SnapshotException e)
        {
            await error.WriteLineAsync($"Not restored: {e.Message}");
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

    private static bool TryParse(string[] args, out string what, out string? from, out string? id, out string problem)
    {
        what = "";
        from = id = null;
        problem = "";
        if (args is not ["snapshot", var command, .. var rest] || command is not ("list" or "restore"))
        {
            problem = "Say what to do: snapshot list, or snapshot restore.";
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
                case "--snapshot" when i + 1 < rest.Length && command == "restore":
                    id = rest[++i];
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
