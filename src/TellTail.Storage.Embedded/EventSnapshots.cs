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
/// segment, a compaction or a rewrite gets a new id), so a file the target already has, listed by a snapshot with the
/// same size, is not copied again: each snapshot copies only segments written since. Archived segments (tiered
/// storage) are downloaded from the bucket and copied like local ones, so a snapshot never depends on the archive.</item>
/// <item><c>snapshots/&lt;id&gt;/catalog|hot/&lt;table&gt;.parquet</c>: the segment catalogs and the hot (not yet sealed)
/// tables, exported in one transaction (<see cref="DuckDbEventStore.OpenSnapshotAsync"/>).</item>
/// <item><c>manifests/&lt;id&gt;.json</c> (<see cref="SnapshotManifest"/>): every file and table the snapshot needs, with
/// its size and SHA-256. Written last: a snapshot is listed (and restorable) only once it is complete.</item>
/// </list>
/// A snapshot that fails deletes what it uploaded; what a crash leaves is deleted by the next retention pass
/// (<see cref="PruneAsync"/>), which deletes only files no kept manifest names.
/// </summary>
public static class EventSnapshots
{
    /// <summary>The manifest format this version writes and the newest it restores.</summary>
    public const int Format = 1;

    public const string ManifestsPrefix = "manifests/";
    public const string FilesPrefix = "files/";
    public const string TablesPrefix = "snapshots/";

    /// <summary>A snapshot's work folder in the data folder (exported tables, downloads), deleted when it ends.</summary>
    public const string WorkFolder = "snapshot-tmp";

    /// <summary>A restore's work folder in the data folder (downloaded tables), deleted when it ends.</summary>
    public const string RestoreFolder = "snapshot-restore";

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

