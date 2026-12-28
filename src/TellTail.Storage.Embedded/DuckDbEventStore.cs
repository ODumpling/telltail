using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Query.Sql;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Embedded event store: the DuckDB hot table in <c>&lt;data&gt;/hot.duckdb</c> plus sealed Parquet
/// segments under <c>&lt;data&gt;/segments/events</c> (see <see cref="SealAsync(CancellationToken)"/>); spans, metric data points and profile samples likewise
/// (<c>spans</c> table, <c>segments/spans</c>; <c>metric_points</c>, <c>segments/metrics</c>; <c>profile_samples</c>, <c>segments/profiles</c>).
/// </summary>
/// <remarks>
/// Each operation opens its own connection; DuckDB.NET shares one database instance per file path.
/// A keep-alive connection held for the store's lifetime keeps that instance open between operations.
/// One store per data folder: <see cref="Open"/> takes an exclusive lock on <see cref="LockFileName"/> for the store's
/// lifetime. DuckDB itself refuses a second process, but not a second store in the same process, which would share
/// the database yet not the seal and reaper bookkeeping (it could delete a segment file another store is sealing).
/// </remarks>
public sealed partial class DuckDbEventStore : IEventStore, IEventQuery, IDisposable
{
    public const string FileName = "hot.duckdb";

    /// <summary>Held (exclusively locked) by the open store; the file itself stays.</summary>
    public const string LockFileName = "store.lock";

    // Data folders (full paths) with a store open in this process.
    private static readonly HashSet<string> OpenFolders = new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    // Columns in the shared logical event schema order.
    private const string Columns =
        "timestamp, ingested_at, id, level, message_template, message, template_hash, exception, " +
        "service, environment, trace_id, span_id, attributes, resource, api_key_id, error_group, pattern";

    private const string Schema =
        """
        CREATE TABLE IF NOT EXISTS events (
            timestamp        TIMESTAMPTZ NOT NULL,
            ingested_at      TIMESTAMPTZ NOT NULL,
            id               UUID NOT NULL,
            level            VARCHAR NOT NULL,
            message_template VARCHAR NOT NULL,
            message          VARCHAR NOT NULL,
            template_hash    UINTEGER NOT NULL,
            exception        VARCHAR,
            service          VARCHAR,
            environment      VARCHAR,
            trace_id         VARCHAR,
            span_id          VARCHAR,
            attributes       JSON NOT NULL,
            resource         MAP(VARCHAR, VARCHAR) NOT NULL,
            api_key_id       UINTEGER,
            error_group      VARCHAR,
            pattern          VARCHAR
        );
        ALTER TABLE events ADD COLUMN IF NOT EXISTS error_group VARCHAR;
        ALTER TABLE events ADD COLUMN IF NOT EXISTS pattern VARCHAR;
        """;

    // The appender cannot write MAP values, so batches land in a per-connection staging table
    // with the resource as parallel key/value lists, then move to `events` in one statement.
    private const string StagingSchema =
        """
        CREATE TEMP TABLE IF NOT EXISTS events_staging (
            timestamp        TIMESTAMPTZ,
            ingested_at      TIMESTAMPTZ,
            id               UUID,
            level            VARCHAR,
            message_template VARCHAR,
            message          VARCHAR,
            template_hash    UINTEGER,
            exception        VARCHAR,
            service          VARCHAR,
            environment      VARCHAR,
            trace_id         VARCHAR,
            span_id          VARCHAR,
            attributes       VARCHAR,
            resource_keys    VARCHAR[],
            resource_values  VARCHAR[],
            api_key_id       UINTEGER,
            error_group      VARCHAR,
            pattern          VARCHAR
        );
        """;

    private const string MoveStaged =
        $"""
        INSERT INTO events ({Columns})
        SELECT timestamp, ingested_at, id, level, message_template, message, template_hash, exception,
               service, environment, trace_id, span_id, attributes, map(resource_keys, resource_values), api_key_id, error_group, pattern
        FROM events_staging;
        DROP TABLE events_staging;
        """;

    private readonly string _dataPath;
    private readonly string _connectionString;
    private readonly DuckDBConnection _keepAlive;
    private readonly DataFolderLock _folder;
    private readonly bool _ownsFolder;
    private readonly SegmentFileReaper _reaper;
    private long _hotRows;
    private bool _disposed;

