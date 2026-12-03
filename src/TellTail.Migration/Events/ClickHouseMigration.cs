using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using DuckDB.NET.Data;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Migration.Events;

/// <summary>Progress after each copied segment.</summary>
public sealed record EventMigrationProgress(string Signal, string Path, int Done, int Total, long Rows, long Inserted);

/// <summary>A summary of the persisted state, for status displays.</summary>
public sealed record EventMigrationStatus(
    EventMigrationPhase Phase, DateTimeOffset StartedAt, DateTimeOffset? CutOverAt, int SnapshotSegments, int SegmentsCopied, long RowsCopied)
{
    /// <summary>The migration's status in <paramref name="dataPath"/>, or <c>null</c> if none was started.</summary>
    public static EventMigrationStatus? Read(string dataPath) => EventMigrationState.Read(dataPath) is { } state
        ? new EventMigrationStatus(
            state.Phase, state.StartedAt, state.CutOverAt, state.Snapshot.Count, state.Copied.Count, state.Copied.Values.Sum(c => c.Rows))
        : null;
}

/// <summary>Rows of one signal on one UTC day, in each store.</summary>
public sealed record DayCount(string Signal, DateOnly Day, long Embedded, long ClickHouse, long Duplicates)
{
    /// <summary>Rows the embedded store has and ClickHouse doesn't, or rows stored twice.</summary>
    public bool Failed => ClickHouse < Embedded || Duplicates > 0;
}

/// <summary>The migration can't go on; the message says why and what to do (it never quotes the connection string).</summary>
public sealed class EventMigrationException(string message) : Exception(message);

/// <summary>Cutover refused: the per-day counts differ.</summary>
public sealed class VerificationFailedException(IReadOnlyList<DayCount> days)
    : Exception($"Verification failed on {days.Count(d => d.Failed)} day(s); nothing was switched.")
{
    public IReadOnlyList<DayCount> Days { get; } = days;
}

/// <summary>
/// Moves the embedded store's events and spans into ClickHouse:
/// <list type="number">
/// <item><see cref="OpenAsync"/>: creates the ClickHouse schema and, on first run, records the segment files that
/// exist (the snapshot) in <see cref="EventMigrationState"/>. From then on a running embedded server dual-writes:
/// every committed batch also goes to ClickHouse.</item>
/// <item><see cref="BackfillAsync"/>: copies the snapshot's segments (safe while the server runs: it only reads
/// sealed, immutable Parquet files).</item>
/// <item><see cref="CutOverAsync"/>: with the store opened by the caller (server stopped, or the running server with its
/// writes held), seals the hot tables,
/// copies every cataloged segment not copied yet, verifies per-segment and per-day counts, then marks the state cut
/// over, which makes the server use ClickHouse. The embedded files stay as they are.</item>
/// </list>
/// Each segment is copied with a native Parquet insert into a staging table, then moved into the real table minus
/// rows already there (dual-written, or copied before an interruption), so any step can be rerun: a crash mid-segment
/// redoes that segment, nothing is stored twice. A segment's checkpoint is written once its rows are all verified
/// present. One migration at a time per data folder (a lock file).
/// </summary>
public sealed class ClickHouseMigration : IDisposable
{
    private static readonly Signal[] Signals =
    [
        new(
            "events",
            DuckDbEventStore.SegmentsFolder,
            "timestamp",
            "id",
            "toString(id)",
            "timestamp, ingested_at, id, level, message_template, message, template_hash, exception, service, environment, trace_id, span_id, attributes, resource, api_key_id",
            "timestamp DateTime64(6, 'UTC'), ingested_at DateTime64(6, 'UTC'), id FixedString(16), level String, message_template String, " +
            "message String, template_hash UInt32, exception Nullable(String), service Nullable(String), environment Nullable(String), " +
            "trace_id Nullable(String), span_id Nullable(String), attributes String, resource Map(String, String), api_key_id Nullable(UInt32)",
            // DuckDB writes a UUID as its 16 bytes (Parquet UUID type), which ClickHouse doesn't convert by itself.
            new Dictionary<string, string> { ["id"] = "toUUID(UUIDNumToString(id))" }),
        new(
            "spans",
            DuckDbEventStore.SpanSegmentsFolder,
            "start",
            // A span sent twice (client retry) is stored twice, ingested at different times; reads show it once.
            "(trace_id, span_id, ingested_at)",
            "concat(trace_id, '/', span_id, '/', toString(ingested_at))",
            "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, status_message, attributes, events, links, service, environment, resource, ingested_at, api_key_id",
            "trace_id String, span_id String, parent_span_id Nullable(String), name String, kind String, start DateTime64(6, 'UTC'), " +
            "duration_ns Int64, status String, status_message Nullable(String), attributes String, events String, links String, " +
            "service Nullable(String), environment Nullable(String), resource Map(String, String), ingested_at DateTime64(6, 'UTC'), api_key_id Nullable(UInt32)",
            new Dictionary<string, string>()),
    ];

