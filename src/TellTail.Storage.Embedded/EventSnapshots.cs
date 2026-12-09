using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DuckDB.NET.Data;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Snapshots of the embedded store's event data (events, spans, metric data points, profile samples): consistent,
/// incremental, restorable on their own. A snapshot in a target (<see cref="ISnapshotTarget"/>: a folder or a bucket
/// prefix) is:
/// <list type="bullet">
/// <item><c>files/&lt;path&gt;</c>: the segment files and their sidecars (token filters, frames files), by their path in
/// the data folder, shared by every snapshot that has them. Segment files are immutable and their paths unique (a new
/// segment, a compaction or a rewrite gets a new id), so a file the target already has, listed by one of this store's
/// snapshots with the same size (and, in object storage, the same MD5), is not copied again: each snapshot copies only
/// segments written since. A share of the reused files, the longest unchecked first, is downloaded and checked against
/// its SHA-256 on every snapshot, and copied again if it doesn't match. Archived segments (tiered storage) are downloaded
/// from the bucket and copied like local ones, so a snapshot never depends on the archive.</item>
/// <item><c>snapshots/&lt;id&gt;/catalog|hot/&lt;table&gt;.parquet</c>: the segment catalogs and the hot (not yet sealed)
/// tables, exported in one transaction (<see cref="DuckDbEventStore.OpenSnapshotAsync"/>).</item>
/// <item><c>manifests/&lt;id&gt;.json</c> (<see cref="SnapshotManifest"/>): every file and table the snapshot needs, with
/// its size and SHA-256, and the store that took it. Written last, once every file it names is checked to be there: a
/// snapshot is listed (and restorable) only once it is complete.</item>
/// <item><c>runs/&lt;id&gt;.json</c>: a snapshot in progress, rewritten every minute while it runs and deleted when it
/// ends.</item>
/// </list>
/// Several stores may share a destination (a server restored on a new host while the old one still runs): each store's
/// retention (<see cref="PruneAsync"/>) deletes only its own snapshots, deletes files only when no snapshot of any store
/// names them, never while another snapshot is in progress, and never ones written in the last hour. A snapshot that
/// fails deletes the files it added that no snapshot names; what a crash leaves goes with a later retention pass.
/// </summary>
public static class EventSnapshots
{
    /// <summary>The manifest format this version writes and the newest it restores.</summary>
    public const int Format = 1;

    public const string ManifestsPrefix = "manifests/";
    public const string FilesPrefix = "files/";
    public const string TablesPrefix = "snapshots/";
    public const string RunsPrefix = "runs/";

    /// <summary>A snapshot's work folder in the data folder (exported tables, downloads), deleted when it ends.</summary>
    public const string WorkFolder = "snapshot-tmp";

    /// <summary>A restore's work folder in the data folder (downloaded tables), deleted when it ends.</summary>
    public const string RestoreFolder = "snapshot-restore";

    /// <summary>Space a snapshot to a folder, or a restore, leaves free on the volume (or it is refused).</summary>
    public const long FreeSpaceReserve = 1L << 30;

    /// <summary>The share of reused files (by bytes) a snapshot checks by default.</summary>
    public const int DefaultVerifyPercent = 10;

    /// <summary>Retention deletes files no snapshot names only once they are older than this (by default).</summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromHours(1);

    /// <summary>A run marker written more recently than this is a snapshot in progress.</summary>
    public static readonly TimeSpan LiveRun = TimeSpan.FromMinutes(10);

    /// <summary>How often a snapshot in progress rewrites its run marker.</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(1);

    private const string ManifestExtension = ".json";
    private const string StampFormat = "yyyyMMdd-HHmmss-fff";
    private const int Parallelism = 4;