    private DuckDbEventStore(
        string dataPath, string connectionString, DuckDBConnection keepAlive, DataFolderLock folder, bool ownsFolder, long hotRows, long hotSpanRows, long hotMetricRows,
        long hotProfileRows, long hotProfileStackBytes)
    {
        _dataPath = dataPath;
        _connectionString = connectionString;
        _keepAlive = keepAlive;
        _folder = folder;
        _ownsFolder = ownsFolder;
        _reaper = new SegmentFileReaper(dataPath, ArchivedDue);
        _hotRows = hotRows;
        _hotSpanRows = hotSpanRows;
        _hotMetricRows = hotMetricRows;
        _hotProfileRows = hotProfileRows;
        _hotProfileStackBytes = hotProfileStackBytes;
    }

    /// <summary>Approximate number of events in the hot table (not yet sealed).</summary>
    public long HotRowCount => Interlocked.Read(ref _hotRows);

    /// <summary>
    /// The hot profile samples this open converted from a table written before frame ids (stacks of names); <c>null</c>
    /// when there was nothing to convert.
    /// </summary>
    public long? UpgradedHotProfileRows { get; private set; }

    /// <summary>Opens (creating if needed) the hot database in <paramref name="dataPath"/>.</summary>
    /// <param name="memoryBytes">DuckDB's memory limit; null: its default, 80% of the machine's.</param>
    /// <param name="threads">DuckDB's threads; null: one per core.</param>
    /// <exception cref="DataFolderInUseException">Another store (in this or another process) has the folder open.</exception>
    public static DuckDbEventStore Open(string dataPath, long? memoryBytes = null, int? threads = null)
    {
        var folder = LockFolder(dataPath);
        try
        {
            return Open(folder, ownsFolder: true, memoryBytes, threads);
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens the store in a data folder <paramref name="folder"/> holds (<see cref="LockFolder"/>). The folder stays held
    /// once the store is closed, until <paramref name="folder"/> is disposed: a command that looks at the folder before
    /// opening the store there, and cleans up after closing it, does both with no other store opened there meanwhile.
    /// </summary>
    /// <exception cref="DataFolderInUseException">A store is already open in it.</exception>
    public static DuckDbEventStore Open(DataFolderLock folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return Open(folder, ownsFolder: false);
    }

    /// <summary>
    /// Takes the data folder's lock (creating the folder and <see cref="LockFileName"/> if needed) without opening the
    /// store: until disposed, no other store (a server, another command) opens there.
    /// </summary>
    /// <exception cref="DataFolderInUseException">Another store (in this or another process) has the folder open.</exception>
    public static DataFolderLock LockFolder(string dataPath)
    {
        dataPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataPath));
        Directory.CreateDirectory(dataPath);

        // In this process by path (a lock file can fail open: some network filesystems, file locking turned off), across
        // processes by the lock file.
        lock (OpenFolders)
        {
            if (!OpenFolders.Add(dataPath))
            {
                throw new DataFolderInUseException(dataPath, "this process already has a store open on it", null);
            }
        }

        try
        {
            // Not deleted on close: another opener could then lock a new file while this one is still held.
            return new DataFolderLock(dataPath, new FileStream(Path.Combine(dataPath, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1));
        }
        catch (Exception e)
        {
            ReleaseFolder(dataPath);
            throw e is IOException and not FileNotFoundException and not DirectoryNotFoundException
                ? new DataFolderInUseException(dataPath, $"its lock file {LockFileName} couldn't be taken: {e.Message}", e)
                : e;
        }
    }

    private static DuckDbEventStore Open(DataFolderLock folder, bool ownsFolder, long? memoryBytes = null, int? threads = null)
    {
        var dataPath = folder.DataPath;
        folder.BeginStore();
        DuckDBConnection? keepAlive = null;
        try
        {
            var settings = new DuckDBConnectionStringBuilder { DataSource = Path.Combine(dataPath, FileName) };
            if (memoryBytes is { } memory)
            {
                settings["memory_limit"] = string.Create(CultureInfo.InvariantCulture, $"{memory}B");
            }

            if (threads is { } count)
            {
                settings["threads"] = count.ToString(CultureInfo.InvariantCulture);
            }

            var connectionString = settings.ConnectionString;
            keepAlive = new DuckDBConnection(connectionString);
            keepAlive.Open();
            using var command = keepAlive.CreateCommand();
            command.CommandText = Schema + SpanSchema + MetricSchema + ProfileSchema + CatalogSchema + ArchiveSchema + RollupSchema + RollupSegmentSchema;
            command.ExecuteNonQuery();

            var upgradedProfileRows = UpgradeHotProfileStacks(keepAlive);
            RemoveUncommittedSegmentFiles(keepAlive, dataPath);
            RemoveUncommittedRollupFiles(keepAlive, dataPath);

            command.CommandText = "SELECT count(*) FROM events";
            var hotRows = Convert.ToInt64(command.ExecuteScalar());
            command.CommandText = "SELECT count(*) FROM spans";
            var hotSpanRows = Convert.ToInt64(command.ExecuteScalar());
            command.CommandText = "SELECT count(*) FROM metric_points";
            var hotMetricRows = Convert.ToInt64(command.ExecuteScalar());
            command.CommandText = "SELECT count(*) FROM profile_samples";
            var hotProfileRows = Convert.ToInt64(command.ExecuteScalar());
            command.CommandText = "SELECT coalesce(sum(stack_size), 0)::BIGINT FROM profile_samples";
            var hotProfileStackBytes = Convert.ToInt64(command.ExecuteScalar());
            var store = new DuckDbEventStore(dataPath, connectionString, keepAlive, folder, ownsFolder, hotRows, hotSpanRows, hotMetricRows, hotProfileRows, hotProfileStackBytes);
            store.UpgradedHotProfileRows = upgradedProfileRows;
            store.LoadArchived();
            return store;
        }
        catch
        {
            try
            {
                keepAlive?.Dispose();
            }
            finally
            {
                folder.EndStore();
            }

            throw;
        }
    }

    public async Task AppendAsync(IReadOnlyList<LogEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0)
        {
            return;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(connection, StagingSchema, cancellationToken);

        using (var appender = connection.CreateAppender("events_staging"))
        {
            foreach (var e in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                appender.CreateRow()
                    .AppendValue(e.Timestamp)
                    .AppendValue(e.IngestedAt)
                    .AppendValue(e.Id)
                    .AppendValue(e.Level)
                    .AppendValue(e.MessageTemplate)
                    .AppendValue(e.Message)
                    .AppendValue(e.TemplateHash)
                    .AppendValue(e.Exception)
                    .AppendValue(e.Service)
                    .AppendValue(e.Environment)
                    .AppendValue(e.TraceId)
                    .AppendValue(e.SpanId)
                    .AppendValue(JsonSerializer.Serialize(e.Attributes))
                    .AppendValue(e.Resource.Keys.ToList())
                    .AppendValue(e.Resource.Values.ToList())
                    .AppendValue(e.ApiKeyId)
                    .AppendValue(e.ErrorGroup)
                    .AppendValue(e.Pattern)
                    .EndRow();
            }
        }

        await ExecuteAsync(connection, MoveStaged, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        Interlocked.Add(ref _hotRows, events.Count);
    }

    /// <summary>
    /// Keyset search over the hot table and the cataloged segments overlapping the time range, newest or oldest first.
    /// </summary>
    /// <remarks>
    /// Reads hot first, then segments in search order (newest first: descending <c>max_ts</c>; oldest first: ascending
    /// <c>min_ts</c>), in batches of 1, 2, 4, ... files. Once the page is full, a segment that lies wholly beyond the page's
    /// last event (newest first: its newest event is older; oldest first: its oldest is newer) can't contribute, and
    /// neither can any after it, so the scan stops: a tail query touches a few segments however much history there is.
    /// Each batch only returns rows up to the page's last timestamp so far. A segment whose bloom sidecar rules out the
    /// filter's message terms is dropped from its batch unread (sidecars load only as batches reach them).
    /// </remarks>
    public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
        RetryScanRaceAsync(() => SearchOnceAsync(search, cancellationToken), cancellationToken);

    private async Task<IReadOnlyList<LogEvent>> SearchOnceAsync(EventSearch search, CancellationToken cancellationToken = default)
    {
        // Entered before the catalog is read: segment files this query lists aren't deleted until it ends.
        using var lease = EnterQuery();
        await using var connection = await OpenConnectionAsync(cancellationToken);

        // One snapshot for catalog + hot: a seal committing in between can't hide or double rows.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var segments = await ListSegmentsToSearchAsync(connection, search, cancellationToken);
        var mayMatch = await BloomCheckAsync(connection, search.Filter, cancellationToken);
        // One now() for the hot table and every segment.
        var now = search.Now ?? DateTimeOffset.UtcNow;
        var tql = search.Filter is null ? null : SqlTranslator.Translate(search.Filter, DuckDbDialect.Instance, now: now);
        var read = search.Filter is not { } filter ? [] : AttributesRead(columns => SqlTranslator.Translate(filter, DuckDbDialect.Instance, columns: columns, now: now));

        var oldestFirst = search.Order == EventOrder.OldestFirst;
        bool Reaches(SegmentFile segment, DateTimeOffset? bound) =>
            bound is not { } b || (oldestFirst ? segment.MinTimestamp <= b : segment.MaxTimestamp >= b);

        var page = await ReadPageAsync(connection, "events", [], search, tql, bound: null, cancellationToken);
        var next = 0;
        for (var batch = 1; next < segments.Count; batch *= 2)
        {
            DateTimeOffset? bound = page.Count == search.Limit ? page[^1].Timestamp : null;
            if (!Reaches(segments[next], bound))
            {
                break;
            }

            // Sorted in search order: the batch ends at the first segment that can't reach the page. Segments the
            // sidecars rule out don't count towards it.
            var take = new List<SegmentFile>(batch);
            while (take.Count < batch && next < segments.Count && Reaches(segments[next], bound))
            {
                var segment = segments[next++];
                if (mayMatch?.Invoke(segment.Path) != false)
                {
                    take.Add(segment);
                }
            }

            if (take.Count == 0)
            {
                break;
            }

            // Archived ones downloaded as their batch reaches them (or left out, for a query that reads none of them).
            take = await FetchAsync(take, cancellationToken);
            if (take.Count == 0)
            {
                continue;
            }
            var source = new QuerySource(read, take);
            var (relation, parameters) = source.Relation(this, hot: false, take);
            var batchTql = source.IsEmpty ? tql : SqlTranslator.Translate(search.Filter!, DuckDbDialect.Instance, columns: source.Column, now: now);
            var rows = await ReadPageAsync(connection, relation, parameters, search, batchTql, bound, cancellationToken);
            page = Merge(page, rows, search.Limit, oldestFirst);
        }

        return page;
    }

    /// <inheritdoc />
    /// <remarks>The newest events, hot or sealed, via <see cref="SearchAsync"/>, so the sample costs one page.</remarks>
    public async Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
        PropertyCatalog.FromEvents(await SearchAsync(new EventSearch { Limit = sampleSize }, cancellationToken));

    /// <summary>
    /// One page of <paramref name="search"/> from <paramref name="source"/>; <paramref name="bound"/> is the last timestamp
    /// the page so far reaches (rows beyond it in search order can't make the page).
    /// </summary>
    private static async Task<List<LogEvent>> ReadPageAsync(
        DuckDBConnection connection, string source, IReadOnlyList<DuckDBParameter> sourceParameters, EventSearch search, SqlFilter? tql,
        DateTimeOffset? bound, CancellationToken cancellationToken)
    {
        var oldestFirst = search.Order == EventOrder.OldestFirst;
        var conditions = new List<string>(5);
        if (search.From is not null)
        {
            conditions.Add("timestamp >= $from");
        }

        if (search.To is not null)
        {
            conditions.Add("timestamp < $to");
        }

        if (search.After is not null)
        {
            // The plain `<=` / `>=` lets DuckDB prune Parquet row groups on timestamp min/max.
            conditions.Add(oldestFirst
                ? "timestamp >= $after_ts AND (timestamp > $after_ts OR id > $after_id)"
                : "timestamp <= $after_ts AND (timestamp < $after_ts OR id < $after_id)");
        }

        if (bound is not null)
        {
            conditions.Add(oldestFirst ? "timestamp <= $bound" : "timestamp >= $bound");
        }

        if (tql is not null)
        {
            conditions.Add(tql.Sql);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM {source}"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + (oldestFirst ? " ORDER BY timestamp, id LIMIT $limit" : " ORDER BY timestamp DESC, id DESC LIMIT $limit");
        command.Parameters.Add(new DuckDBParameter("limit", search.Limit));
        AddTimeParameters(command, search.From, search.To);
        if (search.After is { } after)
        {
            command.Parameters.Add(new DuckDBParameter("after_ts", after.Timestamp));
            command.Parameters.Add(new DuckDBParameter("after_id", after.Id));
        }

        if (bound is not null)
        {
            command.Parameters.Add(new DuckDBParameter("bound", bound.Value));
        }

        foreach (var parameter in tql?.Parameters ?? [])
        {
            command.Parameters.Add(new DuckDBParameter(parameter.Name, parameter.Value));
        }

        foreach (var parameter in sourceParameters)
        {
            command.Parameters.Add(parameter);
        }

        var results = new List<LogEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new LogEvent
            {
                Timestamp = reader.GetFieldValue<DateTimeOffset>(0),
                IngestedAt = reader.GetFieldValue<DateTimeOffset>(1),
                Id = reader.GetGuid(2),
                Level = reader.GetString(3),
                MessageTemplate = reader.GetString(4),
                Message = reader.GetString(5),
                TemplateHash = reader.GetFieldValue<uint>(6),
                Exception = GetNullableString(reader, 7),
                Service = GetNullableString(reader, 8),
                Environment = GetNullableString(reader, 9),
                TraceId = GetNullableString(reader, 10),
                SpanId = GetNullableString(reader, 11),
                Attributes = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.GetString(12))!,
                Resource = reader.GetFieldValue<Dictionary<string, string>>(13),
                ApiKeyId = reader.IsDBNull(14) ? null : reader.GetFieldValue<uint>(14),
                ErrorGroup = GetNullableString(reader, 15),
                Pattern = GetNullableString(reader, 16),
            });
        }

        return results;
    }

