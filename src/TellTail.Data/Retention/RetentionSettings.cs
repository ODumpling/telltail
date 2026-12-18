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
    /// its rules), deleting further as time passes until a retention pass has applied a later one, which settles it
    /// (<see cref="RetentionSettingsService.SettleAsync"/>). Rollups that may have built buckets before a boundary
    /// settled don't build late events in again before it (a longer retention doesn't bring back what a shorter one
    /// deleted from buckets that count them). At most <see cref="MaxDeletedBefore"/> (<see cref="Merge"/>).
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
        var added = replaced.EventRules.Select(r => new RetentionBoundary(r.Filter, now - TimeSpan.FromDays(r.Days), null, r.Days));
        if (replaced.EventsDays is { } days)
        {
            added = added.Append(new RetentionBoundary(null, now - TimeSpan.FromDays(days), null, days));
        }

        return Merge(replaced.DeletedBefore.Concat(added));
    }

    /// <summary>
    /// <paramref name="boundaries"/> without those another of the same filter makes redundant (as late, and settled no
    /// earlier; those still unsettled made one), at most <see cref="MaxDeletedBefore"/>: past that, each filter's are made
    /// one (the latest, settled when the last of them was), then the oldest filters' folded into the one for every event.
    /// Either only ever holds back more rollups, further.
    /// </summary>
    public static List<RetentionBoundary> Merge(IEnumerable<RetentionBoundary> boundaries)
    {
        var kept = new List<RetentionBoundary>();
        foreach (var group in boundaries.GroupBy(b => b.Filter, StringComparer.Ordinal))
        {
            // Latest first, each kept only when settled after every later one (unsettled: after all of them).
            var unsettled = group.Where(b => b.Settled is null).ToList();
            var candidates = group.Where(b => b.Settled is not null).Concat(unsettled.Count > 0 ? [Combine(group.Key, unsettled)] : []);
            DateTimeOffset? settled = null;
            foreach (var boundary in candidates.OrderByDescending(b => b.Before).ThenByDescending(b => b.Settled ?? DateTimeOffset.MaxValue))
            {
                var at = boundary.Settled ?? DateTimeOffset.MaxValue;
                if (settled is null || at > settled)
                {
                    kept.Add(boundary);
                    settled = at;
                }
            }
        }

        if (kept.Count > MaxDeletedBefore)
        {
            kept = [.. kept.GroupBy(b => b.Filter, StringComparer.Ordinal).Select(g => Combine(g.Key, g))];
        }

        if (kept.Count > MaxDeletedBefore)
        {
            var filtered = kept.Where(b => b.Filter is not null).OrderByDescending(b => b.Before).ToList();
            var folded = Combine(null, filtered.Skip(MaxDeletedBefore - 1).Concat(kept.Where(b => b.Filter is null)));
            kept = [.. filtered.Take(MaxDeletedBefore - 1), folded];
        }

        return [.. kept.OrderByDescending(b => b.Before)];
    }

    // One boundary for all of these: the latest, settled once the last of them is (until then, still deleting by the
    // shortest age of those that may).
    private static RetentionBoundary Combine(string? filter, IEnumerable<RetentionBoundary> boundaries)
    {
        var all = boundaries.ToList();
        var unsettled = all.Where(b => b.Settled is null).ToList();
        return unsettled.Count > 0
            ? new(filter, all.Max(b => b.Before), null, unsettled.Min(b => b.Days))
            : new(filter, all.Max(b => b.Before), all.Max(b => b.Settled));
    }
}

/// <summary>
/// Events matching <see cref="Filter"/> (TQL; null: any event) may have been deleted when stamped before
/// <see cref="Before"/>, by a policy no retention pass applies since <see cref="Settled"/>. Until then (null) one may
/// still, further as time passes when it kept events <see cref="Days"/> days (ClickHouse's TTL deletes by it until a pass
/// replaces it): <see cref="BeforeAt"/>.
/// </summary>
public sealed record RetentionBoundary(string? Filter, DateTimeOffset Before, DateTimeOffset? Settled = null, int? Days = null)
{
    /// <summary>How far it may have deleted as of <paramref name="now"/>.</summary>
    public DateTimeOffset BeforeAt(DateTimeOffset now) =>
        Settled is null && Days is { } days && now - TimeSpan.FromDays(days) > Before ? now - TimeSpan.FromDays(days) : Before;

    /// <summary>Settled at <paramref name="now"/> (unless it is), as far as it may have deleted until then.</summary>
    public RetentionBoundary Settle(DateTimeOffset now) => Settled is null ? new(Filter, BeforeAt(now), now) : this;
}

/// <summary>Events matching <see cref="Filter"/> (TQL) are kept <see cref="Days"/> days.</summary>
public sealed record EventRetentionRule(string Filter, int Days)
{
    public const int MaxRules = 20;

    public const int MaxFilterLength = 1000;
}
