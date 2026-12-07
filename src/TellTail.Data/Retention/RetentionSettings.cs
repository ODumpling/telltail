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

    public int? MetricsDays { get; set; }

    public int? ProfilesDays { get; set; }

    /// <summary>Audit log entries older than this are pruned by the retention job.</summary>
    public int? AuditDays { get; set; } = DefaultAuditDays;

    /// <summary>Per-filter event ages, first match wins; events matching none use <see cref="EventsDays"/>. Embedded storage only.</summary>
    public List<EventRetentionRule> EventRules { get; set; } = [];
}

/// <summary>Events matching <see cref="Filter"/> (TQL) are kept <see cref="Days"/> days.</summary>
public sealed record EventRetentionRule(string Filter, int Days)
{
    public const int MaxRules = 20;

    public const int MaxFilterLength = 1000;
}
