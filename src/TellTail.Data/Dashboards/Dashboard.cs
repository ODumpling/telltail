namespace TellTail.Data.Dashboards;

/// <summary>
/// A dashboard: ordered panels laid out left to right in a 12-column grid, sharing one time range. Panels are stored
/// with the dashboard (one JSON column), so a save replaces the whole layout at once.
/// </summary>
public sealed class Dashboard
{
    public const int MaxTitleLength = 200;
    public const int MaxPanels = 50;

    public int Id { get; set; }

    public required string Title { get; set; }

    /// <summary>Default relative time range (<c>15m</c>, <c>1h</c>, <c>24h</c>, ...); null = all time.</summary>
    public string? TimeRange { get; set; }

    /// <summary>How often panels rerun (<c>30s</c>, <c>5m</c>, ...); null = only on demand.</summary>
    public string? RefreshInterval { get; set; }

    public List<DashboardPanel> Panels { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// Goes up by one on every save (a concurrency token): a save based on an older version is refused, so two editors
    /// can't silently overwrite each other.
    /// </summary>
    public int Version { get; set; }
}

/// <summary>One query-backed panel; its place is its index in <see cref="Dashboard.Panels"/>.</summary>
public sealed class DashboardPanel
{
    public const int MaxQueryLength = 4000;
    public const int Columns = 12;
    public const int MaxHeight = 4;

    public required string Title { get; set; }

    /// <summary>A TQL aggregate (<c>select ...</c>).</summary>
    public required string Query { get; set; }

    public PanelVisualization Visualization { get; set; }

    /// <summary>Grid columns, 1 to <see cref="Columns"/>.</summary>
    public int Width { get; set; }

    /// <summary>Grid rows, 1 to <see cref="MaxHeight"/>.</summary>
    public int Height { get; set; }
}

public enum PanelVisualization
{
    Chart,
    Table,
    Value,
}
