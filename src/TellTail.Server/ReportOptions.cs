namespace TellTail.Server;

/// <summary>
/// <c>Reports:*</c>: scheduled reports (<see cref="ReportScheduler"/>, <see cref="ReportRunner"/>). They are emailed
/// through the alert email settings (<c>Alerts:Email:*</c>).
/// </summary>
public sealed class ReportOptions
{
    public const string SectionName = "Reports";

    /// <summary>Whether the leader runs reports on their schedules (sending one by hand works either way).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the leader looks for reports that are due.</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Most reports the leader runs at once (each runs its queries, draws and sends).</summary>
    public int MaxConcurrency { get; set; } = 2;

    /// <summary>The longest one run may take, queries, drawing and sending together; it fails past this.</summary>
    public TimeSpan RunTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// A slot missed while no node ran reports (the server was down, no leader) still runs if it is at most this late (and
    /// two <see cref="TickInterval"/>s, so zero is only on time); an older one is skipped (recorded, not sent). Only the
    /// latest missed slot ever runs. One that waited for other runs to finish isn't missed.
    /// </summary>
    public TimeSpan MissedRunWindow { get; set; } = TimeSpan.FromHours(12);

    /// <summary>The largest attachment: a PDF or PNG past it fails; a CSV is cut to the rows that fit (and says so).</summary>
    public long MaxAttachmentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Most rows a CSV report holds (also at most <c>Query:MaxRows</c>).</summary>
    public int MaxRows { get; set; } = 10_000;

    /// <summary>Most reports a server has.</summary>
    public int MaxReports { get; set; } = 200;

    /// <summary>Panel queries of one dashboard report run this many at once.</summary>
    public int PanelConcurrency { get; set; } = 4;
}
