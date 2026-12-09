using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using DuckDB.NET.Data;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Migration.Events;

/// <summary>Progress after each copied segment.</summary>
/// <param name="UnknownFrames">Profile frame ids with no name anywhere, copied as <c>&lt;unknown frame …&gt;</c> (<see cref="UnknownFrameNames.Placeholder"/>).</param>
public sealed record EventMigrationProgress(string Signal, string Path, int Done, int Total, long Rows, long Inserted, int UnknownFrames = 0);

/// <summary>What the copy does with a profile segment's frame ids whose names are lost (its frames file lost, and no other has them).</summary>
public enum UnknownFrameNames
{
    /// <summary>Stop at the segment with an error naming its frames file (<see cref="LostFrameNamesException"/>).</summary>
    Fail,

    /// <summary>Copy the frames as <c>&lt;unknown frame xxxxxxxxxxxxxxxx&gt;</c> (the id in hex), as embedded reads show them.</summary>
    Placeholder,
}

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
public class EventMigrationException(string message) : Exception(message);

/// <summary>
/// A profile segment's frames file is lost and some of its frame ids are named nowhere else: the message names the file
/// and the way out (<see cref="UnknownFrameNames.Placeholder"/>).
/// </summary>
public sealed class LostFrameNamesException(string message, string framesFile) : EventMigrationException(message)
{
    /// <summary>The frames file (full path).</summary>
    public string FramesFile { get; } = framesFile;
}

/// <summary>
/// ClickHouse's rows per day, counted by <see cref="ClickHouseMigration.PrepareCutOverAsync"/> once <see cref="Segments"/>
/// were copied. The cutover reuses them for every day no segment sealed since touches.
/// </summary>
public sealed class CutOverBaseline
{
    internal CutOverBaseline(IReadOnlySet<string> segments, IReadOnlyDictionary<string, Dictionary<DateOnly, (long Rows, long Unique)>> clickHouse)
    {
        Segments = segments;
        ClickHouse = clickHouse;
    }

    public IReadOnlySet<string> Segments { get; }

    internal IReadOnlyDictionary<string, Dictionary<DateOnly, (long Rows, long Unique)>> ClickHouse { get; }
}

/// <summary>Cutover refused: the per-day counts differ.</summary>
public sealed class VerificationFailedException(IReadOnlyList<DayCount> days)
    : Exception($"Verification failed on {days.Count(d => d.Failed)} day(s); nothing was switched.")
{
    public IReadOnlyList<DayCount> Days { get; } = days;
}

/// <summary>
/// Moves the embedded store's events, spans, metric data points and profile samples into ClickHouse:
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
/// redoes that segment, nothing is stored twice. ClickHouse keeps running a query whose client went away (shutdown,
/// timeout), so a segment's inserts have fixed query ids, and a redo first stops any still running. A segment's
/// checkpoint is written once its rows are all verified present. One migration at a time per data folder (a lock file).
/// </summary>
public sealed class ClickHouseMigration : IDisposable
{
    private static readonly Signal[] Signals =
    [
        new(
            "events",
            DuckDbEventStore.SegmentsFolder,
            "timestamp",
            // Ingest gives every event an id of its own (UUIDv7): two rows with one id are copies of one row, which the key
            // needs nothing more to tell apart. (So no hash of the rest: dual-written events' attributes needn't be the
            // segment's text.)
            "id",
            "timestamp, ingested_at, id, level, message_template, message, template_hash, exception, service, environment, trace_id, span_id, attributes, resource, api_key_id, error_group, pattern",
            "timestamp DateTime64(6, 'UTC'), ingested_at DateTime64(6, 'UTC'), id FixedString(16), level String, message_template String, " +
            "message String, template_hash UInt32, exception Nullable(String), service Nullable(String), environment Nullable(String), " +
            "trace_id Nullable(String), span_id Nullable(String), attributes String, resource Map(String, String), api_key_id Nullable(UInt32), " +
            "error_group Nullable(String), pattern Nullable(String)",
            // DuckDB writes a UUID as its 16 bytes (Parquet UUID type), which ClickHouse doesn't convert by itself.
            new Dictionary<string, string> { ["id"] = "toUUID(UUIDNumToString(id))" },
            // Segments written before error grouping (SegmentInfo.Format 0) have neither error_group nor pattern; those
            // written before log patterns (format 1) have no pattern.
            ["error_group", "pattern"],
            HashRest: false),
        new(
            "spans",
            DuckDbEventStore.SpanSegmentsFolder,
            "start",
            // A span sent twice (client retry) is stored twice, ingested at different times; reads show it once. Copies
            // ingested at the same instant (two requests in one microsecond) differ in some other column, or are the same
            // row: the key's hash of the rest tells them apart (#320).
            "trace_id, span_id, ingested_at",
            "trace_id, span_id, parent_span_id, name, kind, start, duration_ns, status, status_message, attributes, events, links, service, environment, resource, ingested_at, api_key_id, error_group",
            "trace_id String, span_id String, parent_span_id Nullable(String), name String, kind String, start DateTime64(6, 'UTC'), " +
            "duration_ns Int64, status String, status_message Nullable(String), attributes String, events String, links String, " +
            "service Nullable(String), environment Nullable(String), resource Map(String, String), ingested_at DateTime64(6, 'UTC'), api_key_id Nullable(UInt32), " +
            "error_group Nullable(String)",
            new Dictionary<string, string>(),
            ["error_group"]),
        new(
            "metric_points",
            DuckDbEventStore.MetricSegmentsFolder,
            "timestamp",
            // Like spans: a point sent twice is stored twice, ingested at different times (or at the same, told apart by
            // the rest).
            "series_id, timestamp, ingested_at",
            "timestamp, start_time, name, description, unit, type, temporality, monotonic, series_id, value, hist_count, hist_sum, hist_min, hist_max, " +
            "bounds, bucket_counts, service, environment, attributes, resource, scope_name, scope_version, ingested_at, api_key_id",
            "timestamp DateTime64(6, 'UTC'), start_time DateTime64(6, 'UTC'), name String, description Nullable(String), unit Nullable(String), " +
            "type String, temporality String, monotonic Bool, series_id UInt64, value Nullable(Float64), hist_count Nullable(Int64), " +
            "hist_sum Nullable(Float64), hist_min Nullable(Float64), hist_max Nullable(Float64), bounds Array(Float64), bucket_counts Array(Int64), " +
            "service Nullable(String), environment Nullable(String), attributes String, resource Map(String, String), scope_name Nullable(String), " +
            "scope_version Nullable(String), ingested_at DateTime64(6, 'UTC'), api_key_id Nullable(UInt32)",
            new Dictionary<string, string>(),
            []),
        new(
            "profile_samples",
            DuckDbEventStore.ProfileSegmentsFolder,
            "timestamp",
            // One distinct stack, label set and trace link of one profile per row; a profile sent twice is stored twice, ingested at
            // different times. Labels are as stored: ingest merges rows that applied properties or redaction make the same
            // (ProfileSample.Merge), so no two rows of a profile share this key. Its start is in it too: two OTLP profiles may be sent
            // with the same profile_id. The stack and its size come from stack_id (a hash of its names), so the rest's hash
            // leaves them out (and the stack's type differs between segment formats).
            "profile_id, timestamp, profile_type, unit, stack_id, coalesce(trace_id, ''), coalesce(span_id, ''), labels, ingested_at",
            "timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels, resource, profile_id, ingested_at, api_key_id",
            "timestamp DateTime64(6, 'UTC'), end_time DateTime64(6, 'UTC'), service Nullable(String), environment Nullable(String), " +
            "profile_type String, unit String, stack_id UInt64, stack Array(String), stack_size UInt32, value Int64, trace_id Nullable(String), span_id Nullable(String), " +
            "labels String, resource Map(String, String), profile_id String, ingested_at DateTime64(6, 'UTC'), api_key_id Nullable(UInt32)",
            new Dictionary<string, string>(),
            [],
            Derived: ["stack", "stack_size"]),
    ];

