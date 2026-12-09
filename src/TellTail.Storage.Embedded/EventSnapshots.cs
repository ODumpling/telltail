using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DuckDB.NET.Data;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Snapshots of the embedded store's event data (events, spans, metric data points, profile samples): consistent,
/// incremental, restorable on their own. A snapshot destination (<see cref="ISnapshotTarget"/>: a folder or a bucket
/// prefix) holds:
/// <list type="bullet">
/// <item><c>telltail-snapshots.json</c> (<see cref="SnapshotOwner"/>): the one store that writes there. A store claims an
/// empty destination with its first snapshot, and refuses one another store owns, or that holds anything else; only an
/// explicit take-over (<see cref="TakeOverAsync"/>, for a server restored from the owner's snapshots) changes the owner.
/// One writer, which takes, prunes and repairs one at a time (<see cref="DuckDbEventStore.SnapshotLock"/>), so nothing
/// another server does can delete what a snapshot needs.</item>
/// <item><c>files/&lt;path&gt;</c>: the segment files and their sidecars (token filters, frames files), by their path in
/// the data folder, shared by every snapshot that has them. Segment files are immutable and their paths unique (a new
/// segment, a compaction or a rewrite gets a new id), so a file the destination already has, listed by a complete snapshot
/// with the same size and version tag (the entity tag object storage gave when it was written, a file's last-written time
/// in a folder), is not copied again: each snapshot copies only segments written since. A share of the reused files, the
/// longest unchecked first, is downloaded and checked against its SHA-256 on every snapshot, and copied again if it doesn't
/// match. Archived segments (tiered storage) are downloaded from the bucket and copied like local ones, so a snapshot never
/// depends on the archive.</item>
/// <item><c>snapshots/&lt;id&gt;/catalog|hot/&lt;table&gt;.parquet</c>: the segment catalogs and the hot (not yet sealed)
/// tables, exported in one transaction (<see cref="DuckDbEventStore.OpenSnapshotAsync"/>).</item>
/// <item><c>manifests/&lt;id&gt;.json</c> (<see cref="SnapshotManifest"/>): every file and table the snapshot needs, with
/// its size and SHA-256. Written last, once every file it names is checked to be there: a snapshot is listed (and
/// restorable) only once it is complete.</item>
/// <item><c>repairs/&lt;id&gt;.json</c> (<see cref="SnapshotRepairReport"/>): files <see cref="VerifyAsync"/> found
/// damaged; the next snapshot checks them and copies them again. Verifying never deletes anything.</item>
/// <item><c>runs/&lt;id&gt;.json</c> (<see cref="SnapshotJournal"/>): the keys a snapshot is about to write, written before
/// it writes any (deleted once its manifest names them), and those of the snapshots retention expires, before it deletes
/// their manifests.</item>
/// </list>
/// Retention (<see cref="PruneAsync"/>) deletes only files a journal records that no snapshot names, so nothing TellTail
/// didn't write. Before a manifest is written, and before each batch of deletes, the owner file is read again: a server
/// whose destination was taken over meanwhile stops.
/// </summary>
public static class EventSnapshots
{
    /// <summary>The manifest format this version writes, and the only one it restores.</summary>
    public const int Format = 1;

    /// <summary>The destination's owner file (<see cref="SnapshotOwner"/>), at its root.</summary>
    public const string OwnerKey = "telltail-snapshots.json";

    public const string ManifestsPrefix = "manifests/";
    public const string FilesPrefix = "files/";
    public const string TablesPrefix = "snapshots/";
    public const string RepairsPrefix = "repairs/";
    public const string RunsPrefix = "runs/";

    /// <summary>A snapshot's work folder in the data folder (exported tables, downloads), deleted when it ends.</summary>
    public const string WorkFolder = "snapshot-tmp";

    /// <summary>A restore's work folder in the data folder (downloaded tables), deleted when it ends.</summary>
    public const string RestoreFolder = "snapshot-restore";

    /// <summary>Space a snapshot to a folder, or a restore, leaves free on the volume (or it is refused).</summary>
    public const long FreeSpaceReserve = 1L << 30;

    /// <summary>The share of reused files a snapshot checks by default.</summary>
    public const int DefaultVerifyPercent = 10;

    /// <summary>
    /// Retention deletes files no snapshot names only once they are older than this (by default): a defense in depth only,
    /// as one store writes a destination, one operation at a time.
    /// </summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromHours(1);

    private const string ManifestExtension = ".json";
    private const string StampFormat = "yyyyMMdd-HHmmss-fff";
    private const int Parallelism = 4;

    // Deletes between two reads of the owner file (a take-over stops retention within this many).
    private const int DeleteBatch = 100;

    // A manifest is a few hundred bytes a file; one larger than this isn't one of ours. Owner files and repair reports are small.
    private const long MaxManifestBytes = 256L * 1024 * 1024;
    private const long MaxSmallFileBytes = 16L * 1024 * 1024;

