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
public sealed record SegmentCheckpoint(
    string Signal, string Path, long Rows, long Inserted, DateTimeOffset CopiedAt, IReadOnlyList<SegmentDay>? Days = null, int PrintVersion = 0)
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
public sealed record SavedBaseline(
    DateTimeOffset At, IReadOnlyList<string> Segments, IReadOnlyDictionary<string, IReadOnlyList<SegmentDay>> Days, int PrintVersion);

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

    public static string PathIn(string dataPath) => Path.Combine(dataPath, FileName);

    /// <summary>The state in <paramref name="dataPath"/>, or <c>null</c> when no migration was started there.</summary>
    public static EventMigrationState? Read(string dataPath)
    {
        try
        {
            using var file = File.OpenRead(PathIn(dataPath));
            return JsonSerializer.Deserialize<EventMigrationState>(file, Json);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Replaces the file atomically (write a temp file, flush, rename), so a reader never sees half of it.</summary>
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

        File.Move(temp, path, overwrite: true);
    }
}
