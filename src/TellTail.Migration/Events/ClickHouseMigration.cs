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

/// <summary>
/// Rows of one signal on one UTC day, in each store, and of the rows sharing their ids and ingest time (their light key:
/// copies of one row, or rows stored at one instant), the copies ClickHouse has more of (<paramref name="Duplicates"/>)
/// or fewer of (<paramref name="MissingCopies"/>) than the embedded store.
/// </summary>
public sealed record DayCount(string Signal, DateOnly Day, long Embedded, long ClickHouse, long Duplicates, long MissingCopies = 0)
{
    /// <summary>Rows the embedded store has and ClickHouse doesn't, copies of a row missing, or rows stored twice.</summary>
    public bool Failed => ClickHouse < Embedded || Duplicates > 0 || MissingCopies > 0;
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
    internal CutOverBaseline(
        IReadOnlySet<string> segments, IReadOnlyDictionary<string, Dictionary<DateOnly, long>> clickHouse,
        IReadOnlyDictionary<string, Dictionary<DateOnly, (long Extra, long Missing)>>? copies)
    {
        Segments = segments;
        ClickHouse = clickHouse;
        Copies = copies;
    }

    public IReadOnlySet<string> Segments { get; }

    /// <summary>ClickHouse's rows per signal and day.</summary>
    internal IReadOnlyDictionary<string, Dictionary<DateOnly, long>> ClickHouse { get; }