    // What a folder target leaves while it writes a file: "<name>.tmp-<8 hex>".
    private const int PartialSuffixLength = 13;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    // Windows device names, which a path component can't be (with any extension).
    private static readonly HashSet<string> ReservedNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })], StringComparer.OrdinalIgnoreCase);

    /// <summary>A new snapshot id: <c>yyyyMMdd-HHmmss-fff-&lt;random&gt;</c> (UTC), which sorts by time.</summary>
    public static string NewId(DateTimeOffset now) =>
        now.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));

    /// <inheritdoc cref="CreateAsync(DuckDbEventStore, ISnapshotTarget, SnapshotCreateOptions, CancellationToken)"/>
    public static Task<SnapshotManifest> CreateAsync(
        DuckDbEventStore store, ISnapshotTarget target, DateTimeOffset now, string? serverVersion, CancellationToken cancellationToken) =>
        CreateAsync(store, target, new SnapshotCreateOptions { Now = now, ServerVersion = serverVersion }, cancellationToken);

    /// <summary>
    /// Takes a snapshot of <paramref name="store"/> into <paramref name="target"/> (one at a time a store, with retention
    /// and take-overs; a second waits), claiming the destination first if it is empty. Ingest, queries, seals, compaction,
    /// retention and archiving go on meanwhile: the snapshot holds no lock they wait for while it copies, only the files it
    /// hasn't copied yet (each deleted once copied, if replaced meanwhile).
    /// </summary>
    /// <exception cref="SnapshotException">The destination belongs to another store or isn't a snapshot destination, a
    /// segment file is missing or damaged, there isn't room, or a file was deleted from the destination meanwhile.</exception>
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
            var work = Path.Combine(store.DataPath, WorkFolder);
            DeleteFolder(work);
            Directory.CreateDirectory(work);
            try
            {
                // Before anything is written (or cleaned up): a destination this store doesn't own is left as it is.
                var (owner, _) = await ClaimAsync(store, target, options.Now, options.ServerVersion, takeOver: false, work, cancellationToken);
                var created = new ConcurrentStack<string>();
                var manifestKey = ManifestsPrefix + id + ManifestExtension;
                var journalKey = RunsPrefix + id + ManifestExtension;
                var journaled = false;
                try
                {
                    // Read before the view is taken: files listed then were copied by complete snapshots.
                    var listing = await ListAsync(target, cancellationToken);
                    var valid = listing.Snapshots.Where(IsValid).ToList();
                    var stored = (await target.ListAsync(FilesPrefix, cancellationToken)).ToDictionary(o => o.Key, StringComparer.Ordinal);
                    var known = KnownFiles(valid, stored);
                    var named = valid.SelectMany(s => s.Files).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
                    var (reported, reports) = await ReadRepairsAsync(target, named, cancellationToken);
                    var sequence = listing.Snapshots.Select(s => s.Sequence).DefaultIfEmpty().Max() + 1;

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

                    // The rolling share, and every file a check reported damaged.
                    var verify = PickForVerification(copy, known, options.VerifyPercent);
                    verify.UnionWith(copy.Select(f => f.Path).Where(p => reported.Contains(p) && known.ContainsKey(p)));
                    var unrepaired = reported.Except(copy.Select(f => f.Path), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

                    // Every key it may write, recorded before it writes any: retention deletes only what TellTail wrote.
                    var tableKeys = view.Tables.Select(t => TableKey(id, t.Kind, t.Table)).ToList();
                    await WriteJournalAsync(
                        target,
                        journalKey,
                        new SnapshotJournal(id, options.Now, store.SnapshotStoreId, [.. copy.Where(f => !known.ContainsKey(f.Path) || verify.Contains(f.Path)).Select(f => FilesPrefix + f.Path), .. tableKeys, manifestKey]),
                        work,
                        cancellationToken);
                    journaled = true;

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
                                var key = FilesPrefix + file.Path;
                                if (known.TryGetValue(file.Path, out var have))
                                {
                                    if (!verify.Contains(file.Path))
                                    {
                                        files[file.Path] = have;
                                        return;
                                    }

                                    if (await MatchesAsync(target, key, have.Size, have.Sha256, token))
                                    {
                                        files[file.Path] = have with { VerifiedAt = options.Now, VerifiedIn = sequence, Version = stored[key].ETag ?? have.Version };
                                        Interlocked.Increment(ref verified);
                                        return;
                                    }

                                    // Damaged in the destination: copied again below, over it.
                                    repaired.Add(file.Path);
                                }

                                string source;
                                if (file.ArchiveKey is { } archived)
                                {
                                    download = Path.Combine(work, "download-" + Guid.NewGuid().ToString("N"));
                                    await store.DownloadArchivedAsync(archived, file.Bytes, file.ArchiveMd5, download, token);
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
                                if (!stored.ContainsKey(key))
                                {
                                    created.Push(key);
                                }

                                var version = await target.PutAsync(key, source, md5, token);
                                files[file.Path] = new SnapshotFile(file.Path, file.Bytes, sha, version, options.Now, sequence);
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
                    foreach (var (table, key) in view.Tables.Zip(tableKeys))
                    {
                        var size = new FileInfo(table.Path).Length;
                        var (sha, md5) = await HashAsync(table.Path, cancellationToken);
                        created.Push(key);
                        await target.PutAsync(key, table.Path, md5, cancellationToken);
                        tables.Add(new SnapshotTable(table.Table, table.Kind, key, size, sha, table.Rows));
                    }

                    var manifest = new SnapshotManifest
                    {
                        Format = Format,
                        Id = id,
                        StoreId = store.SnapshotStoreId,
                        Sequence = sequence,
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
                        UnrepairedFiles = unrepaired,
                    };

                    // Everything it names must still be there (deleted by hand meanwhile, say).
                    await CheckPresentAsync(target, manifest, cancellationToken);

                    // Last: until it exists the snapshot isn't listed. Never once the destination was taken over meanwhile.
                    var manifestPath = Path.Combine(work, "manifest.json");
                    await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, Json), cancellationToken);
                    await FenceAsync(target, owner, cancellationToken);
                    created.Push(manifestKey);
                    await target.PutAsync(manifestKey, manifestPath, null, cancellationToken);

                    // Acted on: what they reported is checked (and copied again) or can't be. The manifest names what it wrote.
                    foreach (var report in reports)
                    {
                        await TryDeleteAsync(target, report);
                    }

                    await TryDeleteAsync(target, journalKey);
                    return manifest;
                }
                catch
                {
                    if (await CleanUpAsync(target, owner, created, manifestKey) && journaled)
                    {
                        await TryDeleteAsync(target, journalKey);
                    }

                    throw;
                }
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
    /// Makes <paramref name="store"/> the owner of <paramref name="target"/> whoever owns it now (or if it holds other
    /// things): for a server restored from the owner's snapshots, once that server is gone for good. Its snapshots stay,
    /// and the new owner's retention treats them as its own, but deletes no file for <see cref="SnapshotRetention.Grace"/>
    /// (while a server that hasn't noticed yet may still be finishing). Waits for a snapshot or retention in progress.
    /// </summary>
    /// <returns>The owner before, or <c>null</c> (none, or this store already).</returns>
    public static async Task<SnapshotOwner?> TakeOverAsync(
        DuckDbEventStore store, ISnapshotTarget target, DateTimeOffset now, string? serverVersion, CancellationToken cancellationToken)
    {
        await store.SnapshotLock.WaitAsync(cancellationToken);
        try
        {
            var work = Path.Combine(store.DataPath, WorkFolder);
            DeleteFolder(work);
            Directory.CreateDirectory(work);
            try
            {
                return (await ClaimAsync(store, target, now, serverVersion, takeOver: true, work, cancellationToken)).Previous;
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

    /// <summary>The destination's owner (<c>null</c> when it has none).</summary>
    /// <exception cref="SnapshotException">The owner file can't be read (<see cref="SnapshotError.NotOwner"/>).</exception>
    public static async Task<SnapshotOwner?> ReadOwnerAsync(ISnapshotTarget target, CancellationToken cancellationToken)
    {
        try
        {
            using var buffer = new MemoryStream();
            await target.GetAsync(OwnerKey, new LimitedStream(buffer, MaxSmallFileBytes), cancellationToken);
            var owner = JsonSerializer.Deserialize<SnapshotOwner>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json);
            return owner is { StoreId.Length: > 0 }
                ? owner
                : throw new JsonException($"{OwnerKey} names no store.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new SnapshotException(
                SnapshotError.NotOwner,
                $"{target.Location}/{OwnerKey} can't be read ({ex.Message}), so whose snapshots these are can't be told. If they are this server's (or their server is gone for good), take the destination over with the server's `snapshot take-over` command.",
                ex);
        }
    }

    /// <summary>
    /// The complete snapshots in <paramref name="target"/>, newest (by <see cref="SnapshotManifest.Sequence"/>) first, and the keys of manifests that couldn't be read
    /// (damaged, or not TellTail's).
    /// </summary>
    public static async Task<SnapshotListing> ListAsync(ISnapshotTarget target, CancellationToken cancellationToken)
    {
        var snapshots = new List<SnapshotManifest>();
        var unreadable = new List<string>();
        foreach (var manifest in (await target.ListAsync(ManifestsPrefix, cancellationToken))
            .Where(o => IsManifestKey(o.Key))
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

        // Newest first by sequence (each snapshot numbers itself after those before it), so a clock set back doesn't reorder them.
        return new SnapshotListing(
            [.. snapshots.OrderByDescending(s => s.Sequence).ThenByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id, StringComparer.Ordinal)], unreadable);
    }

    /// <summary>
    /// Retention in <paramref name="target"/>, which <paramref name="store"/> must own (one at a time a store, never while
    /// it takes a snapshot): of the scheduled snapshots, and apart from them of those taken on request, keeps the newest
    /// <see cref="SnapshotRetention.Retain"/> (and with a maximum age, none older), always <see cref="SnapshotRetention.Keep"/>;
    /// records the keys of the others in a journal (<c>runs/</c>), then deletes their manifests (so they're no longer
    /// listed). Then, unless a manifest can't be read (its files may be among them), deletes the files and exported tables
    /// that no snapshot names, that a journal records TellTail writing (what expired snapshots, and failed or interrupted
    /// ones, left), and that are older than <see cref="SnapshotRetention.Grace"/>, with partly written metadata files.
    /// Nothing else in the destination is ever deleted, and no file within the grace period after a take-over (an old
    /// server may be finishing). The owner file is read again before each batch of deletes: once another store owns the
    /// destination, this stops.
    /// </summary>
    /// <exception cref="SnapshotException">The destination isn't this store's, or stopped being so (<see cref="SnapshotError.NotOwner"/>).</exception>
    public static async Task<SnapshotPruneResult> PruneAsync(
        DuckDbEventStore store, ISnapshotTarget target, SnapshotRetention retention, CancellationToken cancellationToken)
    {
        await store.SnapshotLock.WaitAsync(cancellationToken);
        var work = Path.Combine(store.DataPath, WorkFolder);
        try
        {
            var owner = await RequireOwnerAsync(store, target, cancellationToken);
            var listing = await ListAsync(target, cancellationToken);
            var expired = new List<SnapshotManifest>();
            foreach (var kind in listing.Snapshots.GroupBy(s => s.Scheduled))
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

            var referenced = listing.Snapshots.Except(expired).SelectMany(Keys).ToHashSet(StringComparer.Ordinal);
            if (expired.Count > 0)
            {
                // Their files keep a record of who wrote them once the manifests are gone (and this pass may be interrupted).
                DeleteFolder(work);
                Directory.CreateDirectory(work);
                await FenceAsync(target, owner, cancellationToken);
                var id = NewId(retention.Now);
                await WriteJournalAsync(
                    target,
                    RunsPrefix + id + ManifestExtension,
                    new SnapshotJournal(id, retention.Now, store.SnapshotStoreId, [.. expired.SelectMany(Keys).Where(k => !referenced.Contains(k)).Distinct(StringComparer.Ordinal)]),
                    work,
                    cancellationToken);
                await DeleteFencedAsync(target, owner, [.. expired.Select(s => ManifestsPrefix + s.Id + ManifestExtension)], cancellationToken);
            }

            var filesDeleted = 0;
            var draining = false;
            if (listing.Unreadable.Count == 0)
            {
                var clock = retention.Clock.GetUtcNow();
                var ownerFile = (await target.ListAsync(OwnerKey, cancellationToken)).FirstOrDefault(o => o.Key == OwnerKey);
                draining = owner.PreviousStoreId is not null && ownerFile is not null && clock - ownerFile.LastModified < retention.Grace;
                if (!draining)
                {
                    var (journaled, journals) = await ReadJournalsAsync(target, cancellationToken);
                    var present = new List<ArchiveObject>();
                    foreach (var prefix in new[] { OwnerKey, FilesPrefix, TablesPrefix, ManifestsPrefix, RepairsPrefix, RunsPrefix })
                    {
                        present.AddRange(await target.ListAsync(prefix, cancellationToken));
                    }

                    var orphans = present.Where(o => IsDeletable(o.Key, journaled) && !referenced.Contains(o.Key)).ToList();
                    var due = orphans.Where(o => clock - o.LastModified >= retention.Grace).Select(o => o.Key).ToList();
                    await DeleteFencedAsync(target, owner, due, cancellationToken);
                    filesDeleted = due.Count;

                    // A journal is done with once nothing it records is left unnamed: its files are deleted or named again.
                    var deleted = due.ToHashSet(StringComparer.Ordinal);
                    var left = orphans.Where(o => !deleted.Contains(o.Key)).Select(o => Unpartial(o.Key)).ToHashSet(StringComparer.Ordinal);
                    var done = journals.Where(j => !j.Keys.Any(left.Contains)).Select(j => j.Key).ToList();
                    await DeleteFencedAsync(target, owner, done, cancellationToken);
                }
            }

            return new SnapshotPruneResult(expired.Count, filesDeleted, listing.Unreadable.Count, draining);
        }
        finally
        {
            DeleteFolder(work);
            store.SnapshotLock.Release();
        }
    }

    /// <summary>
    /// Checks the files of snapshot <see cref="SnapshotVerifyOptions.Id"/> (every snapshot's when <c>null</c>) in
    /// <paramref name="target"/> against the sizes and SHA-256 their manifests record, downloading each, and never changes or
    /// deletes anything there. A manifest that fails the checks a restore makes isn't followed (its files aren't read). With
    /// <see cref="SnapshotVerifyOptions.Report"/>, the damaged segment files are recorded under <c>repairs/</c>, for the next
    /// snapshot to check and copy again (from the store, while it still has them), which repairs every snapshot naming them.
    /// </summary>
    /// <exception cref="SnapshotException">No such snapshot (<see cref="SnapshotError.NotFound"/>).</exception>
    public static async Task<SnapshotVerifyResult> VerifyAsync(ISnapshotTarget target, SnapshotVerifyOptions options, CancellationToken cancellationToken)
    {
        var listing = await ListAsync(target, cancellationToken);
        var snapshots = options.Id is null ? listing.Snapshots : [.. listing.Snapshots.Where(s => s.Id == options.Id)];
        if (snapshots.Count == 0 && (options.Id is not null || listing.Unreadable.Count == 0))
        {
            throw new SnapshotException(
                SnapshotError.NotFound, options.Id is null ? $"There are no snapshots in {target.Location}." : $"There is no snapshot {options.Id} in {target.Location}.");
        }

        var invalid = new List<string>();
        var expected = new Dictionary<string, List<(long Size, string Sha256, string Snapshot)>>(StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            try
            {
                Validate(snapshot);
            }
            catch (SnapshotException ex)
            {
                invalid.Add($"{snapshot.Id}: {ex.Message}");
                continue;
            }

            foreach (var (key, size, sha) in snapshot.Files.Select(f => (FilesPrefix + f.Path, f.Size, f.Sha256)).Concat(snapshot.Tables.Select(t => (t.Key, t.Size, t.Sha256))))
            {
                if (!expected.TryGetValue(key, out var list))
                {
                    expected[key] = list = [];
                }

                list.Add((size, sha, snapshot.Id));
            }
        }

        // Snapshots that disagree about a file: at most one of them can be right.
        var conflicts = expected.Where(e => e.Value.Select(x => (x.Size, x.Sha256.ToLowerInvariant())).Distinct().Count() > 1).Select(e => e.Key).Order(StringComparer.Ordinal).ToList();
        var damaged = new ConcurrentBag<string>();
        var unrestorable = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var done = 0;
        await Parallel.ForEachAsync(
            expected,
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken },
            async (entry, token) =>
            {
                var (length, sha) = await ReadHashAsync(target, entry.Key, token);
                var bad = entry.Value.Where(x => length != x.Size || !string.Equals(sha, x.Sha256, StringComparison.OrdinalIgnoreCase)).ToList();
                if (bad.Count > 0)
                {
                    damaged.Add(entry.Key);
                    bad.ForEach(x => unrestorable[x.Snapshot] = true);
                }

                options.Progress?.Report($"[{Interlocked.Increment(ref done)}/{expected.Count}] {entry.Key}{(bad.Count == 0 ? "" : length < 0 ? ": MISSING" : ": DAMAGED")}");
            });

        string? report = null;
        var repairable = damaged.Where(k => k.StartsWith(FilesPrefix, StringComparison.Ordinal)).Select(k => k[FilesPrefix.Length..]).Order(StringComparer.Ordinal).ToList();
        if (options.Report && repairable.Count > 0)
        {
            report = RepairsPrefix + NewId(options.Now) + ManifestExtension;
            var path = Path.Combine(Path.GetTempPath(), "telltail-repair-" + Guid.NewGuid().ToString("N") + ManifestExtension);
            try
            {
                await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(new SnapshotRepairReport(options.Now, repairable), Json), cancellationToken);
                await target.PutAsync(report, path, null, cancellationToken);
            }
            finally
            {
                TryDelete(path);
            }
        }

        // Files no snapshot names that TellTail has no record of writing: retention never deletes them.
        var named = listing.Snapshots.SelectMany(Keys).ToHashSet(StringComparer.Ordinal);
        var (journaled, _) = await ReadJournalsAsync(target, cancellationToken);
        var unknown = (await target.ListAsync(FilesPrefix, cancellationToken)).Concat(await target.ListAsync(TablesPrefix, cancellationToken))
            .Select(o => o.Key).Where(k => !named.Contains(Unpartial(k)) && !journaled.Contains(Unpartial(k))).Order(StringComparer.Ordinal).ToList();

        return new SnapshotVerifyResult(
            snapshots.Count, expected.Count, [.. damaged.Order(StringComparer.Ordinal)], [.. unrestorable.Keys.Order(StringComparer.Ordinal)], conflicts, invalid,
            listing.Unreadable, report, unknown);
    }

    /// <inheritdoc cref="RestoreAsync(ISnapshotTarget, string, SnapshotRestoreOptions, CancellationToken)"/>
    public static Task<SnapshotManifest> RestoreAsync(
        ISnapshotTarget source, string? id, string dataPath, IProgress<string>? progress, CancellationToken cancellationToken) =>
        RestoreAsync(source, dataPath, new SnapshotRestoreOptions { Id = id, Progress = progress }, cancellationToken);

    /// <summary>
    /// Restores the snapshot <see cref="SnapshotRestoreOptions.Id"/> (the newest when <c>null</c>, refused while a manifest
    /// can't be read) from <paramref name="source"/> into the embedded store in <paramref name="dataPath"/>, which must hold
    /// no event data (a new data folder, or one whose store is empty) and not be open (stop the server). Every file is
    /// checked against the size and SHA-256 its manifest records as it is downloaded, and never written through a link; the
    /// catalog and hot tables are loaded in one transaction once all are in place, and only if every file the catalogs name
    /// is one the snapshot restored, so a restore that fails leaves the store empty (and deletes what it downloaded). Every
    /// segment is restored as local, archived ones too. The restored store has an id of its own
    /// (<see cref="DuckDbEventStore.SnapshotStoreId"/>): to take snapshots into the same destination, it takes it over
    /// (<see cref="TakeOverAsync"/>).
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

        // Before the store is opened: opening it deletes files it doesn't know of, which through a link could be anywhere.
        if (FirstLink(dataPath) is { } link)
        {
            throw new SnapshotException(
                SnapshotError.UnsafePath,
                $"The data folder {dataPath} holds a link ({link}: a symbolic link, junction or mounted folder): restore into a data folder with none. "
                + "Once restored, with the server stopped, move its segments folder where you want it and link it there.");
        }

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
                        var temporary = path + ".tmp";
                        if (DuckDbEventStore.HasLink(store.DataPath, path) || DuckDbEventStore.HasLink(store.DataPath, temporary))
                        {
                            throw new SnapshotException(
                                SnapshotError.UnsafePath,
                                $"{file.Path} in the data folder {store.DataPath} is (or is in) a link (a symbolic link or junction): restore into a data folder with no links in its segments folder.");
                        }

                        // Each new folder's entry is flushed: the files are durable before the catalog naming them commits.
                        DurableFolder.CreateDirectory(Path.GetDirectoryName(path)!);

                        // An uncataloged temp file: the store deletes one a crash leaves (on open).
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
    /// Path in the data folder → its entry, for files the snapshots (complete, and passing the checks a restore makes) name
    /// that the destination still has with the same size and version tag (when the entry records one): the entity tag the
    /// service gave when it stored the file, or a folder file's last-written time. The entry of the newest snapshot by
    /// sequence wins (it carries when the file was last checked), whatever the clocks said.
    /// </summary>
    private static Dictionary<string, SnapshotFile> KnownFiles(IEnumerable<SnapshotManifest> snapshots, Dictionary<string, ArchiveObject> stored)
    {
        var known = new Dictionary<string, SnapshotFile>(StringComparer.Ordinal);
        foreach (var file in snapshots.OrderByDescending(s => s.Sequence).SelectMany(s => s.Files))
        {
            if (!known.ContainsKey(file.Path) && stored.TryGetValue(FilesPrefix + file.Path, out var have) && have.Size == file.Size
                && (file.Version is null || string.Equals(have.ETag, file.Version, StringComparison.Ordinal)))
            {
                known[file.Path] = file;
            }
        }

        return known;
    }

    /// <summary>
    /// The reused files a snapshot checks: <paramref name="percent"/> of them (rounded up), those checked longest ago (by
    /// snapshot sequence, not clock) first, so while the files stay the same each is checked at least every
    /// <c>100 / percent</c> snapshots (rounded up).
    /// </summary>
    private static HashSet<string> PickForVerification(IReadOnlyList<StoreSnapshotFile> files, Dictionary<string, SnapshotFile> known, int percent)
    {
        var reused = files.Where(f => known.ContainsKey(f.Path)).Select(f => known[f.Path])
            .OrderBy(f => f.VerifiedIn).ThenBy(f => f.VerifiedAt ?? DateTimeOffset.MinValue).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
        return reused.Take(VerifyCount(reused.Count, percent)).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary><paramref name="percent"/> of <paramref name="files"/>, rounded up (in whole numbers: 7% of 100 is 7).</summary>
    internal static int VerifyCount(int files, int percent) => percent <= 0 ? 0 : (int)((files * (long)Math.Min(percent, 100) + 99) / 100);

    /// <summary>Whether <paramref name="key"/> is in the target with this size and SHA-256 (downloaded to check).</summary>
    private static async Task<bool> MatchesAsync(ISnapshotTarget target, string key, long size, string sha256, CancellationToken cancellationToken)
    {
        var (length, sha) = await ReadHashAsync(target, key, cancellationToken);
        return length == size && string.Equals(sha, sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The object's length and SHA-256, downloaded; -1 and <c>null</c> when there is none.</summary>
    private static async Task<(long Length, string? Sha256)> ReadHashAsync(ISnapshotTarget target, string key, CancellationToken cancellationToken)
    {
        await using var hash = new HashingStream();
        try
        {
            await target.GetAsync(key, hash, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return (-1, null);
        }

        return (hash.Length, hash.Sha256());
    }

    /// <summary>
    /// Makes <paramref name="store"/> the destination's owner: when it has none and is empty (or <paramref name="takeOver"/>,
    /// whatever it holds and whoever owns it), under a new generation. The owner file is written only if there is none (a
    /// conditional write, which the destination must honor: a second one is written to check it is refused), or over it
    /// for a take-over, then read back.
    /// </summary>
    /// <returns>The owner now (this store, the generation the fences compare), and the one before unless it was this store.</returns>
    /// <exception cref="SnapshotException">Another store owns it, it isn't empty (<see cref="SnapshotError.NotOwner"/>), or it
    /// doesn't honor conditional writes (<see cref="SnapshotError.Unsupported"/>).</exception>
    private static async Task<(SnapshotOwner Current, SnapshotOwner? Previous)> ClaimAsync(
        DuckDbEventStore store, ISnapshotTarget target, DateTimeOffset now, string? serverVersion, bool takeOver, string work, CancellationToken cancellationToken)
    {
        var storeId = store.SnapshotStoreId;
        SnapshotOwner? owner;
        try
        {
            owner = await ReadOwnerAsync(target, cancellationToken);
        }
        catch (SnapshotException) when (takeOver)
        {
            owner = null;
        }

        if (owner is not null && owner.StoreId == storeId)
        {
            return (owner, null);
        }

        if (!takeOver)
        {
            if (owner is not null)
            {
                throw NotOwned(target, owner);
            }

            if (await target.AnyAsync("", cancellationToken))
            {
                throw new SnapshotException(
                    SnapshotError.NotOwner,
                    $"{target.Location} isn't empty, and isn't a TellTail snapshot destination (it has no {OwnerKey}): choose an empty folder or prefix of its own (a subfolder is best). "
                    + "If it does hold only this server's snapshots, take it over with the server's `snapshot take-over` command; retention never deletes what snapshots didn't write.");
            }
        }

        var claim = new SnapshotOwner
        {
            Format = Format,
            StoreId = storeId,
            Generation = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
            ClaimedAt = now,
            ServerVersion = serverVersion,
            PreviousStoreId = owner?.StoreId,
        };
        var path = Path.Combine(work, "owner.json");
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(claim, Json), cancellationToken);
        if (takeOver)
        {
            await target.PutAsync(OwnerKey, path, null, cancellationToken);
        }
        else if (await PutIfAbsentAsync(target, path, cancellationToken))
        {
            // Written. A service that ignores the condition would have let another server's write through too: the same
            // write again must be refused, or neither can be told from the other.
            if (await PutIfAbsentAsync(target, path, cancellationToken))
            {
                await TryDeleteAsync(target, OwnerKey);
                throw new SnapshotException(
                    SnapshotError.Unsupported,
                    $"{target.Location} accepted a conditional write (If-None-Match: *) over an object already there: the storage service ignores conditional writes, "
                    + "which snapshots need so that one server owns a destination. Use a service that supports them (AWS S3 and most S3-compatible services do), or a folder.");
            }
        }

        var after = await ReadOwnerAsync(target, cancellationToken);
        if (after is null || after.StoreId != storeId || after.Generation != claim.Generation)
        {
            throw after is null
                ? new SnapshotException(SnapshotError.NotOwner, $"{target.Location}/{OwnerKey} couldn't be written.")
                : NotOwned(target, after);
        }

        return (claim, owner);
    }

    private static async Task<bool> PutIfAbsentAsync(ISnapshotTarget target, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await target.PutIfAbsentAsync(OwnerKey, path, cancellationToken);
        }
        catch (NotSupportedException ex)
        {
            throw new SnapshotException(
                SnapshotError.Unsupported,
                $"{target.Location} doesn't support conditional writes (If-None-Match: *), which snapshots need so that one server owns a destination: {ex.Message} "
                + "Use a service that supports them (AWS S3 and most S3-compatible services do), or a folder.",
                ex);
        }
    }

    /// <summary>Refuses unless <paramref name="store"/> owns the destination.</summary>
    /// <returns>The owner, for the fences that follow.</returns>
    private static async Task<SnapshotOwner> RequireOwnerAsync(DuckDbEventStore store, ISnapshotTarget target, CancellationToken cancellationToken)
    {
        var owner = await ReadOwnerAsync(target, cancellationToken);
        if (owner is null)
        {
            throw new SnapshotException(SnapshotError.NotOwner, $"{target.Location} has no {OwnerKey}: this server hasn't taken a snapshot there, so retention leaves it alone.");
        }

        return owner.StoreId == store.SnapshotStoreId ? owner : throw NotOwned(target, owner);
    }

    /// <summary>
    /// Reads the owner file again before a write that matters (a manifest) or a batch of deletes: refuses if it changed since
    /// <paramref name="owner"/> was read (taken over meanwhile).
    /// </summary>
    private static async Task FenceAsync(ISnapshotTarget target, SnapshotOwner owner, CancellationToken cancellationToken)
    {
        var now = await ReadOwnerAsync(target, cancellationToken);
        if (now is null || now.StoreId != owner.StoreId || now.Generation != owner.Generation)
        {
            throw now is null
                ? new SnapshotException(SnapshotError.NotOwner, $"{target.Location}/{OwnerKey} was deleted meanwhile: this server no longer writes there.")
                : NotOwned(target, now);
        }
    }

    /// <summary>Deletes <paramref name="keys"/> in batches, each after a fence (<see cref="FenceAsync"/>).</summary>
    private static async Task DeleteFencedAsync(ISnapshotTarget target, SnapshotOwner owner, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        for (var i = 0; i < keys.Count; i++)
        {
            if (i % DeleteBatch == 0)
            {
                await FenceAsync(target, owner, cancellationToken);
            }

            await target.DeleteAsync(keys[i], cancellationToken);
        }
    }

    private static SnapshotException NotOwned(ISnapshotTarget target, SnapshotOwner owner) => new(
        SnapshotError.NotOwner,
        string.Create(
            CultureInfo.InvariantCulture,
            $"{target.Location} holds the snapshots of another TellTail store ({owner.StoreId}, since {owner.ClaimedAt:u}), and only its server writes there. ")
        + "If that server is gone for good (this one was restored from its snapshots, say), take the destination over with the server's `snapshot take-over` command, "
        + "with this server stopped; otherwise give this server a destination of its own.");

    /// <summary>
    /// The files well-formed repair reports name that a snapshot names too (others are no business of a snapshot's), and
    /// the reports' keys. Anything else under <c>repairs/</c> is left alone.
    /// </summary>
    private static async Task<(HashSet<string> Files, List<string> Reports)> ReadRepairsAsync(ISnapshotTarget target, HashSet<string> named, CancellationToken cancellationToken)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        var reports = new List<string>();
        foreach (var entry in await target.ListAsync(RepairsPrefix, cancellationToken))
        {
            if (!IsMetadataKey(entry.Key, RepairsPrefix) || entry.Size > MaxSmallFileBytes)
            {
                continue;
            }

            try
            {
                using var buffer = new MemoryStream();
                await target.GetAsync(entry.Key, new LimitedStream(buffer, MaxSmallFileBytes), cancellationToken);
                if (JsonSerializer.Deserialize<SnapshotRepairReport>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json) is { Files: { } listed } report
                    && report.CreatedAt != default && listed.All(p => p is not null))
                {
                    files.UnionWith(listed.Where(named.Contains));
                    reports.Add(entry.Key);
                }
            }
            catch (Exception ex) when (ex is JsonException or FileNotFoundException or InvalidDataException)
            {
                // Not one (or gone): left alone.
            }
        }

        return (files, reports);
    }

    /// <summary>Writes <paramref name="journal"/> as <paramref name="key"/> (<c>runs/&lt;id&gt;.json</c>).</summary>
    private static async Task WriteJournalAsync(ISnapshotTarget target, string key, SnapshotJournal journal, string work, CancellationToken cancellationToken)
    {
        var path = Path.Combine(work, "journal-" + Guid.NewGuid().ToString("N") + ManifestExtension);
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(journal, Json), cancellationToken);
        await target.PutAsync(key, path, null, cancellationToken);
        TryDelete(path);
    }

    /// <summary>
    /// The keys the journals under <c>runs/</c> record TellTail writing (or leaving, for expired snapshots), and each
    /// readable journal. One that can't be read is left alone, and records nothing.
    /// </summary>
    private static async Task<(HashSet<string> Keys, List<(string Key, IReadOnlyList<string> Keys)> Journals)> ReadJournalsAsync(
        ISnapshotTarget target, CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var journals = new List<(string, IReadOnlyList<string>)>();
        foreach (var entry in await target.ListAsync(RunsPrefix, cancellationToken))
        {
            if (!IsMetadataKey(entry.Key, RunsPrefix) || entry.Size > MaxManifestBytes)
            {
                continue;
            }

            try
            {
                using var buffer = new MemoryStream();
                await target.GetAsync(entry.Key, new LimitedStream(buffer, MaxManifestBytes), cancellationToken);
                if (JsonSerializer.Deserialize<SnapshotJournal>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json) is { Keys: { } recorded }
                    && recorded.All(k => k is not null))
                {
                    keys.UnionWith(recorded);
                    journals.Add((entry.Key, recorded));
                }
            }
            catch (Exception ex) when (ex is JsonException or FileNotFoundException or InvalidDataException)
            {
            }
        }

        return (keys, journals);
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
                    $"The file {key} was deleted from {target.Location} while the snapshot was taken. Try again.");
            }
        }
    }

    /// <summary>
    /// After a failed snapshot: deletes its manifest and tables, and the files it added that no manifest names, while this
    /// store still owns the destination (taken over meanwhile, it leaves them to the new owner's retention). Best effort.
    /// </summary>
    /// <returns>Whether everything it added is deleted (or named by a snapshot): its journal is no longer needed.</returns>
    private static async Task<bool> CleanUpAsync(ISnapshotTarget target, SnapshotOwner owner, IEnumerable<string> created, string manifestKey)
    {
        try
        {
            await FenceAsync(target, owner, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        var done = await TryDeleteAsync(target, manifestKey);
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
                done &= await TryDeleteAsync(target, key);
            }
        }

        return done && referenced is not null;
    }

    private static async Task<bool> TryDeleteAsync(ISnapshotTarget target, string key)
    {
        try
        {
            await target.DeleteAsync(key, CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static IEnumerable<string> Keys(SnapshotManifest manifest) =>
        manifest.Files.Select(f => FilesPrefix + f.Path).Concat(manifest.Tables.Select(t => t.Key));

    private static string TableKey(string id, SnapshotTableKind kind, string table) => $"{TablesPrefix}{id}/{kind.ToString().ToLowerInvariant()}/{table}.parquet";

    private static bool IsSafeId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !id.Contains("..", StringComparison.Ordinal);

    private static bool IsManifestKey(string key) => IsMetadataKey(key, ManifestsPrefix);

    /// <summary>Whether <paramref name="key"/> is <c>&lt;prefix&gt;&lt;safe id&gt;.json</c> (a manifest, repair report or journal).</summary>
    private static bool IsMetadataKey(string key, string prefix) =>
        key.StartsWith(prefix, StringComparison.Ordinal) && key.EndsWith(ManifestExtension, StringComparison.Ordinal)
        && key.Length > prefix.Length + ManifestExtension.Length && IsSafeId(key[prefix.Length..^ManifestExtension.Length]);

    /// <summary>The key a folder destination's partly written file (<c>&lt;key&gt;.tmp-&lt;8 hex&gt;</c>) was for; otherwise the key itself.</summary>
    private static string Unpartial(string key) =>
        key.Length > PartialSuffixLength
        && key.AsSpan(key.Length - PartialSuffixLength).StartsWith(DirectorySnapshotTarget.PartialSuffix, StringComparison.Ordinal)
        && key[^8..].All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
            ? key[..^PartialSuffixLength]
            : key;

    /// <summary>
    /// Whether retention may delete <paramref name="key"/> once no snapshot names it: a segment file or exported table a
    /// journal records TellTail writing (or a partly written one), or a partly written owner file, manifest, repair report or
    /// journal. Nothing else, whatever its name.
    /// </summary>
    private static bool IsDeletable(string key, HashSet<string> journaled)
    {
        var name = Unpartial(key);
        if (name != key && (name == OwnerKey || IsManifestKey(name) || IsMetadataKey(name, RepairsPrefix) || IsMetadataKey(name, RunsPrefix)))
        {
            return true;
        }

        return journaled.Contains(name) && IsSnapshotFileKey(name);
    }

    /// <summary>Whether <paramref name="key"/> has the form of a segment file, sidecar or exported table snapshots write.</summary>
    private static bool IsSnapshotFileKey(string key)
    {
        if (key.StartsWith(FilesPrefix, StringComparison.Ordinal))
        {
            return IsSegmentPath(key[FilesPrefix.Length..])
                && (key.EndsWith(".parquet", StringComparison.Ordinal) || key.EndsWith(DuckDbEventStore.BloomExtension, StringComparison.Ordinal)
                    || key.EndsWith(DuckDbEventStore.FramesExtension, StringComparison.Ordinal));
        }

        if (!key.StartsWith(TablesPrefix, StringComparison.Ordinal) || key[TablesPrefix.Length..].Split('/') is not [var id, var kind, var file]
            || !IsSafeId(id) || !file.EndsWith(".parquet", StringComparison.Ordinal))
        {
            return false;
        }

        var table = file[..^".parquet".Length];
        return kind switch
        {
            "catalog" => DuckDbEventStore.SnapshotCatalogTables.Contains(table),
            "hot" => DuckDbEventStore.SnapshotHotTables.Contains(table),
            _ => false,
        };
    }

    /// <summary>Whether <paramref name="manifest"/> passes the checks a restore makes (<see cref="Validate"/>).</summary>
    private static bool IsValid(SnapshotManifest manifest)
    {
        try
        {
            Validate(manifest);
            return true;
        }
        catch (SnapshotException)
        {
            return false;
        }
    }

    private static async Task<SnapshotManifest> ReadManifestAsync(ISnapshotTarget target, string key, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        try
        {
            await target.GetAsync(key, new LimitedStream(buffer, MaxManifestBytes), cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            throw new JsonException(ex.Message, ex);
        }

        var manifest = JsonSerializer.Deserialize<SnapshotManifest>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), Json)
            ?? throw new JsonException("The manifest is empty.");
        // Every entry whole (a field missing is null here, whatever the type says).
        return manifest.Id + ManifestExtension == key[ManifestsPrefix.Length..] && manifest.Files is not null && manifest.Tables is not null
            && manifest.MissingFiles is not null && manifest.StoreId is not null && manifest.RepairedFiles is not null && manifest.UnrepairedFiles is not null
            && manifest.Files.All(f => f is { Path: not null, Sha256: not null })
            && manifest.Tables.All(t => t is { Name: not null, Key: not null, Sha256: not null })
            && manifest.MissingFiles.All(p => p is not null)
            ? manifest
            : throw new JsonException($"{key} isn't a snapshot manifest.");
    }

    /// <summary>
    /// Refuses a manifest this version can't restore (another format), one that lacks a table, or names a path that isn't
    /// one plain path in the data folder's segments (see <see cref="IsSegmentPath"/>).
    /// </summary>
    private static void Validate(SnapshotManifest manifest)
    {
        if (manifest.Format > Format)
        {
            throw new SnapshotException(
                SnapshotError.Incompatible,
                $"Snapshot {manifest.Id} was taken by a newer TellTail (version {manifest.ServerVersion ?? "unknown"}, manifest format {manifest.Format}); upgrade this server first.");
        }

        if (manifest.Format != Format)
        {
            throw new SnapshotException(
                SnapshotError.Damaged, $"Snapshot {manifest.Id} has a manifest format this server doesn't know ({manifest.Format}): it is damaged, or not a TellTail snapshot.");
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

            if (table.Key != $"{TablesPrefix}{manifest.Id}/{table.Kind.ToString().ToLowerInvariant()}/{table.Name}.parquet")
            {
                throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a table file outside it ({table.Key}).");
            }
        }

        if (manifest.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Files.Count
            || manifest.Tables.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() != manifest.Tables.Count)
        {
            throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a file or table twice.");
        }

        // Every table: a snapshot without one would restore part of the data as if it were all of it.
        if (tables.Except(manifest.Tables.Select(t => (t.Name, t.Kind))).FirstOrDefault() is ({ } lacking, _))
        {
            throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} lacks the table {lacking}.");
        }

        foreach (var (name, size, sha) in manifest.Files.Select(f => (f.Path, f.Size, f.Sha256)).Concat(manifest.Tables.Select(t => (t.Name, t.Size, t.Sha256))))
        {
            if (size < 0 || sha.Length != 64 || !sha.All(char.IsAsciiHexDigit))
            {
                throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} records an impossible size or SHA-256 for {name}.");
            }
        }

        if (manifest.Tables.Any(t => t.Rows < 0) || manifest.Files.Any(f => f.Version is { Length: > 1024 }))
        {
            throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} records an impossible row count or version tag.");
        }

        foreach (var path in manifest.Files.Select(f => f.Path).Concat(manifest.MissingFiles))
        {
            if (!IsSegmentPath(path))
            {
                throw new SnapshotException(SnapshotError.Damaged, $"Snapshot {manifest.Id} names a file that isn't a plain path in the data folder's segments ({path}).");
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a plain relative path under <c>segments/</c> that names one file the same way on
    /// every platform: forward slashes; no empty, <c>.</c> or <c>..</c> component; none starting with a space or ending in a
    /// dot or space (Windows drops those, so two spellings would name one file); no control characters or characters Windows
    /// refuses; no device names; not a temp file.
    /// </summary>
    internal static bool IsSegmentPath(string? path)
    {
        if (path is null)
        {
            return false;
        }

        var parts = path.Split('/');
        if (parts.Length < 2 || parts[0] != "segments" || path.EndsWith(".tmp", StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length == 0 || part is "." or ".." || part[^1] is '.' or ' ' || part[0] == ' '
                || part.Any(c => c < ' ' || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                || ReservedNames.Contains(part.Split('.')[0]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Downloads <paramref name="key"/> to <paramref name="path"/>, refusing it unless its size and SHA-256 match. Into a new
    /// file: whatever was at <paramref name="path"/> (a link, a hard link to another file) is deleted, not written through.
    /// </summary>
    private static async Task DownloadCheckedAsync(ISnapshotTarget source, string key, string path, long size, string sha256, CancellationToken cancellationToken)
    {
        File.Delete(path);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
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

    /// <summary>A file's SHA-256 (hex) and MD5, in one read.</summary>
    private static async Task<(string Sha256, byte[] Md5)> HashAsync(string path, CancellationToken cancellationToken)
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

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), md5.GetHashAndReset());
    }

    /// <summary>The first link (symbolic link, junction, mount point) in <paramref name="folder"/>'s tree, not following any.</summary>
    private static string? FirstLink(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return null;
        }

        var pending = new Stack<DirectoryInfo>([new DirectoryInfo(folder)]);
        while (pending.TryPop(out var current))
        {
            foreach (var entry in current.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return entry.FullName;
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push(child);
                }
            }
        }

        return null;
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

    /// <summary>Writes through to <paramref name="inner"/>, refusing (<see cref="InvalidDataException"/>) more than <paramref name="limit"/> bytes.</summary>
    private sealed class LimitedStream(Stream inner, long limit) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (inner.Length + buffer.Length > limit)
            {
                throw new InvalidDataException($"It is larger than {limit} bytes.");
            }

            inner.Write(buffer);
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

    /// <summary>The share of reused files, longest unchecked first, downloaded and checked; 0 checks none.</summary>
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

/// <summary>How to check snapshots (<see cref="EventSnapshots.VerifyAsync"/>).</summary>
public sealed record SnapshotVerifyOptions
{
    /// <summary>The snapshot to check; every snapshot when <c>null</c>.</summary>
    public string? Id { get; init; }

    /// <summary>Record the damaged segment files under <c>repairs/</c>, for the next snapshot to copy again.</summary>
    public bool Report { get; init; }

    /// <summary>When it checks (names the report).</summary>
    public DateTimeOffset Now { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Told each file checked.</summary>
    public IProgress<string>? Progress { get; init; }
}

/// <summary>
/// The destination's owner (<c>telltail-snapshots.json</c>): the one store whose server writes there, since when, and the
/// store it took over from.
/// </summary>
public sealed record SnapshotOwner
{
    public int Format { get; init; }

    public string StoreId { get; init; } = "";

    /// <summary>New with each claim or take-over: what a running operation compares to find the destination taken over.</summary>
    public string? Generation { get; init; }

    public DateTimeOffset ClaimedAt { get; init; }

    public string? ServerVersion { get; init; }

    public string? PreviousStoreId { get; init; }
}

/// <summary>Segment files a check found damaged (<c>repairs/&lt;id&gt;.json</c>): the next snapshot checks them and copies them again.</summary>
public sealed record SnapshotRepairReport(DateTimeOffset CreatedAt, IReadOnlyList<string> Files);

/// <summary>
/// Keys TellTail is about to write, or leaves behind (<c>runs/&lt;id&gt;.json</c>): a snapshot's, written before it writes
/// any of them, or those of the snapshots retention expires. Retention deletes only such keys once no snapshot names them.
/// </summary>
public sealed record SnapshotJournal(string Id, DateTimeOffset CreatedAt, string StoreId, IReadOnlyList<string> Keys);

/// <summary>
/// What <see cref="EventSnapshots.VerifyAsync"/> found: snapshots and files checked; the damaged or missing files (keys);
/// the snapshots that can't be restored as they are (a file of theirs is damaged); files snapshots disagree about; the
/// snapshots whose manifests fail the checks a restore makes (not followed); the manifests that couldn't be read; and the
/// repair report written, if any; and the files under <c>files/</c> and <c>snapshots/</c> that no snapshot names and no
/// journal records TellTail writing (retention never deletes them).
/// </summary>
public sealed record SnapshotVerifyResult(
    int Snapshots, int Checked, IReadOnlyList<string> Damaged, IReadOnlyList<string> Unrestorable, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Invalid,
    IReadOnlyList<string> Unreadable, string? Report, IReadOnlyList<string> Unknown);

/// <summary>
/// A complete snapshot (<see cref="EventSnapshots"/>): every file and table it needs, so it restores on its own.
/// </summary>
public sealed record SnapshotManifest
{
    /// <summary>The manifest format (<see cref="EventSnapshots.Format"/> when written by this version).</summary>
    public int Format { get; init; }

    /// <summary><c>yyyyMMdd-HHmmss-fff-&lt;random&gt;</c> (UTC): sorts by time.</summary>
    public string Id { get; init; } = "";

    /// <summary>The store that took it (<see cref="DuckDbEventStore.SnapshotStoreId"/>).</summary>
    public string StoreId { get; init; } = "";

    /// <summary>
    /// One more than the highest of the snapshots in the destination when it was taken: their order, whatever the clocks
    /// said (newest first in listings, and which file was checked longest ago).
    /// </summary>
    public long Sequence { get; init; }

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

    /// <summary>Files a check reported damaged that it couldn't copy again: the store no longer has them.</summary>
    public IReadOnlyList<string> UnrepairedFiles { get; init; } = [];

    /// <summary>Segments in its catalogs.</summary>
    public long Segments => Tables.Where(t => t.Kind == SnapshotTableKind.Catalog).Sum(t => t.Rows);

    /// <summary>Rows not sealed yet when it was taken (events, spans, metric data points, profile samples).</summary>
    public long HotRows => Tables.Where(t => t.Kind == SnapshotTableKind.Hot && t.Name != "profile_frames").Sum(t => t.Rows);

    /// <summary>Its files' and tables' bytes: what a restore downloads.</summary>
    public long Bytes => Files.Sum(f => f.Size) + Tables.Sum(t => t.Size);
}

/// <summary>
/// A segment file or sidecar in a snapshot: its path in the data folder, size and SHA-256 (hex); its version tag in the
/// destination when it was copied or last checked (the entity tag the service gave, or a folder file's last-written time:
/// a file is reused only while the destination still lists it with this tag); and when it was last checked there (copied,
/// or downloaded and checked), by time and by the <see cref="SnapshotManifest.Sequence"/> of the snapshot that did.
/// </summary>
public sealed record SnapshotFile(string Path, long Size, string Sha256, string? Version = null, DateTimeOffset? VerifiedAt = null, long VerifiedIn = 0);

/// <summary>A table exported for a snapshot: its name, kind, key in the target, size, SHA-256 (hex) and rows.</summary>
public sealed record SnapshotTable(string Name, SnapshotTableKind Kind, string Key, long Size, string Sha256, long Rows);

/// <summary>The complete snapshots in a target, newest first, and the manifests that couldn't be read.</summary>
public sealed record SnapshotListing(IReadOnlyList<SnapshotManifest> Snapshots, IReadOnlyList<string> Unreadable);

/// <summary>
/// What retention deleted: snapshots (their manifests) and files no snapshot names; how many manifests couldn't be read
/// (while one can't, only manifests are deleted); and whether files were left for now as the destination was taken over
/// less than the grace period ago.
/// </summary>
public sealed record SnapshotPruneResult(int SnapshotsDeleted, int FilesDeleted, int Unreadable, bool Draining = false);

/// <summary>Why a snapshot, retention, a take-over or a restore was refused.</summary>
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

    /// <summary>The destination belongs to another store, or isn't empty and isn't a snapshot destination.</summary>
    NotOwner,

    /// <summary>A path in the data folder goes through a link.</summary>
    UnsafePath,

    /// <summary>The destination's storage service doesn't honor conditional writes.</summary>
    Unsupported,
}

public sealed class SnapshotException(SnapshotError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public SnapshotError Error { get; } = error;
}
