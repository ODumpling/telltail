namespace TellTail.Core.Storage;

/// <summary>Storage settings, bound from the <c>Storage</c> configuration section.</summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>Data folder; relative paths resolve against the server's content root.</summary>
    public string DataPath { get; set; } = "data";

    /// <summary>When hot events are sealed into Parquet segments.</summary>
    public SealOptions Seal { get; set; } = new();
}

/// <summary>Seal triggers: whichever fires first seals the whole hot table.</summary>
public sealed class SealOptions
{
    /// <summary>Seal once the oldest unsealed event has been waiting this long.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Seal once the hot table holds at least this many events.</summary>
    public long MaxRows { get; set; } = 1_000_000;
}