    /// <summary>Merges two lists in the same order (oldest or newest first), keeping the first <paramref name="limit"/>.</summary>
    private static List<LogEvent> Merge(List<LogEvent> a, List<LogEvent> b, int limit, bool oldestFirst)
    {
        if (b.Count == 0)
        {
            return a;
        }

        var merged = new List<LogEvent>(Math.Min(limit, a.Count + b.Count));
        int i = 0, j = 0;
        while (merged.Count < limit && (i < a.Count || j < b.Count))
        {
            merged.Add(j == b.Count || (i < a.Count && (oldestFirst ? -NewestFirst(a[i], b[j]) : NewestFirst(a[i], b[j])) <= 0) ? a[i++] : b[j++]);
        }

        return merged;
    }

    /// <summary>
    /// The SQL order <c>timestamp DESC, id DESC</c>. DuckDB orders UUIDs like their text form, as does
    /// <see cref="Guid.CompareTo(Guid)"/> (fields compared as unsigned, most significant first).
    /// </summary>
    private static int NewestFirst(LogEvent x, LogEvent y)
    {
        var byTime = y.Timestamp.CompareTo(x.Timestamp);
        return byTime != 0 ? byTime : y.Id.CompareTo(x.Id);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _keepAlive.Dispose();
            _sealLock.Dispose();
            _rollupLock.Dispose();
            _maintenanceLock.Dispose();
            _snapshotLock.Dispose();
            _reaper.DeleteUnreferenced();
        }
        finally
        {
            // Whatever failed closing, the folder is let go: otherwise nothing in this process could open it again.
            _folder.EndStore();
            if (_ownsFolder)
            {
                _folder.Dispose();
            }
        }
    }

    internal static void ReleaseFolder(string dataPath)
    {
        lock (OpenFolders)
        {
            OpenFolders.Remove(dataPath);
        }
    }

    private async Task<DuckDBConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var connection = new DuckDBConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecuteAsync(DuckDBConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? GetNullableString(DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}

/// <summary>
/// A data folder's lock (<see cref="DuckDbEventStore.LockFileName"/>, and this process's record of it), taken by
/// <see cref="DuckDbEventStore.LockFolder"/>: while it is held, no other store opens there. One store at a time may be
/// opened in it (<see cref="DuckDbEventStore.Open(DataFolderLock)"/>).
/// </summary>
public sealed class DataFolderLock : IDisposable
{
    private readonly FileStream _file;
    private int _store;
    private int _disposed;

    internal DataFolderLock(string dataPath, FileStream file)
    {
        DataPath = dataPath;
        _file = file;
    }

    /// <summary>The data folder's full path.</summary>
    public string DataPath { get; }

    internal void BeginStore()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _store, 1) != 0)
        {
            throw new DataFolderInUseException(DataPath, "a store is already open on it", null);
        }
    }

    internal void EndStore() => Interlocked.Exchange(ref _store, 0);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                _file.Dispose();
            }
            finally
            {
                DuckDbEventStore.ReleaseFolder(DataPath);
            }
        }
    }
}

/// <summary>
/// Another embedded store has the data folder open, in this process or another (e.g. a running server), or its lock
/// file couldn't be taken for another reason (the inner exception says what the system reported).
/// </summary>
public sealed class DataFolderInUseException(string dataPath, string reason, Exception? inner)
    : IOException(
        $"The data folder {dataPath} is already in use by another TellTail store (a running server, or a command on the same folder): {reason}.",
        inner);
