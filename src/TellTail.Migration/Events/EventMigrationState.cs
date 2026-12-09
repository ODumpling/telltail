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
/// <param name="Days">The file's rows per UTC day, so the cutover's per-day check needn't read it again (<c>null</c> in older checkpoints).</param>
/// <param name="KeyVersion">
/// The row identity <paramref name="Days"/>' distinct counts were made with (ClickHouseMigration.KeyVersion; 0 in older
/// checkpoints): a checkpoint of another version has them counted again from the file, as one without them.
/// </param>
public sealed record SegmentCheckpoint(
    string Signal, string Path, long Rows, long Inserted, DateTimeOffset CopiedAt, IReadOnlyList<SegmentDay>? Days = null, int KeyVersion = 0)
{
    /// <summary>Its per-day counts, when made with the current row identity; null when they must be counted again.</summary>
    [JsonIgnore]
    public IReadOnlyList<SegmentDay>? CurrentDays => KeyVersion == ClickHouseMigration.KeyVersion ? Days : null;
}

/// <summary>
/// Rows of one segment file on one UTC day; <paramref name="Unique"/> counts distinct rows (as ClickHouse tells them apart),
/// less those a segment copied before holds too.
/// </summary>
public sealed record SegmentDay(DateOnly Day, long Rows, long Unique);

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

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public required EventMigrationPhase Phase { get; init; }

    public required string ConnectionString { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? CutOverAt { get; init; }

    /// <summary>The segment files that existed when the migration started: the backfill while the server runs.</summary>
    public required IReadOnlyList<string> Snapshot { get; init; }

    /// <summary>Copied segments by path.</summary>
    public IReadOnlyDictionary<string, SegmentCheckpoint> Copied { get; init; } = new Dictionary<string, SegmentCheckpoint>();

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
