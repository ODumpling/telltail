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
    /// retention doesn't bring back what a shorter one deleted). At most <see cref="MaxDeletedBefore"/>: past that, the
    /// oldest filters' boundaries are folded into the one for every event (later of the two).
    /// </summary>
    public List<RetentionBoundary> DeletedBefore { get; set; } = [];

    public const int MaxDeletedBefore = 50;

    /// <summary>Postgres advisory lock key a save holds, so saves apply (and record what they replace) one at a time.</summary>
    public const long SaveLockKey = 0x5454_4C45_4144_0009;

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

        return Merge(replaced.DeletedBefore.Concat(added));
    }

    /// <summary>
    /// <paramref name="boundaries"/>, the latest per filter, at most <see cref="MaxDeletedBefore"/>: past that, the oldest
    /// filters' are folded into the one for every event (a later boundary only ever builds less again).
    /// </summary>
    public static List<RetentionBoundary> Merge(IEnumerable<RetentionBoundary> boundaries)
    {
        var latest = boundaries.GroupBy(b => b.Filter, StringComparer.Ordinal).Select(g => g.MaxBy(b => b.Before)!).ToList();
        var filtered = latest.Where(b => b.Filter is not null).OrderByDescending(b => b.Before).ToList();
        var all = latest.Find(b => b.Filter is null);
        if (latest.Count > MaxDeletedBefore)
        {
            var kept = filtered.Take(MaxDeletedBefore - 1).ToList();
            var folded = filtered.Skip(MaxDeletedBefore - 1).Max(b => b.Before);
            all = new RetentionBoundary(null, all is { } a && a.Before > folded ? a.Before : folded);
            filtered = kept;
        }

        return [.. (all is null ? filtered : filtered.Append(all)).OrderByDescending(b => b.Before)];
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