    private readonly string _dataPath;
    private readonly FileStream _lock;
    private readonly ClickHouseClient _client;
    private readonly DuckDBConnection _parquet;
    private EventMigrationState _state;

    private ClickHouseMigration(string dataPath, FileStream @lock, ClickHouseClient client, DuckDBConnection parquet, EventMigrationState state)
    {
        _dataPath = dataPath;
        _lock = @lock;
        _client = client;
        _parquet = parquet;
        _state = state;
    }

    public EventMigrationState State => _state;

    /// <summary>
    /// Starts the migration to <paramref name="connectionString"/> (empty target required) or resumes the one in
    /// progress (<paramref name="connectionString"/> may then be omitted; it must name the same server and database).
    /// </summary>
    /// <exception cref="EventMigrationException">Already cut over, another migration holds the folder, wrong or non-empty target.</exception>
    public static async Task<ClickHouseMigration> OpenAsync(string dataPath, string? connectionString, CancellationToken cancellationToken = default)
    {
        dataPath = Path.GetFullPath(dataPath);
        var lockPath = EventMigrationState.PathIn(dataPath) + ".lock";
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        FileStream @lock;
        try
        {
            @lock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new EventMigrationException("Another migration is running on this data folder.");
        }

        ClickHouseClient? client = null;
        DuckDBConnection? parquet = null;
        try
        {
            var state = EventMigrationState.Read(dataPath);
            if (state?.Phase == EventMigrationPhase.CutOver)
            {
                throw new EventMigrationException("The events were already migrated and the server switched to ClickHouse.");
            }

            if (state is not null && connectionString is not null && !SameTarget(state.ConnectionString, connectionString))
            {
                throw new EventMigrationException(
                    "A migration to another ClickHouse server or database is in progress; finish it, or delete migration/clickhouse.json to start over.");
            }

            connectionString ??= state?.ConnectionString ?? throw new EventMigrationException("No ClickHouse connection string.");
            await ClickHouseSchema.MigrateAsync(new ClickHouseOptions { ConnectionString = connectionString }, cancellationToken);

            // A segment insert can take a while; the default timeout is for queries.
            client = new ClickHouseClient(new ClickHouseClientSettings(connectionString) { Timeout = TimeSpan.FromHours(1) });
            parquet = new DuckDBConnection("DataSource=:memory:");
            await parquet.OpenAsync(cancellationToken);

            if (state is null)
            {
                foreach (var signal in Signals)
                {
                    if (await CountAsync(client, $"SELECT count() FROM {signal.Table}", cancellationToken) > 0)
                    {
                        throw new EventMigrationException($"The ClickHouse database already has {signal.Table}; migrate into an empty one.");
                    }
                }

                // Listed before the state is written, so no file in the snapshot holds a row the server dual-wrote.
                state = new EventMigrationState
                {
                    Phase = EventMigrationPhase.Backfilling,
                    ConnectionString = connectionString,
                    StartedAt = DateTimeOffset.UtcNow,
                    Snapshot = [.. Signals.SelectMany(s => ListSegmentFiles(dataPath, s))],
                };
            }
            else
            {
                // Same target; the credentials may have changed.
                state = state with { ConnectionString = connectionString };
            }

            state.Write(dataPath);
            return new ClickHouseMigration(dataPath, @lock, client, parquet, state);
        }
        catch
        {
            client?.Dispose();
            parquet?.Dispose();
            @lock.Dispose();
            throw;
        }
    }

