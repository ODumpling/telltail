using System.Globalization;
using DuckDB.NET.Data;
using TellTail.Core.Events;

namespace TellTail.Storage.Embedded;

// Sealing: hot rows -> zstd Parquet segment + catalog row, crash-safe.
//
// The catalog lives in hot.duckdb (not the metadata database) so that registering a segment and
// deleting its rows from hot commit in one DuckDB transaction. That single commit is the switch point:
//   crash before it -> rows still in hot; the segment file (temp or final name) is not cataloged,
//                      queries never read it, and the next Open deletes it.
//   crash after it  -> rows only in the cataloged segment.
// No event is lost or read twice in either case. Spans use the same mechanism with their own hot table,
// folder and catalog table (`spans`, `segments/spans`, `span_segments`).
public sealed partial class DuckDbEventStore
{
    public const string SegmentsFolder = "segments/events";
    public const string SpanSegmentsFolder = "segments/spans";
    private const string TempSuffix = ".tmp";

    private const string CatalogSchema =
        """
        CREATE TABLE IF NOT EXISTS segments (
            id        UUID PRIMARY KEY,
            path      VARCHAR NOT NULL,
            min_ts    TIMESTAMPTZ NOT NULL,
            max_ts    TIMESTAMPTZ NOT NULL,
            rows      BIGINT NOT NULL,
            bytes     BIGINT NOT NULL,
            services  VARCHAR[] NOT NULL,
            levels    VARCHAR[] NOT NULL,
            sealed_at TIMESTAMPTZ NOT NULL
        );
        CREATE TABLE IF NOT EXISTS span_segments (
            id        UUID PRIMARY KEY,
            path      VARCHAR NOT NULL,
            min_ts    TIMESTAMPTZ NOT NULL,
            max_ts    TIMESTAMPTZ NOT NULL,
            rows      BIGINT NOT NULL,
            bytes     BIGINT NOT NULL,
            services  VARCHAR[] NOT NULL,
            levels    VARCHAR[] NOT NULL,
            sealed_at TIMESTAMPTZ NOT NULL
        );
        """;

    /// <summary>
    /// A signal's hot table, segment folder and catalog table. Span segments are sorted by trace id so a
    /// trace lookup reads one row group per file; their catalog <c>levels</c> are always empty.
    /// </summary>
    private sealed record Signal(string Table, string Folder, string Catalog, string Columns, string Time, string SortKey, string Levels);

    private static readonly Signal EventSignal =
        new("events", SegmentsFolder, "segments", Columns, "timestamp", "service, timestamp", "list(DISTINCT level ORDER BY level)");

    private static readonly Signal SpanSignal =
        new("spans", SpanSegmentsFolder, "span_segments", SpanColumns, "start", "trace_id, start", "[]::VARCHAR[]");

    private static readonly Signal[] Signals = [EventSignal, SpanSignal];

    private const string SegmentColumns = "id, path, min_ts, max_ts, rows, bytes, services, levels, sealed_at";

    private readonly SemaphoreSlim _sealLock = new(1, 1);

    /// <summary>
    /// Moves every event currently in the hot table into a new Parquet segment
    /// (<c>segments/events/yyyy/MM/dd/seg-&lt;uuidv7&gt;.parquet</c>, zstd, sorted by service, timestamp)
    /// and records it in the catalog. Events appended while sealing stay in hot for the next seal.
    /// </summary>
    /// <returns>The new segment, or <c>null</c> when hot was empty.</returns>
    public Task<SegmentInfo?> SealAsync(CancellationToken cancellationToken = default) => SealAsync(EventSignal, cancellationToken);

    /// <summary>
    /// <see cref="SealAsync(CancellationToken)"/> for spans: <c>segments/spans/yyyy/MM/dd/seg-&lt;uuidv7&gt;.parquet</c>,
    /// sorted by trace id, start; cataloged in <c>span_segments</c>.
    /// </summary>
    public Task<SegmentInfo?> SealSpansAsync(CancellationToken cancellationToken = default) => SealAsync(SpanSignal, cancellationToken);

