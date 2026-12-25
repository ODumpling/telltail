using System.Text.Json.Serialization;

namespace TellTail.Core.Templates;

/// <summary>
/// Config as code: signals, dashboards, notification channels, alert rules, rollups and scheduled reports as portable,
/// secret-free JSON templates. Objects are matched by name (title; name for channels, ignoring case) and refer to each
/// other by name, never by id.
/// A document is a bundle (<see cref="TemplateBundle"/>) or one object (<see cref="TemplateDocuments"/>); both start with
/// <c>kind</c> and <c>version</c>. The published JSON schema (docs site, <c>schemas/templates-v1.json</c>) describes the
/// same shapes; property order here is the order files are written in.
/// </summary>
public static class TemplateFormat
{
    /// <summary>The only template format version this build reads and writes.</summary>
    public const int Version = 1;

    public const string Bundle = "Bundle";
    public const string Signal = "Signal";
    public const string Dashboard = "Dashboard";
    public const string Channel = "Channel";
    public const string AlertRule = "AlertRule";
    public const string Rollup = "Rollup";
    public const string Report = "Report";

    /// <summary>Settings of a channel that are secrets: never exported, kept on update (<see cref="ChannelTemplate.Secrets"/>).</summary>
    public const string SecretUrl = "url";
    public const string SecretSigningSecret = "secret";
    public const string SecretToken = "token";
}

/// <summary>Several objects of every kind in one document.</summary>
public sealed record TemplateBundle(
    IReadOnlyList<SignalTemplate>? Signals = null,
    IReadOnlyList<DashboardTemplate>? Dashboards = null,
    IReadOnlyList<ChannelTemplate>? Channels = null,
    IReadOnlyList<AlertRuleTemplate>? Alerts = null,
    IReadOnlyList<RollupTemplate>? Rollups = null,
    IReadOnlyList<ReportTemplate>? Reports = null)
{
    public static TemplateBundle Empty { get; } = new([], [], [], [], [], []);

    [JsonIgnore]
    public int Count =>
        (Signals?.Count ?? 0) + (Dashboards?.Count ?? 0) + (Channels?.Count ?? 0) + (Alerts?.Count ?? 0) + (Rollups?.Count ?? 0)
        + (Reports?.Count ?? 0);
}

/// <summary>A signal: a named, shared TQL filter.</summary>
/// <param name="Group">Signals in one group are ORed when selected together; null: none.</param>
public sealed record SignalTemplate(string Title, string Filter, string? Group = null);

/// <summary>A dashboard, its variables and its panels, in order.</summary>
/// <param name="TimeRange"><c>5m</c>, <c>15m</c>, <c>1h</c>, <c>4h</c>, <c>24h</c>, <c>7d</c> or <c>30d</c>; null: all time.</param>
/// <param name="RefreshInterval"><c>10s</c> … <c>1h</c>; null: only on demand.</param>
/// <param name="Variables">Variables panel queries name as <c>{{name}}</c>; null: none (an import then removes the existing dashboard's).</param>
public sealed record DashboardTemplate(
    string Title,
    string? TimeRange = null,
    string? RefreshInterval = null,
    IReadOnlyList<VariableTemplate>? Variables = null,
    IReadOnlyList<PanelTemplate>? Panels = null);

/// <summary>A dashboard variable.</summary>
/// <param name="Kind"><c>text</c>, <c>list</c> or <c>query</c>.</param>
/// <param name="Label">What its control is labelled; null: the name.</param>
/// <param name="Options">A list's values, in order.</param>
/// <param name="Query">A query variable's TQL: the values are its first column's.</param>
/// <param name="Multi">List and query: more than one value can be picked.</param>
/// <param name="IncludeAll">List and query: offer All (the comparisons on the variable left out).</param>
/// <param name="Default">The value(s) chosen when a link has none; null: All, or the first value without All.</param>
public sealed record VariableTemplate(
    string Name,
    string Kind,
    string? Label = null,
    IReadOnlyList<string>? Options = null,
    string? Query = null,
    bool? Multi = null,
    bool? IncludeAll = null,
    IReadOnlyList<string>? Default = null);