    /// <summary>
    /// The version of the row identity the checkpoints' distinct counts (<see cref="SegmentDay.Unique"/>) were made with:
    /// 0 before #320 (the light key alone); 2 with the hash of the rest, of attributes as the copy writes them, less the
    /// rows an earlier segment holds too (#320). A checkpoint of another version is counted again from its file.
    /// </summary>
    internal const int KeyVersion = 2;

    /// <summary>How long a redo waits for an earlier copy of its segment to stop in ClickHouse.</summary>
    private static readonly TimeSpan LeftoverTimeout = TimeSpan.FromSeconds(60);

    private readonly string _dataPath;
    private readonly string _database;
    private readonly FileStream _lock;
    private readonly ClickHouseClient _client;
    private readonly DuckDBConnection _parquet;
    private EventMigrationState _state;

    private ClickHouseMigration(string dataPath, FileStream @lock, ClickHouseClient client, DuckDBConnection parquet, EventMigrationState state)
    {
        _dataPath = dataPath;
        _database = new ClickHouseClientSettings(state.ConnectionString).Database;
        _lock = @lock;
        _client = client;
        _parquet = parquet;
        _state = state;
    }

    public EventMigrationState State => _state;

    /// <summary>
    /// What the copies of this instance do with profile frame ids whose names are lost: by default they fail at the
    /// segment (<see cref="LostFrameNamesException"/>). The choice is the caller's for each run; it isn't saved.
    /// </summary>
    public UnknownFrameNames UnknownFrames { get; set; }

    /// <summary>
    /// Past this many bytes, the per-day count of ClickHouse's rows spills its aggregation by light key (one per row of the
    /// days counted, to find those that repeat) to disk. Settable so tests measure it.
    /// </summary>
    internal long CountSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>Tests: called with a segment's path once its rows are moved, before they are verified (a throw stands for a crash).</summary>
    internal Action<string>? Moved { get; set; }

    /// <summary>
    /// The hot table's names of the given frame ids, when the embedded store is open in this process (the server's
    /// wizard): where the copy also looks for names a lost frames file held, after the other frames files. Only a copy
    /// before the cutover can find any there: <see cref="CutOverAsync"/> seals the hot table first (the names move to
    /// the new segment's frames file, where the folder search finds them), and a command-line run can't open it at all
    /// while the server runs.
    /// </summary>
    public Func<IReadOnlyCollection<ulong>, CancellationToken, Task<IReadOnlyDictionary<ulong, string>>>? HotFrameNames { get; set; }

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
    /// The part of a cutover that needn't hold ingest: copies <paramref name="paths"/> as <see cref="CatchUpAsync"/>
    /// does (same precondition), adds per-day counts to older checkpoints (and counts again those made with another row
    /// identity, <see cref="KeyVersion"/>), then counts ClickHouse's rows per day.
    /// Passed to <see cref="CutOverAsync"/>, which then recounts only the days of segments sealed since.
    /// </summary>
    public async Task<CutOverBaseline> PrepareCutOverAsync(
        IReadOnlyList<string> paths, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await CatchUpAsync(paths, progress, cancellationToken);
        foreach (var path in _state.Copied.Where(c => c.Value.CurrentDays is null && File.Exists(Path.Combine(_dataPath, c.Key))).Select(c => c.Key).ToList())
        {
            await RecountAsync(path, cancellationToken);
        }

        var clickHouse = new Dictionary<string, Dictionary<DateOnly, (long Rows, long Unique)>>();
        foreach (var signal in Signals)
        {
            clickHouse[signal.Name] = await CountClickHouseDaysAsync(signal, null, cancellationToken);
        }

        return new CutOverBaseline(paths.Where(_state.Copied.ContainsKey).ToHashSet(StringComparer.Ordinal), clickHouse);
    }