    /// <summary>Copies the snapshot's segments not copied yet, oldest first. Segments deleted since (retention) are skipped.</summary>
    /// <returns>The number of segments copied by this call.</returns>
    public async Task<int> BackfillAsync(IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var pending = _state.Snapshot.Where(p => !_state.Copied.ContainsKey(p) && File.Exists(Path.Combine(_dataPath, p))).ToList();
        return await CopyAsync(pending, progress, cancellationToken);
    }

    /// <summary>
    /// Copies segments sealed after the migration started (<paramref name="paths"/>, relative, as cataloged) that
    /// aren't copied yet, so a later cutover has less to do. Their rows may have been dual-written: the caller must
    /// make sure no dual-write of rows in them is still in flight (every batch committed before they were listed has
    /// finished writing to ClickHouse), or a row could be stored twice.
    /// </summary>
    /// <returns>The number of segments copied by this call.</returns>
    public Task<int> CatchUpAsync(
        IEnumerable<string> paths, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default) =>
        CopyAsync([.. paths.Where(p => !_state.Copied.ContainsKey(p) && File.Exists(Path.Combine(_dataPath, p)))], progress, cancellationToken);

    /// <summary>
    /// Seals <paramref name="store"/>'s hot tables, copies every cataloged segment not copied yet, verifies, and on
    /// success records the cutover (the server then starts on ClickHouse). Nothing in the embedded folder is deleted.
    /// </summary>
    /// <returns>Per-day counts; days where ClickHouse has more rows (e.g. segments retention deleted after they were copied) only warn.</returns>
    /// <exception cref="VerificationFailedException">Rows missing in ClickHouse, or stored twice.</exception>
    public async Task<IReadOnlyList<DayCount>> CutOverAsync(
        DuckDbEventStore store, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await store.SealAsync(cancellationToken);
        await store.SealSpansAsync(cancellationToken);
        var catalog = new Dictionary<string, IReadOnlyList<SegmentInfo>>
        {
            ["events"] = await store.ListSegmentsAsync(cancellationToken),
            ["spans"] = await store.ListSpanSegmentsAsync(cancellationToken),
        };

        var pending = catalog.Values.SelectMany(c => c).OrderBy(s => s.MinTimestamp).Select(s => s.Path).Where(p => !_state.Copied.ContainsKey(p));
        await CopyAsync([.. pending], progress, cancellationToken);

        // Per segment: the catalog's count is what the copy found in the file and verified present in ClickHouse.
        foreach (var segment in catalog.Values.SelectMany(c => c))
        {
            if (_state.Copied[segment.Path].Rows != segment.Rows)
            {
                throw new EventMigrationException($"Segment {segment.Path} has {segment.Rows} rows in the catalog but {_state.Copied[segment.Path].Rows} were copied.");
            }
        }

        var days = new List<DayCount>();
        foreach (var signal in Signals)
        {
            days.AddRange(await CountDaysAsync(signal, catalog[signal.Name], cancellationToken));
        }

        if (days.Any(d => d.Failed))
        {
            throw new VerificationFailedException(days);
        }

        // Left by interrupted copies (of segments since deleted by retention; others were recopied).
        var ours = _state.Snapshot.Concat(_state.Copied.Keys)
            .Select(p => StagingTable(Signals.Single(s => p.StartsWith(s.Folder + "/", StringComparison.Ordinal)), p)).ToHashSet();
        foreach (var table in (await StagingTablesAsync(cancellationToken)).Where(ours.Contains))
        {
            await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {table}", null, null, cancellationToken);
        }

        _state = _state with { Phase = EventMigrationPhase.CutOver, CutOverAt = DateTimeOffset.UtcNow };
        _state.Write(_dataPath);
        return days;
    }

    public void Dispose()
    {
        _client.Dispose();
        _parquet.Dispose();
        _lock.Dispose();
    }