/// <param name="Visualization"><c>chart</c>, <c>table</c>, <c>value</c>, <c>pie</c>, <c>bar</c>, <c>heatmap</c>, <c>gauge</c> or <c>map</c>.</param>
/// <param name="Options">How the result is drawn; null: the defaults.</param>
public sealed record PanelTemplate(string Title, string Query, string Visualization, int Width, int Height, PanelOptionsTemplate? Options = null);

/// <summary>A panel's drawing options; every one is optional.</summary>
/// <param name="Donut">Pie: a ring rather than a full pie.</param>
/// <param name="Orientation">Bar: <c>horizontal</c> or <c>vertical</c>.</param>
/// <param name="Limit">Pie and bar: categories shown (1 to 50).</param>
/// <param name="Min">Gauge: the low end of its scale.</param>
/// <param name="Max">Gauge: the high end of its scale.</param>
/// <param name="Unit">Value and gauge: shown after the number.</param>
/// <param name="Colors">Series colours in order: palette names or <c>#rrggbb</c>.</param>
/// <param name="Thresholds">Value → colour steps, ascending.</param>
public sealed record PanelOptionsTemplate(
    bool? Donut = null,
    string? Orientation = null,
    int? Limit = null,
    double? Min = null,
    double? Max = null,
    string? Unit = null,
    IReadOnlyList<string>? Colors = null,
    IReadOnlyList<ThresholdTemplate>? Thresholds = null);

/// <summary>
/// Values from <see cref="Value"/> up take <see cref="Color"/> (a palette name or <c>#rrggbb</c>). Both are nullable so
/// a template missing one is reported by validation rather than read as 0 or no colour.
/// </summary>
public sealed record ThresholdTemplate(double? Value, string? Color);

/// <summary>
/// A notification channel without its secrets. <see cref="Secrets"/> names the secret settings the channel had where it
/// was exported (<c>url</c> for webhooks, Slack and Teams, and for a URL that holds a key; <c>secret</c>, a
/// webhook's signing secret; <c>token</c>, the paging and issue kinds'): an import keeps the existing channel's, and a
/// channel created without them is reported as needing them.
/// </summary>
/// <param name="Kind"><c>webhook</c>, <c>email</c>, <c>slack</c>, <c>teams</c>, <c>plugin</c>, <c>pagerduty</c>, <c>opsgenie</c>, <c>github</c> or <c>jira</c>.</param>
/// <param name="Plugin">Plugin channels: the plugin instance's name.</param>
public sealed record ChannelTemplate(
    string Name,
    string Kind,
    string? Url = null,
    string? Recipients = null,
    string? Plugin = null,
    string? Severity = null,
    string? Project = null,
    string? IssueType = null,
    string? Labels = null,
    string? Username = null,
    string? TitleTemplate = null,
    string? BodyTemplate = null,
    IReadOnlyList<string>? Secrets = null);

/// <summary>An alert rule; its signals and channels by title and name.</summary>
/// <param name="Operator"><c>&gt;</c>, <c>&gt;=</c>, <c>&lt;</c> or <c>&lt;=</c>.</param>
/// <param name="SuppressFor">Least time between firing notifications; null: <c>0s</c>.</param>
/// <param name="Kind"><c>errorGroups</c> for a new-or-regressed error group rule (whose query, operator, threshold, window and
/// suppression are not used); null for a query rule.</param>
/// <param name="Service">An error-group rule's service, if it has one.</param>
/// <param name="Environment">An error-group rule's environment, if it has one.</param>
/// <param name="Anomaly">An anomaly condition (the operator and threshold are then unused); null: the threshold.</param>
public sealed record AlertRuleTemplate(
    string Title,
    string Query,
    string Operator,
    double Threshold,
    string Window,
    string Interval,
    string? SuppressFor = null,
    bool Muted = false,
    IReadOnlyList<string>? Signals = null,
    IReadOnlyList<string>? Channels = null,
    string? Kind = null,
    string? Service = null,
    string? Environment = null,
    AnomalyTemplate? Anomaly = null);