    /// <summary>
    /// Seals <paramref name="store"/>'s hot tables, copies every cataloged segment not copied yet, verifies, and on
    /// success records the cutover (the server then starts on ClickHouse). Nothing in the embedded folder is deleted.
    /// The embedded side of the per-day check comes from the checkpoints; with a <paramref name="baseline"/>, so does
    /// ClickHouse's for days no segment outside it touches. A segment's rows change ClickHouse only on its own days
    /// (copied, or dual-written before it was sealed), and every committed row is in a segment once sealed here.
    /// </summary>
    /// <returns>Per-day counts; days where ClickHouse has more rows (e.g. segments retention deleted after they were copied) only warn.</returns>
    /// <exception cref="VerificationFailedException">Rows missing in ClickHouse, or stored twice.</exception>
    public async Task<IReadOnlyList<DayCount>> CutOverAsync(
        DuckDbEventStore store, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default,
        CutOverBaseline? baseline = null)
    {
        await store.SealAsync(cancellationToken);
        await store.SealSpansAsync(cancellationToken);
        await store.SealMetricsAsync(cancellationToken);
        await store.SealProfilesAsync(cancellationToken);
        var catalog = new Dictionary<string, IReadOnlyList<SegmentInfo>>
        {
            ["events"] = await store.ListSegmentsAsync(cancellationToken),
            ["spans"] = await store.ListSpanSegmentsAsync(cancellationToken),
            ["metric_points"] = await store.ListMetricSegmentsAsync(cancellationToken),
            ["profile_samples"] = await store.ListProfileSegmentsAsync(cancellationToken),
        };

        // Only local segment files are copied: an archived segment's rows would be missing.
        if (catalog.Values.SelectMany(c => c).Count(s => s.ArchiveKey is not null) is > 0 and var archived)
        {
            throw new EventMigrationException($"{archived} segments are archived in object storage; the migration copies local segment files only.");
        }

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
            var segments = catalog[signal.Name];
            var embedded = await CountEmbeddedDaysAsync(segments, cancellationToken);
            var since = segments.Where(s => baseline?.Segments.Contains(s.Path) != true).Select(s => _state.Copied[s.Path].CurrentDays).ToList();
            Dictionary<DateOnly, (long Rows, long Unique)> clickHouse;
            if (baseline is null || since.Any(d => d is null))
            {
                clickHouse = await CountClickHouseDaysAsync(signal, null, cancellationToken);
            }
            else
            {
                var recount = since.SelectMany(d => d!).Select(d => d.Day).ToHashSet();
                clickHouse = new Dictionary<DateOnly, (long Rows, long Unique)>(baseline.ClickHouse[signal.Name]);
                if (recount.Count > 0)
                {
                    var recounted = await CountClickHouseDaysAsync(signal, recount, cancellationToken);
                    foreach (var day in recount)
                    {
                        clickHouse[day] = recounted.GetValueOrDefault(day);
                    }
                }
            }

            days.AddRange(Compare(signal, embedded, clickHouse));
        }

        if (days.Any(d => d.Failed))
        {
            throw new VerificationFailedException(days);
        }

        // Left by interrupted copies (of segments since deleted by retention; others were recopied).
        var ours = _state.Snapshot.Concat(_state.Copied.Keys)
            .Select(p => StagingTable(Signals.Single(s => p.StartsWith(s.Folder + "/", StringComparison.Ordinal)), p))
            .SelectMany(t => new[] { t, FixedTable(t), EarlierTable(t), EarlierTable(t) + "_new" }).ToHashSet();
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

    private async Task<int> CopyAsync(
        IReadOnlyList<string> paths, IProgress<EventMigrationProgress>? progress, CancellationToken cancellationToken)
    {
        var copied = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            var path = paths[i];
            var signal = Signals.Single(s => path.StartsWith(s.Folder + "/", StringComparison.Ordinal));
            SegmentCheckpoint checkpoint;
            int unknownFrames;
            try
            {
                (checkpoint, unknownFrames) = await CopySegmentAsync(signal, path, cancellationToken);
            }
            catch (Exception e) when (e is not OperationCanceledException && !File.Exists(Path.Combine(_dataPath, path)))
            {
                // Deleted while listed (opening it, or DuckDB counting its rows, failed): by retention, or replaced by a rewrite the server committed just before the
                // migration started (its rows are in the replacement, copied later). Its staging table is dropped at cutover.
                // A profile segment's frames file is deleted only after its segment file (SegmentFileReaper), so one missing
                // beside its segment file is lost: its names are looked up elsewhere, and if some are named nowhere, it fails
                // the copy (LostFrameNamesException) unless UnknownFrames says placeholders.
                continue;
            }

            copied++;
            _state = _state with { Copied = new Dictionary<string, SegmentCheckpoint>(_state.Copied) { [path] = checkpoint } };
            _state.Write(_dataPath);
            // Kept until now: a redo before the checkpoint was written needs it (EarlierCopiesAsync).
            await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {EarlierTable(StagingTable(signal, path))}", null, null, cancellationToken);
            progress?.Report(new EventMigrationProgress(signal.Name, path, i + 1, paths.Count, checkpoint.Rows, checkpoint.Inserted, unknownFrames));
        }

