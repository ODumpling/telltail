using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TellTail.Migration.Events;

/// <summary>Where an embedded → ClickHouse event migration stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EventMigrationPhase>))]
public enum EventMigrationPhase
{
    /// <summary>Copying segments; the embedded server also writes new events, spans, metric data points and profile samples to ClickHouse.</summary>
    Backfilling,

    /// <summary>Verified and switched: the server uses ClickHouse; the embedded data is no longer read or written.</summary>
    CutOver,
}

/// <summary>One sealed segment's copy: written once the segment is in ClickHouse and verified.</summary>
/// <param name="Signal"><c>events</c>, <c>spans</c>, <c>metric_points</c> or <c>profile_samples</c>.</param>
/// <param name="Path">Relative to the data folder, as in the segment catalog.</param>
/// <param name="Rows">Rows in the segment file.</param>
/// <param name="Inserted">Rows the copy added (the others were already there: dual-written or copied before a crash).</param>
/// <param name="Days">
/// The file's rows per UTC day and their fingerprint, so the cutover's per-day check needn't read it again (<c>null</c>, or
/// without fingerprints, in older checkpoints: the cutover stages the file again for them).
/// </param>
/// <param name="PrintVersion">
/// The rules the fingerprints were made by (the identity's columns, how attributes are rewritten): fingerprints of another
/// version are made again (<see cref="CurrentPrintVersion"/>).
/// </param>
/// <param name="PlaceholderFrames">
/// The ids of <paramref name="Placeholders"/> in the checkpoint itself, as versions before #348 wrote them: possibly many
/// thousands, rewritten with every checkpoint, so <see cref="ClickHouseMigration.OpenAsync"/> moves them into a list of
/// their own (<see cref="EventMigrationState.MovePlaceholderFramesOut"/>). Not written otherwise.
/// </param>
/// <param name="Placeholders">
/// A profile segment's frame ids named nowhere that the copy stored as <c>&lt;unknown frame …&gt;</c>
/// (<see cref="UnknownFrameNames.Placeholder"/>), in a file of their own (<see cref="PlaceholderFrameList"/>): staged
/// again (the cutover's check, fingerprints), the file gets those so too, whatever that run was told; any other id named
/// nowhere then (a name the copy found, lost since) fails unless that run says placeholders.
/// </param>
public sealed record SegmentCheckpoint(
    string Signal, string Path, long Rows, long Inserted, DateTimeOffset CopiedAt, IReadOnlyList<SegmentDay>? Days = null, int PrintVersion = 0,
    IReadOnlyList<ulong>? PlaceholderFrames = null, PlaceholderFrameList? Placeholders = null)
{
    /// <summary>
    /// The fingerprints' rules: 3 since rows are told by every column and attributes rewritten by #331's rules (#334; a
    /// profile sample's trace and span ids as they are since 3); 0 before (or none).
    /// </summary>
    public const int CurrentPrintVersion = 3;

    /// <summary>Whether its days have fingerprints made by the current rules.</summary>
    [JsonIgnore]
    public bool Fingerprinted =>
        PrintVersion == CurrentPrintVersion && Days is not null && Days.All(d => d.Hash1 is not null && d.Hash2 is not null);

    /// <summary>
    /// The frame ids the copy stored as placeholders, in order (<c>null</c>: none), from the checkpoint itself or the list
    /// <see cref="Placeholders"/> names in <paramref name="dataPath"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The list is missing or damaged (its content isn't the one the checkpoint names).</exception>
    public IReadOnlyList<ulong>? ReadPlaceholderFrames(string dataPath) =>
        PlaceholderFrames is { Count: > 0 } inline ? inline : Placeholders?.Read(dataPath);
}

/// <summary>
/// The profile frame ids a segment's copy stored as placeholders (<see cref="SegmentCheckpoint.Placeholders"/>), kept in a
/// file of their own so the state file stays small however many there are: the state is rewritten after every segment,
/// and read whenever the server polls the migration. The file, <c>migration/placeholders/&lt;Sha256&gt;.bin</c> in the
/// data folder, holds the ids in order, 8 bytes each (little-endian), and is named by its content's SHA-256: written once,
/// before the checkpoint naming it, never changed (other ids are another file), and checked whenever read.
/// </summary>
/// <param name="Count">How many ids.</param>
/// <param name="Sha256">The SHA-256 of the file's content, lower-case hex: its name.</param>
public sealed record PlaceholderFrameList(int Count, string Sha256)
{
    /// <summary>The lists' folder, relative to the data folder.</summary>
    public const string Folder = "migration/placeholders";

    /// <summary>The list's file in <paramref name="dataPath"/>.</summary>
    /// <exception cref="InvalidDataException"><see cref="Sha256"/> isn't one (a state edited by hand): it names no file.</exception>
    public string PathIn(string dataPath) =>
        Sha256.Length == 64 && Sha256.All(char.IsAsciiHexDigitLower)
            ? Path.Combine(dataPath, Folder, Sha256 + ".bin")
            : throw new InvalidDataException($"A checkpoint names a list of frame ids copied as placeholders by \"{Sha256}\", which isn't a SHA-256.");

