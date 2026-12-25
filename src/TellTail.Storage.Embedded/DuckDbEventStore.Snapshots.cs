using System.Security.Cryptography;
using DuckDB.NET.Data;

namespace TellTail.Storage.Embedded;

// Event data snapshots (EventSnapshots): the store's side. A snapshot is taken without the seal or maintenance locks:
//   1. it enters the reaper (SegmentFileReaper) before it reads the catalog, and pins the files the catalog names before
//      it exits, so no file of a segment it lists, local or archived, is deleted until it has copied that file (a
//      compaction, retention or archive pass that replaces a segment meanwhile retires its files; the reaper keeps the
//      pinned ones, each until the snapshot releases it, and deletes the others as usual);
//   2. in one DuckDB transaction, so one snapshot of hot.duckdb, it exports every catalog table and every hot table to
//      Parquet files and lists the files the catalog names. A seal moves rows from a hot table to a segment in one
//      transaction, and a rewrite swaps catalog rows in one, so each is either wholly in the snapshot or not at all:
//      no row is missing or there twice. The rollup tables are exported in it too (as hot ones, manifest format 2 on),
//      so a rollup's buckets and watermark are those of the events in the snapshot. The transaction ends before any
//      segment file is copied.
// Restoring loads those exports back, into an empty store, in one transaction (RestoreSnapshotTablesAsync).
public sealed partial class DuckDbEventStore
{
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);

    /// <summary>The catalog tables, one a signal (segments, span_segments, metric_segments, profile_segments).</summary>
    internal static IReadOnlyList<string> SnapshotCatalogTables => [.. Signals.Select(s => s.Catalog)];

    /// <summary>The hot tables (events, spans, metric_points, profile_samples) and the hot profile frame names.</summary>
    internal static IReadOnlyList<string> SnapshotHotTables => [.. Signals.Select(s => s.Table), .. Signals.Select(s => s.FramesTable).OfType<string>()];

    /// <summary>
    /// The tables a snapshot of manifest format <paramref name="format"/> holds, each once: the catalogs; the hot tables;
    /// from format 2 on, the rollup tables (<see cref="SnapshotRollupTables"/>, as hot ones: they are in the same database,
    /// and a server that predates them refuses the format, never the kind); from format 4 on, the rollup segments'
    /// catalog (<c>rollup_segments</c>, whose files are copied as segment files are).
    /// </summary>
    internal static IReadOnlyList<(string Table, SnapshotTableKind Kind)> SnapshotTables(int format) =>
    [
        .. SnapshotCatalogTables.Select(t => (t, SnapshotTableKind.Catalog)),
        .. SnapshotHotTables.Select(t => (t, SnapshotTableKind.Hot)),
        .. (format >= 2 ? SnapshotRollupTables : []).Select(t => (t, SnapshotTableKind.Hot)),
        .. (format >= 4 ? SnapshotRollupCatalogTables : []).Select(t => (t, SnapshotTableKind.Catalog)),
    ];

    /// <summary>The rollup segments' catalog, in event data snapshots from manifest format 4 on.</summary>
    internal static IReadOnlyList<string> SnapshotRollupCatalogTables => ["rollup_segments"];

    /// <summary>The file in the data folder that holds <see cref="SnapshotStoreId"/>.</summary>
    public const string StoreIdFile = "snapshot-store-id";

    /// <summary>The data folder (absolute).</summary>
    public string DataPath => _dataPath;

    /// <summary>
    /// This store's id in snapshot manifests (<see cref="EventSnapshots"/>): retention and reuse in a destination consider
    /// only this store's snapshots. Made when first asked for, in <see cref="StoreIdFile"/>; a store restored from a
    /// snapshot gets a new one (a copy of the data folder keeps it).
    /// </summary>
    public string SnapshotStoreId => _storeId ??= ReadOrCreateStoreId(_dataPath);

    private string? _storeId;

    /// <summary>Held while a snapshot is taken or restored (<see cref="EventSnapshots"/>): one at a time a store.</summary>
    internal SemaphoreSlim SnapshotLock => _snapshotLock;

    /// <summary>
    /// The archive archived segments are read from (<see cref="UseArchive"/>), or <c>null</c>.
    /// </summary>
    internal ISegmentArchive? SnapshotArchive => _archiveCache?.Archive;

    /// <summary>
    /// A consistent view of the store for a snapshot (see the file comment): exports the catalog and hot tables to
    /// <paramref name="folder"/> and lists the files the catalog names. No such file is deleted until the view releases
    /// it (<see cref="StoreSnapshot.Release"/>) or is disposed.
    /// </summary>
    internal Task<StoreSnapshot> OpenSnapshotAsync(string folder, CancellationToken cancellationToken) =>
        RetryScanRaceAsync(() => OpenSnapshotOnceAsync(folder, cancellationToken), cancellationToken);

    // Run again, it writes the same exports over the ones a failed run left.
    private async Task<StoreSnapshot> OpenSnapshotOnceAsync(string folder, CancellationToken cancellationToken)
    {
        // Entered before the catalog is read, and held until the files it names are pinned: see the file comment.
        using var reader = _reaper.Enter();
        Directory.CreateDirectory(folder);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var tables = new List<StoreSnapshotTable>();
        foreach (var (table, kind) in SnapshotTables(EventSnapshots.Format))
        {
            var path = Path.Combine(folder, $"{kind.ToString().ToLowerInvariant()}-{table}.parquet");
            await ExecuteAsync(connection, $"COPY (SELECT * FROM {table}) TO {Literal(path)} (FORMAT parquet, COMPRESSION zstd)", cancellationToken);
            await using var count = connection.CreateCommand();
            count.CommandText = $"SELECT count(*) FROM {table}";
            tables.Add(new StoreSnapshotTable(table, kind, path, Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken))));
        }

        var files = new List<StoreSnapshotFile>();
        foreach (var signal in Signals)
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT path, bytes, archive_key, archive_md5, bloom, {(signal.FramesTable is null ? "NULL::VARCHAR" : "frames")} FROM {signal.Catalog} ORDER BY path";
            await using var row = await command.ExecuteReaderAsync(cancellationToken);
            while (await row.ReadAsync(cancellationToken))
            {
                files.Add(new StoreSnapshotFile(row.GetString(0), row.GetInt64(1), GetNullableString(row, 2), GetNullableString(row, 3), Sidecar: false));
                foreach (var sidecar in new[] { GetNullableString(row, 4), GetNullableString(row, 5) }.OfType<string>())
                {
                    // Always local; its size from the file (the catalog doesn't keep it). Missing: -1 (deleted by hand).
                    var info = new FileInfo(FullPath(sidecar));
                    files.Add(new StoreSnapshotFile(sidecar, info.Exists ? info.Length : -1, null, null, Sidecar: true));
                }
            }
        }

        // Rollup segment files: always local, no sidecars.
        foreach (var segment in await RollupSegmentsAsync(connection, key: null, from: null, to: null, cancellationToken))
        {
            files.Add(new StoreSnapshotFile(segment.Path, segment.Bytes, null, null, Sidecar: false));
        }

        await transaction.CommitAsync(cancellationToken);
        return new StoreSnapshot(_reaper.Hold(files.Select(f => f.Path)), tables, files);
    }

    /// <summary>
    /// Downloads the archived segment <paramref name="key"/> to <paramref name="destination"/>, checking its size and,
    /// when it was recorded, its MD5. Call it while <see cref="OpenSnapshotAsync"/>'s view holds the segment.
    /// </summary>
    internal async Task DownloadArchivedAsync(string key, long bytes, string? md5, string destination, CancellationToken cancellationToken)
    {
        var archive = SnapshotArchive ?? throw new SegmentArchiveException(
            $"The segment {key} is archived in object storage, but no archive is configured (Storage:Archive:Bucket).");
        byte[] hash;
        await using (var file = new FileStream(destination, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
        {
            await archive.DownloadAsync(key, file, cancellationToken);
            await file.FlushAsync(cancellationToken);
            if (file.Length != bytes)
            {
                throw new SegmentArchiveException($"The archived segment {key} has {file.Length} bytes; the catalog says {bytes}.");
            }

            file.Position = 0;
            hash = await MD5.HashDataAsync(file, cancellationToken);
        }

        if (md5 is not null && !string.Equals(Convert.ToHexStringLower(hash), md5, StringComparison.OrdinalIgnoreCase))
        {
            throw new SegmentArchiveException($"The archived segment {key} doesn't match the MD5 recorded when it was uploaded: it is damaged.");
        }
    }

    /// <summary>Whether the store holds any event data: a cataloged segment, or a row in a hot table or a rollup table.</summary>
    internal async Task<bool> HasEventDataAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT " + string.Join(" OR ", SnapshotTables(EventSnapshots.Format).Select(t => $"EXISTS (SELECT 1 FROM {t.Table})"));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>
    /// Loads a snapshot's catalog and hot tables (Parquet files, by table) into this store, in one transaction. Before it
    /// commits, every file the loaded catalogs name must be one the snapshot restored (<paramref name="files"/>: paths in
    /// the data folder's segments, checked against the manifest), or for a sidecar one it recorded as missing
    /// (<paramref name="missing"/>); otherwise nothing is committed. Every segment is cataloged as local (its file is in
    /// the data folder): archive keys and the per-filter retention marks only archived segments have are cleared. Every
    /// rollup is marked restored at <paramref name="restoredAt"/> (<see cref="Core.Rollups.RollupProgress.Restored"/>):
    /// kept for the definitions a metadata restore brings, though none here has it yet. How far the snapshot's server's
    /// retention may have deleted its events (<paramref name="retention"/>, <see cref="SnapshotManifest.Retention"/>) is
    /// kept for this server's record (<see cref="ListRestoredRetentionAsync"/>). A column this store doesn't have fails it
    /// (a newer snapshot). Nothing after the commit can fail.
    /// </summary>
    /// <exception cref="SnapshotException">The catalogs name a file the snapshot doesn't have (<see cref="SnapshotError.Damaged"/>).</exception>
    internal async Task RestoreSnapshotTablesAsync(
        IReadOnlyDictionary<string, string> tables, IReadOnlySet<string> files, IReadOnlySet<string> missing, DateTimeOffset restoredAt,
        IReadOnlyList<Core.Rollups.RetentionReach> retention, CancellationToken cancellationToken)
    {
        await _sealLock.WaitAsync(cancellationToken);
        var rollupLocked = false;
        try
        {
            // The rollup lock too: no rollup seal pass runs on the rows restored until they are all in.
            await _rollupLock.WaitAsync(cancellationToken);
            rollupLocked = true;
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var (table, path) in tables)
            {
                await ExecuteAsync(connection, $"INSERT INTO {table} BY NAME SELECT * FROM read_parquet({Literal(path)})", cancellationToken);
            }

            foreach (var signal in Signals)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT path, bloom, {(signal.FramesTable is null ? "NULL::VARCHAR" : "frames")} FROM {signal.Catalog}";
                await using var row = await command.ExecuteReaderAsync(cancellationToken);
                while (await row.ReadAsync(cancellationToken))
                {
                    var path = row.GetString(0);
                    if (!files.Contains(path))
                    {
                        throw new SnapshotException(SnapshotError.Damaged, $"The snapshot's catalog names a segment file its manifest doesn't have ({path}).");
                    }

                    foreach (var sidecar in new[] { GetNullableString(row, 1), GetNullableString(row, 2) }.OfType<string>())
                    {
                        if (!files.Contains(sidecar) && !missing.Contains(sidecar))
                        {
                            throw new SnapshotException(SnapshotError.Damaged, $"The snapshot's catalog names a file its manifest doesn't have ({sidecar}).");
                        }
                    }
                }
            }

            foreach (var segment in await RollupSegmentsAsync(connection, key: null, from: null, to: null, cancellationToken))
            {
                if (!segment.Path.StartsWith(RollupSegmentsFolder + "/", StringComparison.Ordinal) || !files.Contains(segment.Path))
                {
                    throw new SnapshotException(SnapshotError.Damaged, $"The snapshot's catalog names a rollup segment file its manifest doesn't have ({segment.Path}).");
                }
            }

            foreach (var catalog in SnapshotCatalogTables)
            {
                await ExecuteAsync(
                    connection,
                    $"UPDATE {catalog} SET archive_key = NULL, archive_md5 = NULL, expiry_checked_at = NULL, expiry_policy = NULL WHERE archive_key IS NOT NULL",
                    cancellationToken);
            }

            await using (var mark = connection.CreateCommand())
            {
                mark.CommandText = "UPDATE rollup_state SET restored = $restored";
                mark.Parameters.Add(new DuckDBParameter("restored", restoredAt));
                await mark.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var reach in retention)
            {
                await using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO restored_retention (filter, before, settled) VALUES ($filter, $before, $settled)";
                insert.Parameters.Add(new DuckDBParameter("filter", reach.Filter));
                insert.Parameters.Add(new DuckDBParameter("before", reach.Before));
                insert.Parameters.Add(new DuckDBParameter("settled", reach.Settled));
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            // Counted before the commit, so nothing after it can fail.
            var hotRows = new List<long>();
            foreach (var signal in Signals)
            {
                await using var count = connection.CreateCommand();
                count.CommandText = $"SELECT count(*) FROM {signal.Table}";
                hotRows.Add(Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken)));
            }

            await using var stacks = connection.CreateCommand();
            stacks.CommandText = $"SELECT coalesce(sum(stack_size), 0)::BIGINT FROM {ProfileSignal.Table}";
            var stackBytes = Convert.ToInt64(await stacks.ExecuteScalarAsync(cancellationToken));

            await transaction.CommitAsync(CancellationToken.None);
            foreach (var (signal, rows) in Signals.Zip(hotRows))
            {
                Interlocked.Exchange(ref HotRows(signal), rows);
            }

            Interlocked.Exchange(ref _hotProfileStackBytes, stackBytes);
        }
        finally
        {
            _sealLock.Release();
            if (rollupLocked)
            {
                _rollupLock.Release();
            }
        }
    }

    private static string ReadOrCreateStoreId(string dataPath)
    {
        var path = Path.Combine(dataPath, StoreIdFile);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.Length > 0)
                {
                    return existing;
                }
            }
            catch (FileNotFoundException)
            {
            }

            // Written whole under a temporary name, then moved into place unless another writer got there first.
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temporary, Guid.NewGuid().ToString("N"));
            try
            {
                File.Move(temporary, path, overwrite: attempt > 0);
                DurableFolder.Flush(dataPath);
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(temporary);
            }
        }
    }
}

