using System.Security.Cryptography;
using DuckDB.NET.Data;

namespace TellTail.Storage.Embedded;

// Event data snapshots (EventSnapshots): the store's side. A snapshot is taken without the seal or maintenance locks:
//   1. it enters the reaper (SegmentFileReaper) before it reads the catalog, so no file of a segment it lists, local or
//      archived, is deleted until it is done copying (a compaction, retention or archive pass that replaces a segment
//      meanwhile retires its files, and the reaper keeps them for readers that entered before);
//   2. in one DuckDB transaction, so one snapshot of hot.duckdb, it exports every catalog table and every hot table to
//      Parquet files and lists the files the catalog names. A seal moves rows from a hot table to a segment in one
//      transaction, and a rewrite swaps catalog rows in one, so each is either wholly in the snapshot or not at all:
//      no row is missing or there twice. The transaction ends before any segment file is copied.
// Restoring loads those exports back, into an empty store, in one transaction (RestoreSnapshotTablesAsync).
public sealed partial class DuckDbEventStore
{
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);

    /// <summary>The catalog tables, one a signal (segments, span_segments, metric_segments, profile_segments).</summary>
    internal static IReadOnlyList<string> SnapshotCatalogTables => [.. Signals.Select(s => s.Catalog)];

    /// <summary>The hot tables (events, spans, metric_points, profile_samples) and the hot profile frame names.</summary>
    internal static IReadOnlyList<string> SnapshotHotTables => [.. Signals.Select(s => s.Table), .. Signals.Select(s => s.FramesTable).OfType<string>()];

    /// <summary>The data folder (absolute).</summary>
    public string DataPath => _dataPath;

    /// <summary>Held while a snapshot is taken or restored (<see cref="EventSnapshots"/>): one at a time a store.</summary>
    internal SemaphoreSlim SnapshotLock => _snapshotLock;

    /// <summary>
    /// The archive archived segments are read from (<see cref="UseArchive"/>), or <c>null</c>.
    /// </summary>
    internal ISegmentArchive? SnapshotArchive => _archiveCache?.Archive;

    /// <summary>
    /// A consistent view of the store for a snapshot (see the file comment): exports the catalog and hot tables to
    /// <paramref name="folder"/> and lists the files the catalog names. Dispose it once they are copied: until then no
    /// such file is deleted.
    /// </summary>
    internal async Task<StoreSnapshot> OpenSnapshotAsync(string folder, CancellationToken cancellationToken)
    {
        // Entered before the catalog is read: see the file comment.
        var reader = _reaper.Enter();
        try
        {
            Directory.CreateDirectory(folder);
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var tables = new List<StoreSnapshotTable>();
            foreach (var (table, kind) in SnapshotCatalogTables.Select(t => (t, SnapshotTableKind.Catalog)).Concat(SnapshotHotTables.Select(t => (t, SnapshotTableKind.Hot))))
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
                        // Always local; its size from the file (the catalog doesn't keep it). Missing: null (deleted by hand).
                        var info = new FileInfo(FullPath(sidecar));
                        files.Add(new StoreSnapshotFile(sidecar, info.Exists ? info.Length : -1, null, null, Sidecar: true));
                    }
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return new StoreSnapshot(reader, tables, files);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Downloads the archived segment <paramref name="key"/> to <paramref name="destination"/>, checking its size and,
    /// when it was recorded, its MD5. Call it inside <see cref="OpenSnapshotAsync"/>'s view, so the object isn't deleted.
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

    /// <summary>Whether the store holds any event data: a cataloged segment, or a row in a hot table.</summary>
    internal async Task<bool> HasEventDataAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT " + string.Join(" OR ", SnapshotCatalogTables.Concat(SnapshotHotTables).Select(t => $"EXISTS (SELECT 1 FROM {t})"));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>
    /// Loads a snapshot's catalog and hot tables (Parquet files, by table) into this store, in one transaction. Every
    /// segment is cataloged as local (its file is in the data folder): archive keys and the per-filter retention marks
    /// only archived segments have are cleared. A column this store doesn't have fails it (a newer snapshot).
    /// </summary>
    internal async Task RestoreSnapshotTablesAsync(IReadOnlyDictionary<string, string> tables, CancellationToken cancellationToken)
    {
        await _sealLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            foreach (var (table, path) in tables)
            {
                await ExecuteAsync(connection, $"INSERT INTO {table} BY NAME SELECT * FROM read_parquet({Literal(path)})", cancellationToken);
            }

            foreach (var catalog in SnapshotCatalogTables)
            {
                await ExecuteAsync(
                    connection,
                    $"UPDATE {catalog} SET archive_key = NULL, archive_md5 = NULL, expiry_checked_at = NULL, expiry_policy = NULL WHERE archive_key IS NOT NULL",
                    cancellationToken);
            }

            await transaction.CommitAsync(CancellationToken.None);

            foreach (var signal in Signals)
            {
                await using var count = connection.CreateCommand();
                count.CommandText = $"SELECT count(*) FROM {signal.Table}";
                var rows = Convert.ToInt64(await count.ExecuteScalarAsync(CancellationToken.None));
                Interlocked.Exchange(ref HotRows(signal), rows);
            }

            await using var stacks = connection.CreateCommand();
            stacks.CommandText = $"SELECT coalesce(sum(stack_size), 0)::BIGINT FROM {ProfileSignal.Table}";
            Interlocked.Exchange(ref _hotProfileStackBytes, Convert.ToInt64(await stacks.ExecuteScalarAsync(CancellationToken.None)));
        }
        finally
        {
            _sealLock.Release();
        }
    }
}

/// <summary>Whether a table in a snapshot is a segment catalog or a hot table.</summary>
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
/// its catalog names, none of which is deleted until this is disposed.
/// </summary>
internal sealed class StoreSnapshot(SegmentFileReaper.Reader reader, IReadOnlyList<StoreSnapshotTable> tables, IReadOnlyList<StoreSnapshotFile> files)
    : IDisposable
{
    private int _disposed;

    public IReadOnlyList<StoreSnapshotTable> Tables => tables;

    public IReadOnlyList<StoreSnapshotFile> Files => files;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            reader.Dispose();
        }
    }
}
