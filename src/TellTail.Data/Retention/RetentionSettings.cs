namespace TellTail.Data.Retention;

/// <summary>The default retention policy, in days; one row. <c>null</c> keeps that signal (or the audit log) forever.</summary>
public sealed class RetentionSettings
{
    public const int SingletonId = 1;

    public const int MaxDays = 36_500;

    public const int DefaultAuditDays = 365;

    public int Id { get; set; } = SingletonId;

    public int? EventsDays { get; set; }

    public int? SpansDays { get; set; }

    /// <summary>Audit log entries older than this are pruned by the retention job.</summary>
    public int? AuditDays { get; set; } = DefaultAuditDays;
}
