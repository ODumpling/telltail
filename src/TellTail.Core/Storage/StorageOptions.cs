namespace TellTail.Core.Storage;

/// <summary>Storage settings, bound from the <c>Storage</c> configuration section.</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public const string EmbeddedProvider = "Embedded";
    public const string ClickHouseProvider = "ClickHouse";

    /// <summary>Event store: <see cref="EmbeddedProvider"/> (DuckDB + Parquet under <see cref="DataPath"/>) or <see cref="ClickHouseProvider"/>.</summary>
    public string Provider { get; set; } = EmbeddedProvider;

    /// <summary>Data folder; relative paths resolve against the server's content root.</summary>
    public string DataPath { get; set; } = "data";

    /// <summary>When hot events are sealed into Parquet segments.</summary>
    public SealOptions Seal { get; set; } = new();

    /// <summary>When the retention policy is applied.</summary>
    public RetentionOptions Retention { get; set; } = new();

    /// <summary>When small segments are merged (embedded store).</summary>
    public CompactionOptions Compaction { get; set; } = new();

    public const int DefaultShreddedProperties = 16;

    /// <summary>
    /// Embedded store: each segment written (seal, compaction, retention rewrite) also stores its most frequent top-level
    /// attributes, up to this many, as typed columns that filters on them read instead of the JSON; 0 = off.
    /// </summary>
    public int ShreddedProperties { get; set; } = DefaultShreddedProperties;
}

/// <summary>Seal triggers: whichever fires first seals the whole hot table.</summary>
public sealed class SealOptions
{
    /// <summary>Seal once the oldest unsealed event has been waiting this long.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Seal once the hot table holds at least this many events.</summary>
    public long MaxRows { get; set; } = 1_000_000;
}

/// <summary>Retention schedule; the policy itself is edited in Settings › Retention.</summary>
public sealed class RetentionOptions
{
    /// <summary>Time between retention passes (one also runs at startup).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Segment compaction (embedded store): segments of a finished hour are merged into one, then those of a finished day
/// (UTC, by each segment's newest row), dropping rows the retention policy has expired.
/// </summary>
public sealed class CompactionOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Time between compaction passes (one also runs at startup).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>A merged segment holds at most this many rows; segments with half as many are left as they are.</summary>
    public long MaxRows { get; set; } = 10_000_000;
}