    // A manifest is a few hundred bytes a file; one larger than this isn't one of ours.
    private const long MaxManifestBytes = 256L * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>A new snapshot id: <c>yyyyMMdd-HHmmss-fff-&lt;random&gt;</c> (UTC), which sorts by time.</summary>
    public static string NewId(DateTimeOffset now) =>
        now.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));

    /// <inheritdoc cref="CreateAsync(DuckDbEventStore, ISnapshotTarget, SnapshotCreateOptions, CancellationToken)"/>
    public static Task<SnapshotManifest> CreateAsync(
        DuckDbEventStore store, ISnapshotTarget target, DateTimeOffset now, string? serverVersion, CancellationToken cancellationToken) =>
        CreateAsync(store, target, new SnapshotCreateOptions { Now = now, ServerVersion = serverVersion }, cancellationToken);

    /// <summary>
    /// Takes a snapshot of <paramref name="store"/> into <paramref name="target"/> (one at a time a store; a second
    /// waits). Ingest, queries, seals, compaction, retention and archiving go on meanwhile: the snapshot holds no lock
    /// while it copies, only the files it hasn't copied yet (each deleted once copied, if replaced meanwhile).
    /// </summary>
    /// <exception cref="SnapshotException">A segment file is missing or damaged, there isn't room, or a file was deleted
    /// from the target meanwhile.</exception>
    public static async Task<SnapshotManifest> CreateAsync(
        DuckDbEventStore store, ISnapshotTarget target, SnapshotCreateOptions options, CancellationToken cancellationToken)
    {
        var id = options.Id ?? NewId(options.Now);
        if (!IsSafeId(id))
        {
            throw new ArgumentException($"{id} isn't a snapshot id.", nameof(options));
        }

        await store.SnapshotLock.WaitAsync(cancellationToken);
        try
        {
            var storeId = store.SnapshotStoreId;
            var work = Path.Combine(store.DataPath, WorkFolder);
            DeleteFolder(work);
            Directory.CreateDirectory(work);
            var created = new ConcurrentStack<string>();
            var manifestKey = ManifestsPrefix + id + ManifestExtension;
            var marker = RunsPrefix + id + ManifestExtension;
            var markerPath = Path.Combine(work, "run.json");
            await File.WriteAllBytesAsync(markerPath, JsonSerializer.SerializeToUtf8Bytes(new SnapshotRunMarker(id, storeId, options.Now), Json), cancellationToken);
            using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task? heartbeat = null;
            try
            {
                // First, so another store's retention leaves what this one uploads alone until it ends.
                await target.PutAsync(marker, markerPath, cancellationToken);
                heartbeat = HeartbeatAsync(target, marker, markerPath, heartbeatStop.Token);

                // Read before the view is taken: files listed then were copied by complete snapshots.
                var listing = await ListAsync(target, cancellationToken);
                var stored = (await target.ListAsync(FilesPrefix, cancellationToken)).ToDictionary(o => o.Key, StringComparer.Ordinal);
                var known = KnownFiles(listing, storeId, stored);

                using var view = await store.OpenSnapshotAsync(Path.Combine(work, "tables"), cancellationToken);
                var missing = view.Files.Where(f => f is { Sidecar: true, Bytes: < 0 }).Select(f => f.Path).Order(StringComparer.Ordinal).ToList();
                missing.ForEach(view.Release);
                var copy = view.Files.Where(f => f.Bytes >= 0).DistinctBy(f => f.Path).ToList();
                if (target.AvailableBytes is { } free)
                {
                    var need = copy.Where(f => !known.ContainsKey(f.Path)).Sum(f => f.Bytes) + view.Tables.Sum(t => new FileInfo(t.Path).Length);
                    if (free - need < FreeSpaceReserve)
                    {
                        throw new SnapshotException(
                            SnapshotError.NoSpace,
                            $"There isn't room in {target.Location}: the snapshot needs {need} bytes, and {free} are free ({FreeSpaceReserve} are kept free).");
                    }
                }

                var verify = PickForVerification(copy, known, options.VerifyPercent);
                var files = new ConcurrentDictionary<string, SnapshotFile>(StringComparer.Ordinal);
                var repaired = new ConcurrentBag<string>();
                var copiedFiles = 0;
                var copiedBytes = 0L;
                var verified = 0;
                await Parallel.ForEachAsync(
                    copy,
                    new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
                    async (file, token) =>
                    {
                        string? download = null;
                        try
                        {
                            if (known.TryGetValue(file.Path, out var have))
                            {
                                if (!verify.Contains(file.Path))
                                {
                                    files[file.Path] = have;
                                    return;
                                }

                                if (await MatchesAsync(target, FilesPrefix + file.Path, have.Size, have.Sha256, token))
                                {
                                    files[file.Path] = have with { VerifiedAt = options.Now };
                                    Interlocked.Increment(ref verified);
                                    return;
                                }

                                // Damaged in the target: copied again below, over it.
                                repaired.Add(file.Path);
                            }

                            string source;
                            if (file.ArchiveKey is { } key)
                            {
                                download = Path.Combine(work, "download-" + Guid.NewGuid().ToString("N"));
                                await store.DownloadArchivedAsync(key, file.Bytes, file.ArchiveMd5, download, token);
                                source = download;
                            }
                            else
                            {
                                source = Path.GetFullPath(file.Path, store.DataPath);
                                var length = new FileInfo(source) is { Exists: true } info ? info.Length : -1;
                                if (length != file.Bytes)
                                {
                                    throw new SnapshotException(
                                        SnapshotError.Damaged,
                                        length < 0
                                            ? $"The segment file {file.Path} is missing from the data folder."
                                            : $"The segment file {file.Path} has {length} bytes; the catalog says {file.Bytes}.");
                                }
                            }

                            var (sha, md5) = await HashAsync(source, token);
                            if (!stored.ContainsKey(FilesPrefix + file.Path))
                            {
                                created.Push(FilesPrefix + file.Path);
                            }

                            await target.PutAsync(FilesPrefix + file.Path, source, token);
                            files[file.Path] = new SnapshotFile(file.Path, file.Bytes, sha, md5, options.Now);
                            Interlocked.Increment(ref copiedFiles);
                            Interlocked.Add(ref copiedBytes, file.Bytes);
                        }
                        finally
                        {
                            // Done with it: the store may delete it now, if it was replaced meanwhile.
                            view.Release(file.Path);
                            if (download is not null)
                            {
                                TryDelete(download);
                            }
                        }
                    });

                var tables = new List<SnapshotTable>();
                foreach (var table in view.Tables)
                {
                    var key = $"{TablesPrefix}{id}/{table.Kind.ToString().ToLowerInvariant()}/{table.Table}.parquet";
                    var size = new FileInfo(table.Path).Length;
                    var (sha, _) = await HashAsync(table.Path, cancellationToken);
                    created.Push(key);
                    await target.PutAsync(key, table.Path, cancellationToken);
                    tables.Add(new SnapshotTable(table.Table, table.Kind, key, size, sha, table.Rows));
                }

                var manifest = new SnapshotManifest
                {
                    Format = Format,
                    Id = id,
                    StoreId = storeId,
                    Scheduled = options.Scheduled,
                    CreatedAt = options.Now,
                    ServerVersion = options.ServerVersion,
                    Files = [.. files.Values.OrderBy(f => f.Path, StringComparer.Ordinal)],
                    Tables = tables,
                    MissingFiles = missing,
                    CopiedFiles = copiedFiles,
                    CopiedBytes = copiedBytes,
                    VerifiedFiles = verified,
                    RepairedFiles = [.. repaired.Order(StringComparer.Ordinal)],
                };

                // Everything it names must still be there (retention of another store's snapshots, gone wrong, could
                // have deleted a file meanwhile).
                await CheckPresentAsync(target, manifest, cancellationToken);

                // Last: until it exists the snapshot isn't listed.
                var manifestPath = Path.Combine(work, "manifest.json");
                await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json), cancellationToken);
                created.Push(manifestKey);
                await target.PutAsync(manifestKey, manifestPath, cancellationToken);
                return manifest;
            }
            catch
            {
                await CleanUpAsync(target, created, manifestKey);
                throw;
            }
            finally
            {
                await heartbeatStop.CancelAsync();
                if (heartbeat is not null)
                {
                    await heartbeat;
                }

                try
                {
                    await target.DeleteAsync(marker, CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Stale in ten minutes; retention deletes it later.
                }

                DeleteFolder(work);
            }
        }
        finally
        {
            store.SnapshotLock.Release();
        }
    }

    /// <summary>
    /// The complete snapshots in <paramref name="target"/> (of every store), newest first, and the keys of manifests
    /// that couldn't be read (damaged, or not TellTail's).
    /// </summary>
    public static async Task<SnapshotListing> ListAsync(ISnapshotTarget target, CancellationToken cancellationToken)
    {
        var snapshots = new List<SnapshotManifest>();
        var unreadable = new List<string>();
        foreach (var manifest in (await target.ListAsync(ManifestsPrefix, cancellationToken))
            .Where(o => o.Key.EndsWith(ManifestExtension, StringComparison.Ordinal) && !o.Key[ManifestsPrefix.Length..].Contains('/'))
            .OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            if (manifest.Size > MaxManifestBytes)
            {
                unreadable.Add(manifest.Key);
                continue;
            }

            try
            {
                snapshots.Add(await ReadManifestAsync(target, manifest.Key, cancellationToken));
            }
            catch (Exception ex) when (ex is JsonException or SnapshotException or FileNotFoundException)
            {
                unreadable.Add(manifest.Key);
            }
        }

        return new SnapshotListing([.. snapshots.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id, StringComparer.Ordinal)], unreadable);
    }

    /// <summary>
    /// Retention for <paramref name="store"/>'s snapshots in <paramref name="target"/> (one at a time a store, never while
    /// it takes one): of its scheduled snapshots, and apart from that of its on-request ones, keeps the newest
    /// <see cref="SnapshotRetention.Retain"/> (and with a maximum age, none older), always
    /// <see cref="SnapshotRetention.Keep"/>; deletes the others' manifests first (so they're no longer listed). Then, unless
    /// a manifest can't be read (its files may be among them) or a snapshot is in progress (of any store: its files aren't
    /// named by a manifest yet), deletes every file under <c>files/</c>, <c>snapshots/</c> and <c>runs/</c> that no
    /// snapshot of any store names and that is older than <see cref="SnapshotRetention.Grace"/>: what expired snapshots,
    /// and failed or interrupted ones, left. Other stores' snapshots are never deleted.
    /// </summary>
    public static async Task<SnapshotPruneResult> PruneAsync(
        DuckDbEventStore store, ISnapshotTarget target, SnapshotRetention retention, CancellationToken cancellationToken)
    {
        await store.SnapshotLock.WaitAsync(cancellationToken);
        try
        {
            var storeId = store.SnapshotStoreId;
            var listing = await ListAsync(target, cancellationToken);
            var expired = new List<SnapshotManifest>();
            foreach (var kind in listing.Snapshots.Where(s => s.StoreId == storeId).GroupBy(s => s.Scheduled))
            {
                var kept = 0;
                foreach (var snapshot in kind.OrderByDescending(s => s.Id == retention.Keep))
                {
                    if (snapshot.Id == retention.Keep
                        || (kept < retention.Retain && (retention.MaxAge <= TimeSpan.Zero || retention.Now - snapshot.CreatedAt <= retention.MaxAge)))
                    {
                        kept++;
                    }
                    else
                    {
                        expired.Add(snapshot);
                    }
                }
            }

            foreach (var snapshot in expired)
            {
                await target.DeleteAsync(ManifestsPrefix + snapshot.Id + ManifestExtension, cancellationToken);
            }

            var filesDeleted = 0;
            var deferred = false;
            if (listing.Unreadable.Count == 0)
            {
                var clock = retention.Clock.GetUtcNow();
                deferred = (await target.ListAsync(RunsPrefix, cancellationToken)).Any(r => clock - r.LastModified < LiveRun);
                if (!deferred)
                {
                    var referenced = listing.Snapshots.Except(expired).SelectMany(Keys).ToHashSet(StringComparer.Ordinal);
                    foreach (var prefix in new[] { FilesPrefix, TablesPrefix, RunsPrefix })
                    {
                        foreach (var orphan in (await target.ListAsync(prefix, cancellationToken))
                            .Where(o => !referenced.Contains(o.Key) && clock - o.LastModified >= retention.Grace))
                        {
                            await target.DeleteAsync(orphan.Key, cancellationToken);
                            filesDeleted++;
                        }
                    }
                }
            }

            return new SnapshotPruneResult(expired.Count, filesDeleted, listing.Unreadable.Count, deferred);
        }
        finally
        {
            store.SnapshotLock.Release();
        }
    }

    /// <summary>
    /// Checks the files of snapshot <paramref name="id"/> (every snapshot's when <c>null</c>) in <paramref name="target"/>
    /// against the sizes and SHA-256 their manifests record, downloading each. With <paramref name="deleteDamaged"/>, a
    /// damaged or missing segment file or sidecar is deleted, so the next snapshot copies it again (while the store still
    /// has it): that repairs every snapshot that names it.
    /// </summary>
    /// <exception cref="SnapshotException">No such snapshot (<see cref="SnapshotError.NotFound"/>).</exception>
    public static async Task<SnapshotVerifyResult> VerifyAsync(
        ISnapshotTarget target, string? id, bool deleteDamaged, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var listing = await ListAsync(target, cancellationToken);
        var snapshots = id is null ? listing.Snapshots : [.. listing.Snapshots.Where(s => s.Id == id)];
        if (snapshots.Count == 0)
        {
            throw new SnapshotException(SnapshotError.NotFound, id is null ? $"There are no snapshots in {target.Location}." : $"There is no snapshot {id} in {target.Location}.");
        }

        var expected = new Dictionary<string, (long Size, string Sha256)>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            foreach (var file in snapshot.Files)
            {
                expected.TryAdd(FilesPrefix + file.Path, (file.Size, file.Sha256));
            }

            foreach (var table in snapshot.Tables)
            {
                expected.TryAdd(table.Key, (table.Size, table.Sha256));
            }
        }

        var damaged = new ConcurrentBag<string>();
        var done = 0;
        await Parallel.ForEachAsync(
            expected,
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                var ok = await MatchesAsync(target, entry.Key, entry.Value.Size, entry.Value.Sha256, token);
                if (!ok)
                {
                    damaged.Add(entry.Key);
                }

                progress?.Report($"[{Interlocked.Increment(ref done)}/{expected.Count}] {entry.Key}{(ok ? "" : ": DAMAGED")}");
            });

        var deleted = 0;
        if (deleteDamaged)
        {
            foreach (var key in damaged.Where(k => k.StartsWith(FilesPrefix, StringComparison.Ordinal)))
            {
                await target.DeleteAsync(key, cancellationToken);
                deleted++;
            }
        }

        return new SnapshotVerifyResult(snapshots.Count, expected.Count, [.. damaged.Order(StringComparer.Ordinal)], deleted, listing.Unreadable);
    }

    /// <inheritdoc cref="RestoreAsync(ISnapshotTarget, string, SnapshotRestoreOptions, CancellationToken)"/>
    public static Task<SnapshotManifest> RestoreAsync(
        ISnapshotTarget source, string? id, string dataPath, IProgress<string>? progress, CancellationToken cancellationToken) =>
        RestoreAsync(source, dataPath, new SnapshotRestoreOptions { Id = id, Progress = progress }, cancellationToken);

    /// <summary>
    /// Restores the snapshot <see cref="SnapshotRestoreOptions.Id"/> (the newest when <c>null</c>, refused while a manifest
    /// can't be read) from <paramref name="source"/> into the embedded store in <paramref name="dataPath"/>, which must hold
    /// no event data (a new data folder, or one whose store is empty) and not be open (stop the server). Every file is
    /// checked against the size and SHA-256 its manifest records as it is downloaded; the catalog and hot tables are
    /// loaded in one transaction once all are in place, and only if every file the catalogs name is one the snapshot
    /// restored, so a restore that fails leaves the store empty (and deletes what it downloaded). Every segment is
    /// restored as local, archived ones too.
    /// </summary>
    /// <exception cref="SnapshotException">Refused: see <see cref="SnapshotError"/>.</exception>
    /// <exception cref="DataFolderInUseException">The data folder is in use (the server is running).</exception>
    public static async Task<SnapshotManifest> RestoreAsync(
        ISnapshotTarget source, string dataPath, SnapshotRestoreOptions options, CancellationToken cancellationToken)
    {
        var id = options.Id;
        var progress = options.Progress;
        SnapshotManifest manifest;
        if (id is null)
        {
            var listing = await ListAsync(source, cancellationToken);
            if (listing.Unreadable.Count > 0)
            {
                throw new SnapshotException(
                    SnapshotError.Damaged,
                    $"{listing.Unreadable.Count} manifest(s) in {source.Location} can't be read ({string.Join(", ", listing.Unreadable)}), and one may be the newest snapshot: name the snapshot to restore.");
            }

            manifest = listing.Snapshots.FirstOrDefault()
                ?? throw new SnapshotException(SnapshotError.NotFound, $"There are no snapshots in {source.Location}.");
        }
        else
        {
            if (!IsSafeId(id))
            {
                throw new SnapshotException(SnapshotError.NotFound, $"There is no snapshot {id} in {source.Location}.");
            }

            try
            {
                manifest = await ReadManifestAsync(source, ManifestsPrefix + id + ManifestExtension, cancellationToken);
            }
            catch (FileNotFoundException)
            {
                throw new SnapshotException(SnapshotError.NotFound, $"There is no snapshot {id} in {source.Location}.");
            }
            catch (JsonException ex)
            {
                throw new SnapshotException(SnapshotError.Damaged, $"The manifest of snapshot {id} can't be read: {ex.Message}", ex);
            }
        }

        Validate(manifest);
        using var store = DuckDbEventStore.Open(dataPath);
        await store.SnapshotLock.WaitAsync(cancellationToken);
        try
        {
            if (await store.HasEventDataAsync(cancellationToken))
            {
                throw new SnapshotException(
                    SnapshotError.NotEmpty,
                    $"The data folder {store.DataPath} already holds event data: a snapshot restores only into a new data folder (or one with no events, spans, metrics or profiles).");
            }

            if (options.FreeSpace(store.DataPath) is { } free && free - manifest.Bytes < FreeSpaceReserve)
            {
                throw new SnapshotException(
                    SnapshotError.NoSpace,
                    $"There isn't room in {store.DataPath}: the snapshot has {manifest.Bytes} bytes (archived segments are restored locally), and {free} are free ({FreeSpaceReserve} are kept free).");
            }

            var work = Path.Combine(store.DataPath, RestoreFolder);
            DeleteFolder(work);
            Directory.CreateDirectory(work);
            var placed = new ConcurrentBag<string>();
            var committed = false;
            try
            {
                var done = 0;
                await Parallel.ForEachAsync(
                    manifest.Files,
                    new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
                    async (file, token) =>
                    {
                        var path = Path.GetFullPath(file.Path, store.DataPath);
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                        // An uncataloged temp file: the store deletes one a crash leaves (on open).
                        var temporary = path + ".tmp";
                        placed.Add(temporary);
                        await DownloadCheckedAsync(source, FilesPrefix + file.Path, temporary, file.Size, file.Sha256, token);
                        placed.Add(path);
                        File.Move(temporary, path, overwrite: true);
                        progress?.Report($"[{Interlocked.Increment(ref done)}/{manifest.Files.Count}] {file.Path}");
                    });

                // The renames are durable before the catalog that names the files is committed.
                foreach (var folder in manifest.Files.Select(f => Path.GetDirectoryName(Path.GetFullPath(f.Path, store.DataPath))!).Distinct(StringComparer.Ordinal))
                {
                    DurableFolder.Flush(folder);
                }

                var tables = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var table in manifest.Tables)
                {
                    var path = Path.Combine(work, $"{table.Kind.ToString().ToLowerInvariant()}-{table.Name}.parquet");
                    await DownloadCheckedAsync(source, table.Key, path, table.Size, table.Sha256, cancellationToken);
                    tables[table.Name] = path;
                }

                try
                {
                    await store.RestoreSnapshotTablesAsync(
                        tables,
                        manifest.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal),
                        manifest.MissingFiles.ToHashSet(StringComparer.Ordinal),
                        cancellationToken);
                    committed = true;
                }
                catch (DuckDBException ex)
                {
                    // A column (or type) this store doesn't have: a snapshot from a newer version.
                    throw new SnapshotException(
                        SnapshotError.Incompatible,
                        $"The snapshot's tables don't fit this server's store (taken by version {manifest.ServerVersion ?? "unknown"}; upgrade this server, then restore): {ex.Message}",
                        ex);
                }

                progress?.Report($"Restored {manifest.Segments} segments and {manifest.HotRows} unsealed rows.");
                return manifest;
            }
            catch
            {
                // Once the catalog is committed the files are the store's: never delete them then.
                if (!committed)
                {
                    foreach (var path in placed)
                    {
                        TryDelete(path);
                    }
                }

                throw;
            }
            finally
            {
                DeleteFolder(work);
            }
        }
        finally
        {
            store.SnapshotLock.Release();
        }
    }

    /// <summary>
    /// Path in the data folder → its entry, for files this store's complete snapshots copied and the target still has
    /// with the same size (and, when the target gives a single-part entity tag, the same MD5). The newest snapshot's entry
    /// wins (it carries when the file was last checked).
    /// </summary>
    private static Dictionary<string, SnapshotFile> KnownFiles(SnapshotListing listing, string storeId, Dictionary<string, ArchiveObject> stored)
    {
        var known = new Dictionary<string, SnapshotFile>(StringComparer.Ordinal);
        foreach (var file in listing.Snapshots.Where(s => s.StoreId == storeId).SelectMany(s => s.Files))
        {
            if (stored.TryGetValue(FilesPrefix + file.Path, out var have) && have.Size == file.Size
                && !(have.ETag is { Length: 32 } etag && file.Md5 is { } md5 && !string.Equals(etag, md5, StringComparison.OrdinalIgnoreCase)))
            {
                known.TryAdd(file.Path, file);
            }
        }

        return known;
    }

    /// <summary>
    /// The reused files a snapshot checks: the longest unchecked first, until <paramref name="percent"/> of the reused
    /// bytes (at least one file when there are any and <paramref name="percent"/> is above zero).
    /// </summary>
    private static HashSet<string> PickForVerification(IReadOnlyList<StoreSnapshotFile> files, Dictionary<string, SnapshotFile> known, int percent)
    {
        var picked = new HashSet<string>(StringComparer.Ordinal);
        var reused = files.Where(f => known.ContainsKey(f.Path)).Select(f => known[f.Path])
            .OrderBy(f => f.VerifiedAt ?? DateTimeOffset.MinValue).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
        if (percent <= 0 || reused.Count == 0)
        {
            return picked;
        }

        var budget = reused.Sum(f => (double)f.Size) * Math.Min(percent, 100) / 100;
        var sum = 0d;
        foreach (var file in reused)
        {
            if (picked.Count > 0 && sum + file.Size > budget)
            {
                break;
            }

            picked.Add(file.Path);
            sum += file.Size;
        }

        return picked;
    }

    /// <summary>Whether <paramref name="key"/> is in the target with this size and SHA-256 (downloaded to check).</summary>
    private static async Task<bool> MatchesAsync(ISnapshotTarget target, string key, long size, string sha256, CancellationToken cancellationToken)
    {
        await using var hash = new HashingStream();
        try
        {
            await target.GetAsync(key, hash, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return false;
        }

        return hash.Length == size && string.Equals(hash.Sha256(), sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Refuses to publish a manifest naming a file the target no longer has (with that size).</summary>
    private static async Task CheckPresentAsync(ISnapshotTarget target, SnapshotManifest manifest, CancellationToken cancellationToken)
    {
        var present = (await target.ListAsync(FilesPrefix, cancellationToken))
            .Concat(await target.ListAsync($"{TablesPrefix}{manifest.Id}/", cancellationToken))
            .ToDictionary(o => o.Key, o => o.Size, StringComparer.Ordinal);
        foreach (var (key, size) in manifest.Files.Select(f => (FilesPrefix + f.Path, f.Size)).Concat(manifest.Tables.Select(t => (t.Key, t.Size))))
        {
            if (!present.TryGetValue(key, out var have) || have != size)
            {
                throw new SnapshotException(
                    SnapshotError.Damaged,
                    $"The file {key} was deleted from {target.Location} while the snapshot was taken (is another server's retention deleting snapshots there?). Try again.");
            }
        }
    }

    /// <summary>
    /// After a failed snapshot: deletes its manifest and tables, and the files it added that no manifest names (another
    /// store's snapshot may have published the same file meanwhile). Best effort; retention deletes whatever is left.
    /// </summary>
    private static async Task CleanUpAsync(ISnapshotTarget target, IEnumerable<string> created, string manifestKey)
    {
        await TryDeleteAsync(target, manifestKey);
        HashSet<string>? referenced = null;
        try
        {
            var listing = await ListAsync(target, CancellationToken.None);
            if (listing.Unreadable.Count == 0)
            {
                referenced = listing.Snapshots.SelectMany(Keys).ToHashSet(StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Can't tell what other snapshots name: keep the files.
        }

        foreach (var key in created.Where(k => k != manifestKey))
        {
            if (!key.StartsWith(FilesPrefix, StringComparison.Ordinal) || (referenced is not null && !referenced.Contains(key)))
            {
                await TryDeleteAsync(target, key);
            }
        }
    }

    private static async Task TryDeleteAsync(ISnapshotTarget target, string key)
    {
        try
        {
            await target.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private static async Task HeartbeatAsync(ISnapshotTarget target, string key, string path, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Heartbeat);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await target.PutAsync(key, path, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The next beat tries again; the snapshot itself fails if the target is gone.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static IEnumerable<string> Keys(SnapshotManifest manifest) =>
        manifest.Files.Select(f => FilesPrefix + f.Path).Concat(manifest.Tables.Select(t => t.Key));

    private static bool IsSafeId(string id) => id.Length > 0 && !id.Contains('/') && !id.Contains('\\') && !id.Contains("..", StringComparison.Ordinal);

    private static async Task<SnapshotManifest> ReadManifestAsync(ISnapshotTarget target, string key, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await target.GetAsync(key, buffer, cancellationToken);
        var manifest = JsonSerializer.Deserialize<SnapshotManifest>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json)
            ?? throw new JsonException("The manifest is empty.");
        return manifest.Id + ManifestExtension == key[ManifestsPrefix.Length..] && manifest.Files is not null && manifest.Tables is not null
            && manifest.MissingFiles is not null && manifest.StoreId is not null
            ? manifest
            : throw new JsonException($"{key} isn't a snapshot manifest.");
    }

    /// <summary>
    /// Refuses a manifest this version can't restore, one that lacks a table, or whose paths would leave the data
    /// folder's segments.
    /// </summary>
    private static void Validate(SnapshotManifest manifest)
    {
        if (manifest.Format > Format)
        {
            throw new SnapshotException(
                SnapshotError.Incompatible,
                $"Snapshot {manifest.Id} was taken by a newer TellTail (version {manifest.ServerVersion ?? "unknown"}, manifest format {manifest.Format}); upgrade this server first.");
        }

        var tables = DuckDbEventStore.SnapshotCatalogTables.Select(t => (t, SnapshotTableKind.Catalog))
            .Concat(DuckDbEventStore.SnapshotHotTables.Select(t => (t, SnapshotTableKind.Hot)))
            .ToHashSet();
        foreach (var table in manifest.Tables)
        {
            if (!tables.Contains((table.Name, table.Kind)))
            {
                throw new SnapshotException(
                    SnapshotError.Incompatible, $"Snapshot {manifest.Id} has a table this server doesn't know ({table.Name}): it was taken by a newer TellTail; upgrade this server first.");
            }

            if (!table.Key.StartsWith($"{TablesPrefix}{manifest.Id}/", StringComparison.Ordinal) || table.Key.Contains("..", StringComparison.Ordinal))
            {
                throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a table file outside it ({table.Key}).");
            }
        }

        if (manifest.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Count
            || manifest.Tables.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != manifest.Tables.Count)
        {
            throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a file or table twice.");
        }

        // Every table of its format: a snapshot without one would restore part of the data as if it were all of it.
        if (manifest.Format == Format && tables.Except(manifest.Tables.Select(t => (t.Name, t.Kind))).FirstOrDefault() is ({ } lacking, _))
        {
            throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} lacks the table {lacking}.");
        }

        foreach (var path in manifest.Files.Select(f => f.Path).Concat(manifest.MissingFiles))
        {
            if (!IsSegmentPath(path))
            {
                throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a file outside the data folder's segments ({path}).");
            }
        }
    }

    private static bool IsSegmentPath(string path) =>
        path.StartsWith("segments/", StringComparison.Ordinal) && !path.Contains("..", StringComparison.Ordinal) && !path.Contains('\\') && !path.Contains(':')
        && !path.Contains("//", StringComparison.Ordinal) && !path.EndsWith(".tmp", StringComparison.Ordinal);

    /// <summary>Downloads <paramref name="key"/> to <paramref name="path"/>, refusing it unless its size and SHA-256 match.</summary>
    private static async Task DownloadCheckedAsync(ISnapshotTarget source, string key, string path, long size, string sha256, CancellationToken cancellationToken)
    {
        await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            try
            {
                await source.GetAsync(key, file, cancellationToken);
            }
            catch (FileNotFoundException ex)
            {
                throw new SnapshotException(SnapshotError.Damaged, $"The snapshot's file {key} is missing from {source.Location}.", ex);
            }

            await file.FlushAsync(cancellationToken);
            file.Flush(flushToDisk: true);
            if (file.Length != size)
            {
                throw new SnapshotException(SnapshotError.Damaged, $"The snapshot's file {key} has {file.Length} bytes; its manifest says {size}: it is damaged.");
            }
        }

        if (!string.Equals((await HashAsync(path, cancellationToken)).Sha256, sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new SnapshotException(SnapshotError.Damaged, $"The snapshot's file {key} doesn't match the SHA-256 in its manifest: it is damaged.");
        }
    }

    /// <summary>A file's SHA-256 and MD5 (hex), in one read.</summary>
    private static async Task<(string Sha256, string Md5)> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = await file.ReadAsync(buffer, cancellationToken)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            md5.AppendData(buffer, 0, read);
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), Convert.ToHexStringLower(md5.GetHashAndReset()));
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still held (Windows): the next run deletes it.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A write-only stream that only hashes (SHA-256) and counts what is written to it.</summary>
    private sealed class HashingStream : Stream
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _length;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public string Sha256() => Convert.ToHexStringLower(_sha.GetHashAndReset());

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _sha.AppendData(buffer);
            _length += buffer.Length;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _sha.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>How to take a snapshot (<see cref="EventSnapshots.CreateAsync(DuckDbEventStore, ISnapshotTarget, SnapshotCreateOptions, CancellationToken)"/>).</summary>
public sealed record SnapshotCreateOptions
{
    /// <summary>When it is taken (recorded in it).</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>Its id (<see cref="EventSnapshots.NewId"/>); a new one when <c>null</c>.</summary>
    public string? Id { get; init; }

    /// <summary>The TellTail version taking it.</summary>
    public string? ServerVersion { get; init; }

    /// <summary>Taken by the schedule (retention keeps scheduled and on-request snapshots apart).</summary>
    public bool Scheduled { get; init; }

    /// <summary>The share of reused files (by bytes), longest unchecked first, downloaded and checked; 0 checks none.</summary>
    public int VerifyPercent { get; init; } = EventSnapshots.DefaultVerifyPercent;
}

/// <summary>Which snapshots retention keeps (<see cref="EventSnapshots.PruneAsync"/>).</summary>
public sealed record SnapshotRetention
{
    /// <summary>Scheduled snapshots kept, newest first; on-request ones are kept to the same number apart from them.</summary>
    public required int Retain { get; init; }

    /// <summary>Above zero: none older than this is kept (except <see cref="Keep"/>).</summary>
    public TimeSpan MaxAge { get; init; }

    /// <summary>The time ages are measured to.</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>A snapshot always kept (the one just taken).</summary>
    public string? Keep { get; init; }

    /// <summary>Files no snapshot names are deleted only once last written longer ago than this.</summary>
    public TimeSpan Grace { get; init; } = EventSnapshots.DefaultGrace;

    /// <summary>The clock files' last-written times are compared with.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;
}

/// <summary>How to restore a snapshot (<see cref="EventSnapshots.RestoreAsync(ISnapshotTarget, string, SnapshotRestoreOptions, CancellationToken)"/>).</summary>
public sealed record SnapshotRestoreOptions
{
    /// <summary>The snapshot; the newest when <c>null</c>.</summary>
    public string? Id { get; init; }

    /// <summary>Told each file restored, and the result.</summary>
    public IProgress<string>? Progress { get; init; }

    /// <summary>Bytes free on a folder's volume, or <c>null</c> when unknown (tests swap it).</summary>
    public Func<string, long?> FreeSpace { get; init; } = DirectorySnapshotTarget.FreeSpaceOf;
}

/// <summary>A snapshot in progress (<c>runs/&lt;id&gt;.json</c>): its id, the store taking it, and when it started.</summary>
public sealed record SnapshotRunMarker(string Id, string StoreId, DateTimeOffset StartedAt);

/// <summary>
/// What <see cref="EventSnapshots.VerifyAsync"/> found: snapshots and files checked, the damaged or missing ones (keys),
/// how many of those it deleted, and the manifests that couldn't be read.
/// </summary>
public sealed record SnapshotVerifyResult(int Snapshots, int Checked, IReadOnlyList<string> Damaged, int Deleted, IReadOnlyList<string> Unreadable);

/// <summary>
/// A complete snapshot (<see cref="EventSnapshots"/>): every file and table it needs, so it restores on its own.
/// </summary>
public sealed record SnapshotManifest
{
    /// <summary>The manifest format (<see cref="EventSnapshots.Format"/> when written by this version).</summary>
    public int Format { get; init; }

    /// <summary><c>yyyyMMdd-HHmmss-fff-&lt;random&gt;</c> (UTC): sorts by time.</summary>
    public string Id { get; init; } = "";

    /// <summary>The store that took it (<see cref="DuckDbEventStore.SnapshotStoreId"/>): retention and reuse consider only a store's own.</summary>
    public string StoreId { get; init; } = "";

    /// <summary>Taken by the schedule, rather than on request (retention keeps them apart).</summary>
    public bool Scheduled { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The TellTail version that took it.</summary>
    public string? ServerVersion { get; init; }

    /// <summary>The segment files and sidecars, by path in the data folder (stored under <c>files/</c>).</summary>
    public IReadOnlyList<SnapshotFile> Files { get; init; } = [];

    /// <summary>The catalog and hot tables, exported when it was taken.</summary>
    public IReadOnlyList<SnapshotTable> Tables { get; init; } = [];

    /// <summary>Sidecar files (token filters, frames files) the catalog named but the data folder didn't have.</summary>
    public IReadOnlyList<string> MissingFiles { get; init; } = [];

    /// <summary>Files this snapshot copied (the others it shares with earlier snapshots).</summary>
    public int CopiedFiles { get; init; }

    /// <summary>Their bytes.</summary>
    public long CopiedBytes { get; init; }

    /// <summary>Reused files it downloaded and checked against their SHA-256 (and found intact).</summary>
    public int VerifiedFiles { get; init; }

    /// <summary>Reused files it found damaged or missing in the destination, and copied again.</summary>
    public IReadOnlyList<string> RepairedFiles { get; init; } = [];

    /// <summary>Segments in its catalogs.</summary>
    public long Segments => Tables.Where(t => t.Kind == SnapshotTableKind.Catalog).Sum(t => t.Rows);

    /// <summary>Rows not sealed yet when it was taken (events, spans, metric data points, profile samples).</summary>
    public long HotRows => Tables.Where(t => t.Kind == SnapshotTableKind.Hot && t.Name != "profile_frames").Sum(t => t.Rows);

    /// <summary>Its files' and tables' bytes: what a restore downloads.</summary>
    public long Bytes => Files.Sum(f => f.Size) + Tables.Sum(t => t.Size);
}

/// <summary>
/// A segment file or sidecar in a snapshot: its path in the data folder, size, SHA-256 and MD5 (hex; the MD5 is compared
/// with the entity tag object storage lists), and when it was last checked in the destination (copied, or downloaded and
/// checked).
/// </summary>
public sealed record SnapshotFile(string Path, long Size, string Sha256, string? Md5 = null, DateTimeOffset? VerifiedAt = null);

/// <summary>A table exported for a snapshot: its name, kind, key in the target, size, SHA-256 (hex) and rows.</summary>
public sealed record SnapshotTable(string Name, SnapshotTableKind Kind, string Key, long Size, string Sha256, long Rows);

/// <summary>The complete snapshots in a target, newest first, and the manifests that couldn't be read.</summary>
public sealed record SnapshotListing(IReadOnlyList<SnapshotManifest> Snapshots, IReadOnlyList<string> Unreadable);

/// <summary>
/// What retention deleted: snapshots (their manifests), files no snapshot names, how many manifests couldn't be read, and
/// whether a snapshot in progress put off deleting files (while a manifest can't be read, or a snapshot is in progress,
/// only manifests are deleted).
/// </summary>
public sealed record SnapshotPruneResult(int SnapshotsDeleted, int FilesDeleted, int Unreadable, bool Deferred = false);

/// <summary>Why a snapshot or a restore was refused.</summary>
public enum SnapshotError
{
    /// <summary>No such snapshot (or none at all).</summary>
    NotFound,

    /// <summary>A file is missing, or doesn't match its size or checksum.</summary>
    Damaged,

    /// <summary>The data folder already holds event data.</summary>
    NotEmpty,

    /// <summary>Taken by a newer TellTail.</summary>
    Incompatible,

    /// <summary>There isn't room for it.</summary>
    NoSpace,
}

public sealed class SnapshotException(SnapshotError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public SnapshotError Error { get; } = error;
}