        return copied;
    }

    /// <summary>
    /// Parquet file → staging table (native insert) → rows not already in the table, then checks every staged row is
    /// there exactly once. The staging table is recreated on a retry, so a half-done earlier attempt doesn't matter,
    /// once it has stopped (<see cref="StopEarlierCopyAsync"/>).
    /// </summary>
    private async Task<(SegmentCheckpoint Checkpoint, int UnknownFrames)> CopySegmentAsync(Signal signal, string path, CancellationToken cancellationToken)
    {
        var file = Path.Combine(_dataPath, path);
        var staging = StagingTable(signal, path);
        var queryId = $"telltail-migration:{_database}:{staging}:";
        await StopEarlierCopyAsync(queryId, path, cancellationToken);
        await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {staging}", null, null, cancellationToken);
        await _client.ExecuteNonQueryAsync($"CREATE TABLE {staging} AS {signal.Table}", null, null, cancellationToken);

        await CheckColumnsAsync(signal, path, file, cancellationToken);
        var select = string.Join(", ", signal.ColumnList.Select(c => signal.Conversions.TryGetValue(c, out var e) ? $"{e} AS {c}" : c));
        var insert = $"INSERT INTO {staging} ({signal.Columns}) SELECT {select} FROM input({Literal(signal.ParquetStructure)}) FORMAT Parquet";

        // Profile segments store stacks as frame ids with the names in a frames file beside them; ClickHouse stores the
        // names (as LowCardinality, its own dictionary), so the file sent has them put back. Older files hold names already.
        // A lost frames file's names are looked up in the other frames files and the hot table (HotFrameNames; ids are
        // hashes of names).
        var named = signal.Table == "profile_samples" ? Path.Combine(Path.GetDirectoryName(EventMigrationState.PathIn(_dataPath))!, staging + ".parquet") : null;
        var unknownFrames = 0;
        try
        {
            if (named is not null)
            {
                var lost = new LostFrameNames(
                    Path.Combine(_dataPath, DuckDbEventStore.ProfileSegmentsFolder), HotFrameNames, UnknownFrames == UnknownFrameNames.Placeholder);
                try
                {
                    var written = await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(_parquet, file, named, lost, cancellationToken);
                    unknownFrames = written ?? 0;
                    named = written is null ? null : named;
                }
                catch (MissingFrameNamesException e)
                {
                    // A command-line run can't read the hot table while the server runs; the server's next seal moves its
                    // names into a frames file, where a later run finds them.
                    var hot = HotFrameNames is null
                        ? " This run didn't search the hot table (the server holds it): running it again after the server's next seal may find more."
                        : "";
                    throw new LostFrameNamesException(
                        $"{e.Message}{hot} Restore {e.FramesFile} from a backup of the data folder, or copy the segment with those frames " +
                        "named <unknown frame …>, as reads show them: run migrate events with --unknown-frames placeholder, or Resume " +
                        "with placeholders in Settings › Storage.",
                        e.FramesFile);
                }
            }

            await using var stream = File.OpenRead(named ?? file);
            using var response = await _client.PostStreamAsync(insert, stream, isCompressed: false, cancellationToken, new QueryOptions
            {
                QueryId = queryId + "load",
                // Segments written before a column existed (SegmentInfo.Format) don't have it: it reads NULL. Only the
                // signal's MayBeMissing columns can be (CheckColumnsAsync), so nothing else is silently left NULL.
                CustomSettings = new Dictionary<string, object> { ["input_format_parquet_allow_missing_columns"] = 1 },
            });
        }
        finally
        {
            if (named is not null)
            {
                File.Delete(named);
            }
        }

        var fileRows = await CountParquetRowsAsync(file, cancellationToken);
        var staged = await CountAsync(_client, $"SELECT count() FROM {staging}", cancellationToken);
        if (staged != fileRows)
        {
            throw new EventMigrationException($"Segment {path} has {fileRows} rows but ClickHouse read {staged}.");
        }

        // The table's rows the staged ones may be: in the staged range, with a staged row's light key, so ClickHouse reads
        // the key's heavy columns (attributes, events...) only for those (PREWHERE on the light key's columns).
        var range = $"{signal.Time} BETWEEN (SELECT min({signal.Time}) FROM {staging}) AND (SELECT max({signal.Time}) FROM {staging})";
        var candidates = signal.Rest.Count == 0 ? range : $"{range} AND {signal.LightKey} IN (SELECT {signal.LightKey} FROM {staging})";
        // Attributes ClickHouse can't parse are rewritten in the staging table, as ClickHouse stores them on ingest, so a
        // staged row's key is that of the row the table holds (dual-written, or copied before), and the queries below
        // need no parameter (one inside a window's partition or a joined subquery wasn't set, #320).
        var fixes = await AttributeFixesAsync(signal, staging, cancellationToken);
        if (fixes.Count > 0)
        {
            await FixAttributesAsync(signal, path, staging, fixes, queryId, cancellationToken);
        }

        // Every copy of a row is copied, so ClickHouse ends with as many copies of each as the segments hold (#320). Of a
        // snapshot segment's rows, the table's copies before its first move are other segments' (no dual-written row is
        // in it): kept in a table of their own (EarlierCopiesAsync) until its checkpoint is written, so a redo adds only
        // what an interrupted move didn't. A later segment's rows (and events, whose ids are their own) may have been
        // dual-written: the table's copies count as the segment's own, and one alike in every column to an earlier
        // segment's is taken as copied (the cutover then finds it missing).
        var earlier = signal.HashRest && _state.Snapshot.Contains(path) ? await EarlierCopiesAsync(signal, staging, candidates, queryId, cancellationToken) : null;
        var present = $"SELECT count() FROM {signal.Table} WHERE {candidates} AND {signal.Key} IN (SELECT {signal.Key} FROM {staging})";
        var before = await CountAsync(_client, present, cancellationToken);

        // A row of the segment whose key it holds once and the table held none of before (most of them): copied unless
        // the table has it. One it holds more than once, or that an earlier segment holds too: as many of its copies as
        // the table is short of, numbered within the segment.
        var repeated = $"SELECT {signal.Key} FROM {staging} GROUP BY {signal.Key} HAVING count() > 1";
        var several = earlier is null ? repeated : $"{repeated} UNION ALL SELECT e_key FROM {earlier}";
        var copies = await CountAsync(_client, $"SELECT count() FROM ({several})", cancellationToken) > 0;
        var move =
            $"""
            INSERT INTO {signal.Table} ({signal.Columns})
            SELECT {signal.Columns} FROM {staging}
            WHERE {signal.Key} NOT IN (SELECT {signal.Key} FROM {signal.Table} WHERE {candidates}){(copies ? $" AND {signal.Key} NOT IN ({several})" : "")}
            SETTINGS max_partitions_per_insert_block = 0
            """;
        await _client.ExecuteNonQueryAsync(move, null, new QueryOptions { QueryId = queryId + "move" }, cancellationToken);
        if (copies)
        {
            var moveCopies =
                $"""
                INSERT INTO {signal.Table} ({signal.Columns})
                SELECT {signal.Columns} FROM (
                    SELECT *, sipHash128({signal.Key}) AS m_key, row_number() OVER (PARTITION BY {signal.Key}) AS m_copy
                    FROM {staging} WHERE {signal.Key} IN ({several})
                ) AS m
                LEFT JOIN (
                    SELECT sipHash128({signal.Key}) AS t_key, count() AS t_count FROM {signal.Table}
                    WHERE {candidates} AND {signal.Key} IN ({several}) GROUP BY t_key
                ) AS t ON m.m_key = t.t_key
                {(earlier is null ? "" : $"LEFT JOIN (SELECT sipHash128(e_key) AS e_hash, e_count FROM {earlier}) AS e ON m.m_key = e.e_hash")}
                WHERE m.m_copy + {(earlier is null ? "0" : "e.e_count")} > t.t_count
                SETTINGS max_partitions_per_insert_block = 0, join_use_nulls = 0
                """;
            await _client.ExecuteNonQueryAsync(moveCopies, null, new QueryOptions { QueryId = queryId + "copies" }, cancellationToken);
        }

        Moved?.Invoke(path);

        var expected = staged + (earlier is null ? 0 : await CountAsync(_client, $"SELECT sum(e_count) FROM {earlier}", cancellationToken));
        var after = await CountAsync(_client, present, cancellationToken);
        if (after != expected)
        {
            throw new EventMigrationException($"Segment {path}: {staged} rows staged, {expected - staged} copies of them already in ClickHouse from other segments, but {after} found in ClickHouse after the copy.");
        }

        // Its rows per day, and distinct rows as ClickHouse tells them apart (attributes as the copy writes them), less
        // those an earlier segment holds: the cutover adds the segments' up.
        var days = new Dictionary<DateOnly, (long Rows, long Unique)>();
        var day = $"toString(toDate({signal.Time}))";
        using (var reader = await _client.ExecuteReaderAsync(
            $"SELECT {day} AS d, count(), uniqExact({signal.Key}) FROM {staging} GROUP BY d", null, null, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                days[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = (
                    Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
            }
        }

        if (earlier is not null)
        {
            using var reader = await _client.ExecuteReaderAsync($"SELECT e_day, count() FROM {earlier} GROUP BY e_day", null, null, cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var shared = DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
                var (rows, unique) = days[shared];
                days[shared] = (rows, unique - Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture));
            }
        }

        await _client.ExecuteNonQueryAsync($"DROP TABLE {staging}", null, null, cancellationToken);
        return (new SegmentCheckpoint(
            signal.Name, path, staged, after - before, DateTimeOffset.UtcNow, [.. days.OrderBy(d => d.Key).Select(d => new SegmentDay(d.Key, d.Value.Rows, d.Value.Unique))], KeyVersion),
            unknownFrames);
    }

    /// <summary>
    /// Rewrites the staged rows' attributes ClickHouse can't parse as JSON (<see cref="AttributeFixesAsync"/>, keyed by
    /// the text read): into a table beside the staging table, which then takes its place. A text the parameter didn't
    /// carry as it is would be stored empty, so the copy stops instead.
    /// </summary>
    private async Task FixAttributesAsync(
        Signal signal, string path, string staging, Dictionary<string, string> fixes, string queryId, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("fixes", fixes);
        var unmatched = $"SELECT count() FROM {staging} WHERE NOT isValidJSON(attributes) AND NOT mapContains({{fixes:Map(String, String)}}, attributes)";
        if (await CountAsync(_client, unmatched, cancellationToken, parameters) is > 0 and var count)
        {
            throw new EventMigrationException($"Segment {path}: {count} rows' attributes ClickHouse can't parse as JSON weren't matched to their rewrite.");
        }

        var fixedTable = FixedTable(staging);
        await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {fixedTable}", null, null, cancellationToken);
        await _client.ExecuteNonQueryAsync($"CREATE TABLE {fixedTable} AS {signal.Table}", null, null, cancellationToken);
        var columns = signal.Columns.Replace("attributes", Signal.FixedAttributes + " AS attributes", StringComparison.Ordinal);
        await _client.ExecuteNonQueryAsync(
            $"INSERT INTO {fixedTable} ({signal.Columns}) SELECT {columns} FROM {staging} SETTINGS max_partitions_per_insert_block = 0",
            parameters, new QueryOptions { QueryId = queryId + "fix" }, cancellationToken);
        await _client.ExecuteNonQueryAsync($"DROP TABLE {staging}", null, null, cancellationToken);
        await _client.ExecuteNonQueryAsync($"RENAME TABLE {fixedTable} TO {staging}", null, null, cancellationToken);
    }

    /// <summary>
    /// The table's copies of a snapshot segment's rows before its first move (<see cref="EarlierTable"/>: key, count and
    /// day of each), made once: a redo reuses it, so the rows an interrupted move added aren't taken for another
    /// segment's. Filled under another name and renamed, so it is whole or missing.
    /// </summary>
    private async Task<string> EarlierCopiesAsync(
        Signal signal, string staging, string candidates, string queryId, CancellationToken cancellationToken)
    {
        var earlier = EarlierTable(staging);
        if (await CountAsync(_client, $"EXISTS TABLE {earlier}", cancellationToken) == 1)
        {
            return earlier;
        }

        await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {earlier}_new", null, null, cancellationToken);
        await _client.ExecuteNonQueryAsync(
            $"CREATE TABLE {earlier}_new ENGINE = MergeTree ORDER BY tuple() AS SELECT {signal.Key} AS e_key, toUInt64(0) AS e_count, '' AS e_day FROM {signal.Table} WHERE 0",
            null, null, cancellationToken);
        await _client.ExecuteNonQueryAsync(
            $"""
            INSERT INTO {earlier}_new
            SELECT {signal.Key} AS e_key, count() AS e_count, toString(toDate(any({signal.Time}))) AS e_day FROM {signal.Table}
            WHERE {candidates} AND {signal.Key} IN (SELECT {signal.Key} FROM {staging}) GROUP BY e_key
            """,
            null, new QueryOptions { QueryId = queryId + "earlier" }, cancellationToken);
        await _client.ExecuteNonQueryAsync($"RENAME TABLE {earlier}_new TO {earlier}", null, null, cancellationToken);
        return earlier;
    }

    // DuckDB's count of a segment file's rows.
    private async Task<long> CountParquetRowsAsync(string file, CancellationToken cancellationToken)
    {
        await using var command = _parquet.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM read_parquet({Literal(file)})";
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Stops an earlier copy of the segment that is still running in ClickHouse (its inserts' ids start with
    /// <paramref name="queryId"/>): it would insert alongside the redo, which can't see its rows yet, so they'd be stored twice.
    /// </summary>
    private async Task StopEarlierCopyAsync(string queryId, string path, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("prefix", queryId);
        const string Running = "SELECT count() FROM system.processes WHERE startsWith(query_id, {prefix:String})";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LeftoverTimeout);
        try
        {
            if (await CountAsync(_client, Running, timeout.Token, parameters) == 0)
            {
                return;
            }

            // Outside any session: a session busy with the query would refuse the kill.
            await _client.ExecuteNonQueryAsync(
                "KILL QUERY WHERE startsWith(query_id, {prefix:String}) ASYNC", parameters, new QueryOptions { UseSession = false }, timeout.Token);
            while (await CountAsync(_client, Running, timeout.Token, parameters) > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EventMigrationException($"An earlier copy of segment {path} is still running in ClickHouse and won't stop; try again later.");
        }
    }

    /// <summary>
    /// Attributes ClickHouse's JSON functions can't parse (an integer beyond 64 bits, a number beyond the double range),
    /// rewritten as the ClickHouse store writes them on ingest. Keyed by the attributes as stored, of which the fix is a
    /// function: every row gets its own, copies at one instant too (#320). Usually none.
    /// </summary>
    private async Task<Dictionary<string, string>> AttributeFixesAsync(Signal signal, string staging, CancellationToken cancellationToken)
    {
        var fixes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!signal.ColumnList.Contains("attributes"))
        {
            return fixes;
        }

        using var reader = await _client.ExecuteReaderAsync(
            $"SELECT DISTINCT attributes FROM {staging} WHERE NOT isValidJSON(attributes)", null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var attributes = reader.GetString(0);
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(attributes)!;
                fixes[attributes] = ClickHouseEventStore.AttributesJson(parsed);
            }
            catch (JsonException)
            {
                fixes[attributes] = attributes;
            }
        }

        return fixes;
    }

    /// <summary>
    /// Per-day rows in the cataloged segments (hot is empty after the seal), from their checkpoints; an older
    /// checkpoint's file is counted again first (<see cref="RecountAsync"/>). Distinct rows are summed per segment: a
    /// checkpoint's leave out those an earlier segment holds.
    /// </summary>
    private async Task<Dictionary<DateOnly, (long Rows, long Unique)>> CountEmbeddedDaysAsync(
        IReadOnlyList<SegmentInfo> segments, CancellationToken cancellationToken)
    {
        var days = new Dictionary<DateOnly, (long Rows, long Unique)>();
        foreach (var segment in segments)
        {
            foreach (var day in _state.Copied[segment.Path].CurrentDays ?? await RecountAsync(segment.Path, cancellationToken))
            {
                var (rows, unique) = days.GetValueOrDefault(day.Day);
                days[day.Day] = (rows + day.Rows, unique + day.Unique);
            }
        }

        return days;
    }

    /// <summary>
    /// Counts an older checkpoint's file again, per day (its distinct rows as the file holds them), and saves the counts in
    /// its checkpoint: one file at a time, so DuckDB's memory is one segment's, and a cutover run again doesn't redo it.
    /// </summary>
    private async Task<IReadOnlyList<SegmentDay>> RecountAsync(string path, CancellationToken cancellationToken)
    {
        var checkpoint = _state.Copied[path];
        var days = await CountParquetDaysAsync(Signals.Single(s => s.Name == checkpoint.Signal), [Path.Combine(_dataPath, path)], cancellationToken);
        var recounted = checkpoint with { Days = [.. days.OrderBy(d => d.Key).Select(d => new SegmentDay(d.Key, d.Value.Rows, d.Value.Unique))], KeyVersion = KeyVersion };
        _state = _state with { Copied = new Dictionary<string, SegmentCheckpoint>(_state.Copied) { [path] = recounted } };
        _state.Write(_dataPath);
        return recounted.Days!;
    }

    // The load lets a column be missing (input_format_parquet_allow_missing_columns) for segments written before it
    // existed; a file missing any other column would load it as NULL or defaults without a word, so it is refused.
    private async Task CheckColumnsAsync(Signal signal, string path, string file, CancellationToken cancellationToken)
    {
        var present = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = _parquet.CreateCommand())
        {
            command.CommandText = $"SELECT * FROM read_parquet({Literal(file)}) LIMIT 0";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                present.Add(reader.GetName(i));
            }
        }

        var missing = signal.ColumnList.Where(c => !present.Contains(c) && !signal.MayBeMissing.Contains(c)).ToList();
        if (missing.Count > 0)
        {
            throw new EventMigrationException($"Segment {path} doesn't have the column(s) {string.Join(", ", missing)}.");
        }
    }

    private async Task<Dictionary<DateOnly, (long Rows, long Unique)>> CountParquetDaysAsync(
        Signal signal, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var days = new Dictionary<DateOnly, (long Rows, long Unique)>();
        // A key that names a column older files may not have: those files' columns are matched by name (NULL where
        // missing), and a column none of them has reads NULL, as the copy loads it. Other signals read as they always did
        // (profile segments' stacks differ in type between formats; the key leaves the stack out).
        var files = $"[{string.Join(", ", paths.Select(Literal))}]";
        var key = signal.ParquetKey;
        var missing = signal.MayBeMissing.Where(c => Regex.IsMatch(key, $@"\b{c}\b", RegexOptions.CultureInvariant)).ToList();
        var source = missing.Count == 0 ? $"read_parquet({files})" : $"read_parquet({files}, union_by_name = true)";
        if (missing.Count > 0)
        {
            var present = new HashSet<string>(StringComparer.Ordinal);
            await using (var probe = _parquet.CreateCommand())
            {
                probe.CommandText = $"SELECT * FROM {source} LIMIT 0";
                await using var columns = await probe.ExecuteReaderAsync(cancellationToken);
                for (var i = 0; i < columns.FieldCount; i++)
                {
                    present.Add(columns.GetName(i));
                }
            }

            foreach (var column in missing.Where(c => !present.Contains(c)))
            {
                key = Regex.Replace(key, $@"\b{column}\b", "NULL", RegexOptions.CultureInvariant);
            }
        }

        await using var command = _parquet.CreateCommand();
        command.CommandText =
            $"SELECT CAST(timezone('UTC', {signal.Time}) AS DATE), count(*), count(DISTINCT {key}) FROM {source} GROUP BY 1";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            days[reader.GetFieldValue<DateOnly>(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        }

        return days;
    }

    /// <summary>
    /// ClickHouse's rows per day: every day, or only <paramref name="only"/>. A row whose light key no other row has is a
    /// distinct row; only the rows that share theirs are told apart by the key, so only those have their heavy columns
    /// read (the rest of the table its light key's columns alone).
    /// </summary>
    private async Task<Dictionary<DateOnly, (long Rows, long Unique)>> CountClickHouseDaysAsync(
        Signal signal, IReadOnlySet<DateOnly>? only, CancellationToken cancellationToken)
    {
        var days = only is null ? "1" : $"toDate({signal.Time}) IN ({string.Join(", ", only.Select(d => Literal(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))})";
        var day = $"toString(toDate({signal.Time}))";
        var sql = signal.Rest.Count == 0
            ? $"SELECT {day}, count(), uniqExact({signal.Key}) FROM {signal.Table} WHERE {days} GROUP BY 1"
            : $"""
              SELECT c_day, sum(c_rows), sum(c_rows) - sum(c_extra) FROM (
                  SELECT {day} AS c_day, count() AS c_rows, toInt64(0) AS c_extra FROM {signal.Table} WHERE {days} GROUP BY c_day
                  UNION ALL
                  SELECT {day} AS c_day, toUInt64(0) AS c_rows, toInt64(count()) - toInt64(uniqExact({signal.Key})) AS c_extra FROM {signal.Table}
                  WHERE {days} AND {signal.LightKey} IN (SELECT {signal.LightKey} FROM {signal.Table} WHERE {days} GROUP BY {signal.Light} HAVING count() > 1)
                  GROUP BY c_day
              ) GROUP BY c_day
              """;
        // The light keys' aggregation holds one key per row of the days counted: it spills to disk past CountSpillBytes.
        var counts = new Dictionary<DateOnly, (long Rows, long Unique)>();
        var options = new QueryOptions { CustomSettings = new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = CountSpillBytes } };
        using var reader = await _client.ExecuteReaderAsync(sql, null, options, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = (
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
        }

        return counts;
    }

    private static IEnumerable<DayCount> Compare(
        Signal signal, Dictionary<DateOnly, (long Rows, long Unique)> embedded, Dictionary<DateOnly, (long Rows, long Unique)> clickHouse) =>
        embedded.Keys.Union(clickHouse.Keys).Where(day => embedded.GetValueOrDefault(day).Rows > 0 || clickHouse.GetValueOrDefault(day).Rows > 0).Order().Select(day =>
        {
            // A span can be stored twice in the embedded store too (sent twice in one request); only extra copies count.
            var (rows, unique) = clickHouse.GetValueOrDefault(day);
            var (source, sourceUnique) = embedded.GetValueOrDefault(day);
            return new DayCount(signal.Name, day, source, rows, Math.Max(0, (rows - unique) - (source - sourceUnique)));
        });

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

    private static async Task<long> CountAsync(
        ClickHouseClient client, string sql, CancellationToken cancellationToken, ClickHouseParameterCollection? parameters = null) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, parameters, null, cancellationToken), CultureInfo.InvariantCulture);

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

    // The table of a snapshot segment's rows' copies already in ClickHouse before its first move (EarlierCopiesAsync).
    private static string EarlierTable(string staging) => staging + "_earlier";

    // The staging table with its attributes rewritten, before it takes the staging table's place (FixAttributesAsync).
    private static string FixedTable(string staging) => staging + "_fixed";

    private static bool SameTarget(string a, string b)
    {
        var x = new ClickHouseClientSettings(a);
        var y = new ClickHouseClientSettings(b);
        return string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase) && x.Port == y.Port && x.Database == y.Database;
    }

    private static string Literal(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    /// <param name="Light">
    /// The columns (or expressions, valid in ClickHouse and DuckDB) that tell rows apart but for copies: they pick the few
    /// rows of the table a staged row may be (a prefilter that reads no heavy column) and, with a hash of the rest
    /// (<see cref="Rest"/>), identify a row (<see cref="Key"/>).
    /// </param>
    /// <param name="ParquetStructure">The segment file's columns as ClickHouse reads them.</param>
    /// <param name="MayBeMissing">Columns an older segment file may not have (they read NULL); every other one must be there.</param>
    /// <param name="HashRest">Whether the key hashes the rest: not for events, whose ids ingest makes unique.</param>
    /// <param name="Derived">Columns the hash leaves out: they follow from the light key's.</param>
    private sealed record Signal(
        string Name, string Folder, string Time, string Light, string Columns, string ParquetStructure,
        IReadOnlyDictionary<string, string> Conversions, IReadOnlyList<string> MayBeMissing, bool HashRest = true, IReadOnlyList<string>? Derived = null)
    {
        /// <summary>A staged row's attributes as the copy writes them: fixed when not valid JSON (<see cref="AttributeFixesAsync"/>).</summary>
        public const string FixedAttributes = "if(isValidJSON(attributes), attributes, {fixes:Map(String, String)}[attributes])";

        public string Table => Name;

        public string[] ColumnList { get; } = Columns.Split(", ");

        /// <summary>The columns not in the light key (nor derived from it), whose hash is in the key.</summary>
        public IReadOnlyList<string> Rest => HashRest
            ? [.. ColumnList.Where(c => !Regex.IsMatch(Light, $@"\b{c}\b", RegexOptions.CultureInvariant) && Derived?.Contains(c) != true)]
            : [];

        /// <summary>The light key, as one value.</summary>
        public string LightKey => Light.Contains(',', StringComparison.Ordinal) ? $"({Light})" : Light;

        /// <summary>
        /// Identifies a row in ClickHouse: dedupes the copy against rows already there (dual-written, or copied before an
        /// interruption, the same row in every column) and counts distinct rows. The rest is hashed as text: staging is
        /// created as the table, so both sides' values have the same types and text. Copies alike in every column are one
        /// row, as reads can't tell them apart (and two rows whose rest hashes alike, a 64-bit collision, would be too).
        /// </summary>
        public string Key => Rest.Count == 0
            ? LightKey
            : $"({Light}, cityHash64(toString(tuple({string.Join(", ", Rest.Select(c => c == "resource" ? "toString(resource)" : c))}))))";

        /// <summary>
        /// The key as DuckDB counts a segment file's distinct rows: a hash of the light key and the rest (a hash table of
        /// 64-bit values, not of the rows' text, which grew past a 3 GB memory limit over 3 million spans). Two rows whose
        /// hashes collide count as one: fewer distinct rows in the segment, which only lets ClickHouse hold as many more
        /// copies, never fails a cutover.
        /// </summary>
        public string ParquetKey => Rest.Count == 0 ? LightKey : $"hash({Light}, {string.Join(", ", Rest)})";
    }
}
