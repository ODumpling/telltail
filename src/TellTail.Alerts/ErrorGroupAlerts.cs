using Microsoft.EntityFrameworkCore;
using TellTail.Core.Access;
using TellTail.Core.Errors;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Errors;

namespace TellTail.Alerts;

/// <summary>An error group an <see cref="AlertRuleKind.ErrorGroups"/> rule found: new, or regressed (<paramref name="Regressed"/>).</summary>
public sealed record AlertErrorGroup(string Fingerprint, string Title, string? Type, string? Culprit, bool Regressed);

/// <summary>What one evaluation of an error-group rule found.</summary>
/// <param name="Groups">The groups, oldest change first, at most <see cref="ErrorGroupAlerts.MaxListed"/>.</param>
/// <param name="Total">How many were found (more than <paramref name="Groups"/> holds when past the limit).</param>
/// <param name="Until">The end of the span read: the rule's next <see cref="AlertRule.ErrorGroupsCheckedUntil"/>.</param>
public sealed record ErrorGroupFind(IReadOnlyList<AlertErrorGroup> Groups, int Total, DateTimeOffset Until);

/// <summary>
/// Finds what an <see cref="AlertRuleKind.ErrorGroups"/> rule fires for: the error groups whose metadata row was made
/// (<see cref="ErrorGroup.CreatedAt"/>: new) or that regressed (<see cref="ErrorGroup.RegressedAt"/> set, with
/// <see cref="ErrorGroup.StatusChangedAt"/>) after the rule's <see cref="AlertRule.ErrorGroupsCheckedUntil"/> and up to
/// <see cref="Settle"/> before now, so a row still being committed is read by the next evaluation rather than missed; the
/// next evaluation reads on from there, so each new group, and each regression, is found once. Only groups that are
/// unresolved now count: one resolved or ignored since (or ignored before it occurred again) doesn't. With a service or
/// environment, only groups with occurrences from it since they became new or regressed (at most
/// <see cref="MaxMatchRange"/> back) count.
/// </summary>
public sealed class ErrorGroupAlerts(MetadataDbContext db, StoreReads store)
{
    /// <summary>Most groups one notification lists (all are counted).</summary>
    public const int MaxListed = 50;

    /// <summary>
    /// How long before now an evaluation reads to: rows committed late (their times taken just before they are saved, on
    /// whichever node saved them) are read next time. Nodes' clocks must agree to well within this (NTP).
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(2);

    /// <summary>How far back a service or environment filter looks for a group's occurrences.</summary>
    public static readonly TimeSpan MaxMatchRange = TimeSpan.FromDays(7);

    // Fingerprints per storage query.
    private const int Chunk = 1000;

    /// <summary>Where a rule that just became an error-group rule starts reading.</summary>
    public static DateTimeOffset Start(DateTimeOffset now) => now - Settle;

    /// <summary>
    /// What <paramref name="rule"/> finds now, reading as <paramref name="scope"/>: refused when it filters rows (a group
    /// is new or regressed by every occurrence, and is named by its stored title) or hides an attribute groups are made from.
    /// </summary>
    public async Task<ErrorGroupFind> FindAsync(AlertRule rule, AccessScope scope, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Demand(AccessNeed.Unfiltered, AccessScope.ErrorGroupSources);
        var reads = store.ErrorGroupsFor(scope);
        var until = now - Settle;
        var since = rule.ErrorGroupsCheckedUntil ?? until;
        if (until <= since)
        {
            return new ErrorGroupFind([], 0, since);
        }

        var rows = await db.ErrorGroups.AsNoTracking()
            .Where(g => (g.CreatedAt > since && g.CreatedAt <= until)
                || (g.RegressedAt != null && g.StatusChangedAt > since && g.StatusChangedAt <= until))
            .ToListAsync(cancellationToken);
        var found = rows
            .Where(g => g.StatusAt(now) == ErrorGroupStatus.Unresolved)
            .Select(g => (Row: g, Regressed: g.RegressedAt is not null && g.StatusChangedAt > since && g.StatusChangedAt <= until))
            .ToList();

        if (found.Count > 0 && (rule.ErrorGroupService is not null || rule.ErrorGroupEnvironment is not null))
        {
            var from = found.Min(f => f.Regressed ? f.Row.RegressedAt!.Value : f.Row.FirstSeenAt);
            // An occurrence timestamped in the future, or long ago, doesn't push the range past what is searched.
            from = from > now ? now : from < now - MaxMatchRange ? now - MaxMatchRange : from;
            var matching = new HashSet<string>(StringComparer.Ordinal);
            foreach (var chunk in found.Select(f => f.Row.Fingerprint).Chunk(Chunk))
            {
                var search = new ErrorGroupSearch
                {
                    From = from,
                    To = now.AddMinutes(5),
                    Service = rule.ErrorGroupService,
                    Environment = rule.ErrorGroupEnvironment,
                    Fingerprints = chunk,
                    Limit = chunk.Length,
                };
                matching.UnionWith((await reads.ListErrorGroupsAsync(search, cancellationToken)).Groups.Select(g => g.Fingerprint));
            }

            found.RemoveAll(f => !matching.Contains(f.Row.Fingerprint));
        }

        var listed = found
            .OrderBy(f => f.Regressed ? f.Row.StatusChangedAt : f.Row.CreatedAt)
            .ThenBy(f => f.Row.Fingerprint, StringComparer.Ordinal)
            .Take(MaxListed)
            .Select(f => new AlertErrorGroup(f.Row.Fingerprint, f.Row.Title, f.Row.Type, f.Row.Culprit, f.Regressed))
            .ToList();
        return new ErrorGroupFind(listed, found.Count, until);
    }

    /// <summary>The rule's condition in words: <c>new or regressed error groups in service api, environment prod</c>.</summary>
    public static string Describe(AlertRule rule)
    {
        var parts = new List<string>();
        if (rule.ErrorGroupService is { } service)
        {
            parts.Add($"service {service}");
        }

        if (rule.ErrorGroupEnvironment is { } environment)
        {
            parts.Add($"environment {environment}");
        }

        return "new or regressed error groups" + (parts.Count > 0 ? " in " + string.Join(", ", parts) : "");
    }
}
