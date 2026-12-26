using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
[JsonConverter(typeof(JsonStringEnumConverter<UnknownFrameNames>))]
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
/// Rows of one signal on one UTC day, in each store. Where their fingerprints differed, the day was checked row by row:
/// <paramref name="Missing"/> copies of rows the segments hold and ClickHouse still lacks, <paramref name="Duplicates"/>
/// copies of rows ClickHouse holds more of than the segments do, the <paramref name="Inserted"/> rows the cutover copied
/// because ClickHouse lacked them, <paramref name="Changed"/> rows ClickHouse holds that no segment does beside a row the
/// segments hold with their light key (the same row stored differently: copying the missing one would store it twice),
/// <paramref name="Deleted"/> rows only ClickHouse holds (deleted from the embedded store since their copy, by retention: a
/// warning), and up to five <paramref name="Samples"/> of the rows that differed, by light key.
/// </summary>
public sealed record DayCount(
    string Signal, DateOnly Day, long Embedded, long ClickHouse, long Duplicates = 0, long Missing = 0, long Inserted = 0,
    long Changed = 0, IReadOnlyList<string>? Samples = null, long Deleted = 0)
{
    /// <summary>Rows the embedded store has and ClickHouse doesn't, rows stored twice, or rows stored differently.</summary>
    public bool Failed => ClickHouse < Embedded || Duplicates > 0 || Missing > 0 || Changed > 0;

    /// <summary>
    /// ClickHouse holds rows the embedded store no longer has (deleted since their copy): a warning, never a refusal. The
    /// command line and the UI both say so by this alone.
    /// </summary>
    public bool MoreInClickHouse => Deleted > 0;
}

/// <summary>The migration can't go on; the message says why and what to do (it never quotes the connection string).</summary>
public class EventMigrationException(string message) : Exception(message);

/// <summary>
/// The migration can't go on now but can once a condition passes, to be waited out or ended (ClickHouse still runs a
/// mutation or a write, or its tables changed during the cutover's check): nothing was switched; the message says what
/// to do, then run it again.
/// </summary>
public sealed class RetryableMigrationException(string message) : EventMigrationException(message);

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
/// ClickHouse's rows and fingerprints per day, made by <see cref="ClickHouseMigration.PrepareCutOverAsync"/> once
/// <see cref="Segments"/> were copied (or saved in the state by <see cref="ClickHouseMigration.SaveBaselineAsync"/>), and
/// the verdicts of the days it checked row by row. The cutover reuses them for every day no segment outside
/// <see cref="Segments"/> touches.
/// </summary>
public sealed class CutOverBaseline
{
    internal CutOverBaseline(
        IReadOnlySet<string> segments, IReadOnlyDictionary<string, Dictionary<DateOnly, DayPrint>> clickHouse,
        IReadOnlyDictionary<string, Dictionary<DateOnly, (DayPrint Embedded, DayPrint ClickHouse, DayCount Verdict)>>? checkedDays,
        bool saved = false, IReadOnlyDictionary<string, IReadOnlyList<DayVersion>>? versions = null)
    {
        Segments = segments;
        ClickHouse = clickHouse;
        CheckedDays = checkedDays;
        Saved = saved;
        Versions = versions;
    }

    public IReadOnlySet<string> Segments { get; }

    /// <summary>ClickHouse's rows and fingerprints per signal and day.</summary>
    internal IReadOnlyDictionary<string, Dictionary<DateOnly, DayPrint>> ClickHouse { get; }

    /// <summary>
    /// Per signal, the days whose fingerprints differed and were checked row by row, with both sides' fingerprints then
    /// and the verdict (when the store was given); a day whose fingerprints are still those needn't be checked again.
    /// </summary>
    internal IReadOnlyDictionary<string, Dictionary<DateOnly, (DayPrint Embedded, DayPrint ClickHouse, DayCount Verdict)>>? CheckedDays { get; }

    /// <summary>Read from the state file (<see cref="EventMigrationState.Baseline"/>): the cutover saves its counts back.</summary>
    internal bool Saved { get; }

    /// <summary>A saved one's versions of ClickHouse's days per signal (<see cref="SavedBaseline.Versions"/>).</summary>
    internal IReadOnlyDictionary<string, IReadOnlyList<DayVersion>>? Versions { get; }
}