    private async Task<int> CopyAsync(IReadOnlyList<string> paths, IProgress<EventMigrationProgress>? progress, CancellationToken cancellationToken)
    {
        var copied = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            var signal = Signals.Single(s => path.StartsWith(s.Folder + "/", StringComparison.Ordinal));
            SegmentCheckpoint checkpoint;
            try
            {
                checkpoint = await CopySegmentAsync(signal, path, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException && !File.Exists(Path.Combine(_dataPath, path)))
            {
                // Deleted while listed (opening it, or DuckDB counting its rows, failed): by retention, or replaced by a rewrite the server committed just before the
                // migration started (its rows are in the replacement, copied later). Its staging table is dropped at cutover.
                continue;
            }

            copied++;
            _state = _state with { Copied = new Dictionary<string, SegmentCheckpoint>(_state.Copied) { [path] = checkpoint } };
            _state.Write(_dataPath);
            progress?.Report(new EventMigrationProgress(signal.Name, path, i + 1, paths.Count, checkpoint.Rows, checkpoint.Inserted));
        }

        return copied;
    }

    /// <summary>
    /// Parquet file → staging table (native insert) → rows not already in the table, then checks every staged row is
    /// there exactly once. The staging table is recreated on a retry, so a half-done earlier attempt doesn't matter.
    /// </summary>
    private async Task<SegmentCheckpoint> CopySegmentAsync(Signal signal, string path, CancellationToken cancellationToken)
    {
        var file = Path.Combine(_dataPath, path);
        var staging = StagingTable(signal, path);
        await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {staging}", null, null, cancellationToken);
        await _client.ExecuteNonQueryAsync($"CREATE TABLE {staging} AS {signal.Table}", null, null, cancellationToken);

        var select = string.Join(", ", signal.ColumnList.Select(c => signal.Conversions.TryGetValue(c, out var e) ? $"{e} AS {c}" : c));
        var insert = $"INSERT INTO {staging} ({signal.Columns}) SELECT {select} FROM input({Literal(signal.ParquetStructure)}) FORMAT Parquet";
        await using (var stream = File.OpenRead(file))
        {
            using var response = await _client.PostStreamAsync(insert, stream, isCompressed: false, cancellationToken);
        }

        var fileRows = await CountParquetRowsAsync(file, cancellationToken);
        var staged = await CountAsync(_client, $"SELECT count() FROM {staging}", cancellationToken);
        if (staged != fileRows)
        {
            throw new EventMigrationException($"Segment {path} has {fileRows} rows but ClickHouse read {staged}.");
        }

        var range = $"{signal.Time} BETWEEN (SELECT min({signal.Time}) FROM {staging}) AND (SELECT max({signal.Time}) FROM {staging})";
        var present = $"SELECT count() FROM {signal.Table} WHERE {range} AND {signal.Key} IN (SELECT {signal.Key} FROM {staging})";
        var before = await CountAsync(_client, present, cancellationToken);

        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("fixes", await AttributeFixesAsync(signal, staging, cancellationToken));
        var columns = signal.Columns.Replace(
            "attributes", "if(isValidJSON(attributes), attributes, {fixes:Map(String, String)}[" + signal.FixKey + "]) AS attributes", StringComparison.Ordinal);
        var move =
            $"""
            INSERT INTO {signal.Table} ({signal.Columns})
            SELECT {columns} FROM {staging}
            WHERE {signal.Key} NOT IN (SELECT {signal.Key} FROM {signal.Table} WHERE {range})
            SETTINGS max_partitions_per_insert_block = 0
            """;
        await _client.ExecuteNonQueryAsync(move, parameters, null, cancellationToken);

        var after = await CountAsync(_client, present, cancellationToken);
        if (after != staged)
        {
            throw new EventMigrationException($"Segment {path}: {staged} rows staged but {after} found in ClickHouse after the copy.");
        }

        await _client.ExecuteNonQueryAsync($"DROP TABLE {staging}", null, null, cancellationToken);
        return new SegmentCheckpoint(signal.Name, path, staged, after - before, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Attributes ClickHouse's JSON functions can't parse (an integer beyond 64 bits, a number beyond the double range),
    /// rewritten as the ClickHouse store writes them on ingest, keyed by row. Usually none.
    /// </summary>
    private async Task<Dictionary<string, string>> AttributeFixesAsync(Signal signal, string staging, CancellationToken cancellationToken)
    {
        var fixes = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = await _client.ExecuteReaderAsync(
            $"SELECT {signal.FixKey}, attributes FROM {staging} WHERE NOT isValidJSON(attributes)", null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var attributes = reader.GetString(1);
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(attributes)!;
                fixes[reader.GetString(0)] = ClickHouseEventStore.AttributesJson(parsed);
            }
            catch (JsonException)
            {
                fixes[reader.GetString(0)] = attributes;
            }
        }

        return fixes;
    }

    /// <summary>Per-day rows in the cataloged segments (hot is empty after the seal) and in ClickHouse.</summary>
    private async Task<IEnumerable<DayCount>> CountDaysAsync(Signal signal, IReadOnlyList<SegmentInfo> segments, CancellationToken cancellationToken)
    {
        var embedded = new Dictionary<DateOnly, (long Rows, long Unique)>();
        if (segments.Count > 0)
        {
            await using var command = _parquet.CreateCommand();
            var files = string.Join(", ", segments.Select(s => Literal(Path.Combine(_dataPath, s.Path))));
            command.CommandText =
                $"SELECT CAST(timezone('UTC', {signal.Time}) AS DATE), count(*), count(DISTINCT {signal.Key}) FROM read_parquet([{files}]) GROUP BY 1";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                embedded[reader.GetFieldValue<DateOnly>(0)] = (reader.GetInt64(1), reader.GetInt64(2));
            }
        }

        var clickHouse = new Dictionary<DateOnly, (long Rows, long Unique)>();
        using (var reader = await _client.ExecuteReaderAsync(
            $"SELECT toString(toDate({signal.Time})), count(), uniqExact({signal.Key}) FROM {signal.Table} GROUP BY 1", null, null, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                clickHouse[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = (
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
            }
        }

        return embedded.Keys.Union(clickHouse.Keys).Order().Select(day =>
        {
            // A span can be stored twice in the embedded store too (sent twice in one request); only extra copies count.
            var (rows, unique) = clickHouse.GetValueOrDefault(day);
            var (source, sourceUnique) = embedded.GetValueOrDefault(day);
            return new DayCount(signal.Name, day, source, rows, Math.Max(0, (rows - unique) - (source - sourceUnique)));
        });
    }

    private async Task<long> CountParquetRowsAsync(string file, CancellationToken cancellationToken)
    {
        await using var command = _parquet.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM read_parquet({Literal(file)})";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private async Task<List<string>> StagingTablesAsync(CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("prefix", "migration_");
        var tables = new List<string>();
        using var reader = await _client.ExecuteReaderAsync(
            "SELECT name FROM system.tables WHERE database = currentDatabase() AND startsWith(name, {prefix:String})", parameters, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            if (name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                tables.Add(name);
            }
        }

        return tables;
    }

    private static async Task<long> CountAsync(ClickHouseClient client, string sql, CancellationToken cancellationToken) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, null, null, cancellationToken), CultureInfo.InvariantCulture);

