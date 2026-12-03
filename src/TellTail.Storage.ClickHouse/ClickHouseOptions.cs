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
}