    /// <summary>
    /// The per-day comparison of copies of rows sharing a light key (<see cref="ClickHouseMigration"/>'s CompareCopiesAsync)
    /// over the catalog then, when the store was given; null when it wasn't.
    /// </summary>
    internal IReadOnlyDictionary<string, Dictionary<DateOnly, (long Extra, long Missing)>>? Copies { get; }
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
/// writes held), seals the hot tables, copies every cataloged segment not copied yet, verifies per-segment and per-day
/// counts and the copies of rows sharing a light key (CompareCopiesAsync), then marks the state cut over, which makes
/// the server use ClickHouse. The embedded files stay as they are.</item>
/// </list>
/// Each segment is copied with a native Parquet insert into a staging table, then moved into the real table minus
/// rows already there (dual-written, copied before an interruption, or another segment's), so any step can be rerun: a
/// crash mid-segment redoes that segment, nothing is stored twice. ClickHouse keeps running a query whose client went
/// away (shutdown, timeout), so every statement of a segment's copy has a fixed query id, and a redo first stops any
/// still running. A segment's checkpoint is written once its rows are all verified present. One migration at a time per data folder (a lock file).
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
            [new("id", KeyKind.Value)],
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
            [new("trace_id", KeyKind.Text), new("span_id", KeyKind.Text), new("ingested_at", KeyKind.Time)],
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
            [new("series_id", KeyKind.Value), new("timestamp", KeyKind.Time), new("ingested_at", KeyKind.Time)],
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
            [
                new("profile_id", KeyKind.Text), new("timestamp", KeyKind.Time), new("profile_type", KeyKind.Text), new("unit", KeyKind.Text),
                new("stack_id", KeyKind.Value), new("trace_id", KeyKind.Optional), new("span_id", KeyKind.Optional), new("labels", KeyKind.Text),
                new("ingested_at", KeyKind.Time),
            ],
            "timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels, resource, profile_id, ingested_at, api_key_id",
            "timestamp DateTime64(6, 'UTC'), end_time DateTime64(6, 'UTC'), service Nullable(String), environment Nullable(String), " +
            "profile_type String, unit String, stack_id UInt64, stack Array(String), stack_size UInt32, value Int64, trace_id Nullable(String), span_id Nullable(String), " +
            "labels String, resource Map(String, String), profile_id String, ingested_at DateTime64(6, 'UTC'), api_key_id Nullable(UInt32)",
            new Dictionary<string, string>(),
            [],
            Derived: ["stack", "stack_size"]),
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
    /// Past this many bytes, the cutover's comparison of copies spills its aggregation of ClickHouse's rows by light key
    /// (one per row of the days compared, to find those that repeat) to disk. Settable so tests measure it.
    /// </summary>
    internal long CountSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// Tests: makes that aggregation two-level from its first key, so that it spills at <see cref="CountSpillBytes"/>
    /// however few rows it has (ClickHouse spills only a two-level aggregation).
    /// </summary>
    internal bool ForceTwoLevelCount { get; set; }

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
            await using (var settings = parquet.CreateCommand())
            {
                // The cutover's comparison of copies (CompareCopiesAsync) holds a light key per row of the segments: past
                // its memory limit, DuckDB writes them to the migration folder.
                settings.CommandText = $"SET temp_directory = {Literal(Path.Combine(Path.GetDirectoryName(lockPath)!, "duckdb"))}";
                await settings.ExecuteNonQueryAsync(cancellationToken);
            }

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
    /// does (same precondition), adds per-day counts to older checkpoints, then counts ClickHouse's rows per day and, with
    /// the <paramref name="store"/> (open in this process, unsealed), compares the copies of rows sharing a light key over
    /// its catalog (<see cref="CompareCopiesAsync"/>). Passed to <see cref="CutOverAsync"/>, which then recounts and
    /// compares again only the days of segments sealed since.
    /// </summary>
    public async Task<CutOverBaseline> PrepareCutOverAsync(
        IReadOnlyList<string> paths, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default,
        DuckDbEventStore? store = null)
    {
        await CatchUpAsync(paths, progress, cancellationToken);
        foreach (var path in _state.Copied.Where(c => c.Value.Days is null && File.Exists(Path.Combine(_dataPath, c.Key))).Select(c => c.Key).ToList())
        {
            await RecountAsync(path, cancellationToken);
        }

        var catalog = store is null ? null : await ListCatalogAsync(store, cancellationToken);
        var clickHouse = new Dictionary<string, Dictionary<DateOnly, long>>();
        var copies = catalog is null ? null : new Dictionary<string, Dictionary<DateOnly, (long Extra, long Missing)>>();
        foreach (var signal in Signals)
        {
            clickHouse[signal.Name] = await CountClickHouseDaysAsync(signal, null, cancellationToken);
            if (catalog is not null)
            {
                copies![signal.Name] = await CompareCopiesAsync(signal, catalog[signal.Name], null, cancellationToken);
            }
        }

        var segments = paths.Concat(catalog?.Values.SelectMany(c => c).Select(s => s.Path) ?? []).Where(_state.Copied.ContainsKey);
        return new CutOverBaseline(segments.ToHashSet(StringComparer.Ordinal), clickHouse, copies);
    }

    /// <summary>
    /// Seals <paramref name="store"/>'s hot tables, copies every cataloged segment not copied yet, verifies, and on
    /// success records the cutover (the server then starts on ClickHouse). Nothing in the embedded folder is deleted.
    /// The embedded side of the per-day check comes from the checkpoints; with a <paramref name="baseline"/>, so do
    /// ClickHouse's counts (and, when it has them, the copies' comparison) for days no segment outside it touches. A segment's rows change ClickHouse only on its own days
    /// (copied, or dual-written before it was sealed), and every committed row is in a segment once sealed here.
    /// </summary>
    /// <returns>Per-day counts; days where ClickHouse has more rows (e.g. segments retention deleted after they were copied) only warn.</returns>
    /// <exception cref="VerificationFailedException">Rows missing in ClickHouse, or stored twice; copies of a row missing.</exception>
    public async Task<IReadOnlyList<DayCount>> CutOverAsync(
        DuckDbEventStore store, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default,
        CutOverBaseline? baseline = null)
    {
        await store.SealAsync(cancellationToken);
        await store.SealSpansAsync(cancellationToken);
        await store.SealMetricsAsync(cancellationToken);
        await store.SealProfilesAsync(cancellationToken);
        var catalog = await ListCatalogAsync(store, cancellationToken);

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
            // Counts the checkpoints' days first (an older checkpoint's file again), so every segment's are known below.
            var embedded = await CountEmbeddedDaysAsync(segments, cancellationToken);
            Dictionary<DateOnly, long> clickHouse;
            Dictionary<DateOnly, (long Extra, long Missing)> copies;
            if (baseline is null)
            {
                clickHouse = await CountClickHouseDaysAsync(signal, null, cancellationToken);
                copies = await CompareCopiesAsync(signal, segments, null, cancellationToken);
            }
            else
            {
                var recount = segments.Where(s => !baseline.Segments.Contains(s.Path)).SelectMany(s => _state.Copied[s.Path].Days!).Select(d => d.Day).ToHashSet();
                clickHouse = new Dictionary<DateOnly, long>(baseline.ClickHouse[signal.Name]);
                copies = baseline.Copies is null
                    ? await CompareCopiesAsync(signal, segments, null, cancellationToken)
                    : new Dictionary<DateOnly, (long Extra, long Missing)>(baseline.Copies[signal.Name]);
                if (recount.Count > 0)
                {
                    var recounted = await CountClickHouseDaysAsync(signal, recount, cancellationToken);
                    var compared = baseline.Copies is null
                        ? null
                        : await CompareCopiesAsync(signal, [.. segments.Where(s => _state.Copied[s.Path].Days!.Any(d => recount.Contains(d.Day)))], recount, cancellationToken);
                    foreach (var day in recount)
                    {
                        clickHouse[day] = recounted.GetValueOrDefault(day);
                        if (compared is not null)
                        {
                            copies[day] = compared.GetValueOrDefault(day);
                        }
                    }
                }
            }

            days.AddRange(Compare(signal, embedded, clickHouse, copies));
        }

        if (days.Any(d => d.Failed))
        {
            throw new VerificationFailedException(days);
        }

        // Left by interrupted copies (of segments since deleted by retention; others were recopied), and the tables of
        // earlier copies' rows an earlier version kept beside a segment's staging table.
        var ours = _state.Snapshot.Concat(_state.Copied.Keys)
            .Select(p => StagingTable(Signals.Single(s => p.StartsWith(s.Folder + "/", StringComparison.Ordinal)), p))
            .SelectMany(t => new[] { t, FixedTable(t), t + "_earlier", t + "_earlier_new" }).ToHashSet();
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
            progress?.Report(new EventMigrationProgress(signal.Name, path, i + 1, paths.Count, checkpoint.Rows, checkpoint.Inserted, unknownFrames));
        }

        return copied;
    }

    /// <summary>
    /// Parquet file → staging table (native insert) → rows not already in the table, then checks every staged row is
    /// there. The staging tables are recreated on a retry, so a half-done earlier attempt doesn't matter, once it has
    /// stopped (<see cref="StopEarlierCopyAsync"/>; every statement of a copy, DDL too, has a query id of the segment's).
    /// </summary>
    private async Task<(SegmentCheckpoint Checkpoint, int UnknownFrames)> CopySegmentAsync(Signal signal, string path, CancellationToken cancellationToken)
    {
        var file = Path.Combine(_dataPath, path);
        var staging = StagingTable(signal, path);
        var queryId = $"telltail-migration:{_database}:{staging}:";
        await StopEarlierCopyAsync(queryId, path, cancellationToken);
        await RunAsync($"DROP TABLE IF EXISTS {FixedTable(staging)}", queryId + "drop-fixed", cancellationToken);
        await RunAsync($"DROP TABLE IF EXISTS {staging}", queryId + "drop", cancellationToken);
        await RunAsync($"CREATE TABLE {staging} AS {signal.Table}", queryId + "create", cancellationToken);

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

        // Attributes ClickHouse can't parse as JSON are rewritten as ClickHouse stores them on ingest, into a table of
        // their own that the rest reads (source), so a staged row's key is that of the row the table holds (dual-written,
        // or copied before), and no query below takes a parameter.
        var fixes = await AttributeFixesAsync(signal, staging, cancellationToken);
        var source = fixes.Count > 0 ? await FixAttributesAsync(signal, path, staging, fixes, queryId, cancellationToken) : staging;

        // The table's rows the staged ones may be: in the staged range, with a staged row's light key, so ClickHouse reads
        // the key's heavy columns (attributes, events...) only for those (PREWHERE on the light key's columns).
        var range = $"{signal.Time} BETWEEN (SELECT min({signal.Time}) FROM {source}) AND (SELECT max({signal.Time}) FROM {source})";
        var candidates = signal.Rest.Count == 0 ? range : $"{range} AND {signal.LightKey} IN (SELECT {signal.LightKey} FROM {source})";
        var present = $"SELECT count() FROM {signal.Table} WHERE {candidates} AND {signal.Key} IN (SELECT {signal.Key} FROM {source})";
        var before = await CountAsync(_client, present, cancellationToken);

        // A row the table has is copied already: dual-written, copied before an interruption (by this version or an
        // earlier one), or another segment's copy of it (a retired file still on disk beside its replacement, or the same
        // row in two segments). Rows alike in every column within the segment are copied as many times as it holds them,
        // counting those the table has (an interrupted move's). Copies of one row in two segments end as one row in
        // ClickHouse: the cutover compares every light key's copies on both sides (CompareCopiesAsync) and refuses.
        var repeated = $"SELECT {signal.Key} FROM {source} GROUP BY {signal.Key} HAVING count() > 1";
        var copies = await CountAsync(_client, $"SELECT count() FROM ({repeated})", cancellationToken) > 0;
        var notRepeated = copies ? $" AND {signal.Key} NOT IN ({repeated})" : "";
        var move =
            $"""
            INSERT INTO {signal.Table} ({signal.Columns})
            SELECT {signal.Columns} FROM {source}
            WHERE {signal.Key} NOT IN (SELECT {signal.Key} FROM {signal.Table} WHERE {candidates}){notRepeated}
            SETTINGS max_partitions_per_insert_block = 0
            """;
        await RunAsync(move, queryId + "move", cancellationToken);
        if (copies)
        {
            var moveCopies =
                $"""
                INSERT INTO {signal.Table} ({signal.Columns})
                SELECT {signal.Columns} FROM (
                    SELECT *, sipHash128({signal.Key}) AS m_key, row_number() OVER (PARTITION BY {signal.Key}) AS m_copy
                    FROM {source} WHERE {signal.Key} IN ({repeated})
                ) AS m
                LEFT JOIN (
                    SELECT sipHash128({signal.Key}) AS t_key, count() AS t_count FROM {signal.Table}
                    WHERE {candidates} AND {signal.Key} IN ({repeated}) GROUP BY t_key
                ) AS t ON m.m_key = t.t_key
                WHERE m.m_copy > t.t_count
                SETTINGS max_partitions_per_insert_block = 0, join_use_nulls = 0
                """;
            await RunAsync(moveCopies, queryId + "copies", cancellationToken);
        }

        Moved?.Invoke(path);

        // Every staged row is there; how many copies of each, the cutover checks.
        var absent = $"SELECT count() FROM {source} WHERE {signal.Key} NOT IN (SELECT {signal.Key} FROM {signal.Table} WHERE {candidates})";
        if (await CountAsync(_client, absent, cancellationToken) is > 0 and var missing)
        {
            throw new EventMigrationException($"Segment {path}: {missing} of its {staged} rows not found in ClickHouse after the copy.");
        }

        var after = await CountAsync(_client, present, cancellationToken);
        var days = new List<SegmentDay>();
        using (var reader = await _client.ExecuteReaderAsync(
            $"SELECT toString(toDate({signal.Time})) AS d, count() FROM {source} GROUP BY d ORDER BY d", null, null, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                days.Add(new SegmentDay(DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)));
            }
        }

        await RunAsync($"DROP TABLE IF EXISTS {FixedTable(staging)}", queryId + "drop-fixed", cancellationToken);
        await RunAsync($"DROP TABLE {staging}", queryId + "drop", cancellationToken);
        return (new SegmentCheckpoint(signal.Name, path, staged, after - before, DateTimeOffset.UtcNow, days), unknownFrames);
    }

    // Runs a statement of a segment's copy under a query id of the segment's (StopEarlierCopyAsync).
    private Task RunAsync(string sql, string queryId, CancellationToken cancellationToken) =>
        _client.ExecuteNonQueryAsync(sql, null, new QueryOptions { QueryId = queryId }, cancellationToken);

    /// <summary>
    /// Copies the staged rows into the staging table's <see cref="FixedTable"/> with the attributes ClickHouse can't parse
    /// as JSON rewritten (<see cref="AttributeFixesAsync"/>, keyed by the text read), and returns it; the staging table
    /// stays as it is. A text the parameter didn't carry as it is would be stored empty, so the copy stops instead.
    /// </summary>
    private async Task<string> FixAttributesAsync(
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
        await RunAsync($"CREATE TABLE {fixedTable} AS {signal.Table}", queryId + "create-fixed", cancellationToken);
        var columns = signal.Columns.Replace("attributes", Signal.FixedAttributes + " AS attributes", StringComparison.Ordinal);
        await _client.ExecuteNonQueryAsync(
            $"INSERT INTO {fixedTable} ({signal.Columns}) SELECT {columns} FROM {staging} SETTINGS max_partitions_per_insert_block = 0",
            parameters, new QueryOptions { QueryId = queryId + "fix" }, cancellationToken);
        return fixedTable;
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
    /// checkpoint's file is counted again first (<see cref="RecountAsync"/>).
    /// </summary>
    private async Task<Dictionary<DateOnly, long>> CountEmbeddedDaysAsync(IReadOnlyList<SegmentInfo> segments, CancellationToken cancellationToken)
    {
        var days = new Dictionary<DateOnly, long>();
        foreach (var segment in segments)
        {
            foreach (var day in _state.Copied[segment.Path].Days ?? await RecountAsync(segment.Path, cancellationToken))
            {
                days[day.Day] = days.GetValueOrDefault(day.Day) + day.Rows;
            }
        }

        return days;
    }

    /// <summary>
    /// Counts an older checkpoint's file again, per day, and saves the counts in its checkpoint: one file at a time, and a
    /// cutover run again doesn't redo it.
    /// </summary>
    private async Task<IReadOnlyList<SegmentDay>> RecountAsync(string path, CancellationToken cancellationToken)
    {
        var checkpoint = _state.Copied[path];
        var signal = Signals.Single(s => s.Name == checkpoint.Signal);
        var days = new List<SegmentDay>();
        await using (var command = _parquet.CreateCommand())
        {
            command.CommandText =
                $"SELECT CAST(timezone('UTC', {signal.Time}) AS DATE) AS d, count(*) FROM read_parquet({Literal(Path.Combine(_dataPath, path))}) GROUP BY d ORDER BY d";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                days.Add(new SegmentDay(reader.GetFieldValue<DateOnly>(0), reader.GetInt64(1)));
            }
        }

        _state = _state with { Copied = new Dictionary<string, SegmentCheckpoint>(_state.Copied) { [path] = checkpoint with { Days = days } } };
        _state.Write(_dataPath);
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

    /// <summary>ClickHouse's rows per day: every day, or only <paramref name="only"/>.</summary>
    private async Task<Dictionary<DateOnly, long>> CountClickHouseDaysAsync(Signal signal, IReadOnlySet<DateOnly>? only, CancellationToken cancellationToken)
    {
        var counts = new Dictionary<DateOnly, long>();
        using var reader = await _client.ExecuteReaderAsync(
            $"SELECT toString(toDate({signal.Time})) AS d, count() FROM {signal.Table} WHERE {ClickHouseDays(signal, only)} GROUP BY d", null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
        }

        return counts;
    }

    /// <summary>
    /// Per day (every day, or only <paramref name="only"/>), the copies of rows ClickHouse has more of (Extra) or fewer of
    /// (Missing) than <paramref name="segments"/>: for every light key more than one row has on either side, how many rows
    /// have it on each. The copy checks that each of a segment's rows is in ClickHouse and copies rows alike in every column
    /// as often as the segment holds them, but doesn't copy a row the table already has (dual-written, copied before, or
    /// another segment's): the same row in two cataloged segments ends as one, which this finds (Missing), as it finds a
    /// row stored twice (Extra), whatever other rows the day's counts have. Only the light keys' columns are read: each
    /// file's light keys are counted in DuckDB (one file at a time, spilling to the migration folder), ClickHouse's
    /// repeated ones in an aggregation that spills past <see cref="CountSpillBytes"/>, and both, sorted by the bytes of
    /// their text, are merged here. A light key no other row has on either side is one row on both: the copy found it.
    /// </summary>
    private async Task<Dictionary<DateOnly, (long Extra, long Missing)>> CompareCopiesAsync(
        Signal signal, IReadOnlyList<SegmentInfo> segments, IReadOnlySet<DateOnly>? only, CancellationToken cancellationToken)
    {
        var parts = signal.CopyKey;
        var duckDay = $"CAST(timezone('UTC', {signal.Time}) AS DATE)";
        var duckWhere = only is null
            ? ""
            : $" WHERE {duckDay} IN ({string.Join(", ", only.Order().Select(d => "DATE " + Literal(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))})";
        var keyColumns = string.Join(", ", parts.Select((p, i) => $"{p.Grouped} AS k{i}"));
        var keyNames = string.Join(", ", parts.Select((_, i) => $"k{i}"));
        var duckText = $"hex(concat_ws(chr(31), {string.Join(", ", parts.Select((p, i) => p.DuckDbText($"k{i}")))}))";
        var clickHouseText = $"hex(concatWithSeparator(char(31), {string.Join(", ", parts.Select((p, i) => p.ClickHouseText($"k{i}")))}))";
        var clickHouse =
            $"""
            SELECT c_day, {clickHouseText} AS c_key, c_count FROM (
                SELECT toString(toDate({signal.Time})) AS c_day, {keyColumns}, count() AS c_count FROM {signal.Table}
                WHERE {ClickHouseDays(signal, only)} GROUP BY c_day, {keyNames} HAVING c_count > 1
            ) ORDER BY c_day, c_key
            """;
        var settings = new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = CountSpillBytes };
        if (ForceTwoLevelCount)
        {
            settings["group_by_two_level_threshold"] = 1;
            settings["group_by_two_level_threshold_bytes"] = 1;
        }

        await ExecuteDuckDbAsync("SET memory_limit = '2GB'", cancellationToken);
        await ExecuteDuckDbAsync("DROP TABLE IF EXISTS migration_keys", cancellationToken);
        try
        {
            foreach (var segment in segments)
            {
                var file = $"read_parquet({Literal(Path.Combine(_dataPath, segment.Path))})";
                await ExecuteDuckDbAsync(
                    segment == segments[0]
                        ? $"CREATE TEMP TABLE migration_keys AS SELECT CAST({duckDay} AS VARCHAR) AS d, {keyColumns}, count(*) AS n FROM {file}{duckWhere} GROUP BY ALL"
                        : $"INSERT INTO migration_keys SELECT CAST({duckDay} AS VARCHAR) AS d, {keyColumns}, count(*) AS n FROM {file}{duckWhere} GROUP BY ALL",
                    cancellationToken);
            }

            var copies = new Dictionary<DateOnly, (long Extra, long Missing)>();
            void Add(string day, long extra, long missing)
            {
                var date = DateOnly.Parse(day, CultureInfo.InvariantCulture);
                var (e, m) = copies.GetValueOrDefault(date);
                copies[date] = (e + extra, m + missing);
            }

            await using var command = _parquet.CreateCommand();
            command.CommandText = segments.Count == 0
                ? "SELECT NULL, NULL, NULL WHERE false"
                : $"SELECT d, {duckText} AS k, CAST(sum(n) AS BIGINT) FROM migration_keys GROUP BY d, {keyNames} HAVING sum(n) > 1 ORDER BY d, k";
            await using var source = await command.ExecuteReaderAsync(cancellationToken);
            using var target = await _client.ExecuteReaderAsync(clickHouse, null, new QueryOptions { CustomSettings = settings }, cancellationToken);
            var hasSource = await source.ReadAsync(cancellationToken);
            var hasTarget = await target.ReadAsync(cancellationToken);
            while (hasSource || hasTarget)
            {
                var order = !hasSource ? 1 : !hasTarget ? -1 : CompareKeys(source.GetString(0), source.GetString(1), target.GetString(0), target.GetString(1));
                if (order < 0)
                {
                    // Repeated in the segments only: ClickHouse has the row once (the copy found it).
                    Add(source.GetString(0), 0, source.GetInt64(2) - 1);
                    hasSource = await source.ReadAsync(cancellationToken);
                }
                else if (order > 0)
                {
                    Add(target.GetString(0), Convert.ToInt64(target.GetValue(2), CultureInfo.InvariantCulture) - 1, 0);
                    hasTarget = await target.ReadAsync(cancellationToken);
                }
                else
                {
                    var difference = Convert.ToInt64(target.GetValue(2), CultureInfo.InvariantCulture) - source.GetInt64(2);
                    Add(source.GetString(0), Math.Max(0, difference), Math.Max(0, -difference));
                    hasSource = await source.ReadAsync(cancellationToken);
                    hasTarget = await target.ReadAsync(cancellationToken);
                }
            }

            return copies;
        }
        finally
        {
            await ExecuteDuckDbAsync("DROP TABLE IF EXISTS migration_keys", CancellationToken.None);
            await ExecuteDuckDbAsync("RESET memory_limit", CancellationToken.None);
        }

        static int CompareKeys(string dayA, string keyA, string dayB, string keyB) =>
            string.CompareOrdinal(dayA, dayB) is var day and not 0 ? day : string.CompareOrdinal(keyA, keyB);
    }

    private async Task ExecuteDuckDbAsync(string sql, CancellationToken cancellationToken)
    {
        await using var command = _parquet.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ClickHouse's condition on the signal's time for the given days (or every day).
    private static string ClickHouseDays(Signal signal, IReadOnlySet<DateOnly>? only) => only is null
        ? "1"
        : $"toDate({signal.Time}) IN ({string.Join(", ", only.Order().Select(d => Literal(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))})";

    private static IEnumerable<DayCount> Compare(
        Signal signal, Dictionary<DateOnly, long> embedded, Dictionary<DateOnly, long> clickHouse, Dictionary<DateOnly, (long Extra, long Missing)> copies) =>
        embedded.Keys.Union(clickHouse.Keys).Union(copies.Keys)
            .Where(day => embedded.GetValueOrDefault(day) > 0 || clickHouse.GetValueOrDefault(day) > 0).Order()
            .Select(day =>
            {
                var (extra, missing) = copies.GetValueOrDefault(day);
                return new DayCount(signal.Name, day, embedded.GetValueOrDefault(day), clickHouse.GetValueOrDefault(day), extra, missing);
            });

    private static async Task<Dictionary<string, IReadOnlyList<SegmentInfo>>> ListCatalogAsync(DuckDbEventStore store, CancellationToken cancellationToken) => new()
    {
        ["events"] = await store.ListSegmentsAsync(cancellationToken),
        ["spans"] = await store.ListSpanSegmentsAsync(cancellationToken),
        ["metric_points"] = await store.ListMetricSegmentsAsync(cancellationToken),
        ["profile_samples"] = await store.ListProfileSegmentsAsync(cancellationToken),
    };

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

    // The staging table with its attributes rewritten, which the copy reads instead (FixAttributesAsync).
    private static string FixedTable(string staging) => staging + "_fixed";

    private static bool SameTarget(string a, string b)
    {
        var x = new ClickHouseClientSettings(a);
        var y = new ClickHouseClientSettings(b);
        return string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase) && x.Port == y.Port && x.Database == y.Database;
    }

    private static string Literal(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    /// <param name="CopyKey">
    /// The light key: the columns that tell rows apart but for copies. They pick the few rows of the table a staged row may
    /// be (a prefilter that reads no heavy column), identify a row with a hash of the rest (<see cref="Rest"/>,
    /// <see cref="Key"/>), and tell the cutover which rows to compare copies of (<see cref="CompareCopiesAsync"/>).
    /// </param>
    /// <param name="ParquetStructure">The segment file's columns as ClickHouse reads them.</param>
    /// <param name="MayBeMissing">Columns an older segment file may not have (they read NULL); every other one must be there.</param>
    /// <param name="HashRest">Whether the key hashes the rest: not for events, whose ids ingest makes unique.</param>
    /// <param name="Derived">Columns the hash leaves out: they follow from the light key's.</param>
    private sealed record Signal(
        string Name, string Folder, string Time, IReadOnlyList<KeyPart> CopyKey, string Columns, string ParquetStructure,
        IReadOnlyDictionary<string, string> Conversions, IReadOnlyList<string> MayBeMissing, bool HashRest = true, IReadOnlyList<string>? Derived = null)
    {
        /// <summary>A staged row's attributes as the copy writes them: fixed when not valid JSON (<see cref="AttributeFixesAsync"/>).</summary>
        public const string FixedAttributes = "if(isValidJSON(attributes), attributes, {fixes:Map(String, String)}[attributes])";

        public string Table => Name;

        public string[] ColumnList { get; } = Columns.Split(", ");

        /// <summary>The light key's columns, valid in ClickHouse and DuckDB.</summary>
        public string Light { get; } = string.Join(", ", CopyKey.Select(p => p.Grouped));

        /// <summary>The columns not in the light key (nor derived from it), whose hash is in the key.</summary>
        public IReadOnlyList<string> Rest => HashRest ? [.. ColumnList.Where(c => !CopyKey.Any(p => p.Column == c) && Derived?.Contains(c) != true)] : [];

        /// <summary>The light key, as one value.</summary>
        public string LightKey => CopyKey.Count > 1 ? $"({Light})" : Light;

        /// <summary>
        /// Identifies a row in ClickHouse: the copy leaves out the staged rows the table has (dual-written, copied before an
        /// interruption, or another segment's) and copies the segment's rows alike in every column as often as it holds
        /// them. The rest is hashed as text: staging is created as the table, so both sides' values have the same types and
        /// text (two rows whose rest hashes alike, a 64-bit collision, would be taken for copies).
        /// </summary>
        public string Key => Rest.Count == 0
            ? LightKey
            : $"({Light}, cityHash64(toString(tuple({string.Join(", ", Rest.Select(c => c == "resource" ? "toString(resource)" : c))}))))";
    }

    private enum KeyKind
    {
        /// <summary>Text, never NULL.</summary>
        Text,

        /// <summary>Text or NULL, compared as empty text.</summary>
        Optional,

        /// <summary>A number or UUID, written as text.</summary>
        Value,

        /// <summary>A time, written as microseconds since 1970.</summary>
        Time,
    }

    /// <summary>A column of a light key, and its text, alike in DuckDB (a segment file's) and ClickHouse (the table's).</summary>
    private sealed record KeyPart(string Column, KeyKind Kind)
    {
        /// <summary>The column as it is grouped and compared.</summary>
        public string Grouped => Kind == KeyKind.Optional ? $"coalesce({Column}, '')" : Column;

        public string DuckDbText(string grouped) => Kind switch
        {
            KeyKind.Time => $"CAST(epoch_us({grouped}) AS VARCHAR)",
            KeyKind.Value => $"CAST({grouped} AS VARCHAR)",
            _ => grouped,
        };

        public string ClickHouseText(string grouped) => Kind switch
        {
            KeyKind.Time => $"toString(toUnixTimestamp64Micro({grouped}))",
            KeyKind.Value => $"toString({grouped})",
            _ => grouped,
        };
    }
}