    /// <summary>The signal's segment files on disk, relative to the data folder, oldest first (names are UUIDv7).</summary>
    private static IEnumerable<string> ListSegmentFiles(string dataPath, Signal signal)
    {
        var folder = Path.Combine(dataPath, signal.Folder);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "seg-*.parquet", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(dataPath, f).Replace('\\', '/'))
                .OrderBy(Path.GetFileName, StringComparer.Ordinal)
            : [];
    }

    private static string StagingTable(Signal signal, string path) =>
        $"migration_{signal.Name}_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32]}";

    private static bool SameTarget(string a, string b)
    {
        var x = new ClickHouseClientSettings(a);
        var y = new ClickHouseClientSettings(b);
        return string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase) && x.Port == y.Port && x.Database == y.Database;
    }

    private static string Literal(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    /// <param name="Key">Identifies a row: dedupes the copy against rows already there.</param>
    /// <param name="FixKey">The key as text, for attribute fixes.</param>
    /// <param name="ParquetStructure">The segment file's columns as ClickHouse reads them.</param>
    private sealed record Signal(
        string Name, string Folder, string Time, string Key, string FixKey, string Columns, string ParquetStructure,
        IReadOnlyDictionary<string, string> Conversions)
    {
        public string Table => Name;

        public string[] ColumnList { get; } = Columns.Split(", ");
    }
}