    /// <summary>
    /// Takes a snapshot of <paramref name="store"/> into <paramref name="target"/> (one at a time a store; a second
    /// waits). Ingest, queries, seals, compaction, retention and archiving go on meanwhile: the snapshot holds no lock
    /// while it copies, only the files it lists (which are deleted once it ends, if replaced meanwhile).
    /// </summary>
    /// <exception cref="SnapshotException">A segment file is missing or damaged.</exception>
    public static async Task<SnapshotManifest> CreateAsync(
        DuckDbEventStore store, ISnapshotTarget target, DateTimeOffset now, string? serverVersion, CancellationToken cancellationToken)
    {
        await store.SnapshotLock.WaitAsync(cancellationToken);
        try
        {
            var id = now.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));
            var work = Path.Combine(store.DataPath, WorkFolder);
            DeleteFolder(work);
            Directory.CreateDirectory(work);
            var uploaded = new ConcurrentStack<string>();
            var manifestKey = ManifestsPrefix + id + ManifestExtension;
            try
            {
                // Read before the view is taken: files listed then were copied by complete snapshots.
                var known = await KnownFilesAsync(target, cancellationToken);
                using var view = await store.OpenSnapshotAsync(Path.Combine(work, "tables"), cancellationToken);
                var files = new ConcurrentDictionary<string, SnapshotFile>(StringComparer.Ordinal);
                var copiedFiles = 0;
                var copiedBytes = 0L;
                var missing = view.Files.Where(f => f is { Sidecar: true, Bytes: < 0 }).Select(f => f.Path).Order(StringComparer.Ordinal).ToList();
                await Parallel.ForEachAsync(
                    view.Files.Where(f => f.Bytes >= 0).DistinctBy(f => f.Path),
                    new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
                    async (file, token) =>
                    {
                        if (known.TryGetValue(file.Path, out var have) && have.Size == file.Bytes)
                        {
                            files[file.Path] = have;
                            return;
                        }

                        string? download = null;
                        try
                        {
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

                            var sha = await Sha256Async(source, token);
                            uploaded.Push(FilesPrefix + file.Path);
                            await target.PutAsync(FilesPrefix + file.Path, source, token);
                            files[file.Path] = new SnapshotFile(file.Path, file.Bytes, sha);
                            Interlocked.Increment(ref copiedFiles);
                            Interlocked.Add(ref copiedBytes, file.Bytes);
                        }
                        finally
                        {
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
                    var sha = await Sha256Async(table.Path, cancellationToken);
                    uploaded.Push(key);
                    await target.PutAsync(key, table.Path, cancellationToken);
                    tables.Add(new SnapshotTable(table.Table, table.Kind, key, size, sha, table.Rows));
                }

                var manifest = new SnapshotManifest
                {
                    Format = Format,
                    Id = id,
                    CreatedAt = now,
                    ServerVersion = serverVersion,
                    Files = [.. files.Values.OrderBy(f => f.Path, StringComparer.Ordinal)],
                    Tables = tables,
                    MissingFiles = missing,
                    CopiedFiles = copiedFiles,
                    CopiedBytes = copiedBytes,
                };

                // Last: until it exists the snapshot isn't listed.
                var manifestPath = Path.Combine(work, "manifest.json");
                await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json), cancellationToken);
                uploaded.Push(manifestKey);
                await target.PutAsync(manifestKey, manifestPath, cancellationToken);
                return manifest;
            }
            catch
            {
                // Never listed: delete what this run uploaded, the manifest first (it may exist if its upload failed late).
                // Best effort; a later retention pass deletes whatever is left.
                foreach (var key in uploaded)
                {
                    try
                    {
                        await target.DeleteAsync(key, CancellationToken.None);
                    }
                    catch (Exception cleanup) when (cleanup is not OperationCanceledException)
                    {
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
    /// The complete snapshots in <paramref name="target"/>, newest first, and the keys of manifests that couldn't be
    /// read (damaged, or not TellTail's).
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
    /// Keeps the newest <paramref name="retain"/> snapshots (and with <paramref name="maxAge"/> above zero, none older
    /// than that), always <paramref name="keep"/>: deletes the others' manifests first (so they're no longer listed),
    /// then every file under <c>files/</c> and <c>snapshots/</c> no kept manifest names, which includes what a failed
    /// or interrupted snapshot left. While a manifest can't be read, its files may be among those: nothing but
    /// manifests is deleted then. Call it only while no snapshot is being taken into the target.
    /// </summary>
    public static async Task<SnapshotPruneResult> PruneAsync(
        ISnapshotTarget target, int retain, TimeSpan maxAge, DateTimeOffset now, string? keep, CancellationToken cancellationToken)
    {
        var listing = await ListAsync(target, cancellationToken);
        var kept = new List<SnapshotManifest>();
        var expired = new List<SnapshotManifest>();
        foreach (var snapshot in listing.Snapshots.OrderByDescending(s => s.Id == keep))
        {
            if (snapshot.Id == keep || (kept.Count < retain && (maxAge <= TimeSpan.Zero || now - snapshot.CreatedAt <= maxAge)))
            {
                kept.Add(snapshot);
            }
            else
            {
                expired.Add(snapshot);
            }
        }

        foreach (var snapshot in expired)
        {
            await target.DeleteAsync(ManifestsPrefix + snapshot.Id + ManifestExtension, cancellationToken);
        }

        var filesDeleted = 0;
        if (listing.Unreadable.Count == 0)
        {
            var referenced = kept.SelectMany(s => s.Files.Select(f => FilesPrefix + f.Path).Concat(s.Tables.Select(t => t.Key))).ToHashSet(StringComparer.Ordinal);
            foreach (var prefix in new[] { FilesPrefix, TablesPrefix })
            {
                foreach (var orphan in (await target.ListAsync(prefix, cancellationToken)).Where(o => !referenced.Contains(o.Key)))
                {
                    await target.DeleteAsync(orphan.Key, cancellationToken);
                    filesDeleted++;
                }
            }
        }

        return new SnapshotPruneResult(expired.Count, filesDeleted, listing.Unreadable.Count);
    }

    /// <summary>
    /// Restores the snapshot <paramref name="id"/> (the newest when <c>null</c>) from <paramref name="source"/> into the
    /// embedded store in <paramref name="dataPath"/>, which must hold no event data (a new data folder, or one whose store
    /// is empty) and not be open (stop the server). Every file is checked against the size and SHA-256 its manifest
    /// records as it is downloaded; the catalog and hot tables are loaded in one transaction once all are in place, so
    /// a restore that fails leaves the store empty (and deletes what it downloaded). Every segment is restored as local,
    /// archived ones too.
    /// </summary>
    /// <exception cref="SnapshotException">Refused: see <see cref="SnapshotError"/>.</exception>
    /// <exception cref="DataFolderInUseException">The data folder is in use (the server is running).</exception>
    public static async Task<SnapshotManifest> RestoreAsync(
        ISnapshotTarget source, string? id, string dataPath, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        SnapshotManifest manifest;
        if (id is null)
        {
            manifest = (await ListAsync(source, cancellationToken)).Snapshots.FirstOrDefault()
                ?? throw new SnapshotException(SnapshotError.NotFound, $"There are no snapshots in {source.Location}.");
        }
        else
        {
            if (id.Length == 0 || id.Contains('/') || id.Contains('\\') || id.Contains(".."))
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

            var work = Path.Combine(store.DataPath, RestoreFolder);
            DeleteFolder(work);
            Directory.CreateDirectory(work);
            var placed = new ConcurrentBag<string>();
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
                        var n = Interlocked.Increment(ref done);
                        progress?.Report($"[{n}/{manifest.Files.Count}] {file.Path}");
                    });

                var tables = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var table in manifest.Tables)
                {
                    var path = Path.Combine(work, $"{table.Kind.ToString().ToLowerInvariant()}-{table.Name}.parquet");
                    await DownloadCheckedAsync(source, table.Key, path, table.Size, table.Sha256, cancellationToken);
                    tables[table.Name] = path;
                }

                try
                {
                    await store.RestoreSnapshotTablesAsync(tables, cancellationToken);
                }
                catch (DuckDBException ex)
                {
                    // A column (or type) this store doesn't have: a snapshot from a newer version.
                    throw new SnapshotException(
                        SnapshotError.Incompatible,
                        $"The snapshot's tables don't fit this server's store (taken by version {manifest.ServerVersion ?? "unknown"}; upgrade this server, then restore): {ex.Message}",
                        ex);
                }

                progress?.Report($"Restored {manifest.Tables.Where(t => t.Kind == SnapshotTableKind.Catalog).Sum(t => t.Rows)} segments and {manifest.HotRows} unsealed rows.");
                return manifest;
            }
            catch
            {
                foreach (var path in placed)
                {
                    TryDelete(path);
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

    /// <summary>Path in the data folder → its entry, for files complete snapshots copied and the target still has.</summary>
    private static async Task<Dictionary<string, SnapshotFile>> KnownFilesAsync(ISnapshotTarget target, CancellationToken cancellationToken)
    {
        var listing = await ListAsync(target, cancellationToken);
        var stored = (await target.ListAsync(FilesPrefix, cancellationToken)).ToDictionary(o => o.Key, o => o.Size, StringComparer.Ordinal);
        var known = new Dictionary<string, SnapshotFile>(StringComparer.Ordinal);
        foreach (var file in listing.Snapshots.SelectMany(s => s.Files))
        {
            if (stored.TryGetValue(FilesPrefix + file.Path, out var size) && size == file.Size)
            {
                known.TryAdd(file.Path, file);
            }
        }

        return known;
    }

    private static async Task<SnapshotManifest> ReadManifestAsync(ISnapshotTarget target, string key, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await target.GetAsync(key, buffer, cancellationToken);
        var manifest = JsonSerializer.Deserialize<SnapshotManifest>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json)
            ?? throw new JsonException("The manifest is empty.");
        return manifest.Id + ManifestExtension == key[ManifestsPrefix.Length..] && manifest.Files is not null && manifest.Tables is not null
            ? manifest
            : throw new JsonException($"{key} isn't a snapshot manifest.");
    }

    /// <summary>Refuses a manifest this version can't restore, or whose paths would leave the data folder's segments.</summary>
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

            if (!table.Key.StartsWith($"{TablesPrefix}{manifest.Id}/", StringComparison.Ordinal) || table.Key.Contains(".."))
            {
                throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a table file outside it ({table.Key}).");
            }
        }

        if (manifest.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Count
            || manifest.Tables.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != manifest.Tables.Count)
        {
            throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a file or table twice.");
        }

        foreach (var file in manifest.Files)
        {
            if (!file.Path.StartsWith("segments/", StringComparison.Ordinal) || file.Path.Contains("..") || file.Path.Contains('\\') || file.Path.Contains(':')
                || file.Path.EndsWith(".tmp", StringComparison.Ordinal))
            {
                throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a file outside the data folder's segments ({file.Path}).");
            }
        }
    }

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