    /// <summary>When the oldest event still in hot was ingested, or <c>null</c> when hot is empty.</summary>
    public Task<DateTimeOffset?> GetOldestHotIngestedAtAsync(CancellationToken cancellationToken = default) =>
        GetOldestHotIngestedAtAsync(EventSignal, cancellationToken);

    /// <summary>When the oldest span still in hot was ingested, or <c>null</c> when none is.</summary>
    public Task<DateTimeOffset?> GetOldestHotSpanIngestedAtAsync(CancellationToken cancellationToken = default) =>
        GetOldestHotIngestedAtAsync(SpanSignal, cancellationToken);

    /// <summary>All cataloged event segments, newest data first.</summary>
    public async Task<IReadOnlyList<SegmentInfo>> ListSegmentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadSegmentsAsync(connection, EventSignal, id: null, cancellationToken);
    }

    /// <summary>All cataloged span segments, newest data first.</summary>
    public async Task<IReadOnlyList<SegmentInfo>> ListSpanSegmentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        return await ReadSegmentsAsync(connection, SpanSignal, id: null, cancellationToken);
    }

    private async Task<SegmentInfo?> SealAsync(Signal signal, CancellationToken cancellationToken)
    {
        await _sealLock.WaitAsync(cancellationToken);
        try
        {
            return await SealCoreAsync(signal, cancellationToken);
        }
        finally
        {
            _sealLock.Release();
        }
    }

    private async Task<DateTimeOffset?> GetOldestHotIngestedAtAsync(Signal signal, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT min(ingested_at) FROM {signal.Table}";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    /// <summary>
    /// Disk usage: exact hot row count and the segment catalog from one snapshot (a concurrent seal
    /// can't count rows twice or not at all), plus the current size of the hot database files.
    /// </summary>
    public async Task<StorageUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long hotRows;
        await using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT count(*) FROM events";
            hotRows = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        var segments = await ReadSegmentsAsync(connection, EventSignal, id: null, cancellationToken);
        var hotFile = Path.Combine(_dataPath, FileName);
        var hotBytes = FileLength(hotFile) + FileLength(hotFile + ".wal");
        return new StorageUsage(hotRows, hotBytes, segments);
    }

    private static long FileLength(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    private static async Task<IReadOnlyList<SegmentInfo>> ReadSegmentsAsync(
        DuckDBConnection connection, Signal signal, Guid? id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SegmentColumns} FROM {signal.Catalog}"
            + (id is null ? "" : " WHERE id = $id")
            + " ORDER BY max_ts DESC, id DESC";
        if (id is not null)
        {
            command.Parameters.Add(new DuckDBParameter("id", id.Value));
        }

        var segments = new List<SegmentInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            segments.Add(new SegmentInfo(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetFieldValue<List<string>>(6),
                reader.GetFieldValue<List<string>>(7),
                reader.GetFieldValue<DateTimeOffset>(8)));
        }

        return segments;
    }

    private async Task<SegmentInfo?> SealCoreAsync(Signal signal, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Every statement below reads the same snapshot of the hot table. Rows committed by concurrent
        // appends after it are invisible: neither copied nor deleted, so they wait for the next seal.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long rows;
        await using (var count = connection.CreateCommand())
        {
            count.CommandText = $"SELECT count(*) FROM {signal.Table}";
            rows = Convert.ToInt64(await count.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        if (rows == 0)
        {
            return null;
        }

        var sealedAt = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(sealedAt);
        var relativePath = string.Create(CultureInfo.InvariantCulture, $"{signal.Folder}/{sealedAt:yyyy}/{sealedAt:MM}/{sealedAt:dd}/seg-{id}.parquet");
        var path = FullPath(relativePath);
        var tempPath = path + TempSuffix;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var commitStarted = false;
        try
        {
            await ExecuteAsync(
                connection,
                $"COPY (SELECT {signal.Columns} FROM {signal.Table} ORDER BY {signal.SortKey}) TO {Literal(tempPath)} (FORMAT parquet, COMPRESSION zstd)",
                cancellationToken);

            // Durable contents before the name is published.
            using (var file = new FileStream(tempPath, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Flush(flushToDisk: true);
            }

            File.Move(tempPath, path);
            var bytes = new FileInfo(path).Length;

            await using (var register = connection.CreateCommand())
            {
                register.CommandText =
                    $"""
                    INSERT INTO {signal.Catalog}
                    SELECT $id, $path, min({signal.Time}), max({signal.Time}), count(*), $bytes,
                           coalesce(list(DISTINCT service ORDER BY service) FILTER (WHERE service IS NOT NULL), []),
                           {signal.Levels},
                           $sealed_at
                    FROM {signal.Table};
                    DELETE FROM {signal.Table};
                    """;
                register.Parameters.Add(new DuckDBParameter("id", id));
                register.Parameters.Add(new DuckDBParameter("path", relativePath));
                register.Parameters.Add(new DuckDBParameter("bytes", bytes));
                register.Parameters.Add(new DuckDBParameter("sealed_at", sealedAt));
                await register.ExecuteNonQueryAsync(cancellationToken);
            }

            // Past this point the outcome is decided by DuckDB: the files must stay in place.
            commitStarted = true;
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch when (!commitStarted)
        {
            TryDelete(tempPath);
            TryDelete(path);
            throw;
        }

        Interlocked.Add(ref HotRows(signal), -rows);
        return (await ReadSegmentsAsync(connection, signal, id, CancellationToken.None)).Single();
    }

    /// <summary>
    /// Deletes segment files left by a seal that never committed: temp files and Parquet files with
    /// no catalog row (their rows are still in hot) or whose
    /// catalog row retention deleted. Runs on open, before any seal can start.
    /// </summary>
    private static void RemoveUncommittedSegmentFiles(DuckDBConnection connection, string dataPath)
    {
        foreach (var signal in Signals)
        {
            RemoveUncommittedSegmentFiles(connection, dataPath, signal);
        }
    }

    private static void RemoveUncommittedSegmentFiles(DuckDBConnection connection, string dataPath, Signal signal)
    {
        var folder = Path.Combine(dataPath, signal.Folder);
        if (!Directory.Exists(folder))
        {
            return;
        }

        var cataloged = new HashSet<string>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"SELECT path FROM {signal.Catalog}";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cataloged.Add(reader.GetString(0));
            }
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(dataPath, file).Replace('\\', '/');
            if (file.EndsWith(TempSuffix, StringComparison.Ordinal)
                || (file.EndsWith(".parquet", StringComparison.Ordinal) && !cataloged.Contains(relative)))
            {
                // A file something else still holds open stays until a later open.
                TryDelete(file);
            }
        }
    }

    /// <summary>Segments that may hold matches for <paramref name="search"/>, newest data first.</summary>
    private static async Task<List<(string Path, DateTimeOffset MaxTimestamp)>> ListSegmentsToSearchAsync(
        DuckDBConnection connection, EventSearch search, CancellationToken cancellationToken, string catalog = "segments")
    {
        var where = new List<string>(3);
        if (search.From is not null)
        {
            where.Add("max_ts >= $from");
        }

        if (search.To is not null)
        {
            where.Add("min_ts < $to");
        }

        await using var command = connection.CreateCommand();
        if (search.After is { } after)
        {
            where.Add("min_ts <= $after_ts");
            command.Parameters.Add(new DuckDBParameter("after_ts", after.Timestamp));
        }

        command.CommandText = $"SELECT path, max_ts FROM {catalog}"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
            + " ORDER BY max_ts DESC, id DESC";
        AddTimeParameters(command, search.From, search.To);

        var segments = new List<(string, DateTimeOffset)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            segments.Add((reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }

        return segments;
    }

    private static void AddTimeParameters(DuckDBCommand command, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from is { } f)
        {
            command.Parameters.Add(new DuckDBParameter("from", f));
        }

        if (to is { } t)
        {
            command.Parameters.Add(new DuckDBParameter("to", t));
        }
    }

    private string FullPath(string relativePath) => Path.GetFullPath(relativePath, _dataPath);

    private static string Literal(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