/// <summary>Cutover refused: rows missing in ClickHouse, stored twice, or stored differently.</summary>
public sealed class VerificationFailedException(IReadOnlyList<DayCount> days)
    : Exception(SummaryOf(days) + Describe(days))
{
    public IReadOnlyList<DayCount> Days { get; } = days;

    /// <summary>The message without the failed days' samples (for displays that list the days).</summary>
    public string Summary { get; } = SummaryOf(days);

    /// <summary>
    /// What to do: run again when rows are still missing (rare: the check copies them, unless it stopped part way); rows
    /// stored twice or differently stay so, whatever runs again. The command line, the API and the UI all show this text.
    /// </summary>
    public string Recovery => !Retryable
        ? "Rows stored twice or differently in ClickHouse aren't fixed by a retry: keep using the embedded store, or start the migration over "
          + "(drop the ClickHouse database, or name an empty one, and delete migration/clickhouse.json in the data folder)."
        : "Cut over again: the check copies rows ClickHouse lacks.";

    /// <summary>Only rows missing: a cutover run again copies them (<see cref="Recovery"/>).</summary>
    public bool Retryable => !Days.Any(d => d.Duplicates > 0 || d.Changed > 0);

    private static string SummaryOf(IReadOnlyList<DayCount> days) =>
        $"Verification failed on {days.Count(d => d.Failed)} day(s); nothing was switched.{Copied(days)}";

    // Rows the check copied before it refused (rows the segments hold that ClickHouse lacked, in no other form): they stay.
    private static string Copied(IReadOnlyList<DayCount> days) => days.Sum(d => d.Inserted) is > 0 and var inserted
        ? $" The check had copied {inserted} row(s) ClickHouse lacked first (on {days.Count(d => d.Inserted > 0)} day(s)); they stay."
        : "";

    // The failed days' samples, so a refusal names some of the rows (a few days at most).
    private static string Describe(IReadOnlyList<DayCount> days) => string.Concat(days.Where(d => d.Failed).Take(3).Select(d =>
        $" {d.Signal} {d.Day:yyyy-MM-dd}: {d.Embedded} rows embedded, {d.ClickHouse} in ClickHouse" +
        (d.Missing > 0 ? $", {d.Missing} missing" : "") + (d.Changed > 0 ? $", {d.Changed} stored differently" : "") +
        (d.Duplicates > 0 ? $", {d.Duplicates} stored twice" : "") +
        (d.Samples is { Count: > 0 } ? $" (e.g. {string.Join("; ", d.Samples)})" : "") + "."));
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
/// writes held), seals the hot tables, copies every cataloged segment not copied yet, verifies per-segment counts and
/// per-day fingerprints (checking a day that differs row by row and copying rows ClickHouse lacks, <see cref="VerifyAsync"/>),
/// copies the rollups' buckets and progress (<see cref="CopyRollupsAsync"/>), then marks the state cut over, which makes
/// the server use ClickHouse. The embedded files stay as they are.</item>
/// </list>
/// <para>
/// A row is identified by every column (<see cref="Signal.Identity"/>; an event by its id), so two rows sharing their ids
/// and ingest time (their light key) are told apart, and a copy is exact in rows and their multiplicity. Each segment is
/// copied with a native Parquet insert into a staging table (attributes rewritten as ingest writes them), then moved into
/// the real table minus the copies of each row already there (dual-written, copied before an interruption, or another
/// segment's), a part of its light keys at a time (<see cref="KeysPerPart"/>), so any step can be rerun: a crash
/// mid-segment redoes that segment, nothing is stored twice. ClickHouse keeps running a query whose client went away
/// (shutdown, timeout), so every statement of a segment's copy has a fixed query id, and a redo first ends any still
/// running (<see cref="StopEarlierCopyAsync"/>: its inserts into the real table are waited for); a dual-write the server
/// abandoned the same way is waited for before copying or counting (<see cref="WaitForAbandonedWritesAsync"/>). A
/// segment's checkpoint is written once its rows are all verified present. One migration at a time per data folder (a
/// lock file).
/// </para>
/// </summary>
public sealed class ClickHouseMigration : IDisposable
{
    /// <summary>
    /// The log comment (ClickHouse's <c>log_comment</c> setting) of the server's dual-writes, so the migration can tell one
    /// still running in ClickHouse after the server gave up on it (<see cref="WaitForAbandonedWritesAsync"/>).
    /// </summary>
    public const string DualWriteComment = "telltail-migration-dual-write";

    private static readonly Signal[] Signals =
    [
        new(
            "events",
            DuckDbEventStore.SegmentsFolder,
            "timestamp",
            // Ingest gives every event an id of its own (UUIDv7): two rows with one id are copies of one row, which the
            // identity needs nothing more to tell apart. (So none of the rest: dual-written events' attributes needn't be the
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
            // ingested at the same instant (two versions in one batch, two requests in one microsecond) differ in some other
            // column, or are the same row: the identity's rest tells them apart (#320, #334).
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
            // with the same profile_id. The stack and its size come from stack_id (a hash of its names), so the identity
            // leaves them out (and the stack's type differs between segment formats).
            "profile_id, timestamp, profile_type, unit, stack_id, coalesce(trace_id, ''), coalesce(span_id, ''), labels, ingested_at",
            "timestamp, end_time, service, environment, profile_type, unit, stack_id, stack, stack_size, value, trace_id, span_id, labels, resource, profile_id, ingested_at, api_key_id",
            "timestamp DateTime64(6, 'UTC'), end_time DateTime64(6, 'UTC'), service Nullable(String), environment Nullable(String), " +
            "profile_type String, unit String, stack_id UInt64, stack Array(String), stack_size UInt32, value Int64, trace_id Nullable(String), span_id Nullable(String), " +
            "labels String, resource Map(String, String), profile_id String, ingested_at DateTime64(6, 'UTC'), api_key_id Nullable(UInt32)",
            new Dictionary<string, string>(),
            [],
            Derived: ["stack", "stack_size"],
            // A sample names its profile, time, type, stack and ingest time, and its labels only by a hash: they may hold
            // what the admin shouldn't see in a refusal or the log.
            Sample: "concat(toString(tuple({0}.1, {0}.2, {0}.3, {0}.5, {0}.9)), ' labels ', hex(sipHash64({0}.8)))"),
    ];

    /// <summary>How long the migration waits for a dual-write the server gave up on to end in ClickHouse.</summary>
    private static readonly TimeSpan AbandonedWriteTimeout = TimeSpan.FromSeconds(60);

    /// <summary>How long a redo waits for an earlier copy of its segment to end in ClickHouse.</summary>
    private static readonly TimeSpan EarlierCopyTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The query ids of a copy's (or check's) inserts into the signal's table (<see cref="MoveAsync"/>, <see cref="RepairAsync"/>),
    /// after its prefix: never stopped (<see cref="StopEarlierCopyAsync"/>).
    /// </summary>
    private const string SignalWrites = ":(move|copies|repair)[0-9_]*$";

    // ClickHouse's error for a KILL QUERY that finds no query (26.x; earlier versions answer with no rows).
    private const int NothingToKill = 785;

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
    /// segment (<see cref="LostFrameNamesException"/>). The choice is the caller's for each run; it isn't saved (the
    /// server's wizard saves its choice for the cutovers with <see cref="ChooseCutOverUnknownFrames"/>).
    /// </summary>
    public UnknownFrameNames UnknownFrames { get; set; }

    /// <summary>
    /// Records what the server's next cutovers do with lost frame names (<see cref="EventMigrationState.CutOverUnknownFrames"/>),
    /// written to the state file at once unless unchanged.
    /// </summary>
    public void ChooseCutOverUnknownFrames(UnknownFrameNames choice)
    {
        if (_state.CutOverUnknownFrames != choice)
        {
            _state = _state with { CutOverUnknownFrames = choice };
            _state.Write(_dataPath);
        }
    }

    /// <summary>
    /// Past this many bytes, the copy's and the cutover check's aggregations by row identity (<see cref="MoveAsync"/>,
    /// <see cref="CheckBatchAsync"/>) spill to disk. Settable so tests measure it.
    /// </summary>
    internal long CountSpillBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// Tests: makes those aggregations two-level from their first key, so that they spill at <see cref="CountSpillBytes"/>
    /// however few rows they have (ClickHouse spills only a two-level aggregation).
    /// </summary>
    internal bool ForceTwoLevelCount { get; set; }

    /// <summary>
    /// Rows of a segment one part of its move handles (a part of its light keys, by hash): the server holds the part's light
    /// keys and the keys of the rows to insert as sets, of fixed width whatever the columns hold (<see cref="Signal.LightSet"/>,
    /// <see cref="Signal.IdentityHash"/>), some tens of bytes per row. The cutover's repair takes its light keys and the
    /// rows it inserts in parts of this size too. Settable for tests.
    /// </summary>
    internal long KeysPerPart { get; set; } = 1_000_000;

    /// <summary>
    /// Rows (the segments' and ClickHouse's together) of the days one batch of the cutover's row-by-row check stages and
    /// compares: the check table holds the segments' rows of one batch at a time. A day with more rows is a batch of its
    /// own. Settable for tests.
    /// </summary>
    internal long CheckRowsPerBatch { get; set; } = 20_000_000;

    /// <summary>Tests: called with a segment's path once its rows are moved, before they are verified (a throw stands for a crash).</summary>
    internal Action<string>? Moved { get; set; }

    /// <summary>Tests: called with a rollup's data key once the cutover has copied and checkpointed it (a throw stands for a crash).</summary>
    internal Action<Guid>? RollupCopied { get; set; }

    /// <summary>How many rollups the last <see cref="CutOverAsync"/> copied (the others were already, unchanged since).</summary>
    public int RollupsCopied { get; private set; }

    /// <summary>How long a statement of a rollup's copy may take (as a segment's insert, <see cref="OpenAsync"/>).</summary>
    private static readonly TimeSpan RollupCopyTimeout = TimeSpan.FromHours(1);

    /// <summary>
    /// Tests: called with a signal's name as a count with versions (<see cref="CountWithVersionsAsync"/>) is about to read
    /// the days' versions (<c>false</c>), and once it has counted the days (<c>true</c>).
    /// </summary>
    internal Func<string, bool, CancellationToken, Task>? Counting { get; set; }

    /// <summary>
    /// The hot table's names of the given frame ids, when the embedded store is open in this process (the server's
    /// wizard): where the copy also looks for names a lost frames file held, after the other frames files. Only a copy
    /// before the cutover can find any there: <see cref="CutOverAsync"/> seals the hot table first (the names move to
    /// the new segment's frames file, where the folder search finds them), and a command-line run can't open it at all
    /// while the server runs.
    /// </summary>
    public Func<IReadOnlyCollection<ulong>, CancellationToken, Task<IReadOnlyDictionary<ulong, string>>>? HotFrameNames { get; set; }

    /// <summary>
    /// ClickHouse's rows and fingerprints per day as the command run without <c>--cutover</c> saved them
    /// (<see cref="SaveBaselineAsync"/>), for <see cref="CutOverAsync"/>; <c>null</c> if none is saved.
    /// </summary>
    public CutOverBaseline? SavedBaseline => _state.Baseline is { PrintVersion: SegmentCheckpoint.CurrentPrintVersion } saved
        ? new CutOverBaseline(
            saved.Segments.ToHashSet(StringComparer.Ordinal),
            saved.Days.ToDictionary(s => s.Key, s => s.Value.ToDictionary(d => d.Day, d => new DayPrint(d.Rows, d.Hash1 ?? 0, d.Hash2 ?? 0))),
            null,
            saved: true,
            versions: saved.Versions)
        : null;

    /// <summary>
    /// Starts the migration to <paramref name="connectionString"/> (empty target required) or resumes the one in
    /// progress (<paramref name="connectionString"/> may then be omitted; it must name the same server and database). A
    /// state an earlier version of TellTail wrote (<see cref="EventMigrationState.Format"/>) is taken over: the segments
    /// it may have copied part of are noted (<see cref="EventMigrationState.Suspect"/>), and its checkpoints get
    /// fingerprints before the cutover.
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
            client = new ClickHouseClient(new ClickHouseClientSettings(ClickHouseConnections.Settings(connectionString)) { Timeout = TimeSpan.FromHours(1) });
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

                // A migration started over (its state deleted, its target empty) leaves its lists of placeholder frame
                // ids: none is named now.
                PlaceholderFrameList.DeleteAll(dataPath);

                // Listed before the state is written, so no file in the snapshot holds a row the server dual-wrote.
                state = new EventMigrationState
                {
                    Phase = EventMigrationPhase.Backfilling,
                    ConnectionString = connectionString,
                    StartedAt = DateTimeOffset.UtcNow,
                    Snapshot = [.. Signals.SelectMany(s => ListSegmentFiles(dataPath, s))],
                    Format = EventMigrationState.CurrentFormat,
                };
            }
            else if (state.Format < EventMigrationState.CurrentFormat)
            {
                // An earlier version's copy may have stopped part way through any segment on disk not checkpointed (rows
                // of one key all kept or all skipped, attributes rewritten by key): each is checked before it is copied.
                state = state with
                {
                    ConnectionString = connectionString,
                    Format = EventMigrationState.CurrentFormat,
                    Suspect = [.. Signals.SelectMany(s => ListSegmentFiles(dataPath, s)).Where(p => !state.Copied.ContainsKey(p))],
                    Baseline = null,
                };
            }
            else
            {
                // Same target; the credentials may have changed.
                state = state with { ConnectionString = connectionString };
            }

            // A state an earlier build wrote may hold placeholder frame ids in its checkpoints: moved into lists of their own.
            state = state.MovePlaceholderFramesOut(dataPath);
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

    /// <summary>
    /// <paramref name="connectionString"/> with the log comment of a dual-write (<see cref="DualWriteComment"/>): the
    /// server's dual-writes connect with it.
    /// </summary>
    public static string DualWriteConnectionString(string connectionString)
    {
        var builder = new ClickHouseConnectionStringBuilder(connectionString);
        builder["set_log_comment"] = DualWriteComment;
        return builder.ConnectionString;
    }

    /// <summary>
    /// Copies the snapshot's segments not copied yet, oldest first. Segments deleted since (retention) are skipped; an
    /// earlier run's copy of one, cut off, may still write in ClickHouse, so every earlier statement of the migration is
    /// waited for first (<see cref="StopEarlierRunsAsync"/>).
    /// </summary>
    /// <returns>The number of segments copied by this call.</returns>
    public async Task<int> BackfillAsync(IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var pending = _state.Snapshot.Where(p => !_state.Copied.ContainsKey(p) && File.Exists(Path.Combine(_dataPath, p))).ToList();
        if (pending.Count == 0)
        {
            return 0;
        }

        await StopEarlierRunsAsync(cancellationToken);
        return await CopyAsync(pending, progress, cancellationToken);
    }

    /// <summary>
    /// Copies segments sealed after the migration started (<paramref name="paths"/>, relative, as cataloged) that
    /// aren't copied yet, so a later cutover has less to do. Their rows may have been dual-written: the caller must
    /// make sure no dual-write of rows in them is still in flight in the server (every batch committed before they were
    /// listed has finished writing to ClickHouse), and one ClickHouse still runs after the server gave up on it is waited
    /// for here (<see cref="WaitForAbandonedWritesAsync"/>), or a row could be stored twice.
    /// </summary>
    /// <returns>The number of segments copied by this call.</returns>
    public async Task<int> CatchUpAsync(
        IEnumerable<string> paths, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var pending = paths.Where(p => !_state.Copied.ContainsKey(p) && File.Exists(Path.Combine(_dataPath, p))).ToList();
        if (pending.Count == 0)
        {
            return 0;
        }

        await WaitForAbandonedWritesAsync(cancellationToken);
        return await CopyAsync(pending, progress, cancellationToken);
    }

    /// <summary>
    /// The part of a cutover that needn't hold ingest: copies <paramref name="paths"/> as <see cref="CatchUpAsync"/>
    /// does (same precondition), gives older checkpoints their fingerprints (<see cref="FingerprintAsync"/>), then counts
    /// ClickHouse's rows and fingerprints per day and, with the <paramref name="store"/> (open in this process, unsealed),
    /// verifies its catalog's copied segments' days (<see cref="VerifyAsync"/>: copying rows ClickHouse lacks). Passed to
    /// <see cref="CutOverAsync"/>, which then counts and checks again only the days of segments sealed since and the days
    /// whose version changed (<see cref="CountWithVersionsAsync"/>: rows written or changed in place meanwhile, the
    /// checks' own copies included). Refuses first, as the cutover does, while ClickHouse runs a mutation of a table.
    /// </summary>
    public async Task<CutOverBaseline> PrepareCutOverAsync(
        IReadOnlyList<string> paths, IProgress<EventMigrationProgress>? progress = null, CancellationToken cancellationToken = default,
        DuckDbEventStore? store = null)
    {
        // As the cutover would (before hours of checks, whose counts of the table it would then make again holding ingest).
        await RefusePendingMutationsAsync(cancellationToken);

        // The run in the server counts its own: a count saved by the command line would miss what its checks copy.
        if (_state.Baseline is not null)
        {
            _state = _state with { Baseline = null };
            _state.Write(_dataPath);
        }

        await CatchUpAsync(paths, progress, cancellationToken);
        await FingerprintAsync(cancellationToken);
        await WaitForAbandonedWritesAsync(cancellationToken);

        var catalog = store is null ? null : await ListCatalogAsync(store, cancellationToken);
        var clickHouse = new Dictionary<string, Dictionary<DateOnly, DayPrint>>();
        var versions = new Dictionary<string, IReadOnlyList<DayVersion>?>();
        var checkedDays = catalog is null ? null : new Dictionary<string, Dictionary<DateOnly, (DayPrint, DayPrint, DayCount)>>();
        // Every segment copied so far: ClickHouse's counts below hold its rows (the cutover counts again the days of those
        // copied after, and the days whose version changed: rows changed in place while the checks below ran).
        var segments = _state.Copied.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var signal in Signals)
        {
            (clickHouse[signal.Name], versions[signal.Name]) = await CountWithVersionsAsync(signal, cancellationToken);
            if (catalog is null)
            {
                continue;
            }

            // The copied ones: a segment sealed since is copied by the cutover, which checks its days again.
            var copied = catalog[signal.Name].Where(s => _state.Copied.TryGetValue(s.Path, out var c) && c.Fingerprinted).ToList();
            var embedded = await CountEmbeddedDaysAsync(copied, cancellationToken);
            var before = new Dictionary<DateOnly, DayPrint>(clickHouse[signal.Name]);
            try
            {
                var verdicts = await VerifyAsync(signal, copied, catalog[signal.Name], embedded, clickHouse[signal.Name], null, cancellationToken);
                checkedDays![signal.Name] = verdicts.Where(v => embedded.GetValueOrDefault(v.Day) != before.GetValueOrDefault(v.Day) && v.Embedded > 0)
                    .ToDictionary(v => v.Day, v => (embedded.GetValueOrDefault(v.Day), clickHouse[signal.Name].GetValueOrDefault(v.Day), v));
            }
            catch (Exception e) when (e is not OperationCanceledException && copied.Any(s => !File.Exists(Path.Combine(_dataPath, s.Path))))
            {
                // A segment a rewrite retired meanwhile: the cutover checks this signal's days instead.
                checkedDays![signal.Name] = [];
                (clickHouse[signal.Name], versions[signal.Name]) = await CountWithVersionsAsync(signal, cancellationToken);
                segments.ExceptWith(catalog[signal.Name].Select(s => s.Path));
            }
        }

        return new CutOverBaseline(segments, clickHouse, checkedDays, versions: Known(versions));
    }

    /// <summary>
    /// For the command run without <c>--cutover</c>, while the server runs: counts ClickHouse's rows and fingerprints per
    /// day (reading every column of each table once) and saves them in the state (<see cref="EventMigrationState.Baseline"/>)
    /// with the segments copied so far, so the cutover, with the server stopped, counts only the days of segments sealed
    /// since (<see cref="SavedBaseline"/>). Anything written to ClickHouse after this is in such a segment: dual-writes
    /// (in segments sealed later), copies of segments not copied yet, and the cutover's own repairs, which it saves back.
    /// </summary>
    /// <returns>How many days it counted, over all signals.</returns>
    public async Task<int> SaveBaselineAsync(CancellationToken cancellationToken = default)
    {
        await WaitForAbandonedWritesAsync(cancellationToken);
        var segments = _state.Copied.Keys.ToList();
        var days = new Dictionary<string, Dictionary<DateOnly, DayPrint>>();
        var versions = new Dictionary<string, IReadOnlyList<DayVersion>?>();
        foreach (var signal in Signals)
        {
            (days[signal.Name], versions[signal.Name]) = await CountWithVersionsAsync(signal, cancellationToken);
        }

        SaveBaseline(segments, days, versions);
        return days.Values.Sum(d => d.Count);
    }

    /// <summary>
    /// Gives the checkpoints an earlier version wrote (no per-day fingerprints, or ones made by other normalization rules:
    /// <see cref="SegmentCheckpoint.PrintVersion"/>) theirs, staging each segment file again, so the cutover needn't (safe
    /// while the server runs: segment files are immutable). Each is saved as it is made.
    /// </summary>
    /// <returns>How many checkpoints were fingerprinted.</returns>
    public async Task<int> FingerprintAsync(CancellationToken cancellationToken = default)
    {
        var older = _state.Copied.Where(c => !c.Value.Fingerprinted && File.Exists(Path.Combine(_dataPath, c.Key))).Select(c => c.Key).ToList();
        var fingerprinted = 0;
        foreach (var path in older)
        {
            try
            {
                await RecountAsync(path, cancellationToken);
                fingerprinted++;
            }
            catch (Exception e) when (e is not OperationCanceledException && !File.Exists(Path.Combine(_dataPath, path)))
            {
                // Deleted meanwhile by the running server (retention): the cutover goes by the catalog, and drops the
                // staging tables left.
            }
        }

        return fingerprinted;
    }

    /// <summary>
    /// Seals <paramref name="store"/>'s hot tables, copies every cataloged segment not copied yet, verifies, and on
    /// success records the cutover (the server then starts on ClickHouse). Nothing in the embedded folder is deleted.
    /// Each day's rows and fingerprint on the embedded side come from the checkpoints (one per segment, made from its staged
    /// rows), on ClickHouse's from one aggregation by day; with a <paramref name="baseline"/>, ClickHouse's come from it
    /// for days no segment outside it touches (a segment's rows change ClickHouse only on its own days: copied, or
    /// dual-written before it was sealed, and every committed row is in a segment once sealed here). A day whose
    /// fingerprints differ is checked row by row (<see cref="VerifyAsync"/>), unless the baseline checked it with the same
    /// fingerprints. Once the events pass, the rollups are copied (<see cref="CopyRollupsAsync"/>: nothing may build the
    /// store's meanwhile) and, last, checked to be as copied on both sides (<see cref="CheckRollupsAsync"/>).
    /// </summary>
    /// <returns>Per-day counts; days where ClickHouse has more rows (segments retention deleted after they were copied) only warn.</returns>
    /// <exception cref="VerificationFailedException">Rows missing in ClickHouse, stored twice, or stored differently.</exception>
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

        // A dual-write the server gave up on (a timeout, or its shutdown) may still be running in ClickHouse.
        await WaitForAbandonedWritesAsync(cancellationToken);
        // The versions first: a mutation made after them has a higher one; one made before is listed below, or ended.
        var highest = await HighestVersionsAsync(cancellationToken);
        var mutations = await RefusePendingMutationsAsync(cancellationToken);
        var pending = catalog.Values.SelectMany(c => c).OrderBy(s => s.MinTimestamp).Select(s => s.Path).Where(p => !_state.Copied.ContainsKey(p));
        await CopyAsync([.. pending], progress, cancellationToken);

        // Per segment: the catalog's count is what the copy found in the file and verified present in ClickHouse.
        foreach (var segment in catalog.Values.SelectMany(c => c))
        {
            if (!_state.Copied.TryGetValue(segment.Path, out var copy))
            {
                // Not copied, its file gone (the copy skips a missing file: retention, which uncatalogs it first).
                throw new EventMigrationException(
                    $"Segment {segment.Path} is in the catalog but its file is missing, so its rows can't be copied. Restore it from a backup of the data folder.");
            }

            if (copy.Rows != segment.Rows)
            {
                throw new EventMigrationException($"Segment {segment.Path} has {segment.Rows} rows in the catalog but {copy.Rows} were copied.");
            }
        }

        var days = new List<DayCount>();
        var counted = new Dictionary<string, Dictionary<DateOnly, DayPrint>>();
        var versions = new Dictionary<string, IReadOnlyList<DayVersion>?>();
        var inserted = new Dictionary<string, Dictionary<DateOnly, long>>();
        foreach (var signal in Signals)
        {
            var segments = catalog[signal.Name];
            // Fingerprints the older checkpoints first, so every segment's days are known below.
            var embedded = await CountEmbeddedDaysAsync(segments, cancellationToken);
            Dictionary<DateOnly, DayPrint> clickHouse;
            var reused = new List<DayCount>();

            // Before counting (no mutation is running, and a change since but the check's copies is refused below).
            versions[signal.Name] = await DayVersionsAsync(signal, cancellationToken);
            if (baseline?.Versions?.GetValueOrDefault(signal.Name) is null || versions[signal.Name] is null)
            {
                // Without a baseline, or with one whose days' versions are unknown: every day.
                clickHouse = await CountClickHouseDaysAsync(signal, null, cancellationToken);
            }
            else
            {
                // The days of the segments copied since the baseline, cataloged or deleted since (retention): their rows
                // reached ClickHouse after it (every cataloged segment is copied by now).
                var recount = _state.Copied.Values.Where(c => c.Signal == signal.Name && !baseline.Segments.Contains(c.Path))
                    .SelectMany(c => c.Days ?? []).Select(d => d.Day).ToHashSet();
                clickHouse = new Dictionary<DateOnly, DayPrint>(baseline.ClickHouse.GetValueOrDefault(signal.Name) ?? []);

                // A baseline the command saved may be days old: ClickHouse's rows per day now (reading the time column
                // only); a day whose count isn't the baseline's changed since in a way no segment sealed since explains
                // (rows deleted, or written there otherwise), so its fingerprint is made again. (The server's own, made
                // by the same run, goes by the versions below.)
                if (baseline.Saved)
                {
                    var rows = await CountClickHouseRowsAsync(signal, cancellationToken);
                    recount.UnionWith(rows.Keys.Union(clickHouse.Keys).Where(d => rows.GetValueOrDefault(d) != clickHouse.GetValueOrDefault(d).Rows));
                }

                // And a day whose version or rows changed: rows written or changed in place since (a mutation, also one
                // ended part way, or a partition attached or replaced), or a part dropped or detached, whatever the count
                // above. (The server's own baseline too: its checks may have run for hours; their repairs changed their
                // days' versions, which are counted again.)
                var then = baseline.Versions!.GetValueOrDefault(signal.Name)!.ToDictionary(v => v.Day);
                var now = versions[signal.Name]!.ToDictionary(v => v.Day);
                recount.UnionWith(now.Keys.Union(then.Keys).Where(d => now.GetValueOrDefault(d) != then.GetValueOrDefault(d)));
                if (recount.Count > 0)
                {
                    var recounted = await CountClickHouseDaysAsync(signal, recount, cancellationToken);
                    foreach (var day in recount)
                    {
                        clickHouse[day] = recounted.GetValueOrDefault(day);
                    }
                }

                if (baseline.CheckedDays?.GetValueOrDefault(signal.Name) is { } known)
                {
                    reused.AddRange(known.Where(k => embedded.GetValueOrDefault(k.Key) == k.Value.Embedded && clickHouse.GetValueOrDefault(k.Key) == k.Value.ClickHouse)
                        .Select(k => k.Value.Verdict));
                }
            }

            var others = embedded.Keys.Union(clickHouse.Keys).Except(reused.Select(r => r.Day)).ToHashSet();
            var verified = await VerifyAsync(signal, segments, segments, embedded, clickHouse, others, cancellationToken);
            days.AddRange(reused);
            days.AddRange(verified);
            inserted[signal.Name] = verified.Where(d => d.Inserted > 0).ToDictionary(d => d.Day, d => d.Inserted);
            counted[signal.Name] = clickHouse;
        }

        days = [.. days.OrderBy(d => d.Signal, StringComparer.Ordinal).ThenBy(d => d.Day)];
        var failed = days.Any(d => d.Failed);
        if (!failed)
        {
            // Left by interrupted copies (of segments since deleted by retention; others were recopied) and checks, whatever
            // their segment: the database was empty when the migration started (OpenAsync), so the tables named as the
            // migration's staging and check tables are its own; none is in use (WaitForAbandonedWritesAsync).
            var checks = Signals.Select(CheckTable).ToHashSet(StringComparer.Ordinal);
            foreach (var table in (await StagingTablesAsync(cancellationToken)).Where(t => checks.Contains(StagingOf(t)) || IsStagingTable(StagingOf(t))))
            {
                await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {table}", null, null, cancellationToken);
            }

            // The rollups' buckets and progress, now that the events they were built from are verified. Their tables aren't
            // the signal tables the check below looks at, so these copies neither trip it nor hide a change from it.
            RollupsCopied = await CopyRollupsAsync(store, cancellationToken);
        }

        // Last before the switch is recorded: anything but the check's own copies that changed the tables meanwhile (a
        // mutation begun, also one ended part way; rows written, dropped or replaced otherwise) may have changed rows after
        // they were counted or checked. The baseline isn't saved back: the days changed have other versions.
        await RefuseChangesDuringCheckAsync(mutations, highest, versions, counted, inserted, cancellationToken);
        if (failed)
        {
            // The days the check counted again (after copying rows ClickHouse lacked) are current: a later cutover from the
            // saved baseline starts from them.
            if (baseline?.Saved == true)
            {
                SaveBaseline([.. _state.Copied.Keys], counted, versions);
            }

            throw new VerificationFailedException(days);
        }

        // And the rollups still as copied, on both sides.
        await CheckRollupsAsync(store, cancellationToken);
        _state = _state with
        {
            Phase = EventMigrationPhase.CutOver,
            CutOverAt = DateTimeOffset.UtcNow,
            Baseline = null,
            Suspect = [],
            CutOverUnknownFrames = UnknownFrameNames.Fail,
        };
        _state.Write(_dataPath);

        // Nothing stages a segment again once cut over.
        PlaceholderFrameList.DeleteAll(_dataPath);
        return days;
    }

    public void Dispose()
    {
        _client.Dispose();
        _parquet.Dispose();
        _lock.Dispose();
    }

    /// <summary>
    /// Copies the rollups' buckets and progress (<c>rollup_rows</c> and <c>rollup_state</c>: watermark, floor, layout
    /// and restored mark) from <paramref name="store"/> to ClickHouse, each rollup as a build of its own that replaces
    /// whatever ClickHouse held for its data key (<see cref="ClickHouseEventStore.ImportRollupAsync"/>), and checkpointed
    /// in the state as it goes (<see cref="EventMigrationState.Rollups"/>): one unchanged on both sides since its
    /// checkpoint isn't copied again. Rollups ClickHouse holds that the store doesn't (an earlier cutover's, deleted
    /// since) are deleted. Nothing may build the store's rollups meanwhile: the server is stopped, or the one running the
    /// cutover has paused its rollup builder (and keeps it paused once switched, until it restarts on ClickHouse). Late
    /// events noted and not yet built in stay noted in the metadata, for the builder on ClickHouse.
    /// </summary>
    /// <returns>How many rollups were copied.</returns>
    private async Task<int> CopyRollupsAsync(DuckDbEventStore store, CancellationToken cancellationToken)
    {
        using var target = ClickHouseEventStore.Connect(_state.ConnectionString, RollupCopyTimeout);
        var embedded = await store.ListRollupExportsAsync(cancellationToken);
        foreach (var gone in (await target.ListRollupsAsync(cancellationToken)).Keys.Where(k => !embedded.ContainsKey(k)))
        {
            await target.DeleteRollupAsync(gone, cancellationToken);
        }

        // Rows of imports an earlier run left without a state (it failed, or was cut off, before naming them); never those
        // recorded as copied (named, though a replica that answers may not have the state yet).
        await target.DeleteUnreadBuildsAsync(CopiedBuilds(), cancellationToken);

        var checkpoints = _state.Rollups.Where(r => embedded.ContainsKey(r.Key)).ToDictionary();
        if (checkpoints.Count != _state.Rollups.Count)
        {
            _state = _state with { Rollups = new Dictionary<Guid, RollupCheckpoint>(checkpoints) };
            _state.Write(_dataPath);
        }

        var folder = Path.GetDirectoryName(EventMigrationState.PathIn(_dataPath))!;
        var copied = 0;
        foreach (var (key, rollup) in embedded.OrderBy(r => r.Key))
        {
            if (await CopiedAsync(target, key, rollup, cancellationToken))
            {
                continue;
            }

            // Beside the state, as a profile segment's names (StageAsync), and deleted once sent.
            var file = Path.Combine(folder, $"rollup-{key:N}.parquet");
            try
            {
                if (await store.ExportRollupAsync(key, file, cancellationToken) is not { } exported)
                {
                    // Deleted meanwhile (it can't be, with nothing building): the check below refuses.
                    continue;
                }

                var build = await target.ImportRollupAsync(
                    key, exported.Progress, file, exported.Rows, $"telltail-migration:{_database}:rollup_{key:N}:", cancellationToken);
                var progress = exported.Progress;
                checkpoints[key] = new RollupCheckpoint(
                    build, progress.Signature, progress.Watermark, progress.Floor, progress.Restored, exported.Rows, exported.Print, DateTimeOffset.UtcNow);
                _state = _state with { Rollups = new Dictionary<Guid, RollupCheckpoint>(checkpoints) };
                _state.Write(_dataPath);
                copied++;
            }
            finally
            {
                File.Delete(file);
            }

            RollupCopied?.Invoke(key);
        }

        return copied;
    }

    /// <summary>
    /// Refuses the cutover unless ClickHouse holds every rollup of <paramref name="store"/> as its checkpoint says it was
    /// copied, and no other: something built the store's rollups since, or wrote ClickHouse's.
    /// </summary>
    private async Task CheckRollupsAsync(DuckDbEventStore store, CancellationToken cancellationToken)
    {
        using var target = ClickHouseEventStore.Connect(_state.ConnectionString, RollupCopyTimeout);

        // Rows of this run's imports that failed part way, before the state named them (every copied build is named now).
        await target.DeleteUnreadBuildsAsync(CopiedBuilds(), cancellationToken);
        var embedded = await store.ListRollupExportsAsync(cancellationToken);
        foreach (var key in embedded.Keys.Union((await target.ListRollupsAsync(cancellationToken)).Keys).Order())
        {
            if (!embedded.TryGetValue(key, out var rollup) || !await CopiedAsync(target, key, rollup, cancellationToken))
            {
                throw new RetryableMigrationException(
                    $"The buckets of rollup data key {key} changed during the cutover, in the embedded store or in ClickHouse, so ClickHouse " +
                    "may not hold them as the embedded store does. Cut over again.");
            }
        }
    }

    // The builds the state records as copied: each named by its rollup's state once its import returned.
    private HashSet<Guid> CopiedBuilds() => [.. _state.Rollups.Values.Select(r => r.Build)];

    // Whether ClickHouse holds the rollup as the embedded store has it now: its checkpoint is of these rows and progress,
    // and ClickHouse's state names the checkpoint's build, with that progress and as many rows.
    private async Task<bool> CopiedAsync(ClickHouseEventStore target, Guid key, RollupExport rollup, CancellationToken cancellationToken)
    {
        var progress = rollup.Progress;
        return _state.Rollups.TryGetValue(key, out var done)
            && done.Signature == progress.Signature && done.Watermark == progress.Watermark && done.Floor == progress.Floor
            && done.Restored == progress.Restored && done.Rows == rollup.Rows && done.Print == rollup.Print
            && await target.RollupCopyAsync(key, cancellationToken) is { } copy
            && copy.Build == done.Build && copy.Progress == progress && copy.Rows == rollup.Rows;
    }

    /// <summary>
    /// Waits, under the migration's lock, for the server's dual-writes (<see cref="DualWriteComment"/>) that started in
    /// ClickHouse before this call and still run there: the server gave up on them (a timeout, or its shutdown) but
    /// ClickHouse goes on, and a copy of the segment holding their rows, not seeing them yet, would store them twice. They
    /// are never stopped: ClickHouse 26.x may still store a stopped insert's rows after it has left the process list. One
    /// still running after <see cref="AbandonedWriteTimeout"/> stops the migration (try again later); a dual-write started
    /// after this call holds rows of later batches only, in no segment listed before it. Before that, ends the statements
    /// of the migration's own earlier copies and checks still running there (<see cref="StopEarlierRunsAsync"/>).
    /// </summary>
    internal async Task WaitForAbandonedWritesAsync(CancellationToken cancellationToken)
    {
        await StopEarlierRunsAsync(cancellationToken);
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("comment", DualWriteComment);
        parameters.AddParameter("since", Convert.ToInt64(
            await _client.ExecuteScalarAsync("SELECT toUnixTimestamp64Micro(now64(6))", null, null, cancellationToken), CultureInfo.InvariantCulture));
        const string Running =
            """
            SELECT count() FROM system.processes
            WHERE current_database = currentDatabase() AND query_kind = 'Insert' AND Settings['log_comment'] = {comment:String}
              AND elapsed * 1e6 > toUnixTimestamp64Micro(now64(6)) - {since:Int64}
            """;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AbandonedWriteTimeout);
        try
        {
            while (await CountAsync(_client, Running, timeout.Token, parameters) > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RetryableMigrationException(
                "A write of new data the server gave up on is still running in ClickHouse; copying its rows now could store them twice. Try again once it ends.");
        }
    }

    /// <summary>
    /// Ends the statements of the migration's own earlier copies and checks still running in ClickHouse, whatever their
    /// segment (<see cref="StopEarlierCopyAsync"/>): under the lock, every one is an earlier run's. One of a segment since
    /// deleted (retention, or a rewrite's retired file reaped) is redone no more, so no redo waits for it, and its inserts
    /// into the real tables would land after this run copied the same rows from another segment, or counted them.
    /// </summary>
    private Task StopEarlierRunsAsync(CancellationToken cancellationToken) =>
        StopEarlierCopyAsync($"telltail-migration:{_database}:", "copy or check of the migration", cancellationToken);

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
            _state = _state with
            {
                Copied = new Dictionary<string, SegmentCheckpoint>(_state.Copied) { [path] = checkpoint },
                Suspect = _state.Suspect.Contains(path) ? [.. _state.Suspect.Where(p => p != path)] : _state.Suspect,
            };
            _state.Write(_dataPath);
            progress?.Report(new EventMigrationProgress(signal.Name, path, i + 1, paths.Count, checkpoint.Rows, checkpoint.Inserted, unknownFrames));
        }

        return copied;
    }

    /// <summary>
    /// Stage (<see cref="StageAsync"/>) → the copies of each row the table lacks, a part of the staged rows' light keys at a
    /// time (<see cref="MoveAsync"/>), then checks the table holds every staged row as often as the segment does and records
    /// the segment's rows per day with their fingerprint (<see cref="PrintsAsync"/>), from the staged rows. A segment an
    /// earlier version may have copied part of (<see cref="EventMigrationState.Suspect"/>) is checked first
    /// (<see cref="AmbiguousAsync"/>).
    /// </summary>
    private async Task<(SegmentCheckpoint Checkpoint, int UnknownFrames)> CopySegmentAsync(Signal signal, string path, CancellationToken cancellationToken)
    {
        var stage = await StageAsync(signal, path, cancellationToken);
        var inserted = 0L;
        if (stage.Rows > 0)
        {
            var range = await RangeAsync(signal, stage.Source, stage.QueryId + "range", cancellationToken);
            var parts = PartsOf(stage.Rows);
            if (_state.Suspect.Contains(path))
            {
                for (var part = 0; part < parts; part++)
                {
                    if (await AmbiguousAsync(signal, stage, range, parts, part, cancellationToken) is > 0 and var ambiguous)
                    {
                        throw new EventMigrationException(
                            $"Segment {path}: {ambiguous} of its rows' ids and ingest times are in ClickHouse in another form, which an earlier " +
                            "version's copy of this segment, interrupted before its checkpoint, may have stored; copying them would store them " +
                            "twice. Start the migration over: drop the ClickHouse database (or name an empty one) and delete " +
                            "migration/clickhouse.json in the data folder.");
                    }
                }
            }

            for (var part = 0; part < parts; part++)
            {
                inserted += await MoveAsync(signal, stage, range, parts, part, cancellationToken);
            }

            Moved?.Invoke(path);

            // Every staged row is there, as often as the segment holds it (rows more often there: the cutover checks).
            for (var part = 0; part < parts; part++)
            {
                if (await CountAsync($"SELECT sum(m_n) FROM ({NeedQuery(signal, stage.Source, range, InPart(signal, parts, part))})",
                    stage.QueryId + "absent" + PartSuffix(parts, part), cancellationToken, spill: true) is > 0 and var missing)
                {
                    throw new EventMigrationException($"Segment {path}: {missing} of its rows not found in ClickHouse after the copy, as often as it holds them.");
                }
            }
        }

        var days = await PrintsAsync(signal, stage.Source, "1", stage.QueryId + "days", cancellationToken);
        await DropStageAsync(stage, cancellationToken);
        return (new SegmentCheckpoint(
            signal.Name, path, stage.Rows, inserted, DateTimeOffset.UtcNow, ToSegmentDays(days), SegmentCheckpoint.CurrentPrintVersion,
            Placeholders: PlaceholderFrameList.Write(_dataPath, stage.UnknownFrames)),
            stage.UnknownFrames.Count);
    }

    /// <summary>
    /// Moves one part of a staged segment's rows (<paramref name="part"/> of <paramref name="parts"/>, by a hash of the
    /// light key) into the table: each row as many times as the segment holds it, less the copies the table has (in the
    /// staged time range, with a light key of the part's: the table's rows the staged ones may be, read by those light keys
    /// first). The counts are an aggregation by row identity that spills to disk; the rows to insert are kept by their
    /// identities' hash in a table of the segment's (<see cref="NeedTable"/>), and the server holds the part's light keys,
    /// and those hashes a part of them at a time, as sets (<see cref="KeysPerPart"/> bounds both). Rows of which the table
    /// has no copy are inserted as they are; of the rest (rows alike in every column, some of which the table has: an
    /// interrupted move's), one of each, as many times as missing.
    /// </summary>
    /// <returns>The rows inserted.</returns>
    private async Task<long> MoveAsync(Signal signal, Stage stage, string range, int parts, int part, CancellationToken cancellationToken)
    {
        var suffix = PartSuffix(parts, part);
        var inPart = InPart(signal, parts, part);
        var need = NeedTable(stage.Staging);
        var queryId = stage.QueryId;
        await RunAsync($"DROP TABLE IF EXISTS {need}", queryId + "drop-need" + suffix, cancellationToken);
        await RunAsync($"CREATE TABLE {need} (n_key FixedString(16), n_n UInt64, n_s UInt64) ENGINE = MergeTree ORDER BY n_key", queryId + "create-need" + suffix, cancellationToken);
        await RunAsync($"INSERT INTO {need} {NeedQuery(signal, stage.Source, range, inPart)}", queryId + "need" + suffix, cancellationToken, spill: true);

        long rows, whole, partial;
        using (var reader = await _client.ExecuteReaderAsync(
            $"SELECT sum(n_n), countIf(n_n = n_s), countIf(n_n < n_s) FROM {need}", null, new QueryOptions { QueryId = queryId + "needed" + suffix }, cancellationToken))
        {
            await reader.ReadAsync(cancellationToken);
            rows = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
            whole = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
            partial = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture);
        }

        // A part of the identities at a time: a light key may hold many (versions of a row sent in one batch), so a part of
        // the light keys may have more than KeysPerPart of them.
        var keyParts = whole == 0 ? 0 : PartsOf(whole);
        for (var k = 0; k < keyParts; k++)
        {
            await RunAsync(
                $"""
                INSERT INTO {signal.Table} ({signal.Columns})
                SELECT {signal.Columns} FROM {stage.Source}
                WHERE {inPart} AND {signal.IdentityHash} IN (SELECT n_key FROM {need} WHERE n_n = n_s AND {KeyPart(keyParts, k)})
                SETTINGS max_partitions_per_insert_block = 0
                """,
                queryId + "move" + suffix + KeyPartSuffix(keyParts, k), cancellationToken);
        }

        keyParts = partial == 0 ? 0 : PartsOf(partial);
        for (var k = 0; k < keyParts; k++)
        {
            await RunAsync(
                CopiesInsert(signal, stage.Source, inPart, $"SELECT n_key, n_n FROM {need} WHERE n_n < n_s AND {KeyPart(keyParts, k)}"),
                queryId + "copies" + suffix + KeyPartSuffix(keyParts, k), cancellationToken);
        }

        await RunAsync($"DROP TABLE IF EXISTS {need}", queryId + "drop-need" + suffix, cancellationToken);
        return rows;
    }

    /// <summary>
    /// The staged rows of a part whose copies the table lacks (among the rows it may hold of them: in the staged range,
    /// with a light key of the part's), by their identities' hash: how many to insert (<c>n_n</c>) and how many the segment
    /// holds (<c>n_s</c>).
    /// </summary>
    private static string NeedQuery(Signal signal, string source, string range, string inPart) =>
        $"""
        SELECT m_key, toUInt64(sum(m_s) - sum(m_t)) AS m_n, toUInt64(sum(m_s)) FROM (
            SELECT {signal.IdentityHash} AS m_key, toInt64(1) AS m_s, toInt64(0) AS m_t FROM {source} WHERE {inPart}
            UNION ALL
            SELECT {signal.IdentityHash}, toInt64(0), toInt64(1) FROM {signal.Table}
            WHERE {range} AND {inPart} AND {signal.LightSet} IN (SELECT {signal.LightSet} FROM {source} WHERE {inPart})
        ) GROUP BY m_key HAVING sum(m_s) > sum(m_t)
        """;

    /// <summary>
    /// Inserts, of the rows of <paramref name="source"/> in <paramref name="inPart"/>, one per identity hash that
    /// <paramref name="need"/> (<c>n_key, n_n</c>) lists, <c>n_n</c> times (rows of one identity are alike in every column).
    /// The server holds the part's listed hashes, as a set and to join.
    /// </summary>
    private static string CopiesInsert(Signal signal, string source, string inPart, string need) =>
        $"""
        INSERT INTO {signal.Table} ({signal.Columns})
        SELECT {signal.Columns} FROM (
            SELECT *, arrayJoin(range(n.n_n)) AS m_copy FROM (
                SELECT *, {signal.IdentityHash} AS m_key FROM {source}
                WHERE {inPart} AND {signal.IdentityHash} IN (SELECT n_key FROM ({need}))
                LIMIT 1 BY m_key
            ) AS m INNER JOIN ({need}) AS n ON m.m_key = n.n_key
        )
        SETTINGS max_partitions_per_insert_block = 0, join_use_nulls = 0
        """;

    /// <summary>
    /// Of the staged rows of a part, how many light keys hold on a day a row the table lacks beside one the table holds that
    /// the segment doesn't (another form of a row, or another row with those ids and ingest time). For a segment an earlier
    /// version may have copied part of, that form may be its (an attribute rewrite keyed by light key), so the copy refuses
    /// rather than store the row twice; for any other, it is another segment's row, or one deleted since its copy, and the
    /// cutover tells them apart.
    /// </summary>
    private Task<long> AmbiguousAsync(Signal signal, Stage stage, string range, int parts, int part, CancellationToken cancellationToken)
    {
        var inPart = InPart(signal, parts, part);
        return CountAsync(
            $"""
            SELECT count() FROM (
                SELECT a_light FROM (
                    SELECT a_light, a_day, a_key, sum(a_s) AS a_ss, sum(a_t) AS a_tt FROM (
                        SELECT {signal.LightKey} AS a_light, toDate({signal.Time}) AS a_day, {signal.IdentityHash} AS a_key, toInt64(1) AS a_s, toInt64(0) AS a_t
                        FROM {stage.Source} WHERE {inPart}
                        UNION ALL
                        SELECT {signal.LightKey}, toDate({signal.Time}), {signal.IdentityHash}, toInt64(0), toInt64(1) FROM {signal.Table}
                        WHERE {range} AND {inPart} AND {signal.LightSet} IN (SELECT {signal.LightSet} FROM {stage.Source} WHERE {inPart})
                    ) GROUP BY a_light, a_day, a_key
                ) GROUP BY a_light, a_day HAVING countIf(a_ss > a_tt) > 0 AND countIf(a_ss = 0) > 0
            )
            """,
            stage.QueryId + "ambiguous" + PartSuffix(parts, part), cancellationToken, spill: true);
    }

    // The staged rows' time range, as a condition on the table (its literals let ClickHouse skip other days' partitions).
    private async Task<string> RangeAsync(Signal signal, string source, string queryId, CancellationToken cancellationToken)
    {
        using var reader = await _client.ExecuteReaderAsync(
            $"SELECT toString(min({signal.Time})), toString(max({signal.Time})) FROM {source}", null, new QueryOptions { QueryId = queryId }, cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return $"{signal.Time} BETWEEN toDateTime64({Literal(reader.GetString(0))}, 6, 'UTC') AND toDateTime64({Literal(reader.GetString(1))}, 6, 'UTC')";
    }

    // How many parts of its light keys a segment of so many rows moves in (KeysPerPart).
    private int PartsOf(long rows) => (int)Math.Clamp((rows + KeysPerPart - 1) / KeysPerPart, 1, int.MaxValue);

    private static string InPart(Signal signal, int parts, int part) =>
        parts == 1 ? "1" : $"cityHash64({signal.LightKey}) % {parts} = {part}";

    private static string PartSuffix(int parts, int part) => parts == 1 ? "" : part.ToString(CultureInfo.InvariantCulture);

    // One part of the identities (by their hash, n_key) a need table lists (MoveAsync, RepairAsync).
    private static string KeyPart(int parts, int part) => parts == 1 ? "1" : $"cityHash64(n_key) % {parts} = {part}";

    private static string KeyPartSuffix(int parts, int part) => parts == 1 ? "" : "_" + part.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Parquet file → staging table (native insert), checked against the file's row count, with the attributes to rewrite
    /// as ClickHouse stores them on ingest (<see cref="AttributesToFix"/>) rewritten into a table of their own that the
    /// rest reads (<see cref="Stage.Source"/>, <see cref="FixAttributesAsync"/>), so a staged row's identity is that of the
    /// row the table holds (dual-written, or copied before). The staging tables are recreated on a retry, so a half-done
    /// earlier attempt doesn't matter, once it has stopped (<see cref="StopEarlierCopyAsync"/>: every statement on a
    /// segment's staging tables has a query id of the segment's).
    /// </summary>
    private async Task<Stage> StageAsync(Signal signal, string path, CancellationToken cancellationToken)
    {
        var file = Path.Combine(_dataPath, path);
        var staging = StagingTable(signal, path);
        var queryId = $"telltail-migration:{_database}:{staging}:";
        await StopEarlierCopyAsync(queryId, $"copy of segment {path}", cancellationToken);
        await DropStageAsync(new Stage(staging, staging, queryId, 0, []), cancellationToken);
        await RunAsync($"CREATE TABLE {staging} AS {signal.Table}", queryId + "create", cancellationToken);

        await CheckColumnsAsync(signal, path, file, cancellationToken);
        var select = string.Join(", ", signal.ColumnList.Select(c => signal.Conversions.TryGetValue(c, out var e) ? $"{e} AS {c}" : c));
        var insert = $"INSERT INTO {staging} ({signal.Columns}) SELECT {select} FROM input({Literal(signal.ParquetStructure)}) FORMAT Parquet";

        // Profile segments store stacks as frame ids with the names in a frames file beside them; ClickHouse stores the
        // names (as LowCardinality, its own dictionary), so the file sent has them put back. Older files hold names already.
        // A lost frames file's names are looked up in the other frames files and the hot table (HotFrameNames; ids are
        // hashes of names).
        var named = signal.Table == "profile_samples" ? Path.Combine(Path.GetDirectoryName(EventMigrationState.PathIn(_dataPath))!, staging + ".parquet") : null;
        IReadOnlyList<ulong> unknownFrames = [];
        try
        {
            if (named is not null)
            {
                // Placeholders if this run says so; otherwise only for the ids the segment's copy wrote so (staged again to
                // check it), so a name that copy found is never replaced by one.
                var placeholders = UnknownFrames == UnknownFrameNames.Placeholder;
                IReadOnlySet<ulong>? allowed = null;
                var listLost = "";
                if (!placeholders && _state.Copied.GetValueOrDefault(path) is { } copied)
                {
                    try
                    {
                        allowed = copied.ReadPlaceholderFrames(_dataPath)?.ToHashSet();
                    }
                    catch (InvalidDataException e)
                    {
                        // Which ids the copy wrote so is unknown: none is taken for one, so every id named nowhere fails,
                        // with the same way out.
                        listLost = $" {e.Message} So none of the segment's frame ids could be taken for its copy's placeholders.";
                    }
                }

                var lost = new LostFrameNames(Path.Combine(_dataPath, DuckDbEventStore.ProfileSegmentsFolder), HotFrameNames, placeholders, allowed);
                try
                {
                    var written = await DuckDbEventStore.WriteProfileSegmentWithNamesAsync(_parquet, file, named, lost, cancellationToken);
                    unknownFrames = written ?? [];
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
                        $"{e.Message}{hot}{listLost} Restore {e.FramesFile} from a backup of the data folder, or copy the segment with those frames " +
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
        var staged = await CountAsync($"SELECT count() FROM {staging}", queryId + "staged", cancellationToken);
        if (staged != fileRows)
        {
            throw new EventMigrationException($"Segment {path} has {fileRows} rows but ClickHouse read {staged}.");
        }

        var source = await FixAttributesAsync(signal, path, staging, queryId, cancellationToken);
        return new Stage(staging, source, queryId, staged, unknownFrames);
    }

    private async Task DropStageAsync(Stage stage, CancellationToken cancellationToken)
    {
        await RunAsync($"DROP TABLE IF EXISTS {NeedTable(stage.Staging)}", stage.QueryId + "drop-need", cancellationToken);
        await RunAsync($"DROP TABLE IF EXISTS {FixedTable(stage.Staging)}", stage.QueryId + "drop-fixed", cancellationToken);

        // Fixes tables an attempt that failed or was cut off left (FixAttributesAsync drops each part's when it can).
        foreach (var fixes in (await StagingTablesAsync(cancellationToken)).Where(t => t != stage.Staging && StagingOf(t) == stage.Staging))
        {
            await RunAsync($"DROP TABLE IF EXISTS {fixes}", stage.QueryId + "drop-fixes", cancellationToken);
        }

        await RunAsync($"DROP TABLE IF EXISTS {stage.Staging}", stage.QueryId + "drop", cancellationToken);
    }

    // Runs a statement of a segment's copy (or a check) under a query id of its own (StopEarlierCopyAsync); spilling
    // aggregations past CountSpillBytes.
    private Task RunAsync(string sql, string queryId, CancellationToken cancellationToken, bool spill = false) =>
        _client.ExecuteNonQueryAsync(sql, null, new QueryOptions { QueryId = queryId, CustomSettings = spill ? SpillSettings() : null }, cancellationToken);

    private Dictionary<string, object> SpillSettings()
    {
        var settings = new Dictionary<string, object> { ["max_bytes_before_external_group_by"] = CountSpillBytes };
        if (ForceTwoLevelCount)
        {
            settings["group_by_two_level_threshold"] = 1;
            settings["group_by_two_level_threshold_bytes"] = 1;
        }

        return settings;
    }

    /// <summary>
    /// When the staged rows have attributes to rewrite (<see cref="AttributesToFix"/>, as ingest writes them), copies them
    /// into the staging table's <see cref="FixedTable"/> with those rewritten, and returns it (the staging table is dropped);
    /// else returns the staging table. The rewrites are joined by their text (<see cref="FixesTable"/>, of which a rewrite is
    /// a function), a part of the texts at a time, as many parts as keep each one's rewrites to about
    /// <see cref="FixBytesPerPart"/>, so the server holds one part's rewrites at once. A row to rewrite whose rewrite
    /// isn't found stops the copy rather than be stored empty.
    /// </summary>
    private async Task<string> FixAttributesAsync(Signal signal, string path, string staging, string queryId, CancellationToken cancellationToken)
    {
        if (!signal.ColumnList.Contains("attributes"))
        {
            return staging;
        }

        var bytes = await CountAsync($"SELECT sum(length(attributes)) FROM {staging} WHERE {AttributesToFix}", queryId + "to-fix", cancellationToken);
        if (bytes == 0)
        {
            return staging;
        }

        var fixedTable = FixedTable(staging);
        await RunAsync($"CREATE TABLE {fixedTable} AS {signal.Table}", queryId + "create-fixed", cancellationToken);
        var parts = (int)Math.Clamp((bytes + FixBytesPerPart - 1) / FixBytesPerPart, 1, int.MaxValue);
        for (var part = 0; part < parts; part++)
        {
            var inPart = parts == 1 ? "1" : $"cityHash64(attributes) % {parts} = {part}";

            // INSERT ... SELECT fills the columns in order, so the rewritten column takes a name of its own (the condition
            // reads the staged attributes).
            var columns = signal.Columns;
            var from = staging;
            try
            {
                if (await WriteAttributeFixesAsync(signal, path, staging, part, inPart, $"{queryId}fix{part}-", cancellationToken))
                {
                    columns = signal.Columns.Replace("attributes", $"if({AttributesToFix}, tql_fix.fixed, attributes) AS tql_attributes", StringComparison.Ordinal);
                    from = $"{staging} LEFT ANY JOIN {FixesTable(staging, part)} AS tql_fix ON {staging}.attributes = tql_fix.original";
                }

                await RunAsync(
                    $"""
                    INSERT INTO {fixedTable} ({signal.Columns})
                    SELECT {columns} FROM {from} WHERE {inPart}
                    SETTINGS max_partitions_per_insert_block = 0, join_use_nulls = 0
                    """,
                    queryId + "fix" + PartSuffix(parts, part), cancellationToken);
            }
            catch
            {
                // The fixes table (Memory) holds its rows in the server's memory until it is dropped: a part that fails
                // drops it too, if it can in a while (else the redo or the cutover does: DropStageAsync).
                try
                {
                    using var drop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await _client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {FixesTable(staging, part)}", null, new QueryOptions { UseSession = false }, drop.Token);
                }
                catch (Exception e) when (e is ClickHouseServerException or HttpRequestException or IOException or OperationCanceledException)
                {
                }

                throw;
            }

            await RunAsync($"DROP TABLE IF EXISTS {FixesTable(staging, part)}", queryId + "drop-fixes" + PartSuffix(parts, part), cancellationToken);
        }

        await RunAsync($"DROP TABLE IF EXISTS {staging}", queryId + "drop-staged", cancellationToken);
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
    /// Ends an earlier copy of the segment (or check) still running in ClickHouse (its statements' ids start with
    /// <paramref name="queryId"/>): its inserts would add rows beside the redo, which can't see them yet, so they'd be stored
    /// twice. Its statements on the migration's own tables are stopped (the redo drops and makes those again); its inserts
    /// into the signal's table (<see cref="SignalWrites"/>) are waited for, never stopped: ClickHouse 26.x may still store a
    /// stopped insert's rows after it has left the process list, where nothing tells it apart. One that runs on past
    /// <see cref="EarlierCopyTimeout"/> stops the redo (try again later).
    /// </summary>
    private async Task StopEarlierCopyAsync(string queryId, string what, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("prefix", queryId);
        parameters.AddParameter("writes", SignalWrites);
        const string Running = "SELECT count() FROM system.processes WHERE startsWith(query_id, {prefix:String})";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(EarlierCopyTimeout);
        try
        {
            if (await CountAsync(_client, Running, timeout.Token, parameters) == 0)
            {
                return;
            }

            // Outside any session: a session busy with the query would refuse the kill. ClickHouse 26.x refuses a kill that
            // finds no query (its writes alone run, or the rest ended meanwhile).
            try
            {
                await _client.ExecuteNonQueryAsync(
                    "KILL QUERY WHERE startsWith(query_id, {prefix:String}) AND NOT match(query_id, {writes:String}) ASYNC",
                    parameters, new QueryOptions { UseSession = false }, timeout.Token);
            }
            catch (ClickHouseServerException e) when (e.ErrorCode == NothingToKill)
            {
            }

            while (await CountAsync(_client, Running, timeout.Token, parameters) > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RetryableMigrationException($"An earlier {what} is still writing in ClickHouse; try again once it ends.");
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
    /// alone, and finds their rewrites by their text (<see cref="FixesTable"/>); so does the cutover's check, which stages
    /// the segments the same way.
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
    /// rewrite (<see cref="FixAttributesAsync"/>) takes: the server holds about twice that in the fixes table, and the same
    /// again to join it. Settable for tests.
    /// </summary>
    internal long FixBytesPerPart { get; set; } = 128L * 1024 * 1024;

    /// <summary>
    /// Writes the rewrites of the staged attributes to fix (<see cref="AttributesToFix"/>) of the rows in one part of the
    /// rewrite (<paramref name="inPart"/>, a condition) to the staging table's <see cref="FixesTable"/>, keyed by the
    /// attributes' text, of which the rewrite is a function (two rows with one light key, a span sent twice in one batch,
    /// may differ in attributes). Each text is rewritten once, and sent as read, a few MB to an insert (in the request
    /// body), however many there are. Throws if a row to fix has no rewrite there. False when there's none to fix in the
    /// part. Its read and check carry ids that start with <paramref name="queryId"/>, so a redo stops them too
    /// (<see cref="StopEarlierCopyAsync"/>); the driver gives each insert an id of its own, and the redo drops and makes
    /// the table again before inserting.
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
            $"SELECT count() FROM {staging} WHERE {inPart} AND {AttributesToFix} AND attributes NOT IN (SELECT original FROM {table})",
            queryId + "check", cancellationToken);
        if (unmatched != 0)
        {
            throw new EventMigrationException($"Segment {path}: {unmatched} rows' attributes to rewrite have no rewrite.");
        }

        return true;
    }

    /// <summary>
    /// Per-day rows and fingerprints of the cataloged segments (hot is empty after the seal), from their checkpoints; a
    /// checkpoint without current fingerprints (made by an earlier version) has its file staged again first (<see cref="RecountAsync"/>).
    /// </summary>
    private async Task<Dictionary<DateOnly, DayPrint>> CountEmbeddedDaysAsync(IReadOnlyList<SegmentInfo> segments, CancellationToken cancellationToken)
    {
        var days = new Dictionary<DateOnly, DayPrint>();
        foreach (var segment in segments)
        {
            var checkpoint = _state.Copied[segment.Path];
            foreach (var day in checkpoint.Fingerprinted ? checkpoint.Days! : await RecountAsync(segment.Path, cancellationToken))
            {
                days[day.Day] = days.GetValueOrDefault(day.Day).Add(new DayPrint(day.Rows, day.Hash1!.Value, day.Hash2!.Value));
            }
        }

        return days;
    }

    /// <summary>
    /// Stages an older checkpoint's file again (<see cref="StageAsync"/>) for its rows and fingerprints per day, and saves
    /// them in its checkpoint: one file at a time, and a cutover run again doesn't redo it.
    /// </summary>
    private async Task<IReadOnlyList<SegmentDay>> RecountAsync(string path, CancellationToken cancellationToken)
    {
        var checkpoint = _state.Copied[path];
        var signal = Signals.Single(s => s.Name == checkpoint.Signal);
        if (!File.Exists(Path.Combine(_dataPath, path)))
        {
            throw new EventMigrationException(
                $"Segment {path} is in the catalog but its file is missing, so its rows can't be counted. Restore it from a backup of the data folder.");
        }

        var stage = await StageAsync(signal, path, cancellationToken);
        var days = ToSegmentDays(await PrintsAsync(signal, stage.Source, "1", stage.QueryId + "days", cancellationToken));
        await DropStageAsync(stage, cancellationToken);
        _state = _state with
        {
            Copied = new Dictionary<string, SegmentCheckpoint>(_state.Copied)
            {
                // The lost frame names staged as placeholders (told to, or the checkpoint's own) are staged so again.
                [path] = checkpoint with
                {
                    Days = days,
                    PrintVersion = SegmentCheckpoint.CurrentPrintVersion,
                    PlaceholderFrames = null,
                    Placeholders = PlaceholderFrameList.Write(_dataPath, stage.UnknownFrames),
                },
            },
        };
        _state.Write(_dataPath);
        if (checkpoint.Placeholders is { } replaced && !_state.Copied.Values.Any(c => c.Placeholders == replaced))
        {
            // No longer named (a list is named by its content, so one replaced is another's only if they're equal).
            replaced.TryDelete(_dataPath);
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

    /// <summary>ClickHouse's rows and fingerprints per day: every day, or only <paramref name="only"/>.</summary>
    private Task<Dictionary<DateOnly, DayPrint>> CountClickHouseDaysAsync(Signal signal, IReadOnlySet<DateOnly>? only, CancellationToken cancellationToken) =>
        PrintsAsync(signal, signal.Table, ClickHouseDays(signal, only), null, cancellationToken);

    /// <summary>
    /// The rows of <paramref name="table"/> (the signal's, or a staging table) per day, and their fingerprint: the sums,
    /// modulo 2^64, of two 64-bit hashes of each row's identity (<see cref="Signal.Identity"/>). It is probabilistic: two
    /// multisets of rows with the same count and sums are taken for the same rows, as often each, though different ones
    /// match by a chance of about 2^-128 (independent hashes assumed), and the identity's text is ClickHouse's
    /// (<c>toString</c>), so a ClickHouse upgrade that writes a type's text otherwise makes every day differ, and the
    /// cutover checks them all row by row: slow, not wrong. Grouped by day alone, so it holds a few numbers per day
    /// whatever the rows.
    /// </summary>
    private async Task<Dictionary<DateOnly, DayPrint>> PrintsAsync(
        Signal signal, string table, string where, string? queryId, CancellationToken cancellationToken)
    {
        var prints = new Dictionary<DateOnly, DayPrint>();
        using var reader = await _client.ExecuteReaderAsync(
            $"""
            SELECT toString(toDate({signal.Time})) AS d, count(), sumWithOverflow(cityHash64({signal.Identity})), sumWithOverflow(sipHash64({signal.Identity}))
            FROM {table} WHERE {where} GROUP BY d
            """,
            null, new QueryOptions { QueryId = queryId }, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            prints[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = new DayPrint(
                Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                Convert.ToUInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                Convert.ToUInt64(reader.GetValue(3), CultureInfo.InvariantCulture));
        }

        return prints;
    }

    // ClickHouse's rows of the signal per day (reading its time column only).
    private async Task<Dictionary<DateOnly, long>> CountClickHouseRowsAsync(Signal signal, CancellationToken cancellationToken)
    {
        var rows = new Dictionary<DateOnly, long>();
        using var reader = await _client.ExecuteReaderAsync(
            $"SELECT toString(toDate({signal.Time})) AS d, count() FROM {signal.Table} GROUP BY d", null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
        }

        return rows;
    }

    private static List<SegmentDay> ToSegmentDays(Dictionary<DateOnly, DayPrint> prints) =>
        [.. prints.OrderBy(p => p.Key).Select(p => new SegmentDay(p.Key, p.Value.Rows, p.Value.Hash1, p.Value.Hash2))];

    private void SaveBaseline(
        IReadOnlyList<string> segments, Dictionary<string, Dictionary<DateOnly, DayPrint>> days,
        IReadOnlyDictionary<string, IReadOnlyList<DayVersion>?> versions)
    {
        _state = _state with
        {
            Baseline = new SavedBaseline(
                DateTimeOffset.UtcNow, [.. segments.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                days.ToDictionary(s => s.Key, s => (IReadOnlyList<SegmentDay>)ToSegmentDays(s.Value)), SegmentCheckpoint.CurrentPrintVersion,
                Known(versions)),
        };
        _state.Write(_dataPath);
    }

    /// <summary>The signals whose days' versions are known (a <c>null</c> one is counted in full by the cutover).</summary>
    private static Dictionary<string, IReadOnlyList<DayVersion>> Known(IReadOnlyDictionary<string, IReadOnlyList<DayVersion>?> versions) =>
        versions.Where(v => v.Value is not null).ToDictionary(v => v.Key, v => v.Value!);

    /// <summary>
    /// Counts a signal's days in ClickHouse (<see cref="CountClickHouseDaysAsync"/>) with their versions, read first
    /// (<see cref="DayVersionsAsync"/>: a write, or a mutation made after, raises a day's version past them). The versions
    /// are <c>null</c> (the cutover then counts every day) if a mutation of the table still ran once they were read, or
    /// began meanwhile: a mutation raises a day's version with the first part it rewrites there, so one that had
    /// rewritten a part of a day when the versions were read changes the day's other parts unseen. The mutations are read
    /// after the versions: one ended (done, or killed, which lists it no more) by then changes no row after the count.
    /// </summary>
    private async Task<(Dictionary<DateOnly, DayPrint> Days, IReadOnlyList<DayVersion>? Versions)> CountWithVersionsAsync(
        Signal signal, CancellationToken cancellationToken)
    {
        if (Counting is { } counting)
        {
            await counting(signal.Name, false, cancellationToken);
        }

        var versions = await DayVersionsAsync(signal, cancellationToken);
        var before = (await MutationsAsync(cancellationToken)).GetValueOrDefault(signal.Table, NoMutations);
        var days = await CountClickHouseDaysAsync(signal, null, cancellationToken);
        if (Counting is { } counted)
        {
            await counted(signal.Name, true, cancellationToken);
        }

        var after = (await MutationsAsync(cancellationToken)).GetValueOrDefault(signal.Table, NoMutations);
        return (days, before.Running.Length == 0 && before == after ? versions : null);
    }

    /// <summary>
    /// Refuses the cutover while ClickHouse runs a mutation of a signal's table: it may change rows after they are checked
    /// (one that has changed some since a baseline has raised those days' versions, <see cref="DayVersionsAsync"/>).
    /// </summary>
    /// <returns>The tables' mutations (<see cref="MutationsAsync"/>), none running: the cutover refuses one begun since.</returns>
    private async Task<IReadOnlyDictionary<string, Mutations>> RefusePendingMutationsAsync(CancellationToken cancellationToken)
    {
        var mutations = await MutationsAsync(cancellationToken);
        if (Signals.FirstOrDefault(s => mutations.GetValueOrDefault(s.Table, NoMutations).Running.Length > 0) is { } signal)
        {
            var id = mutations[signal.Table].Running;
            throw new RetryableMigrationException(
                $"ClickHouse is still running a mutation of the {signal.Table} table ({id}); rows it changes after the check would go unverified. " +
                $"Let it finish, or end it (KILL MUTATION WHERE database = {Literal(_database)} AND table = {Literal(signal.Table)} " +
                $"AND mutation_id = {Literal(id)}), then cut over again.");
        }

        return mutations;
    }

    /// <summary>
    /// A table's mutations as <c>system.mutations</c> lists them: every id (done or not), and the oldest one still running
    /// (empty if none). Ids only grow, so the same record later means no mutation began or ended meanwhile.
    /// </summary>
    private sealed record Mutations(string Ids, string Running);

    private static readonly Mutations NoMutations = new("", "");

    /// <summary>The signal tables' mutations (<see cref="Mutations"/>); a table with none isn't listed.</summary>
    private async Task<IReadOnlyDictionary<string, Mutations>> MutationsAsync(CancellationToken cancellationToken)
    {
        var mutations = new Dictionary<string, Mutations>(StringComparer.Ordinal);
        using var reader = await _client.ExecuteReaderAsync(
            $"""
            SELECT table, arrayStringConcat(arraySort(groupArray(mutation_id)), ' '), argMinIf(mutation_id, create_time, NOT is_done)
            FROM system.mutations
            WHERE database = currentDatabase() AND table IN ({string.Join(", ", Signals.Select(s => Literal(s.Table)))})
            GROUP BY table
            """,
            null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            mutations[reader.GetString(0)] = new Mutations(reader.GetString(1), reader.GetString(2));
        }

        return mutations;
    }

    /// <summary>
    /// The version of each day's data in the signal's table (<see cref="DayVersion"/>): per partition (the tables are
    /// partitioned by day, so a partition's id is its day as <c>yyyyMMdd</c>), the highest block number of its active
    /// parts or the mutation version a part was rewritten to, and their rows; <c>null</c> if a partition isn't a day.
    /// </summary>
    private async Task<IReadOnlyList<DayVersion>?> DayVersionsAsync(Signal signal, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", signal.Table);
        var versions = new List<DayVersion>();
        using var reader = await _client.ExecuteReaderAsync(
            """
            SELECT partition_id, max(greatest(max_block_number, toInt64(data_version))), sum(rows) FROM system.parts
            WHERE database = currentDatabase() AND table = {table:String} AND active GROUP BY partition_id ORDER BY partition_id
            """,
            parameters, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!DateOnly.TryParseExact(reader.GetString(0), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                return null;
            }

            versions.Add(new DayVersion(
                day, Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture), Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture)));
        }

        return versions;
    }

    /// <summary>
    /// Per signal table and partition, the highest block number or mutation version of its active parts
    /// (<see cref="DayVersionsAsync"/>): a mutation made after this has a higher one in each partition, and every part of
    /// the partition it rewrites gets it. Per partition, not per table: a plain <c>MergeTree</c> numbers blocks and
    /// mutations with one counter per table, but a <c>ReplicatedMergeTree</c> (one an operator made so: a <c>Replicated</c>
    /// database keeps a <c>MergeTree</c> as it is) and a cloud service's shared engine number them per partition, so there
    /// a mutation of a partition with low block numbers
    /// gets a version below another partition's blocks (#346).
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, long>>> HighestVersionsAsync(CancellationToken cancellationToken)
    {
        var highest = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        using var reader = await _client.ExecuteReaderAsync(
            $"""
            SELECT table, partition_id, max(greatest(max_block_number, toInt64(data_version))) FROM system.parts
            WHERE database = currentDatabase() AND active AND table IN ({string.Join(", ", Signals.Select(s => Literal(s.Table)))})
            GROUP BY table, partition_id
            """,
            null, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var table = reader.GetString(0);
            if (!highest.TryGetValue(table, out var partitions))
            {
                highest[table] = partitions = new Dictionary<string, long>(StringComparer.Ordinal);
            }

            partitions[reader.GetString(1)] = Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture);
        }

        return highest.ToDictionary(h => h.Key, h => (IReadOnlyDictionary<string, long>)h.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Per partition of the signal's table, the highest data version of its active parts that a mutation rewrote: a part's
    /// data version is its first block number until a mutation rewrites it, then that mutation's version (a merge keeps
    /// the highest of its parts', or its first block number if none was rewritten).
    /// </summary>
    private async Task<IReadOnlyDictionary<string, long>> RewrittenVersionsAsync(Signal signal, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("table", signal.Table);
        var rewritten = new Dictionary<string, long>(StringComparer.Ordinal);
        using var reader = await _client.ExecuteReaderAsync(
            """
            SELECT partition_id, max(toInt64(data_version)) FROM system.parts
            WHERE database = currentDatabase() AND table = {table:String} AND active AND toInt64(data_version) != min_block_number
            GROUP BY partition_id
            """,
            parameters, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rewritten[reader.GetString(0)] = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
        }

        return rewritten;
    }

    /// <summary>
    /// Refuses the cutover if anything but its own copies changed ClickHouse's tables during its check: a mutation begun
    /// (still listed, or <paramref name="mutations"/> otherwise changed), a part a mutation newer than
    /// <paramref name="highest"/> rewrote (one ended part way is listed no more: its parts are found by a data version
    /// above their own partition's in <paramref name="highest"/>, or in a partition made since, that isn't their first
    /// block, as an insert's is), a day whose version or rows aren't those it was counted with
    /// (<paramref name="counted"/>): rows written, dropped or detached otherwise (a day with fewer rows at the same version
    /// is fingerprinted again, so a merge that purged rows a lightweight DELETE had masked passes), or a day
    /// the check copied rows to (<paramref name="inserted"/>; its copies changed its version) whose fingerprint isn't the
    /// one counted right after them (<paramref name="prints"/>): rows written, dropped or replaced there since.
    /// </summary>
    private async Task RefuseChangesDuringCheckAsync(
        IReadOnlyDictionary<string, Mutations> mutations, IReadOnlyDictionary<string, IReadOnlyDictionary<string, long>> highest,
        IReadOnlyDictionary<string, IReadOnlyList<DayVersion>?> counted, IReadOnlyDictionary<string, Dictionary<DateOnly, DayPrint>> prints,
        IReadOnlyDictionary<string, Dictionary<DateOnly, long>> inserted, CancellationToken cancellationToken)
    {
        var since = await MutationsAsync(cancellationToken);
        foreach (var signal in Signals)
        {
            // Each partition's rewritten parts against its own highest version at the start (-1 for a partition made since).
            // On a plain MergeTree a partition's is never above the table's, so this is at least as strict as one per table.
            var start = highest.GetValueOrDefault(signal.Table) ?? new Dictionary<string, long>();
            if (since.GetValueOrDefault(signal.Table, NoMutations) != mutations.GetValueOrDefault(signal.Table, NoMutations)
                || (await RewrittenVersionsAsync(signal, cancellationToken)).Any(r => r.Value > start.GetValueOrDefault(r.Key, -1)))
            {
                throw new RetryableMigrationException(
                    $"ClickHouse ran a mutation of the {signal.Table} table during the check, so rows it changed may have gone unverified. Cut over again.");
            }

            RetryableMigrationException Changed(DateOnly day) => new(
                $"ClickHouse's {signal.Table} table changed on {day:yyyy-MM-dd} during the check, other than by the check's own copies " +
                "(rows written, dropped, replaced or detached there), so it may have gone unverified. Cut over again.");

            // The days the check copied rows to: their copies changed their versions, so their rows are fingerprinted again,
            // for the fingerprints counted right after the copies.
            var copied = inserted.GetValueOrDefault(signal.Name) ?? [];
            if (copied.Count > 0)
            {
                var recounted = await CountClickHouseDaysAsync(signal, copied.Keys.ToHashSet(), cancellationToken);
                var expected = prints.GetValueOrDefault(signal.Name) ?? [];
                foreach (var day in copied.Keys.Order())
                {
                    if (recounted.GetValueOrDefault(day) != expected.GetValueOrDefault(day))
                    {
                        throw Changed(day);
                    }
                }
            }

            if (counted.GetValueOrDefault(signal.Name) is not { } then || await DayVersionsAsync(signal, cancellationToken) is not { } now)
            {
                // A partition that isn't a day: the mutations and fingerprints above are all that is looked at.
                continue;
            }

            var before = then.ToDictionary(v => v.Day);
            var after = now.ToDictionary(v => v.Day);
            var fewer = new HashSet<DateOnly>();
            foreach (var day in before.Keys.Union(after.Keys).Where(d => !copied.ContainsKey(d)).Order())
            {
                var (was, @is) = (before.GetValueOrDefault(day) ?? new DayVersion(day, -1), after.GetValueOrDefault(day) ?? new DayVersion(day, -1));
                if (was.Version >= 0 && @is.Version <= was.Version && @is.Rows < was.Rows)
                {
                    // Fewer rows in the parts, the version kept (or lower, or the day gone: its newest parts, or all, removed):
                    // a part dropped or detached, or a merge that purged rows a lightweight DELETE had masked (system.parts
                    // counts those; a part left empty is removed). Only the first changes the rows a query sees, so the day
                    // is fingerprinted again for the one counted.
                    fewer.Add(day);
                }
                else if (was != @is)
                {
                    throw Changed(day);
                }
            }

            if (fewer.Count > 0)
            {
                var recounted = await CountClickHouseDaysAsync(signal, fewer, cancellationToken);
                var expected = prints.GetValueOrDefault(signal.Name) ?? [];
                foreach (var day in fewer.Order())
                {
                    if (recounted.GetValueOrDefault(day) != expected.GetValueOrDefault(day))
                    {
                        throw Changed(day);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Verifies a signal's days (every day of <paramref name="embedded"/> and <paramref name="clickHouse"/>, or the
    /// <paramref name="only"/> ones) against the cataloged <paramref name="segments"/> (of <paramref name="catalog"/>, the
    /// whole catalog of the signal). A day whose fingerprints match holds the same rows on both sides. A day the segments
    /// have no rows of holds only rows deleted from the embedded store since their copy (retention): a warning. Any other
    /// day is checked row by row (<see cref="CheckRowsAsync"/>), which copies the rows ClickHouse lacks and counts rows
    /// stored twice or differently. <paramref name="clickHouse"/> is updated for the days checked.
    /// </summary>
    private async Task<List<DayCount>> VerifyAsync(
        Signal signal, IReadOnlyList<SegmentInfo> segments, IReadOnlyList<SegmentInfo> catalog, Dictionary<DateOnly, DayPrint> embedded,
        Dictionary<DateOnly, DayPrint> clickHouse, IReadOnlySet<DateOnly>? only, CancellationToken cancellationToken)
    {
        var verdicts = new Dictionary<DateOnly, DayCount>();
        var check = new HashSet<DateOnly>();
        foreach (var day in embedded.Keys.Union(clickHouse.Keys).Where(d => only?.Contains(d) != false))
        {
            var (source, target) = (embedded.GetValueOrDefault(day), clickHouse.GetValueOrDefault(day));
            if (source == target || source.Rows == 0)
            {
                verdicts[day] = new DayCount(signal.Name, day, source.Rows, target.Rows, Deleted: source.Rows == 0 ? target.Rows : 0);
            }
            else
            {
                check.Add(day);
            }
        }

        if (check.Count > 0)
        {
            // Counts the checked days again, batch by batch (after their copies).
            foreach (var (day, verdict) in await CheckRowsAsync(signal, segments, catalog, check, embedded, clickHouse, cancellationToken))
            {
                verdicts[day] = verdict with { Embedded = embedded.GetValueOrDefault(day).Rows, ClickHouse = clickHouse.GetValueOrDefault(day).Rows };
            }
        }

        return [.. verdicts.Values.Where(d => d.Embedded > 0 || d.ClickHouse > 0)];
    }

    /// <summary>
    /// Checks <paramref name="days"/> row by row, in batches of days of about <see cref="CheckRowsPerBatch"/> rows
    /// (<see cref="CheckBatchAsync"/>), so the check table holds one batch's rows at a time. Rows ClickHouse holds beyond
    /// the segments that the copied segments since deleted (retention) held exactly are told by their fingerprints: the
    /// checkpoints of those segments (<see cref="DeletedPrints"/>) are the provenance that tells such a row from another
    /// form of a live row, which an earlier version's copy may have written. Each batch's days are counted again in
    /// <paramref name="clickHouse"/> right after its copies, so the cutover tells a later change by anything else from
    /// them (<see cref="RefuseChangesDuringCheckAsync"/>).
    /// </summary>
    private async Task<Dictionary<DateOnly, DayCount>> CheckRowsAsync(
        Signal signal, IReadOnlyList<SegmentInfo> segments, IReadOnlyList<SegmentInfo> catalog, IReadOnlySet<DateOnly> days,
        IReadOnlyDictionary<DateOnly, DayPrint> embedded, Dictionary<DateOnly, DayPrint> clickHouse, CancellationToken cancellationToken)
    {
        var deleted = DeletedPrints(signal, catalog);
        var verdicts = new Dictionary<DateOnly, DayCount>();
        var batch = new List<DateOnly>();
        var rows = 0L;

        async Task CheckAsync()
        {
            var batchDays = batch.ToHashSet();
            foreach (var (d, v) in await CheckBatchAsync(signal, segments, batchDays, deleted, rows, cancellationToken))
            {
                verdicts[d] = v;
            }

            var recounted = await CountClickHouseDaysAsync(signal, batchDays, cancellationToken);
            foreach (var d in batchDays)
            {
                if (recounted.TryGetValue(d, out var print))
                {
                    clickHouse[d] = print;
                }
                else
                {
                    clickHouse.Remove(d);
                }
            }

            batch.Clear();
            rows = 0;
        }

        foreach (var day in days.Order())
        {
            var dayRows = embedded.GetValueOrDefault(day).Rows + clickHouse.GetValueOrDefault(day).Rows;
            if (batch.Count > 0 && rows + dayRows > CheckRowsPerBatch)
            {
                await CheckAsync();
            }

            batch.Add(day);
            rows += dayRows;
        }

        if (batch.Count > 0)
        {
            await CheckAsync();
        }

        return verdicts;
    }

    /// <summary>
    /// The fingerprints, per day, of the rows of the signal's copied segments that are no longer cataloged (deleted by
    /// retention, or retired by a rewrite, since their copy), from their checkpoints; a day such a checkpoint has no
    /// current fingerprint of (an earlier version's, its file gone) is left out, so it can't be told.
    /// </summary>
    private Dictionary<DateOnly, DayPrint> DeletedPrints(Signal signal, IReadOnlyList<SegmentInfo> catalog)
    {
        var cataloged = catalog.Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
        var prints = new Dictionary<DateOnly, DayPrint>();
        var unknown = new HashSet<DateOnly>();
        foreach (var checkpoint in _state.Copied.Values.Where(c => c.Signal == signal.Name && !cataloged.Contains(c.Path)))
        {
            if (checkpoint.Days is null)
            {
                // Its days unknown: none can be told.
                return [];
            }

            foreach (var day in checkpoint.Days)
            {
                if (checkpoint.Fingerprinted)
                {
                    prints[day.Day] = prints.GetValueOrDefault(day.Day).Add(new DayPrint(day.Rows, day.Hash1!.Value, day.Hash2!.Value));
                }
                else
                {
                    unknown.Add(day.Day);
                }
            }
        }

        foreach (var day in unknown)
        {
            prints.Remove(day);
        }

        return prints;
    }

    /// <summary>
    /// Checks one batch of days row by row: stages the cataloged segments' rows of those days again (<see cref="StageAsync"/>)
    /// into one table, then counts each row identity's copies there and in ClickHouse, grouped by the full identity (not a
    /// hash of it) and then by light key and day, in aggregations that spill to disk past <see cref="CountSpillBytes"/>
    /// (<see cref="VerdictQuery"/>). Per light key the segments hold on a day: copies ClickHouse lacks are missing; rows it
    /// holds more of than the segments, which hold them, are stored twice; rows it holds that the segments don't are stored
    /// differently (another form of a row, which copying the missing one would store twice). Rows of light keys the
    /// segments don't hold on that day were deleted since their copy (a warning). A day whose rows beyond the segments'
    /// are exactly those of copied segments since deleted (their checkpoints' fingerprints) holds deleted rows only: a
    /// warning too. Then the copies ClickHouse lacks of rows in no other form there (or on such a day) are copied
    /// (<see cref="RepairAsync"/>), whatever else refuses the cutover: they are rows the segments hold, and stay. Each day's
    /// verdict gives a few of the light keys whose rows differ, with their rows on each side.
    /// </summary>
    private async Task<Dictionary<DateOnly, DayCount>> CheckBatchAsync(
        Signal signal, IReadOnlyList<SegmentInfo> segments, IReadOnlySet<DateOnly> days, IReadOnlyDictionary<DateOnly, DayPrint> deleted, long rows,
        CancellationToken cancellationToken)
    {
        var check = CheckTable(signal);
        var queryId = $"telltail-migration:{_database}:{check}:";
        var inDays = ClickHouseDays(signal, days);
        await StopEarlierCopyAsync(queryId, $"check of the {signal.Name}", cancellationToken);
        await RunAsync($"DROP TABLE IF EXISTS {NeedTable(check)}", queryId + "drop-need", cancellationToken);
        await RunAsync($"DROP TABLE IF EXISTS {check}", queryId + "drop", cancellationToken);
        await RunAsync($"CREATE TABLE {check} AS {signal.Table}", queryId + "create", cancellationToken);
        foreach (var segment in segments.Where(s => _state.Copied[s.Path].Days!.Any(d => days.Contains(d.Day))))
        {
            if (!File.Exists(Path.Combine(_dataPath, segment.Path)))
            {
                throw new EventMigrationException(
                    $"Segment {segment.Path} is in the catalog but its file is missing, so its rows can't be checked. Restore it from a backup of the data folder.");
            }

            var stage = await StageAsync(signal, segment.Path, cancellationToken);
            await RunAsync(
                $"INSERT INTO {check} ({signal.Columns}) SELECT {signal.Columns} FROM {stage.Source} WHERE {inDays} SETTINGS max_partitions_per_insert_block = 0",
                stage.QueryId + "check", cancellationToken);
            await DropStageAsync(stage, cancellationToken);
        }

        var before = await VerdictAsync(signal, check, inDays, days, queryId + "verdict", cancellationToken);
        var explained = before.Where(d => d.Value.Excess.Rows > 0 && deleted.TryGetValue(d.Key, out var print) && print == d.Value.Excess)
            .Select(d => d.Key).ToHashSet();
        var after = before;
        if (before.Any(d => d.Value.Repairable > 0 || (explained.Contains(d.Key) && d.Value.Missing > 0)))
        {
            await RepairAsync(signal, check, inDays, explained, rows, queryId, cancellationToken);
            after = await VerdictAsync(signal, check, inDays, days, queryId + "verdict-after", cancellationToken);
        }

        await RunAsync($"DROP TABLE IF EXISTS {check}", queryId + "drop", cancellationToken);
        return after.ToDictionary(
            d => d.Key,
            d =>
            {
                var (now, then) = (d.Value, before[d.Key]);
                var samples = now.Samples.Count > 0 ? now.Samples : then.Samples;

                // The repair adds no copy beyond the segments': rows beyond them that changed meanwhile weren't deleted.
                return explained.Contains(d.Key) && now.Excess == then.Excess
                    ? new DayCount(signal.Name, d.Key, 0, 0, Missing: now.Missing, Inserted: then.Missing - now.Missing, Samples: samples, Deleted: now.Excess.Rows)
                    : new DayCount(
                        signal.Name, d.Key, 0, 0, now.Twice, now.Missing, then.Missing - now.Missing, now.Changed, samples, now.Only);
            });
    }

    /// <summary>
    /// The row-by-row comparison of a batch (the check table against ClickHouse's rows of <paramref name="inDays"/>): per
    /// identity (the full text, <see cref="Signal.Identity"/>) its copies on each side, summed per light key and day (a
    /// row's forms share their time, so each day's verdict is that of its own rows, whatever days share its batch), for
    /// the light keys whose rows differ, then per day: copies missing, stored twice, stored differently, only in
    /// ClickHouse, the fingerprint of every copy beyond the segments' (to tell deleted rows), the missing copies of light
    /// keys without rows beyond the segments' (those the repair copies), and up to five samples (light keys the segments
    /// hold). Every step is an aggregation that spills; a light key's state holds its sums, not its identities, however
    /// many rows share it.
    /// </summary>
    private static string VerdictQuery(Signal signal, string check, string inDays) =>
        $"""
        SELECT toString(d_day) AS v_day,
               sum(d_missing), sum(d_twice), sum(if(d_s > 0, d_foreign, 0)), sum(if(d_s = 0, d_foreign, 0)),
               sum(d_extra), sumWithOverflow(d_h1), sumWithOverflow(d_h2),
               sum(if(d_extra = 0, d_missing, 0)),
               groupArrayIf(5)(concat({string.Format(CultureInfo.InvariantCulture, signal.Sample, "d_light")}, ': ', toString(d_s), ' in the segments, ', toString(d_t), ' in ClickHouse',
                                      if(d_foreign > 0, ', which differ in other columns', '')), d_s > 0)
        FROM (
            SELECT i_light AS d_light, i_day AS d_day, sum(i_s) AS d_s, sum(i_t) AS d_t,
                   sum(greatest(i_s - i_t, 0)) AS d_missing, sum(if(i_s > 0, greatest(i_t - i_s, 0), 0)) AS d_twice,
                   sum(if(i_s = 0, i_t, 0)) AS d_foreign, sum(greatest(i_t - i_s, 0)) AS d_extra,
                   sumWithOverflow(i_h1 * toUInt64(greatest(i_t - i_s, 0))) AS d_h1, sumWithOverflow(i_h2 * toUInt64(greatest(i_t - i_s, 0))) AS d_h2
            FROM (
                SELECT any(c_light) AS i_light, any(c_day) AS i_day, sum(c_s) AS i_s, sum(c_t) AS i_t,
                       cityHash64(c_id) AS i_h1, sipHash64(c_id) AS i_h2
                FROM (
                    SELECT {signal.Identity} AS c_id, {signal.LightKey} AS c_light, toDate({signal.Time}) AS c_day, toInt64(1) AS c_s, toInt64(0) AS c_t
                    FROM {check}
                    UNION ALL
                    SELECT {signal.Identity}, {signal.LightKey}, toDate({signal.Time}), toInt64(0), toInt64(1)
                    FROM {signal.Table} WHERE {inDays}
                ) GROUP BY c_id
            ) GROUP BY d_light, d_day
            HAVING d_missing > 0 OR d_extra > 0
        )
        GROUP BY d_day
        """;

    private async Task<Dictionary<DateOnly, BatchDay>> VerdictAsync(
        Signal signal, string check, string inDays, IReadOnlySet<DateOnly> days, string queryId, CancellationToken cancellationToken)
    {
        var found = days.ToDictionary(d => d, _ => new BatchDay(0, 0, 0, 0, default, 0, []));
        using var reader = await _client.ExecuteReaderAsync(
            VerdictQuery(signal, check, inDays), null, new QueryOptions { QueryId = queryId, CustomSettings = SpillSettings() }, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            long Long(int i) => Convert.ToInt64(reader.GetValue(i), CultureInfo.InvariantCulture);
            found[DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = new BatchDay(
                Long(1), Long(2), Long(3), Long(4),
                new DayPrint(Long(5), Convert.ToUInt64(reader.GetValue(6), CultureInfo.InvariantCulture), Convert.ToUInt64(reader.GetValue(7), CultureInfo.InvariantCulture)),
                Long(8),
                [.. ((System.Collections.IEnumerable)reader.GetValue(9)).Cast<object>().Select(s => s.ToString()!)]);
        }

        return found;
    }

    /// <summary>
    /// Copies the copies ClickHouse lacks of the check table's rows, in light keys without rows beyond the segments' on
    /// that day (as <see cref="VerdictQuery"/> groups them; or on <paramref name="explained"/> days, whose rows beyond them
    /// were deleted since their copy): the identities and counts go to a table on disk (<see cref="NeedTable"/>), a part of
    /// the light keys at a time (of about <see cref="KeysPerPart"/> of the batch's <paramref name="rows"/>, by hash), each
    /// from aggregations that spill, the server holding the hashes of the part's light keys and days with rows beyond the
    /// segments' as a set; then they are inserted in parts of at
    /// most <see cref="KeysPerPart"/> identities (<see cref="CopiesInsert"/>), so the server holds one part's identity hashes.
    /// </summary>
    private async Task RepairAsync(
        Signal signal, string check, string inDays, IReadOnlySet<DateOnly> explained, long rows, string queryId, CancellationToken cancellationToken)
    {
        var need = NeedTable(check);
        var exempt = explained.Count == 0 ? "0" : $"i_day IN ({string.Join(", ", explained.Order().Select(d => $"toDate({Literal(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))})"))})";
        await RunAsync($"DROP TABLE IF EXISTS {need}", queryId + "drop-need", cancellationToken);
        await RunAsync($"CREATE TABLE {need} (n_key FixedString(16), n_n UInt64) ENGINE = MergeTree ORDER BY n_key", queryId + "create-need", cancellationToken);
        var lightParts = PartsOf(rows);
        for (var part = 0; part < lightParts; part++)
        {
            var inPart = InPart(signal, lightParts, part);
            var copies =
                $"""
                SELECT sipHash128(c_id) AS i_key, any(c_lh) AS i_lh, any(c_day) AS i_day, sum(c_s) AS i_s, sum(c_t) AS i_t
                FROM (
                    SELECT {signal.Identity} AS c_id, sipHash128({signal.LightKey}, toDate({signal.Time})) AS c_lh, toDate({signal.Time}) AS c_day, toInt64(1) AS c_s, toInt64(0) AS c_t
                    FROM {check} WHERE {inPart}
                    UNION ALL
                    SELECT {signal.Identity}, sipHash128({signal.LightKey}, toDate({signal.Time})), toDate({signal.Time}), toInt64(0), toInt64(1)
                    FROM {signal.Table} WHERE {inDays} AND {inPart}
                ) GROUP BY c_id
                """;
            await RunAsync(
                $"""
                INSERT INTO {need}
                SELECT i_key, toUInt64(i_s - i_t) FROM ({copies})
                WHERE i_s > i_t AND ({exempt} OR i_lh NOT IN (SELECT i_lh FROM ({copies}) GROUP BY i_lh HAVING sum(greatest(i_t - i_s, 0)) > 0))
                """,
                queryId + "repair-need" + PartSuffix(lightParts, part), cancellationToken, spill: true);
        }

        var identities = await CountAsync($"SELECT count() FROM {need}", queryId + "repair-count", cancellationToken);
        var parts = identities == 0 ? 0 : PartsOf(identities);
        for (var part = 0; part < parts; part++)
        {
            await RunAsync(
                CopiesInsert(signal, check, "1", $"SELECT n_key, n_n FROM {need} WHERE {KeyPart(parts, part)}"),
                queryId + "repair" + PartSuffix(parts, part), cancellationToken);
        }

        await RunAsync($"DROP TABLE IF EXISTS {need}", queryId + "drop-need", cancellationToken);
    }

    // ClickHouse's condition on the signal's time for the given days (or every day).
    private static string ClickHouseDays(Signal signal, IReadOnlySet<DateOnly>? only) => only is null
        ? "1"
        : $"toDate({signal.Time}) IN ({string.Join(", ", only.Order().Select(d => Literal(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))))})";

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

    // A count run under a query id of a segment's (StopEarlierCopyAsync).
    private async Task<long> CountAsync(string sql, string queryId, CancellationToken cancellationToken, bool spill = false) =>
        Convert.ToInt64(
            await _client.ExecuteScalarAsync(sql, null, new QueryOptions { QueryId = queryId, CustomSettings = spill ? SpillSettings() : null }, cancellationToken),
            CultureInfo.InvariantCulture);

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

    // Whether a table is named as a segment's staging table (StagingTable), whatever its segment.
    private static bool IsStagingTable(string table) =>
        Signals.Any(s => table.Length == $"migration_{s.Name}_".Length + 32 && table.StartsWith($"migration_{s.Name}_", StringComparison.Ordinal)
            && table.AsSpan($"migration_{s.Name}_".Length).IndexOfAnyExcept("0123456789abcdef") < 0);

    // The staging table with its attributes rewritten, which the copy reads instead (FixAttributesAsync).
    private static string FixedTable(string staging) => staging + "_fixed";

    // The rewrites of the attributes in one part of a staging table's rewrite (WriteAttributeFixesAsync), which the part
    // joins by their text.
    private static string FixesTable(string staging, int part) => staging + "_fixes" + part.ToString(CultureInfo.InvariantCulture);

    // The identities a staging (or check) table's part inserts, and how often (MoveAsync, RepairAsync).
    private static string NeedTable(string staging) => staging + "_need";

    // The table a row-by-row check stages a signal's rows of the days it checks into (CheckBatchAsync).
    private static string CheckTable(Signal signal) => $"migration_check_{signal.Name}";

    // The staging (or check) table a table of the migration's is, or belongs to (FixedTable, FixesTable, NeedTable).
    private static string StagingOf(string table)
    {
        foreach (var suffix in new[] { "_fixed", "_need" })
        {
            if (table.EndsWith(suffix, StringComparison.Ordinal))
            {
                return table[..^suffix.Length];
            }
        }

        var at = table.LastIndexOf("_fixes", StringComparison.Ordinal);
        return at > 0 && table.Length > at + "_fixes".Length && table.AsSpan(at + "_fixes".Length).IndexOfAnyExceptInRange('0', '9') < 0 ? table[..at] : table;
    }

    /// <summary>Whether two connection strings name the same ClickHouse server and database (their credentials may differ).</summary>
    public static bool SameTarget(string a, string b)
    {
        var x = new ClickHouseClientSettings(a);
        var y = new ClickHouseClientSettings(b);
        return string.Equals(x.Host, y.Host, StringComparison.OrdinalIgnoreCase) && x.Port == y.Port && x.Database == y.Database;
    }

    private static string Literal(string value) => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";

    /// <summary>
    /// A segment staged in ClickHouse: its staging table, the table its rows are read from (the staging table, or its
    /// <see cref="FixedTable"/>), its statements' query id prefix and its rows.
    /// </summary>
    private sealed record Stage(string Staging, string Source, string QueryId, long Rows, IReadOnlyList<ulong> UnknownFrames);

    /// <summary>One day of a check batch's verdict (<see cref="VerdictQuery"/>).</summary>
    /// <param name="Excess">The rows ClickHouse holds beyond the segments' (each copy beyond theirs), and their fingerprint.</param>
    /// <param name="Repairable">Missing copies in light keys without rows beyond the segments'.</param>
    private sealed record BatchDay(long Missing, long Twice, long Changed, long Only, DayPrint Excess, long Repairable, IReadOnlyList<string> Samples);

    /// <param name="Light">
    /// The columns (or expressions) that tell rows apart but for copies and versions, the light key: they pick the few rows
    /// of the table a staged row may be (a prefilter that reads no heavy column), and the cutover's check groups a row's
    /// forms by them and their day (a row's forms differ in attributes, never in its time).
    /// </param>
    /// <param name="ParquetStructure">The segment file's columns as ClickHouse reads them.</param>
    /// <param name="MayBeMissing">Columns an older segment file may not have (they read NULL); every other one must be there.</param>
    /// <param name="HashRest">Whether the identity holds the rest: not for events, whose ids ingest makes unique.</param>
    /// <param name="Derived">Columns the identity leaves out: they follow from the light key's.</param>
    /// <param name="Sample">How a refusal names a light key (<c>{0}</c>, the light key as one value): by default its text.</param>
    private sealed record Signal(
        string Name, string Folder, string Time, string Light, string Columns, string ParquetStructure,
        IReadOnlyDictionary<string, string> Conversions, IReadOnlyList<string> MayBeMissing, bool HashRest = true, IReadOnlyList<string>? Derived = null,
        string Sample = "toString({0})")
    {
        public string Table => Name;

        public string[] ColumnList { get; } = Columns.Split(", ");

        /// <summary>
        /// The columns not in the light key as they are (nor derived from it), which the identity holds too: one the light
        /// key holds only through an expression is among them (a profile sample's trace id, NULL or empty alike there).
        /// </summary>
        public IReadOnlyList<string> Rest => HashRest
            ? [.. ColumnList.Where(c => !Light.Split(", ").Contains(c) && Derived?.Contains(c) != true)]
            : [];

        /// <summary>The light key, as one value.</summary>
        public string LightKey => Light.Contains(',', StringComparison.Ordinal) ? $"({Light})" : Light;

        /// <summary>
        /// The light key as a value of fixed width, for the sets of a part's light keys the copy holds in memory
        /// (<see cref="NeedQuery"/>, <see cref="AmbiguousAsync"/>): a light key of several columns by its 128-bit hash (a
        /// profile sample's holds its labels, of any length), an event's id as it is. Light keys sharing a hash only widen
        /// that prefilter: the rows it picks are counted by identity.
        /// </summary>
        public string LightSet => Light.Contains(',', StringComparison.Ordinal) ? $"sipHash128({LightKey})" : LightKey;

        /// <summary>
        /// A row's identity as text, the canonical form of every column but the derived ones (an event: its id): the
        /// cutover's check groups rows by it, its fingerprints hash it (<see cref="PrintsAsync"/>) and the copy keys rows by
        /// its hash (<see cref="IdentityHash"/>). Staging is created as the table, so both sides' values have the same types
        /// and text.
        /// </summary>
        public string Identity => Rest.Count == 0
            ? $"toString({LightKey})"
            : $"toString(tuple({Light}, {string.Join(", ", Rest.Select(c => c == "resource" ? "toString(resource)" : c))}))";

        /// <summary>
        /// The copy's key of a row (<see cref="MoveAsync"/>): a 128-bit hash of its <see cref="Identity"/>, so rows alike in
        /// every column share it and others don't but by a chance of about 2^-128 (which the cutover's check, by the full
        /// identity, would catch).
        /// </summary>
        public string IdentityHash => $"sipHash128({Identity})";
    }
}

/// <summary>
/// A day's rows and their fingerprint: the sums, modulo 2^64, of two hashes of each row's identity. Probabilistic: see
/// <c>ClickHouseMigration.PrintsAsync</c>.
/// </summary>
internal readonly record struct DayPrint(long Rows, ulong Hash1, ulong Hash2)
{
    public DayPrint Add(DayPrint other) => new(Rows + other.Rows, unchecked(Hash1 + other.Hash1), unchecked(Hash2 + other.Hash2));
}
