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

    /// <summary>
    /// How far earlier policies may have deleted events: on each save, the policy replaced (its events age and each of
    /// its rules) as of then, the latest per filter. Rollups don't build late events in again before these (a longer
    /// retention doesn't bring back what a shorter one deleted). At most <see cref="MaxDeletedBefore"/>, the latest.
    /// </summary>
    public List<RetentionBoundary> DeletedBefore { get; set; } = [];

    public const int MaxDeletedBefore = 50;

    /// <summary>
    /// <see cref="DeletedBefore"/> once <paramref name="replaced"/> (as it was until <paramref name="now"/>) is replaced:
    /// its events age and rules, as of <paramref name="now"/>, merged in.
    /// </summary>
    public static List<RetentionBoundary> DeletedBeforeAfter(RetentionSettings replaced, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(replaced);
        var added = replaced.EventRules.Select(r => new RetentionBoundary(r.Filter, now - TimeSpan.FromDays(r.Days)));
        if (replaced.EventsDays is { } days)
        {
            added = added.Append(new RetentionBoundary(null, now - TimeSpan.FromDays(days)));
        }

        return [.. replaced.DeletedBefore.Concat(added)
            .GroupBy(b => b.Filter, StringComparer.Ordinal)
            .Select(g => g.MaxBy(b => b.Before)!)
            .OrderByDescending(b => b.Before)
            .Take(MaxDeletedBefore)];
    }
}

/// <summary>
/// Events matching <see cref="Filter"/> (TQL; null: any event) may have been deleted when stamped before
/// <see cref="Before"/>.
/// </summary>
public sealed record RetentionBoundary(string? Filter, DateTimeOffset Before);

/// <summary>Events matching <see cref="Filter"/> (TQL) are kept <see cref="Days"/> days.</summary>
public sealed record EventRetentionRule(string Filter, int Days)
{
    public const int MaxRules = 20;

    public const int MaxFilterLength = 1000;
}
