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

    /// <summary>
    /// Variables panel queries reference as <c>{{name}}</c>, shown as controls above the panels in this order. Their
    /// values are chosen in the viewer (and kept in its URL), never saved; see <c>TellTail.Query.QueryVariables</c>.
    /// Dashboards saved before variables existed have none.
    /// </summary>
    public List<DashboardVariable> Variables { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// Goes up by one on every save (a concurrency token): a save based on an older version is refused, so two editors
    /// can't silently overwrite each other.
    /// </summary>
    public int Version { get; set; }
}

/// <summary>
/// A dashboard variable: a name panel queries use as <c>{{name}}</c>, and how its value is chosen: typed in
/// (<see cref="VariableKind.Text"/>), picked from <see cref="Options"/> (<see cref="VariableKind.List"/>), or picked from
/// the values <see cref="Query"/> returns (<see cref="VariableKind.Query"/>).
/// </summary>
public sealed class DashboardVariable
{
    public const int MaxVariables = 20;
    public const int MaxLabelLength = 100;

    /// <summary>Most options a list holds, and most values a query's options are cut to.</summary>
    public const int MaxOptions = 100;

    /// <summary>Longest option or default value (a query may be given longer ones, up to <c>QueryVariables.MaxValueLength</c>, typed into a text box).</summary>
    public const int MaxValueLength = 200;

    /// <summary>ASCII letters, digits and <c>_</c>, not starting with a digit; different from the others' ignoring case.</summary>
    public required string Name { get; set; }

    /// <summary>What the control is labelled; null: the name.</summary>
    public string? Label { get; set; }

    public VariableKind Kind { get; set; }

    /// <summary><see cref="VariableKind.List"/>: the values to pick from, in order (1 to <see cref="MaxOptions"/>, all different).</summary>
    public List<string> Options { get; set; } = [];

    /// <summary>
    /// <see cref="VariableKind.Query"/>: a TQL aggregate or metric query whose first column's values (up to
    /// <see cref="MaxOptions"/>, in the query's row order) are the values to pick from, such as
    /// <c>select count(*) group by @Service</c>. It may use the variables before this one.
    /// </summary>
    public string? Query { get; set; }

    /// <summary>List and query: more than one value can be picked (matching any of them).</summary>
    public bool Multi { get; set; }

    /// <summary>List and query: an "All" choice, which leaves out the comparisons on the variable.</summary>
    public bool IncludeAll { get; set; }

    /// <summary>
    /// The value(s) chosen when the URL has none: text, or options (a list's must be among them; at most one unless
    /// <see cref="Multi"/>). None: All where <see cref="IncludeAll"/> (and for an empty text box), else the first option.
    /// </summary>
    public List<string> Default { get; set; } = [];
}

public enum VariableKind
{
    Text,
    List,
    Query,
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

    /// <summary>
    /// How the result is drawn (colours, thresholds, a gauge's range, ...); null: the defaults. Panels saved before panel
    /// options existed have none.
    /// </summary>
    public PanelOptions? Options { get; set; }
}

/// <summary>
/// How a panel draws its result. Every setting is optional and kept whatever the visualization, so switching a panel's
/// type and back keeps them; each type reads the ones that apply to it.
/// </summary>
public sealed class PanelOptions
{
    public const int MaxColors = 8;
    public const int MaxThresholds = 10;
    public const int MaxLimit = 50;
    public const int MaxUnitLength = 16;

    /// <summary>Pie: a ring (donut) rather than a full pie.</summary>
    public bool? Donut { get; set; }

    /// <summary>Bar: <see cref="BarOrientation.Horizontal"/> (the default) or vertical.</summary>
    public BarOrientation? Orientation { get; set; }

    /// <summary>
    /// Pie and bar: how many categories to show, 1 to <see cref="MaxLimit"/>; the rest are summed into "Other" where
    /// adding them up means something (counts and sums).
    /// </summary>
    public int? Limit { get; set; }

    /// <summary>Gauge: the low end of its scale (default 0).</summary>
    public double? Min { get; set; }

    /// <summary>Gauge: the high end of its scale (default: the highest threshold, else a round number above the value).</summary>
    public double? Max { get; set; }

    /// <summary>Value and gauge: a unit shown after the number (<c>ms</c>, <c>%</c>).</summary>
    public string? Unit { get; set; }

    /// <summary>
    /// Series colours in order, replacing the default palette's first ones: a palette name
    /// (<see cref="PanelColors.Names"/>) or <c>#rrggbb</c>. Heatmaps and maps shade the first.
    /// </summary>
    public List<string> Colors { get; set; } = [];

    /// <summary>
    /// Value → colour steps, ascending: a value takes the colour of the highest step at or below it (below them all,
    /// the panel's first colour). Value, gauge and bar panels use them.
    /// </summary>
    public List<PanelThreshold> Thresholds { get; set; } = [];
}

/// <summary>A threshold step: values from <see cref="Value"/> up take <see cref="Color"/>.</summary>
public sealed class PanelThreshold
{
    public double Value { get; set; }

    /// <summary>A palette name (<see cref="PanelColors.Names"/>) or <c>#rrggbb</c>.</summary>
    public required string Color { get; set; }
}

public enum BarOrientation
{
    Horizontal,
    Vertical,
}

/// <summary>The colours a panel may name: the theme's series palette (with light and dark variants), or <c>#rrggbb</c>.</summary>
public static class PanelColors
{
    public static readonly string[] Names = ["blue", "orange", "teal", "yellow", "pink", "green", "purple", "red", "gray"];

    /// <summary>The colour in its saved form (a name, or <c>#rrggbb</c> in lower case), or null if it isn't one.</summary>
    public static string? Normalize(string? value)
    {
        var color = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(color))
        {
            return null;
        }

        if (Names.Contains(color))
        {
            return color;
        }

        return color.Length == 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit) ? color : null;
    }
}

public enum PanelVisualization
{
    Chart,
    Table,
    Value,
    Pie,
    Bar,
    Heatmap,
    Gauge,
    Map,
}
