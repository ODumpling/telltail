namespace TellTail.Storage.ClickHouse;

/// <summary>ClickHouse backend settings, bound from <c>Storage:ClickHouse</c> (used when <c>Storage:Provider</c> is <c>ClickHouse</c>).</summary>
public sealed class ClickHouseOptions
{
    public const string SectionName = "Storage:ClickHouse";

    /// <summary>
    /// Driver connection string, e.g. <c>Host=localhost;Port=8123;Database=telltail;Username=default;Password=...</c>.
    /// The database is created if missing.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// Table TTL in days for the <c>events</c> table, set when the table is created: ClickHouse drops older rows on
    /// merges regardless of the retention policy. 0 (default) = no TTL: the retention policy alone decides.
    /// </summary>
    public int TtlDays { get; set; }
}
