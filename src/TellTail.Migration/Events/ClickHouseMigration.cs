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
/// Each segment is copied with a native Parquet insert into a staging table, then moved into the real table (a part of
/// its keys at a time when it has many attributes to rewrite, each key in one part) minus rows already there
/// (dual-written, or copied before an interruption), so any step can be rerun: a crash mid-segment redoes that segment,
/// nothing is stored twice. ClickHouse keeps running a query whose client went away (shutdown,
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
            ["error_group", "pattern"]),
        new(
            "spans",
            DuckDbEventStore.SpanSegmentsFolder,
            "start",
            // A span sent twice (client retry) is stored twice, ingested at different times; reads show it once.
            "(trace_id, span_id, ingested_at)",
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
            // Like spans: a point sent twice is stored twice, ingested at different times.
            "(series_id, timestamp, ingested_at)",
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
            // with the same profile_id.
            "(profile_id, timestamp, profile_type, unit, stack_id, coalesce(trace_id, ''), coalesce(span_id, ''), labels, ingested_at)",
            "timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels, resource, profile_id, ingested_at, api_key_id",
            "timestamp DateTime64(6, 'UTC'), end_time DateTime64(6, 'UTC'), service Nullable(String), environment Nullable(String), " +
            "profile_type String, unit String, stack_id UInt64, stack Array(String), stack_size UInt32, value Int64, trace_id Nullable(String), span_id Nullable(String), " +
            "labels String, resource Map(String, String), profile_id String, ingested_at DateTime64(6, 'UTC'), api_key_id Nullable(UInt32)",
            new Dictionary<string, string>(),
            []),
    ];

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
    /// does (same precondition), adds per-day counts to older checkpoints, then counts ClickHouse's rows per day.
    /// Passed to <see cref="CutOverAsync"/>, which then recounts only the days of segments sealed since.
    /// </summary>
    public async Task<CutOverBaseline> PrepareCutOverAsync(
        IReadOnlyList<string> paths, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await CatchUpAsync(paths, progress, cancellationToken);
        var copied = new Dictionary<string, SegmentCheckpoint>(_state.Copied);
        foreach (var (path, checkpoint) in _state.Copied.Where(c => c.Value.Days is null && File.Exists(Path.Combine(_dataPath, c.Key))))
        {
            var days = await CountParquetDaysAsync(Signals.Single(s => s.Name == checkpoint.Signal), [Path.Combine(_dataPath, path)], cancellationToken);
            copied[path] = checkpoint with { Days = [.. days.OrderBy(d => d.Key).Select(d => new SegmentDay(d.Key, d.Value.Rows, d.Value.Unique))] };
        }

        if (copied.Count(c => c.Value.Days is not null) != _state.Copied.Count(c => c.Value.Days is not null))
        {
            _state = _state with { Copied = copied };
            _state.Write(_dataPath);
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
            var embedded = await CountEmbeddedDaysAsync(signal, segments, cancellationToken);
            var since = segments.Where(s => baseline?.Segments.Contains(s.Path) != true).Select(s => _state.Copied[s.Path].Days).ToList();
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
            .ToHashSet();
        foreach (var table in (await StagingTablesAsync(cancellationToken)).Where(t => ours.Contains(StagingOf(t))))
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

        var fileDays = await CountParquetDaysAsync(signal, [file], cancellationToken);
        var fileRows = fileDays.Values.Sum(d => d.Rows);
        var staged = await CountAsync(_client, $"SELECT count() FROM {staging}", cancellationToken);
        if (staged != fileRows)
        {
            throw new EventMigrationException($"Segment {path} has {fileRows} rows but ClickHouse read {staged}.");
        }

        var range = $"{signal.Time} BETWEEN (SELECT min({signal.Time}) FROM {staging}) AND (SELECT max({signal.Time}) FROM {staging})";
        var present = $"SELECT count() FROM {signal.Table} WHERE {range} AND {signal.Key} IN (SELECT {signal.Key} FROM {staging})";
        var before = await CountAsync(_client, present, cancellationToken);

        // Attributes to fix are joined with their rewrites (FixesTable), by their text. The rows move a part of their keys at
        // a time, as many parts as keep each one's rewrites to about FixBytesPerPart (one when there are none to fix), so the
        // server holds one part's rewrites, and the keys it skips, at once. Rows of one key are in one part, so a key in the
        // table is one moved before, or copied before this run (and skipped as a whole on a redo).
        var parts = await FixPartsAsync(signal, staging, cancellationToken);
        for (var part = 0; part < parts; part++)
        {
            var inPart = parts == 1 ? "1" : $"sipHash64({signal.Key}) % {parts} = {part}";

            // INSERT ... SELECT fills the columns in order, so the rewritten column takes a name of its own (the condition
            // reads the staged attributes).
            var columns = signal.Columns;
            var from = staging;
            if (await WriteAttributeFixesAsync(signal, path, staging, part, inPart, $"{queryId}fix{part}-", cancellationToken))
            {
                columns = signal.Columns.Replace("attributes", $"if({AttributesToFix}, tql_fix.fixed, attributes) AS tql_attributes", StringComparison.Ordinal);
                from = $"{staging} LEFT ANY JOIN {FixesTable(staging, part)} AS tql_fix ON {staging}.attributes = tql_fix.original";
            }

            var move =
                $"""
                INSERT INTO {signal.Table} ({signal.Columns})
                SELECT {columns} FROM {from}
                WHERE {inPart} AND {signal.Key} NOT IN (SELECT {signal.Key} FROM {signal.Table} WHERE {range} AND {inPart})
                SETTINGS max_partitions_per_insert_block = 0, join_use_nulls = 0
                """;
            await _client.ExecuteNonQueryAsync(move, null, new QueryOptions { QueryId = queryId + "move" + (parts == 1 ? "" : part.ToString(CultureInfo.InvariantCulture)) }, cancellationToken);
            await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {FixesTable(staging, part)}", null, null, cancellationToken);
        }

        var after = await CountAsync(_client, present, cancellationToken);
        if (after != staged)
        {
            throw new EventMigrationException($"Segment {path}: {staged} rows staged but {after} found in ClickHouse after the copy.");
        }

        await _client.ExecuteNonQueryAsync($"DROP TABLE {staging}", null, null, cancellationToken);
        return (new SegmentCheckpoint(
            signal.Name, path, staged, after - before, DateTimeOffset.UtcNow, [.. fileDays.OrderBy(d => d.Key).Select(d => new SegmentDay(d.Key, d.Value.Rows, d.Value.Unique))]),
            unknownFrames);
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
    /// Whether a staged row's attributes (the <c>attributes</c> column) are to be rewritten as the ClickHouse store writes
    /// them on ingest (<see cref="ClickHouseEventStore.AttributesJson"/>), as an SQL condition: those holding an integer
    /// beyond 64 bits or a number beyond the double range. Up to ClickHouse 25.x its JSON functions can't parse them
    /// (<c>isValidJSON</c>); from 26.x they can, reading such an integer as a string (#327), so they are also told by
    /// their numbers: a pattern picks the rows that may hold one (a number of 20 digits, or <c>-</c> and 19, or with a
    /// 3-digit exponent, after <c>:</c>, <c>,</c> or <c>[</c>), and of those, the ones holding an integer of 19 digits or
    /// more that no Int64 (negative) or UInt64 holds, or a number beyond the largest double (<see cref="BeyondDouble"/>:
    /// such as <c>1e400</c>, or more than 309 digits before a point, or of 309 digits and above the largest double). Ids and
    /// hashes logged as 64-bit integers aren't picked, nor is the largest double as ingest writes it. Such text inside a
    /// string may pick a row, rewritten to the same values. Every copy that rewrites attributes picks its rows with this
    /// alone, and finds their rewrites by their text (<see cref="FixesTable"/>).
    /// </summary>
    internal const string AttributesToFix =
        @"(NOT isValidJSON(attributes) OR (match(attributes, '[:,\\[]\\s*(?:-[0-9]{19}|[0-9]{20}|-?[0-9][0-9.]*[eE]\\+?[0-9]{3})') " +
        @"AND arrayExists(tql_n -> (match(tql_n, '^-?[0-9]{19,}$') AND if(startsWith(tql_n, '-'), isNull(toInt64OrNull(tql_n)), isNull(toUInt64OrNull(tql_n)))) " +
        "OR " + BeyondDouble + ", " +
        @"extractAll(attributes, '[:,\\[]\\s*(-?[0-9][0-9.eE+-]*)'))))";

    /// <summary>
    /// Whether the number <c>tql_n</c> (JSON number text) is beyond the largest double, by its digits alone: the power of
    /// ten of its first significant digit is past 308, or 308 with significant digits past the largest double's (compared
    /// as text). Not by parsing it as a float: ClickHouse's default float parsing (<c>precise_float_parsing = 0</c>) may
    /// round the largest double's own text past it (25.8). A number that rounds to the largest double counts too; ingest
    /// writes it as the largest double either way. An exponent of more than 18 digits (after leading zeros) counts as 10^18,
    /// its sign kept: a shortcut for the comparison, as a number with such an exponent is far past the double range either
    /// way (a mantissa would need some 10^18 digits to bring it back).
    /// </summary>
    internal const string BeyondDouble =
        @"arrayMap(tql_p -> arrayMap(tql_d -> replaceRegexpOne(replaceRegexpOne(tql_d, '^0+', ''), '0+$', '') != '' " +
        @"AND arrayMap(tql_e -> tql_e > 308 OR (tql_e = 308 AND replaceRegexpOne(replaceRegexpOne(tql_d, '^0+', ''), '0+$', '') > '" + LargestDoubleDigits + "'), " +
        @"[toInt64(length(splitByChar('.', tql_p[1])[1])) - 1 - (toInt64(length(tql_d)) - toInt64(length(replaceRegexpOne(tql_d, '^0+', '')))) " +
        @"+ if(length(replaceRegexpOne(tql_p[2], '^[+-]?0*', '')) > 18, 1000000000000000000, toInt64OrZero(replaceRegexpOne(tql_p[2], '^[+-]?0*', ''))) * if(startsWith(tql_p[2], '-'), -1, 1)])[1], [replaceOne(tql_p[1], '.', '')])[1], " +
        @"[splitByRegexp('[eE]', if(startsWith(tql_n, '-'), substring(tql_n, 2), tql_n))])[1]";

    // The largest double's 309 digits (it ends in 8: none to strip).
    private const string LargestDoubleDigits =
        "179769313486231570814527423731704356798070567525844996598917476803157260780028538760589558632766878171540458953514382464234321326889464182768467546703537516986049910576551282076245490090389328944075868508455133942304583236903222948165808559332123348274797826204144723168738177180919299881250404026184124858368";

    /// <summary>
    /// Text (UTF-16 characters, originals and rewrites) of the fixes sent in one insert: what the migration holds at once.
    /// Settable for tests.
    /// </summary>
    internal int FixCharsPerInsert { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// Bytes of staged attributes to fix (counted before rows of one text are taken once) that one part of a segment's
    /// move rewrites: the server holds about twice that in the fixes table, and the same again to join it. Settable for tests.
    /// </summary>
    internal long FixBytesPerPart { get; set; } = 128L * 1024 * 1024;

    /// <summary>
    /// How many parts of its keys a staging table moves in (<see cref="FixBytesPerPart"/>): one when it has no attributes
    /// to fix (usually), or no attributes.
    /// </summary>
    private async Task<int> FixPartsAsync(Signal signal, string staging, CancellationToken cancellationToken)
    {
        if (!signal.ColumnList.Contains("attributes"))
        {
            return 1;
        }

        var bytes = await CountAsync(_client, $"SELECT sum(length(attributes)) FROM {staging} WHERE {AttributesToFix}", cancellationToken);
        return (int)Math.Clamp((bytes + FixBytesPerPart - 1) / FixBytesPerPart, 1, int.MaxValue);
    }

    /// <summary>
    /// Writes the rewrites of the staged attributes to fix (<see cref="AttributesToFix"/>) of the rows in one part of the
    /// move (<paramref name="inPart"/>, a condition) to the staging table's <see cref="FixesTable"/>, keyed by the
    /// attributes' text, of which the rewrite is a function (two rows with one key, a span sent twice in one batch, may
    /// differ in attributes). Each text is rewritten once, and sent as read, a few MB to an insert (in the request body),
    /// however many there are. Throws if a row to fix has no rewrite there. False when there's none to fix (usually).
    /// Its read and check carry ids that start with <paramref name="queryId"/>, so a redo stops them too
    /// (<see cref="StopEarlierCopyAsync"/>); the driver gives each insert an id of its own (it doesn't take one), and the
    /// redo drops and makes the table again before inserting.
    /// </summary>
    private async Task<bool> WriteAttributeFixesAsync(Signal signal, string path, string staging, int part, string inPart, string queryId, CancellationToken cancellationToken)
    {
        if (!signal.ColumnList.Contains("attributes"))
        {
            return false;
        }

        var table = FixesTable(staging, part);
        var created = false;
        var batch = new List<object[]>();
        var chars = 0L;
        async Task InsertAsync()
        {
            if (!created)
            {
                // In memory, as the copy's join holds it anyway; no parts to merge. A Memory table lives on the server
                // that made it alone: TellTail supports one ClickHouse server (not replicas), which runs every statement here.
                // Outside any session, as the inserts are (the read below holds a session's lock while they run).
                await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {table}", null, new QueryOptions { UseSession = false }, cancellationToken);
                await _client.ExecuteNonQueryAsync($"CREATE TABLE {table} (original String, fixed String) ENGINE = Memory", null, new QueryOptions { UseSession = false }, cancellationToken);
                created = true;
            }

            await _client.InsertBinaryAsync(table, ["original", "fixed"], batch, new InsertOptions { BatchSize = batch.Count, UseSession = false }, cancellationToken);
            batch.Clear();
            chars = 0;
        }

        // Read and inserted into outside any session (UseSession in the connection string): a session runs one query at a
        // time, and the inserts run while the read is open.
        using (var reader = await _client.ExecuteReaderAsync(
            $"SELECT DISTINCT attributes FROM {staging} WHERE {inPart} AND {AttributesToFix}", null, new QueryOptions { QueryId = queryId + "read", UseSession = false }, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var attributes = reader.GetString(0);
                string fixedText;
                try
                {
                    fixedText = ClickHouseEventStore.AttributesJson(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(attributes)!);
                }
                catch (JsonException)
                {
                    fixedText = attributes;
                }

                batch.Add([attributes, fixedText]);
                chars += attributes.Length + fixedText.Length;
                if (chars >= FixCharsPerInsert)
                {
                    await InsertAsync();
                }
            }
        }

        if (batch.Count > 0)
        {
            await InsertAsync();
        }

        if (!created)
        {
            return false;
        }

        // Keyed as the copy's join is: a row to fix that the join would find no rewrite for stops the copy.
        var unmatched = await CountAsync(
            _client, $"SELECT count() FROM {staging} WHERE {inPart} AND {AttributesToFix} AND attributes NOT IN (SELECT original FROM {table})",
            cancellationToken, queryId: queryId + "check");
        if (unmatched != 0)
        {
            throw new EventMigrationException($"Segment {path}: {unmatched} rows' attributes to rewrite have no rewrite.");
        }

        return true;
    }

    // The rewrites of the attributes in one part of a staging table's move (WriteAttributeFixesAsync), which the part's
    // move joins by their text.
    private static string FixesTable(string staging, int part) => staging + "_fixes" + part.ToString(CultureInfo.InvariantCulture);

    // The staging table a table of the migration's is, or holds fixes of (FixesTable).
    private static string StagingOf(string table)
    {
        var at = table.LastIndexOf("_fixes", StringComparison.Ordinal);
        return at > 0 && table.AsSpan(at + "_fixes".Length).IndexOfAnyExceptInRange('0', '9') < 0 ? table[..at] : table;
    }

    /// <summary>
    /// Per-day rows in the cataloged segments (hot is empty after the seal), from their checkpoints; files of older
    /// checkpoints are read. Distinct keys are summed per segment: a row is in one segment only.
    /// </summary>
    private async Task<Dictionary<DateOnly, (long Rows, long Unique)>> CountEmbeddedDaysAsync(
        Signal signal, IReadOnlyList<SegmentInfo> segments, CancellationToken cancellationToken)
    {
        var unread = segments.Where(s => _state.Copied[s.Path].Days is null).Select(s => Path.Combine(_dataPath, s.Path)).ToList();
        var days = unread.Count > 0 ? await CountParquetDaysAsync(signal, unread, cancellationToken) : [];
        foreach (var day in segments.SelectMany(s => _state.Copied[s.Path].Days ?? []))
        {
            var (rows, unique) = days.GetValueOrDefault(day.Day);
            days[day.Day] = (rows + day.Rows, unique + day.Unique);
        }

        return days;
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
        Signal signal, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var days = new Dictionary<DateOnly, (long Rows, long Unique)>();
        await using var command = _parquet.CreateCommand();
        command.CommandText =
            $"SELECT CAST(timezone('UTC', {signal.Time}) AS DATE), count(*), count(DISTINCT {signal.Key}) FROM read_parquet([{string.Join(", ", files.Select(Literal))}]) GROUP BY 1";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            days[reader.GetFieldValue<DateOnly>(0)] = (reader.GetInt64(1), reader.GetInt64(2));
        }

        return days;
    }

    /// <summary>ClickHouse's rows per day: every day, or only <paramref name="only"/>.</summary>
    private async Task<Dictionary<DateOnly, (long Rows, long Unique)>> CountClickHouseDaysAsync(
        Signal signal, IReadOnlySet<DateOnly>? only, CancellationToken cancellationToken)
    {
        var where = only is null ? "" : $"WHERE toDate({signal.Time}) IN ({string.Join(", ", only.Select(d => Literal(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))})";
        var days = new Dictionary<DateOnly, (long Rows, long Unique)>();
        using var reader = await _client.ExecuteReaderAsync(
            $"SELECT toString(toDate({signal.Time})), count(), uniqExact({signal.Key}) FROM {signal.Table} {where} GROUP BY 1", null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            days[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = (
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture));
        }

        return days;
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
        ClickHouseClient client, string sql, CancellationToken cancellationToken, ClickHouseParameterCollection? parameters = null, string? queryId = null) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, parameters, queryId is null ? null : new QueryOptions { QueryId = queryId }, cancellationToken), CultureInfo.InvariantCulture);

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
    /// <param name="ParquetStructure">The segment file's columns as ClickHouse reads them.</param>
    /// <param name="MayBeMissing">Columns an older segment file may not have (they read NULL); every other one must be there.</param>
    private sealed record Signal(
        string Name, string Folder, string Time, string Key, string Columns, string ParquetStructure,
        IReadOnlyDictionary<string, string> Conversions, IReadOnlyList<string> MayBeMissing)
    {
        public string Table => Name;

        public string[] ColumnList { get; } = Columns.Split(", ");
    }
}