    /// <summary>
    /// Writes the list of <paramref name="ids"/> to <paramref name="dataPath"/>, unless it is there already, flushed to
    /// disk and then renamed into place, so a checkpoint written next never names a file cut short. <c>null</c> for none.
    /// </summary>
    public static PlaceholderFrameList? Write(string dataPath, IEnumerable<ulong> ids)
    {
        var sorted = ids.Distinct().Order().ToArray();
        if (sorted.Length == 0)
        {
            return null;
        }

        var bytes = new byte[sorted.Length * sizeof(ulong)];
        for (var i = 0; i < sorted.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong)), sorted[i]);
        }

        var list = new PlaceholderFrameList(sorted.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var path = list.PathIn(dataPath);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            return list;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return list;
            }
            catch (Exception e) when (EventMigrationState.Transient(e, attempt))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(20 * attempt));
            }
        }
    }

    /// <summary>Deletes the list's file, if it can: one left behind is only space (nothing names it).</summary>
    public void TryDelete(string dataPath)
    {
        try
        {
            File.Delete(PathIn(dataPath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
        }
    }

    /// <summary>Deletes every list in <paramref name="dataPath"/>, if it can, once none is named (or will be needed).</summary>
    public static void DeleteAll(string dataPath)
    {
        try
        {
            Directory.Delete(Path.Combine(dataPath, Folder), recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Gone already (DirectoryNotFoundException), or held: lists left behind are only space.
        }
    }

    /// <summary>The ids, in order.</summary>
    /// <exception cref="InvalidDataException">The file is missing or can't be read, or its content isn't this list's.</exception>
    public IReadOnlyList<ulong> Read(string dataPath)
    {
        var path = PathIn(dataPath);
        if (Count <= 0)
        {
            throw new InvalidDataException($"The list of frame ids copied as placeholders, {path}, is named with {Count} ids.");
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"The list of frame ids copied as placeholders, {path}, can't be read ({e.Message}).", e);
        }

        if (bytes.Length != (long)Count * sizeof(ulong) || Convert.ToHexStringLower(SHA256.HashData(bytes)) != Sha256)
        {
            throw new InvalidDataException($"The list of frame ids copied as placeholders, {path}, is damaged (its content isn't the one its checkpoint names).");
        }

        var ids = new ulong[Count];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i * sizeof(ulong)));
        }

        return ids;
    }
}

/// <summary>
/// Rows of one segment file on one UTC day, and their fingerprint: the sums, modulo 2^64, of two hashes of each staged
/// row's identity, as ClickHouse makes them (<c>null</c> in older checkpoints).
/// </summary>
public sealed record SegmentDay(DateOnly Day, long Rows, ulong? Hash1 = null, ulong? Hash2 = null);

/// <summary>
/// ClickHouse's rows and fingerprints per signal and day, counted while the server ran (the command without
/// <c>--cutover</c>), with the segments copied then: the cutover counts again only the days of segments copied since.
/// </summary>
/// <param name="Versions">
/// Per signal, the version of each day's data in ClickHouse when it was counted (<see cref="DayVersion"/>): a day whose
/// version differs by the cutover had rows written or changed in place since, and is counted again (<c>null</c>, or a
/// signal missing: unknown, every day is).
/// </param>
public sealed record SavedBaseline(
    DateTimeOffset At, IReadOnlyList<string> Segments, IReadOnlyDictionary<string, IReadOnlyList<SegmentDay>> Days, int PrintVersion,
    IReadOnlyDictionary<string, IReadOnlyList<DayVersion>>? Versions = null);

/// <summary>
/// The version of a day's data in a ClickHouse table (its partition): the highest block number of its active parts, or
/// the mutation version a part was rewritten to, and the rows those parts hold. Inserts, mutations (also one ended part
/// way) and attached or replaced partitions raise the version; a part dropped or detached changes the rows (or the
/// version, if it held the highest); merges keep both (unless they purge rows a lightweight delete marked: rows change,
/// so the day is counted again for nothing).
/// </summary>
public sealed record DayVersion(DateOnly Day, long Version, long Rows = 0);

/// <summary>
/// One rollup's copy by a cutover: its build in ClickHouse, and the rollup as the embedded store had it then (its
/// progress, rows and their fingerprint, the sum of DuckDB's hash of each row).
/// </summary>
public sealed record RollupCheckpoint(
    Guid Build, string Signature, DateTimeOffset Watermark, DateTimeOffset? Floor, DateTimeOffset? Restored, long Rows, string Print,
    DateTimeOffset CopiedAt);

/// <summary>
/// The migration's persisted state, <c>&lt;data&gt;/migration/clickhouse.json</c>: target, phase and per-segment
/// checkpoints. It lives next to the data it describes, so the CLI and the server (which dual-writes while it says
/// <see cref="EventMigrationPhase.Backfilling"/> and switches to ClickHouse once it says
/// <see cref="EventMigrationPhase.CutOver"/>) read the same file. Holds the target's connection string: keep the data
/// folder private, as it already is.
/// </summary>
public sealed record EventMigrationState
{
    public const string FileName = "migration/clickhouse.json";

