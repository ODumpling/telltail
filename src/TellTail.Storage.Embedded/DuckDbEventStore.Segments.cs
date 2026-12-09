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
// No event is lost or read twice in either case. Spans, metric data points and profile samples use the same mechanism with their own
// hot table, folder and catalog table (`spans`, `segments/spans`, `span_segments`; `metric_points`, `segments/metrics`,
// `metric_segments`; `profile_samples`, `segments/profiles`, `profile_segments`).
public sealed partial class DuckDbEventStore
{
    public const string SegmentsFolder = "segments/events";
    public const string SpanSegmentsFolder = "segments/spans";
    public const string MetricSegmentsFolder = "segments/metrics";
    public const string ProfileSegmentsFolder = "segments/profiles";
    private const string TempSuffix = ".tmp";

    // No function defaults (`DEFAULT MAP {}`) in ALTER ... ADD COLUMN: DuckDB can't replay one from the WAL
    // ("GetDefaultDatabase with no default database set"), so a process killed before its first checkpoint
    // never opened again. Backfill with UPDATE instead.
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
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS shredded MAP(VARCHAR, VARCHAR);
        UPDATE segments SET shredded = MAP {} WHERE shredded IS NULL;
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS bloom VARCHAR;
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS format INTEGER;
        UPDATE segments SET format = 0 WHERE format IS NULL;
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
        ALTER TABLE span_segments ADD COLUMN IF NOT EXISTS shredded MAP(VARCHAR, VARCHAR);
        UPDATE span_segments SET shredded = MAP {} WHERE shredded IS NULL;
        ALTER TABLE span_segments ADD COLUMN IF NOT EXISTS bloom VARCHAR;
        ALTER TABLE span_segments ADD COLUMN IF NOT EXISTS format INTEGER;
        UPDATE span_segments SET format = 0 WHERE format IS NULL;
        CREATE TABLE IF NOT EXISTS metric_segments (
            id        UUID PRIMARY KEY,
            path      VARCHAR NOT NULL,
            min_ts    TIMESTAMPTZ NOT NULL,
            max_ts    TIMESTAMPTZ NOT NULL,
            rows      BIGINT NOT NULL,
            bytes     BIGINT NOT NULL,
            services  VARCHAR[] NOT NULL,
            levels    VARCHAR[] NOT NULL,
            sealed_at TIMESTAMPTZ NOT NULL,
            shredded  MAP(VARCHAR, VARCHAR),
            bloom     VARCHAR
        );
        ALTER TABLE metric_segments ADD COLUMN IF NOT EXISTS format INTEGER;
        UPDATE metric_segments SET format = 1 WHERE format IS NULL;
        CREATE TABLE IF NOT EXISTS profile_segments (
            id        UUID PRIMARY KEY,
            path      VARCHAR NOT NULL,
            min_ts    TIMESTAMPTZ NOT NULL,
            max_ts    TIMESTAMPTZ NOT NULL,
            rows      BIGINT NOT NULL,
            bytes     BIGINT NOT NULL,
            services  VARCHAR[] NOT NULL,
            levels    VARCHAR[] NOT NULL,
            sealed_at TIMESTAMPTZ NOT NULL,
            shredded  MAP(VARCHAR, VARCHAR),
            bloom     VARCHAR,
            format    INTEGER
        );
        ALTER TABLE profile_segments ADD COLUMN IF NOT EXISTS format INTEGER;
        UPDATE profile_segments SET format = 1 WHERE format IS NULL;
        ALTER TABLE profile_segments ADD COLUMN IF NOT EXISTS stack_bytes BIGINT;
        ALTER TABLE segments ADD COLUMN IF NOT EXISTS shredded_paths MAP(VARCHAR, VARCHAR);
        ALTER TABLE span_segments ADD COLUMN IF NOT EXISTS shredded_paths MAP(VARCHAR, VARCHAR);
        ALTER TABLE metric_segments ADD COLUMN IF NOT EXISTS shredded_paths MAP(VARCHAR, VARCHAR);
        ALTER TABLE profile_segments ADD COLUMN IF NOT EXISTS shredded_paths MAP(VARCHAR, VARCHAR);
        """;

    /// <summary>
    /// A signal's hot table, segment folder and catalog table. Span segments are sorted by trace id so a
    /// trace lookup reads one row group per file; their catalog <c>levels</c> are always empty.
    /// </summary>
    private sealed record Signal(string Table, string Folder, string Catalog, string Columns, string Time, string SortKey, string Levels)
    {
        /// <summary>
        /// Columns segment files of older formats (<see cref="SegmentInfo.Format"/>) don't have: each one's name, DuckDB
        /// type, and the format its files first hold it in.
        /// </summary>
        public IReadOnlyList<(string Name, string Type, int Since)> Added { get; init; } = [];

        /// <summary>The columns a segment file of <paramref name="format"/> holds, in <see cref="Columns"/> order.</summary>
        public string FileColumns(int format) =>
            Added.All(a => a.Since <= format) ? Columns : string.Join(", ", ColumnList.Where(c => !Added.Any(a => a.Name == c && a.Since > format)));

        /// <summary>
        /// What a read selects from a segment file of <paramref name="format"/>: <see cref="Columns"/>, the ones the format
        /// predates as NULL.
        /// </summary>
        public string ReadColumns(int format) =>
            Added.All(a => a.Since <= format)
                ? Columns
                : string.Join(", ", ColumnList.Select(c => Added.FirstOrDefault(a => a.Name == c && a.Since > format) is { Name: not null } a ? $"NULL::{a.Type} AS {c}" : c));

        /// <summary>
        /// The aggregate its catalog's <c>stack_bytes</c> records (profile samples: their stacks' sizes summed), or <c>null</c>
        /// when the catalog has no such column. A segment cataloged before the column existed has it NULL until a compaction
        /// pass reads it from the file (<see cref="BackfillStackBytesAsync"/>).
        /// </summary>
        public string? StackBytes { get; init; }

        private IEnumerable<string> ColumnList => Columns.Split(", ");
    }

    // Format 1 added the error group (events and spans), format 2 the event's log pattern. Metric and profile segments
    // have the same columns in every format.
    private static readonly Signal EventSignal =
        new("events", SegmentsFolder, "segments", Columns, "timestamp", "service, timestamp", "list(DISTINCT level ORDER BY level)")
        {
            Added = [("error_group", "VARCHAR", 1), ("pattern", "VARCHAR", 2)],
        };

    private static readonly Signal SpanSignal =
        new("spans", SpanSegmentsFolder, "span_segments", SpanColumns, "start", "trace_id, start", "[]::VARCHAR[]")
        {
            Added = [("error_group", "VARCHAR", 1)],
        };

    private static readonly Signal MetricSignal =
        new("metric_points", MetricSegmentsFolder, "metric_segments", MetricColumns, "timestamp", "name, series_id, timestamp", "[]::VARCHAR[]");

    private static readonly Signal ProfileSignal =
        new("profile_samples", ProfileSegmentsFolder, "profile_segments", ProfileColumns, "timestamp", "service, profile_type, unit, timestamp", "[]::VARCHAR[]")
        {
            StackBytes = "coalesce(sum(stack_size), 0)::BIGINT",
        };

    private static readonly Signal[] Signals = [EventSignal, SpanSignal, MetricSignal, ProfileSignal];

    private const string SegmentColumns = "id, path, min_ts, max_ts, rows, bytes, services, levels, sealed_at, shredded, shredded_paths, bloom, format";

    private readonly SemaphoreSlim _sealLock = new(1, 1);

    /// <summary>For tests: holding it stops a retention pass partway (it deletes under this lock).</summary>
    internal SemaphoreSlim SealLock => _sealLock;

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
    /// Disk usage: exact hot row counts and the segment catalogs (events, spans, metric data points and profile samples) from one snapshot (a concurrent seal
    /// can't count rows twice or not at all), plus the current size of the hot database files.
    /// </summary>
    public async Task<StorageUsage> GetUsageAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long hotRows, hotSpanRows, hotMetricRows, hotProfileRows;
        await using (var count = connection.CreateCommand())
        {
            count.CommandText = $"SELECT (SELECT count(*) FROM {EventSignal.Table}), (SELECT count(*) FROM {SpanSignal.Table}), (SELECT count(*) FROM {MetricSignal.Table}), (SELECT count(*) FROM {ProfileSignal.Table})";
            await using var reader = await count.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            hotRows = reader.GetInt64(0);
            hotSpanRows = reader.GetInt64(1);
            hotMetricRows = reader.GetInt64(2);
            hotProfileRows = reader.GetInt64(3);
        }

        var segments = await ReadSegmentsAsync(connection, EventSignal, id: null, cancellationToken);
        var spanSegments = await ReadSegmentsAsync(connection, SpanSignal, id: null, cancellationToken);
        var metricSegments = await ReadSegmentsAsync(connection, MetricSignal, id: null, cancellationToken);
        var profileSegments = await ReadSegmentsAsync(connection, ProfileSignal, id: null, cancellationToken);
        var hotFile = Path.Combine(_dataPath, FileName);
        var hotBytes = FileLength(hotFile) + FileLength(hotFile + ".wal");
        return new StorageUsage(hotRows, hotBytes, segments, hotSpanRows, spanSegments) { MetricHotRows = hotMetricRows, MetricSegments = metricSegments, ProfileHotRows = hotProfileRows, ProfileSegments = profileSegments };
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
        command.CommandText = $"SELECT {SegmentColumns}, archive_key, expiry_checked_at, expiry_policy, {(signal.StackBytes is null ? "NULL::BIGINT" : "stack_bytes")} FROM {signal.Catalog}"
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
                reader.GetFieldValue<DateTimeOffset>(8),
                ReadShredded(reader, names: 9, paths: 10),
                GetNullableString(reader, 11),
                reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
                GetNullableString(reader, 13))
            {
                ExpiryCheckedAt = reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
                ExpiryPolicy = GetNullableString(reader, 15),
                StackBytes = reader.IsDBNull(16) ? null : reader.GetInt64(16),
            });
        }

        return segments;
    }

    private async Task<SegmentInfo?> SealCoreAsync(Signal signal, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // Every statement below reads the same snapshot of the hot table. Rows committed by concurrent
        // appends after it are invisible: neither copied nor deleted, so they wait for the next seal.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        long rows, stackBytes;
        await using (var count = connection.CreateCommand())
        {
            count.CommandText = $"SELECT count(*), {(signal == ProfileSignal ? "coalesce(sum(stack_size), 0)::BIGINT" : "0::BIGINT")} FROM {signal.Table}";
            await using var reader = await count.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            rows = reader.GetInt64(0);
            stackBytes = reader.GetInt64(1);
        }

        if (rows == 0)
        {
            return null;
        }

        var sealedAt = DateTimeOffset.UtcNow;
        var id = Guid.CreateVersion7(sealedAt);
        string? relativePath = null;
        string? bloom = null;
        var commitStarted = false;
        try
        {
            (relativePath, var bytes, var shredded, bloom, var format) = await WriteSegmentFileAsync(
                connection, signal, signal.Table, where: null, [], id, sealedAt, cancellationToken);

            await using (var register = connection.CreateCommand())
            {
                register.CommandText = RegisterSegmentSql(signal, signal.Table) + $"; DELETE FROM {signal.Table};";
                AddRegisterParameters(register, id, relativePath, bytes, sealedAt, shredded, bloom, format);
                await register.ExecuteNonQueryAsync(cancellationToken);
            }

            // Past this point the outcome is decided by DuckDB: the files must stay in place.
            commitStarted = true;
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch when (!commitStarted && relativePath is not null)
        {
            TryDelete(FullPath(relativePath));
            if (bloom is not null)
            {
                TryDelete(FullPath(bloom));
            }

            throw;
        }

        Interlocked.Add(ref HotRows(signal), -rows);
        Interlocked.Add(ref _hotProfileStackBytes, -stackBytes);
        return (await ReadSegmentsAsync(connection, signal, id, CancellationToken.None)).Single();
    }

    /// <summary>
    /// Deletes segment files left by a seal that never committed: temp files and Parquet files (and bloom sidecars) with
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
            // An archived segment's local file is left over from its archiving: no longer cataloged as such.
            command.CommandText = $"SELECT path, bloom, archive_key IS NOT NULL FROM {signal.Catalog}";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.GetBoolean(2))
                {
                    cataloged.Add(reader.GetString(0));
                }

                if (!reader.IsDBNull(1))
                {
                    cataloged.Add(reader.GetString(1));
                }
            }
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(dataPath, file).Replace('\\', '/');
            if (file.EndsWith(TempSuffix, StringComparison.Ordinal)
                || ((file.EndsWith(".parquet", StringComparison.Ordinal) || file.EndsWith(BloomExtension, StringComparison.Ordinal))
                    && !cataloged.Contains(relative)))
            {
                // A file something else still holds open stays until a later open.
                TryDelete(file);
            }
        }
    }

    /// <summary>
    /// Segments that may hold matches for <paramref name="search"/> in its order: newest first by <c>max_ts</c>, oldest
    /// first by <c>min_ts</c>. With <paramref name="ranges"/>, only those overlapping one of them too.
    /// </summary>
    private static async Task<List<SegmentFile>> ListSegmentsToSearchAsync(
        DuckDBConnection connection, EventSearch search, CancellationToken cancellationToken, string catalog = "segments",
        IReadOnlyList<TimeWindow>? ranges = null)
    {
        await using var command = connection.CreateCommand();
        var where = new List<string>(4);
        if (ranges is not null)
        {
            where.Add(RangesCondition(command, ranges, "max_ts", "min_ts"));
        }

        if (search.From is not null)
        {
            where.Add("max_ts >= $from");
        }

        if (search.To is not null)
        {
            where.Add("min_ts < $to");
        }

        if (catalog == EventSignal.Catalog && IdSought(search.Filter) is { } id)
        {
            // Archived segments record their id range (DuckDbEventStore.Archive.cs): an event lookup skips the rest unread.
            where.Add("(min_id IS NULL OR $sought_id BETWEEN min_id AND max_id)");
            command.Parameters.Add(new DuckDBParameter("sought_id", id));
        }

        var oldestFirst = search.Order == EventOrder.OldestFirst;
        if (search.After is { } after)
        {
            where.Add(oldestFirst ? "max_ts >= $after_ts" : "min_ts <= $after_ts");
            command.Parameters.Add(new DuckDBParameter("after_ts", after.Timestamp));
        }

        command.CommandText = $"SELECT path, min_ts, max_ts, shredded, shredded_paths, format FROM {catalog}"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
            + (oldestFirst ? " ORDER BY min_ts, id" : " ORDER BY max_ts DESC, id DESC");
        AddTimeParameters(command, search.From, search.To);

        var segments = new List<SegmentFile>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            segments.Add(new SegmentFile(
                reader.GetString(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                ReadShredded(reader, names: 3, paths: 4),
                reader.IsDBNull(5) ? 0 : reader.GetInt32(5)));
        }

        return segments;
    }

    /// <summary>The event id <paramref name="filter"/> requires (<c>@Id = '...'</c>, alone or and-ed), if any.</summary>
    private static Guid? IdSought(TellTail.Query.Predicate? filter) => filter switch
    {
        TellTail.Query.Comparison { Property: TellTail.Query.BuiltInProperty { Field: TellTail.Query.BuiltIn.Id }, Operator: TellTail.Query.ComparisonOperator.Equal, Value: TellTail.Query.UuidLiteral id } => id.Value,
        TellTail.Query.AndPredicate and => IdSought(and.Left) ?? IdSought(and.Right),
        _ => null,
    };

    /// <summary>A segment file a query reads, the attributes it shreds and its format (<see cref="SegmentInfo.Format"/>).</summary>
    private sealed record SegmentFile(
        string Path, DateTimeOffset MinTimestamp, DateTimeOffset MaxTimestamp, IReadOnlyList<ShreddedProperty> Shredded, int Format);

    /// <summary>
    /// The rows of segment files of <paramref name="signal"/> as one relation (parenthesized) with the signal's columns:
    /// files of an older format read NULL for the columns they predate, so files of each format are read apart.
    /// <paramref name="extra"/> is selected from each file as it is (shredded columns); <paramref name="filename"/> adds
    /// the file's full path as <c>filename</c>.
    /// </summary>
    private string SegmentRows(Signal signal, IEnumerable<(string Path, int Format)> files, string extra = "", bool filename = false) =>
        "(" + string.Join(" UNION ALL ", files
            .GroupBy(f => Math.Min(f.Format, SegmentInfo.CurrentFormat))
            .OrderBy(g => g.Key)
            .Select(g =>
                $"SELECT {signal.ReadColumns(g.Key)}{extra}{(filename ? ", filename" : "")} " +
                $"FROM read_parquet([{string.Join(", ", g.Select(f => Literal(FullPath(f.Path))))}]{(filename ? ", filename = true" : "")})")) + ")";

    /// <summary>
    /// A condition that holds where <paramref name="end"/> reaches one of <paramref name="ranges"/>' starts and
    /// <paramref name="start"/> is before its end (for rows, both the timestamp), with their bounds added to
    /// <paramref name="command"/> (<c>$range_from_i</c>, <c>$range_to_i</c>); false with none.
    /// </summary>
    private static string RangesCondition(DuckDBCommand command, IReadOnlyList<TimeWindow> ranges, string end, string start)
    {
        if (ranges.Count == 0)
        {
            return "false";
        }

        var conditions = new string[ranges.Count];
        for (var i = 0; i < ranges.Count; i++)
        {
            conditions[i] = $"({end} >= $range_from_{i} AND {start} < $range_to_{i})";
            command.Parameters.Add(new DuckDBParameter($"range_from_{i}", ranges[i].From));
            command.Parameters.Add(new DuckDBParameter($"range_to_{i}", ranges[i].To));
        }

        return "(" + string.Join(" OR ", conditions) + ")";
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