/// <summary>An alert rule's anomaly condition (see the alerts docs).</summary>
/// <param name="Direction"><c>both</c>, <c>above</c> or <c>below</c>.</param>
/// <param name="MinHistory">History needed before it fires (<c>7d</c>).</param>
public sealed record AnomalyTemplate(double Sensitivity, string Direction, string MinHistory, double MinDeviation = 0);

/// <summary>
/// A rollup: a <c>select</c> query's aggregates kept per bucket of <see cref="Interval"/>. The rollups a template
/// directory applied at startup declares are managed by it (unless the apply only creates): it deletes those it no
/// longer declares.
/// </summary>
/// <param name="Query">The <c>select</c> query (TQL) whose aggregates are kept, without <c>time()</c>.</param>
/// <param name="Interval">The bucket width: a whole number of minutes, hours or a day, from <c>1m</c> to <c>1d</c>.</param>
/// <param name="RetainDays">Days of buckets kept (1 to 3650); null: for good.</param>
public sealed record RollupTemplate(string Name, string Query, string Interval, int? RetainDays = null, string? Description = null);

/// <summary>
/// A scheduled report; its dashboard, signals and email channels by title and name. Run state (the last slot, the latest
/// run, the version) is never part of it.
/// </summary>
/// <param name="Kind"><c>dashboard</c> (the dashboard's panels as PDF or PNG) or <c>query</c> (a TQL query's result as CSV).</param>
/// <param name="Dashboard">A dashboard report's dashboard, by title.</param>
/// <param name="Variables">A dashboard report's variable values by name (an empty list: All); null: the dashboard's starting values.</param>
/// <param name="Query">A query report's TQL; empty: every event.</param>
/// <param name="Signals">A query report's signals, by title.</param>
/// <param name="Format"><c>pdf</c> or <c>png</c> (dashboard), <c>csv</c> (query).</param>
/// <param name="Cron">A five-field cron expression in <paramref name="TimeZone"/>; or <paramref name="IntervalMinutes"/>.</param>
/// <param name="TimeZone">An IANA time zone; null: <c>UTC</c>.</param>
/// <param name="TimeRange">
/// What each run reads, ending at its slot: a duration (<c>24h</c>, <c>7d</c>) or a calendar period (<c>today</c>,
/// <c>this-week</c>, <c>this-month</c>, <c>previous-day</c>, <c>previous-week</c>, <c>previous-month</c>).
/// </param>
/// <param name="Recipients">Email addresses, comma-separated (personal data: leave them out, and name email channels, to keep them out of git).</param>
/// <param name="Channels">Email channels it also goes to, by name.</param>
/// <param name="Enabled">Whether a report the import creates runs (null: it does); an update keeps the server's.</param>
/// <param name="Owner">
/// Who it reads as, by user name (an enabled Editor or Admin): used by a startup apply that creates it, or updates it
/// while it has no owner. An import through the API makes the importer its owner, as a save does.
/// </param>
public sealed record ReportTemplate(
    string Title,
    string Kind,
    string? Dashboard = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Variables = null,
    string? Query = null,
    IReadOnlyList<string>? Signals = null,
    string? Format = null,
    string? Cron = null,
    int? IntervalMinutes = null,
    string? TimeZone = null,
    string? TimeRange = null,
    string? Recipients = null,
    IReadOnlyList<string>? Channels = null,
    bool? Enabled = null,
    string? Owner = null);

/// <summary>A problem with a template document: where (<c>Source</c>: a file or <c>document 2</c>; <c>Path</c> in it) and what.</summary>
public sealed record TemplateError(string Source, string? Path, string Message)
{
    public override string ToString() => Path is null or "$" ? $"{Source}: {Message}" : $"{Source} ({Path}): {Message}";
}