    /// <summary>The copy's rules: 1 since a copy is exact in rows and their multiplicity (#334); 0 before.</summary>
    public const int CurrentFormat = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public required EventMigrationPhase Phase { get; init; }

    public required string ConnectionString { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? CutOverAt { get; init; }

    /// <summary>The segment files that existed when the migration started: the backfill while the server runs.</summary>
    public required IReadOnlyList<string> Snapshot { get; init; }

    /// <summary>Copied segments by path.</summary>
    public IReadOnlyDictionary<string, SegmentCheckpoint> Copied { get; init; } = new Dictionary<string, SegmentCheckpoint>();

    /// <summary>
    /// The rules of the copies that wrote this state (<see cref="CurrentFormat"/>); a state an earlier version wrote is
    /// taken over by the current one, which notes the segments it may have copied part of (<see cref="Suspect"/>).
    /// </summary>
    public int Format { get; init; }

    /// <summary>
    /// Segment files on disk, not checkpointed, when a state an earlier version wrote was taken over: its copy, interrupted,
    /// may have stored part of one, by other rules. Each is checked before it is copied (a row of it in ClickHouse in
    /// another form refuses), and leaves the list once copied.
    /// </summary>
    public IReadOnlyList<string> Suspect { get; init; } = [];

    /// <summary>ClickHouse's rows and fingerprints per day, as last counted while the server ran (<c>null</c>: none).</summary>
    public SavedBaseline? Baseline { get; init; }

    /// <summary>
    /// The rollups a cutover copied, by data key: a cutover that runs again (after one that stopped or refused) copies
    /// again only those that changed in the embedded store since, or in ClickHouse.
    /// </summary>
    public IReadOnlyDictionary<Guid, RollupCheckpoint> Rollups { get; init; } = new Dictionary<Guid, RollupCheckpoint>();

    /// <summary>
    /// What the server's cutovers do with profile frame names lost since the copy (#347): <see cref="UnknownFrameNames.Placeholder"/>
    /// once the admin resumed with placeholders after a cutover stopped at them, kept across restarts and cutovers refused
    /// for other reasons until one switches (it's reset then), a copy stops at lost frame names (that error offers a
    /// choice of its own, for the copy), or the migration is started over (a new state). The command line's cutover is
    /// told per run instead.
    /// </summary>
    public UnknownFrameNames CutOverUnknownFrames { get; init; }

    public static string PathIn(string dataPath) => Path.Combine(dataPath, FileName);

    /// <summary>
    /// The state with the frame ids its checkpoints hold themselves (<see cref="SegmentCheckpoint.PlaceholderFrames"/>, as
    /// versions before #348 wrote them) moved into lists of their own in <paramref name="dataPath"/>
    /// (<see cref="PlaceholderFrameList"/>), written there before the state that names them is.
    /// </summary>
    public EventMigrationState MovePlaceholderFramesOut(string dataPath) =>
        Copied.Values.Any(c => c.PlaceholderFrames is not null)
            ? this with
            {
                Copied = Copied.ToDictionary(
                    c => c.Key,
                    c => c.Value.PlaceholderFrames is { } ids
                        ? c.Value with { PlaceholderFrames = null, Placeholders = c.Value.Placeholders ?? PlaceholderFrameList.Write(dataPath, ids) }
                        : c.Value),
            }
            : this;

    /// <summary>
    /// The state in <paramref name="dataPath"/>, or <c>null</c> when no migration was started there. Opened sharing
    /// delete, so a <see cref="Write"/> may replace the file meanwhile; on Windows, an open that meets the replace (the file
    /// briefly refused) is tried again.
    /// </summary>
    public static EventMigrationState? Read(string dataPath)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var file = new FileStream(PathIn(dataPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<EventMigrationState>(file, Json);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception e) when (Transient(e, attempt))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(20 * attempt));
            }
        }
    }

    /// <summary>
    /// Replaces the file atomically (write a temp file, flush, rename), so a reader never sees half of it. On Windows, a
    /// rename refused while another process (a reader of an older version, a scanner) holds the file is tried again.
    /// </summary>
    public void Write(string dataPath)
    {
        var path = PathIn(dataPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            // It holds the target's credentials.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var file = new FileStream(temp, options))
        {
            JsonSerializer.Serialize(file, this, Json);
            file.Flush(flushToDisk: true);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception e) when (Transient(e, attempt))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(20 * attempt));
            }
        }
    }

    // Windows refuses to open (or replace) a file while it is being replaced (or held open without sharing delete):
    // for a moment only, so it is tried a few times, for about a second in all.
    internal static bool Transient(Exception e, int attempt) =>
        OperatingSystem.IsWindows() && attempt < 10 && e is IOException or UnauthorizedAccessException;
}