/// <summary>
/// Whether a table in a snapshot is a segment catalog or a table of the store's database besides (the hot tables, and
/// the rollup tables). A new kind would make every manifest naming it unreadable to servers that predate it, rather than
/// refused as newer: a new table takes a new manifest format (<see cref="EventSnapshots.Format"/>) instead.
/// </summary>
public enum SnapshotTableKind
{
    Catalog,
    Hot,
}

/// <summary>A table exported for a snapshot: its name, kind, the exported file (full path) and its rows.</summary>
internal sealed record StoreSnapshotTable(string Table, SnapshotTableKind Kind, string Path, long Rows);

/// <summary>
/// A file the catalog names, relative to the data folder: a segment file (archived when <paramref name="ArchiveKey"/> is
/// set, with its MD5 when recorded), or a sidecar (token filter, frames file), always local; <paramref name="Bytes"/> is
/// -1 for a sidecar that is missing.
/// </summary>
internal sealed record StoreSnapshotFile(string Path, long Bytes, string? ArchiveKey, string? ArchiveMd5, bool Sidecar);

/// <summary>
/// A consistent view of the store (<see cref="DuckDbEventStore.OpenSnapshotAsync"/>): its exported tables and the files
/// its catalog names, each kept until released, or until this is disposed.
/// </summary>
internal sealed class StoreSnapshot(SegmentFileReaper.Pin pin, IReadOnlyList<StoreSnapshotTable> tables, IReadOnlyList<StoreSnapshotFile> files)
    : IDisposable
{
    public IReadOnlyList<StoreSnapshotTable> Tables => tables;

    public IReadOnlyList<StoreSnapshotFile> Files => files;

    /// <summary>The snapshot is done with <paramref name="path"/> (copied, or not needed): the store may delete it.</summary>
    public void Release(string path) => pin.Release(path);

    public void Dispose() => pin.Dispose();
}