        if (!string.Equals(await Sha256Async(path, cancellationToken), sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new SnapshotException(SnapshotError.Damaged, $"The snapshot's file {key} doesn't match the SHA-256 in its manifest: it is damaged.");
        }
    }

    private static async Task<string> Sha256Async(string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellationToken));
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
}

/// <summary>
/// A complete snapshot (<see cref="EventSnapshots"/>): every file and table it needs, so it restores on its own.
/// </summary>
public sealed record SnapshotManifest
{
    /// <summary>The manifest format (<see cref="EventSnapshots.Format"/> when written by this version).</summary>
    public int Format { get; init; }

    /// <summary><c>yyyyMMdd-HHmmss-fff-&lt;random&gt;</c> (UTC): sorts by time.</summary>
    public string Id { get; init; } = "";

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

    /// <summary>Segments in its catalogs.</summary>
    public long Segments => Tables.Where(t => t.Kind == SnapshotTableKind.Catalog).Sum(t => t.Rows);

    /// <summary>Rows not sealed yet when it was taken (events, spans, metric data points, profile samples).</summary>
    public long HotRows => Tables.Where(t => t.Kind == SnapshotTableKind.Hot && t.Name != "profile_frames").Sum(t => t.Rows);

    /// <summary>Its files' and tables' bytes: what a restore downloads.</summary>
    public long Bytes => Files.Sum(f => f.Size) + Tables.Sum(t => t.Size);
}

/// <summary>A segment file or sidecar in a snapshot: its path in the data folder, size and SHA-256 (hex).</summary>
public sealed record SnapshotFile(string Path, long Size, string Sha256);

/// <summary>A table exported for a snapshot: its name, kind, key in the target, size, SHA-256 (hex) and rows.</summary>
public sealed record SnapshotTable(string Name, SnapshotTableKind Kind, string Key, long Size, string Sha256, long Rows);

/// <summary>The complete snapshots in a target, newest first, and the manifests that couldn't be read.</summary>
public sealed record SnapshotListing(IReadOnlyList<SnapshotManifest> Snapshots, IReadOnlyList<string> Unreadable);

/// <summary>
/// What retention deleted: snapshots (their manifests), files no kept snapshot names, and how many manifests couldn't be
/// read (while any can't, only manifests are deleted).
/// </summary>
public sealed record SnapshotPruneResult(int SnapshotsDeleted, int FilesDeleted, int Unreadable);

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
}

public sealed class SnapshotException(SnapshotError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public SnapshotError Error { get; } = error;
}
