using TellTail.Core.Access;
using TellTail.Data.Alerts;
using TellTail.Data.Dashboards;
using TellTail.Data.Signals;

namespace TellTail.Data.Reports;

/// <summary>What a report sends.</summary>
public enum ReportKind
{
    /// <summary>A dashboard's panels, drawn as a PDF or PNG.</summary>
    Dashboard,

    /// <summary>A TQL query's result as CSV: an aggregate's table, or a search's events.</summary>
    Query,
}

/// <summary>The attachment's format.</summary>
public enum ReportFormat
{
    Pdf,
    Png,
    Csv,
}

/// <summary>How a report's latest run ended.</summary>
public enum ReportRunStatus
{
    /// <summary>Every destination got it (<see cref="Report.LastError"/> may still note panels that failed, or rows left out).</summary>
    Sent,

    /// <summary>Some destinations got it, others didn't (<see cref="Report.LastError"/> says which and why).</summary>
    Partial,

    /// <summary>No destination got it.</summary>
    Failed,

    /// <summary>A slot that was missed by more than <c>Reports:MissedRunWindow</c> (no node ran reports then): not sent.</summary>
    Skipped,
}

/// <summary>
/// A scheduled report: a dashboard (PDF or PNG) or a query (CSV) emailed on a schedule (a cron expression in
/// <see cref="TimeZone"/>, or every <see cref="IntervalMinutes"/>) over a time range relative to each run, to the
/// <see cref="Recipients"/> and the email <see cref="Channels"/>. The cluster leader runs each slot of the schedule at
/// most once (<see cref="LastSlot"/>). Its queries read as <see cref="OwnerId"/>, the user who last saved it.
/// </summary>
public sealed class Report
{
    public const int MaxTitleLength = 200;
    public const int MaxRecipientsLength = 2000;
    public const int MaxCronLength = 100;
    public const int MaxTimeZoneLength = 64;
    public const int MaxTimeRangeLength = 32;
    public const int MaxErrorLength = 2000;
    public const int MaxOwnerNameLength = 256;

    /// <summary>Most channels a report goes to.</summary>
    public const int MaxChannels = 20;

    public int Id { get; set; }

    public required string Title { get; set; }

    public ReportKind Kind { get; set; }

    /// <summary><see cref="ReportKind.Dashboard"/>: the dashboard (one a report uses can't be deleted).</summary>
    public int? DashboardId { get; set; }

    public Dashboard? Dashboard { get; set; }

    /// <summary>
    /// <see cref="ReportKind.Dashboard"/>: the values chosen for the dashboard's variables, by name (an empty list: All),
    /// as the dashboard's URL keeps them; a variable left out takes the value the dashboard starts with.
    /// </summary>
    public Dictionary<string, List<string>> Variables { get; set; } = [];

    /// <summary><see cref="ReportKind.Query"/>: TQL, an aggregate (<c>select ...</c>, a piped query) or a search filter.</summary>
    public string? Query { get; set; }

    /// <summary><see cref="ReportKind.Query"/>: saved filters narrowing it (one a report uses can't be deleted).</summary>
    public List<Signal> Signals { get; set; } = [];

    public ReportFormat Format { get; set; }

    /// <summary>A five-field cron expression (minute hour day-of-month month day-of-week) in <see cref="TimeZone"/>; null with <see cref="IntervalMinutes"/>.</summary>
    public string? Cron { get; set; }

    /// <summary>Every this many minutes, counted from 1970-01-01T00:00Z; null with <see cref="Cron"/>.</summary>
    public int? IntervalMinutes { get; set; }

    /// <summary>An IANA time zone (<c>Europe/Berlin</c>): where the cron expression and calendar time ranges are read, and times are shown.</summary>
    public string TimeZone { get; set; } = "UTC";

    /// <summary>
    /// The range each run reads, ending at its slot: a duration (<c>24h</c>, <c>7d</c>) or a calendar period before it in
    /// <see cref="TimeZone"/> (<c>previous-day</c>, <c>previous-week</c>, <c>previous-month</c>).
    /// </summary>
    public required string TimeRange { get; set; }

    /// <summary>Email addresses, comma-separated; null for none (then at least one channel).</summary>
    public string? Recipients { get; set; }

    /// <summary>Email channels it also goes to (one a report uses can't be deleted).</summary>
    public List<NotificationChannel> Channels { get; set; } = [];

    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The user who last saved it: its queries read as them. Not a foreign key, so a deleted user's reports fail (rather
    /// than reading as someone else) until an Editor saves them again. Null for a report saved while sign-in is off: it
    /// reads as the server.
    /// </summary>
    public string? OwnerId { get; set; }

    /// <summary>The owner's user name when they saved it, for display.</summary>
    public string? OwnerName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Goes up on every save; an update sent with an older one is refused.</summary>
    public int Version { get; set; }

    /// <summary>
    /// The latest slot of the schedule that was run (or skipped), or the one before the schedule was last set (so slots
    /// before then don't count). A slot runs only once it is later than this, after the scheduler moved this to it in one
    /// conditional update: across nodes and failovers each slot runs at most once.
    /// </summary>
    public DateTimeOffset? LastSlot { get; set; }

    /// <summary>When the scheduler started running <see cref="LastSlot"/>; null when no scheduled run is going.</summary>
    public DateTimeOffset? RunningSince { get; set; }

    /// <summary>
    /// When someone sent it by hand (Send now), while that goes on; null otherwise. A second send meanwhile is refused;
    /// one left behind by a node that stopped counts as over after <c>Reports:RunTimeout</c> and a minute.
    /// </summary>
    public DateTimeOffset? SendingSince { get; set; }

    /// <summary>When the latest run (scheduled or sent by hand) ended.</summary>
    public DateTimeOffset? LastRunAt { get; set; }

    public ReportRunStatus? LastStatus { get; set; }

    /// <summary>Why the latest run failed, or what it left out (panels that failed, rows cut); null when it went fully.</summary>
    public string? LastError { get; set; }

    /// <summary>
    /// What <see cref="LastError"/> may show: the latest run read through this access scope (<see cref="AccessScope.Key"/>),
    /// and its error can quote values (a panel that fails on one) and counts. <see cref="Everything"/> when no policy
    /// restricted its owner, null when it read nothing.
    /// </summary>
    public string? LastScopeKey { get; set; }

    /// <summary><see cref="LastScopeKey"/> of a run no access policy restricted.</summary>
    public const string Everything = "*";
}
