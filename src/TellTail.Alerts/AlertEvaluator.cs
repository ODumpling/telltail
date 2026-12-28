using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Alerts.Anomaly;
using TellTail.Core;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data.Alerts;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>A grouped rule's query result: each group's value, furthest past the threshold first.</summary>
/// <param name="Capped">More groups matched than were returned (<see cref="AlertOptions.MaxGroupsPerRule"/>).</param>
public sealed record AlertGroupResult(IReadOnlyList<(AlertGroupKey Key, double? Value)> Groups, bool Capped);

/// <summary>
/// Evaluates one rule at a given time and sends what that calls for, updating the rule's state in place and
/// returning the history entries to record. Each channel's delivery is tracked on its own
/// (<see cref="AlertRule.ChannelStates"/>), so one channel failing, or being added or pointed somewhere new, never
/// re-sends to the others. Notification rules, per channel:
/// <list type="bullet">
/// <item>OK → firing: a firing notification, unless muted or within <see cref="AlertRule.SuppressFor"/> of the last
/// one the channel got (then it waits until the window passes, if still firing).</item>
/// <item>Still firing: a channel that hasn't got this firing (failed, muted, suppressed, new or changed) gets it once
/// it can; one that has is reminded each time <see cref="AlertRule.SuppressFor"/> passes (never if zero).</item>
/// <item>Firing → OK: a resolve notification, to the channels that got the firing (none if muted).</item>
/// </list>
/// A grouped rule (<c>… group by @Service</c>) runs these per group (<see cref="AlertRule.Groups"/>): each group has its
/// own state, per-channel delivery and mute, and its notifications name it. At most
/// <see cref="AlertOptions.MaxGroupsPerRule"/> groups are evaluated, furthest past the threshold first; with more, the
/// rule is marked capped. A group missing from the results:
/// <list type="bullet">
/// <item>has the value of no events (0 for counts, else none), so <c>count(*) &gt; 10</c> resolves and
/// <c>count(*) &lt; 1</c> fires, unless the results were capped; then it may be past the cap instead, and is judged so
/// only if both the last group returned and the value of no events don't meet the condition. Otherwise it keeps its
/// state (a firing group left out by the cap stays firing).</item>
/// <item>is dropped as soon as it is OK, unless it is muted, the value of no events meets the condition, a channel
/// got a notification for it within <see cref="AlertRule.SuppressFor"/> (so a group that comes back fires within its
/// suppression as an ungrouped rule would, not afresh), or a channel still has its resolve due; an OK group missing for
/// <see cref="GroupExpiry"/> is dropped either way once outside its suppression (one with a resolve still due counted
/// from when it became due if later, so the resolve is given up, and recorded, first). A firing group is never dropped for
/// being missing (so never resolved without its condition clearing), except when it is muted, known to be still firing
/// (not left out by the cap) and has been missing for <see cref="GroupExpiry"/> (no resolve is sent; recorded as
/// <see cref="AlertHistoryKind.Removed"/>), or when the rule is grouped by other keys than before: then all old groups
/// are resolved and dropped.</item>
/// </list>
/// A rule keeps at most <see cref="AlertOptions.GroupStoreLimit"/> groups: to make room for new ones, missing OK groups
/// are dropped (first those with nothing to keep, then the longest missing; a resolve still due is given up, recorded
/// with <see cref="DroppedResolveDetail"/>); a new group that still finds no room isn't
/// tracked or notified, and the rule is marked capped. Once a channel fails for one series (anything but
/// <see cref="DeliveryResult.Rejected"/>, a refusal of that one notification), the rest of the evaluation sends it no
/// firings or reminders (they are tried again on the next evaluation, as after a failure) and resolves with a single
/// attempt, and none at all once one of those fails too, so a channel that hangs or refuses everything (a wrong
/// password) costs one series' retries and one more attempt per evaluation, not every group's. A group's resolve a
/// channel doesn't get that way stays due on that channel and is sent on the next evaluation (until it gets through,
/// the group fires again, it is dropped, or <see cref="GroupExpiry"/> passes since it became due, however long the
/// group fired before: then it is given up, recorded with <see cref="GivenUpResolveDetail"/>; a channel within its
/// suppression when the group fires again isn't sent the firing, still showing the last one, and gets reminders and the
/// resolve of the new firing saying when the one it shows started). A channel that rejects one group's notification
/// is still tried for the others, and its error stays on the rule even if a later group's notification gets through.
/// A rule reads as its user (<see cref="AlertReads"/>, #181): at the first evaluation through another access scope than its
/// state was read through (<see cref="AlertRule.RunScopeKey"/>), what is firing goes on if it is met in what the rule
/// reads now, else it resolves with <see cref="AlertScopes.ScopeChangedReason"/>, groups no longer in the results too.
/// A failed evaluation (including a query that runs past <c>Query:AlertTimeout</c>) keeps the status and records an
/// error once until it succeeds again. Cancelled after a notification got through, it still returns the state (so the
/// caller saves it and the notification isn't sent again); cancelled before, it throws.
/// </summary>
public sealed partial class AlertEvaluator(
    AlertReads reads,
    ErrorGroupAlerts errorGroups,
    AlertNotifications notifications,
    AlertDeliveryGate gate,
    IOptions<QueryLimitOptions> limits,
    IOptions<AlertOptions> options,
    FailureText failures,
    ILogger<AlertEvaluator> logger)
{
    /// <summary>What a channel skipped for a group reports, because it failed for another group of the same evaluation.</summary>
    public const string SkippedError = "Not sent: this channel failed for another group in this evaluation.";

    /// <summary>The detail of a reminder or resolve whose channels all take nothing for it (issue channels).</summary>
    public const string NothingSentDetail = "Nothing to send: issue channels open an issue only when the rule starts firing.";

    /// <summary>
    /// The start of the detail of the history entry of a group whose resolve, still due to some channels (it failed, or
    /// was skipped), is given up because the group or rule is now muted; the channels' names follow.
    /// </summary>
    public const string MutedResolveDetail = "Muted: the resolve still due is not sent to";

    /// <summary>
    /// The start of the detail of the history entry of a group whose resolve, still due to some channels, is given up
    /// because at least <see cref="GroupExpiry"/> has passed since it became due to them (when the group resolved),
    /// however long the group fired before; that span and the channels' names follow
    /// (<c>Given up after at least 1d: the resolve still due is not sent to Pager.</c>).
    /// </summary>
    public const string GivenUpResolveDetail = "Given up after at least";

    /// <summary>
    /// The start of the detail of the history entry of a missing OK group dropped to make room for new ones
    /// (<see cref="AlertOptions.GroupStoreLimit"/>) while its resolve is still due to some channels; their names follow.
    /// </summary>
    public const string DroppedResolveDetail = "Dropped to make room: the resolve still due is not sent to";

    /// <summary>The detail of the history entry of a muted firing group dropped for being missing for <see cref="GroupExpiry"/>.</summary>
    public const string ExpiredDetail = "Removed: muted and missing from the results for too long; no resolve is sent.";

    /// <summary>
    /// How long an OK (or muted firing) group may be missing from a grouped rule's results before it is dropped, and how
    /// long after a group's resolve became due to a channel (it failed, or was skipped, when the group resolved) it is
    /// sent again before it is given up: a day, or three of the rule's intervals if longer.
    /// </summary>
    public static TimeSpan GroupExpiry(TimeSpan interval) => TimeSpan.FromTicks(Math.Max(TimeSpan.FromDays(1).Ticks, interval.Ticks * 3));

    /// <param name="rule">
    /// Tracked, with its <see cref="AlertRule.Channels"/>, <see cref="AlertRule.ChannelStates"/>,
    /// <see cref="AlertRule.Groups"/> and <see cref="AlertRule.Signals"/> (which narrow its query).
    /// </param>
    /// <param name="now">The end of the window.</param>
    /// <param name="computed">The computed fields the query and signals may use, as they are now.</param>
    /// <param name="cancellationToken">Stops the evaluation.</param>
    /// <param name="baselines">
    /// An anomaly rule's baselines (<see cref="AlertBaseline"/>; those learned for another basis are ignored): a series
    /// without a ready one is learning, and never fires.
    /// </param>
    public async Task<IReadOnlyList<AlertHistoryEntry>> EvaluateAsync(
        AlertRule rule, DateTimeOffset now, ComputedFields computed, CancellationToken cancellationToken, IReadOnlyCollection<AlertBaseline>? baselines = null)
    {
        var entries = new List<AlertHistoryEntry>();
        rule.LastEvaluatedAt = now;
        if (rule.Kind == AlertRuleKind.ErrorGroups)
        {
            return await EvaluateErrorGroupsAsync(rule, now, entries, cancellationToken);
        }

        var order = AlertCondition.OrderOperator(rule);
        IReadOnlyList<GroupKey> groupBy;
        double? noData;
        double? value = null;
        AlertGroupResult? groups = null;
        (bool Known, string? Value) key = default;
        IReadOnlySet<int> withheld;
        try
        {
            // As the rule's user (AlertReads), on this store (AlertScopes.KeyOfAsync).
            var scope = await reads.ScopeAsync(rule, cancellationToken);
            key = (true, await ScopeKeyAsync(scope, rule.RunScopeKey, cancellationToken));
            withheld = await reads.WithheldAsync(rule, scope, cancellationToken);
            var (events, metrics) = (reads.Store.EventsFor(scope), reads.Store.MetricsFor(scope));
            if (AlertQuery.IsMetric(rule.Query))
            {
                var metric = MetricQueryOf(rule);
                (groupBy, noData) = (metric.GroupBy, AlertQuery.NoDataValue(metric));
                if (groupBy.Count > 0)
                {
                    groups = await QueryTimeout.RunAsync(
                        limits.Value.AlertTimeout,
                        ct => MetricGroupsAsync(metrics, metric, order, options.Value.GroupCap, now - rule.Window, now, now, ct),
                        cancellationToken);
                }
                else
                {
                    value = await QueryTimeout.RunAsync(
                        limits.Value.AlertTimeout,
                        ct => metrics.RunAsync(metric, now - rule.Window, now, now, 1, ct),
                        cancellationToken) is { } result && result.Rows.Count > 0 && result.Rows[0][^1] is { } cell
                        ? Convert.ToDouble(cell, CultureInfo.InvariantCulture)
                        : noData;
                }
            }
            else
            {
                var query = QueryOf(rule, computed);
                (groupBy, noData) = (query.GroupBy, AlertQuery.NoEventsValue(query));
                if (groupBy.Count > 0)
                {
                    groups = await QueryTimeout.RunAsync(
                        limits.Value.AlertTimeout,
                        ct => GroupsAsync(events, query, order, options.Value.GroupCap, now - rule.Window, now, now, ct),
                        cancellationToken);
                }
                else
                {
                    value = await QueryTimeout.RunAsync(
                        limits.Value.AlertTimeout,
                        ct => events.AggregateAsync(new EventAggregation { Query = query, From = now - rule.Window, To = now, Now = now, Limit = 1 }, ct),
                        cancellationToken) is { } result && result.Rows.Count > 0 && result.Rows[0][^1] is { } cell
                        ? Convert.ToDouble(cell, CultureInfo.InvariantCulture)
                        : null;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AddError(rule, key, now, ex, entries);
            return entries;
        }

        rule.LastError = null;

        // From here its state is what this scope reads; a firing read through another is resolved or goes on by what this
        // one reads (AlertScopes).
        var (scopeKey, scopeSince) = (rule.RunScopeKey, rule.RunScopeSince);
        var evaluation = new Evaluation
        {
            ScopeChanged = AlertScopes.Enter(rule, key.Value, now),
            PreviousScopeKey = scopeKey,
            Withheld = withheld,
            Computed = computed,
            Anomaly = rule.Condition == AlertConditionKind.Anomaly
                ? new AnomalyJudge(rule, baselines, computed, AnomalyBaselines.Lookback(options.Value, limits.Value), now, noData == 0)
                : null,
        };
        var delivered = groups is null
            ? await EvaluateRuleAsync(rule, value, now, evaluation, entries, cancellationToken)
            : await EvaluateGroupsAsync(rule, groupBy, noData, groups, now, evaluation, entries, cancellationToken);
        if (evaluation.ScopeChanged)
        {
            // What the rule as a whole resolved was fired on through the scope before: told only to who sees that one's.
            foreach (var entry in entries.Where(e => e.Kind == AlertHistoryKind.Resolved && e.GroupId is null))
            {
                entry.ScopeKey = evaluation.PreviousScopeKey;
            }

            if (evaluation.CutShort)
            {
                // Some groups still hold what the scope before read: the next evaluation goes on from there (without the
                // value this one read).
                (rule.RunScopeKey, rule.RunScopeSince) = (scopeKey, scopeSince);
                (rule.LastValue, rule.LastExpected) = (null, null);
            }
        }

        if (!delivered)
        {
            // Nothing got out: drop the evaluation rather than record deliveries the stop cut short.
            cancellationToken.ThrowIfCancellationRequested();
        }

        return entries;
    }

    /// <summary>
    /// An <see cref="AlertRuleKind.ErrorGroups"/> rule: the groups that became new or regressed since the last evaluation
    /// (<see cref="ErrorGroupAlerts"/>). None: OK (nothing is sent; a rule that fired before resolves without a
    /// notification). Some: firing, and one notification lists them, to every channel (no suppression or reminders; each
    /// group fires once). Muted, or without channels, it is recorded and the groups are passed over. When no channel got it
    /// (each failed), the span read isn't moved on, so the next evaluation finds those groups again and sends them with
    /// any new ones; when some did, the others are recorded as failed and not sent again.
    /// </summary>
    private async Task<IReadOnlyList<AlertHistoryEntry>> EvaluateErrorGroupsAsync(
        AlertRule rule, DateTimeOffset now, List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        if (rule.Groups.Count > 0)
        {
            // A grouped query rule before: its groups go (no resolve is sent; it is another kind of rule now).
            rule.Groups.Clear();
            rule.GroupsCapped = false;
        }

        ErrorGroupFind found;
        (bool Known, string? Value) key = default;
        IReadOnlySet<int> withheld;
        try
        {
            var scope = await reads.ScopeAsync(rule, cancellationToken);
            key = (true, await ScopeKeyAsync(scope, rule.RunScopeKey, cancellationToken));
            withheld = await reads.WithheldAsync(rule, scope, cancellationToken);
            found = await QueryTimeout.RunAsync(limits.Value.AlertTimeout, ct => errorGroups.FindAsync(rule, scope, now, ct), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            AddError(rule, key, now, ex, entries);
            return entries;
        }

        rule.LastError = null;
        AlertScopes.Enter(rule, key.Value, now);
        rule.LastValue = found.Total;
        if (found.Total == 0)
        {
            (rule.Status, rule.FiringSince, rule.FiringNotified) = (AlertStatus.Ok, null, false);
            rule.ErrorGroupsCheckedUntil = found.Until;
            return entries;
        }

        (rule.Status, rule.FiringSince, rule.FiringNotified) = (AlertStatus.Firing, now, false);
        if (rule.Muted || !AlertNotifications.AnyConfigured(rule))
        {
            rule.ErrorGroupsCheckedUntil = found.Until;
            entries.Add(Entry(rule, null, now, AlertHistoryKind.Fired, found.Total, rule.Muted ? AlertDelivery.Muted : AlertDelivery.None, null));
            return entries;
        }

        var notification = new AlertNotification(AlertNotificationKind.Firing, rule, found.Total, now, now)
        {
            Gate = gate.For(rule),
            Withheld = withheld,
            ErrorGroups = found.Groups,
        };
        var results = await notifications.SendAsync(notification, rule.Channels, cancellationToken);
        foreach (var (channel, result) in results)
        {
            if (rule.ChannelStates.FirstOrDefault(l => l.ChannelId == channel.Id) is not { } link)
            {
                continue;
            }

            if (result.Delivered)
            {
                link.NotificationError = null;
                link.LastNotifiedAt = now;
            }
            else if (!result.Stopped)
            {
                (link.NotificationError, link.NotificationErrorScopeKey) = (Truncate(result.Error), rule.RunScopeKey);
            }
        }

        rule.NotificationError = DescribeErrors(rule);
        var (outcome, error) = AlertNotifications.Summarize(results);
        if (outcome == AlertDelivery.Sent)
        {
            rule.FiringNotified = true;
            rule.LastNotifiedAt = now;
            rule.ErrorGroupsCheckedUntil = found.Until;
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            // Nothing got out before the stop: the next leader finds the same groups and sends them.
            cancellationToken.ThrowIfCancellationRequested();
        }

        entries.Add(Entry(rule, null, now, AlertHistoryKind.Fired, found.Total, outcome, error));
        return entries;
    }

    // The key of what a rule whose state is kept under kept reads through scope on this store (AlertReads.KeyAsync), in
    // the alert timeout. A store that doesn't say how it changes case in time fails as one that can't say: it isn't the
    // rule's query that ran long.
    private async Task<string?> ScopeKeyAsync(AccessScope scope, string? kept, CancellationToken cancellationToken)
    {
        try
        {
            return await QueryTimeout.RunAsync(limits.Value.AlertTimeout, ct => reads.KeyAsync(scope, kept, ct), cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                $"The store didn't say within {limits.Value.AlertTimeout.TotalSeconds:0.#} s how it changes case, which the access policies of the user the rule runs as depend on.",
                ex);
        }
    }

    // Records why an evaluation failed (once until it succeeds again), as read through the scope of key (when known: not
    // when the failure came before it was); the rule's state stays the one its last scope read.
    private void AddError(AlertRule rule, (bool Known, string? Value) key, DateTimeOffset now, Exception exception, List<AlertHistoryEntry> entries)
    {
        var message = Truncate(exception is TqlException ? $"Invalid query: {exception.Message}" : failures.Of(exception))!;
        if (rule.LastError != message)
        {
            var entry = Entry(rule, null, now, AlertHistoryKind.Error, null, AlertDelivery.None, message);
            entry.ScopeKey = key.Known ? key.Value : entry.ScopeKey;
            entries.Add(entry);
        }

        rule.LastError = message;
    }

    /// <summary>
    /// Sends a test notification for the rule (its saved settings) and returns the history entry. <paramref name="computed"/>:
    /// the computed fields its query may use, for the message.
    /// </summary>
    public async Task<AlertHistoryEntry> TestAsync(AlertRule rule, DateTimeOffset now, ComputedFields? computed, CancellationToken cancellationToken)
    {
        // It holds nothing read, so who sees the rule now sees its entry too, whatever its state was read through.
        var scopeKey = rule.RunScopeKey;
        IReadOnlySet<int>? withheld = null;
        try
        {
            var scope = await reads.ScopeAsync(rule, cancellationToken);
            withheld = await reads.WithheldAsync(rule, scope, cancellationToken);
            try
            {
                scopeKey = await ScopeKeyAsync(scope, rule.RunScopeKey, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // The store couldn't say (soon enough) how it changes case: the entry goes with the rule's state, as it holds nothing read.
            }
        }
        catch (AccessDeniedException)
        {
            // Its user is gone: the test still says whether its channels work.
        }

        var (delivery, error) = await notifications.SendAsync(
            new AlertNotification(AlertNotificationKind.Test, rule, null, now, null) { Computed = computed, Withheld = withheld }, cancellationToken);
        var entry = Entry(rule, null, now, AlertHistoryKind.Test, null, delivery, error);
        entry.ScopeKey = scopeKey;
        return entry;
    }

    /// <summary>
    /// Runs a grouped rule's query (<see cref="AlertQuery.ForGroups"/>) over <paramref name="from"/> to
    /// <paramref name="to"/>: at most <paramref name="cap"/> groups, furthest past the threshold first. Rows that are the
    /// same group (a store may group key values apart that read the same here, such as JSON <c>500</c> and
    /// <c>500.0</c>) are one: counts and sums added, the least of mins and the most of maxes, distinct counts added for
    /// <c>&gt;</c> and <c>&gt;=</c> (at most their sum, so leaning past the threshold) and the most of them for <c>&lt;</c>
    /// and <c>&lt;=</c> (at least the largest), and of any other aggregate the value furthest past the threshold.
    /// </summary>
    public static async Task<AlertGroupResult> GroupsAsync(
        IEventQuery events, AggregateQuery query, AlertOperator op, int cap, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var result = await events.AggregateAsync(
            new EventAggregation { Query = AlertQuery.ForGroups(query, op), From = from, To = to, Now = now, Limit = cap }, cancellationToken);
        var groups = new List<(AlertGroupKey Key, double? Value)>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var merged = false;
        foreach (var row in result.Rows)
        {
            var key = AlertGroupKey.From(result.Columns, row);
            var value = row[^1] is { } cell ? Convert.ToDouble(cell, CultureInfo.InvariantCulture) : (double?)null;
            if (index.TryGetValue(key.Id, out var i))
            {
                groups[i] = (groups[i].Key, Combine(query.Aggregates[0].Function, op, groups[i].Value, value));
                merged = true;
            }
            else
            {
                index[key.Id] = groups.Count;
                groups.Add((key, value));
            }
        }

        if (merged)
        {
            // A merged value may have moved: furthest past the threshold first again (stable, so ties keep their order).
            var descending = op is AlertOperator.GreaterThan or AlertOperator.GreaterThanOrEqual;
            groups = descending
                ? [.. groups.OrderBy(g => g.Value is null).ThenByDescending(g => g.Value)]
                : [.. groups.OrderBy(g => g.Value is null).ThenBy(g => g.Value)];
        }

        return new AlertGroupResult(groups, result.Truncated);
    }

    internal static double? Combine(AggregateFunction function, AlertOperator op, double? a, double? b)
    {
        if (a is not { } x)
        {
            return b;
        }

        if (b is not { } y)
        {
            return a;
        }

        var above = op is AlertOperator.GreaterThan or AlertOperator.GreaterThanOrEqual;
        return function switch
        {
            AggregateFunction.Count or AggregateFunction.Sum => x + y,

            // The distinct values of both rows are at least the larger count and at most the sum (some may be in both).
            AggregateFunction.CountDistinct => above ? x + y : Math.Max(x, y),
            AggregateFunction.Min => Math.Min(x, y),
            AggregateFunction.Max => Math.Max(x, y),
            _ => above ? Math.Max(x, y) : Math.Min(x, y),
        };
    }

    /// <summary>
    /// The channels' failures, by channel name: <c>name: error; …</c>, or null if none failed. What
    /// <see cref="AlertRule.NotificationError"/> holds.
    /// </summary>
    public static string? DescribeErrors(AlertRule rule)
    {
        var errors = rule.Channels
            .Select(c => (Channel: c, Link: rule.ChannelStates.FirstOrDefault(l => l.ChannelId == c.Id)))
            .Where(x => x.Link?.NotificationError is not null)
            .OrderBy(x => x.Channel.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Channel.Id)
            .Select(x => $"{x.Channel.Name}: {x.Link!.NotificationError}")
            .ToArray();
        return errors.Length == 0 ? null : Truncate(string.Join("; ", errors));
    }

    private static AggregateQuery QueryOf(AlertRule rule, ComputedFields computed)
    {
        var query = AlertQuery.Parse(rule.Query, computed);
        if (rule.Signals.Count > 0)
        {
            // Narrowed by the rule's signals as they are now, combined as on every other read path.
            query = SignalFilter.NarrowOrThrow(rule.Signals, query, computed);
        }

        return query;
    }

    // Signals filter events: a metric rule saved with some (before its query became one) fails until they are removed.
    private static MetricQuery MetricQueryOf(AlertRule rule) => rule.Signals.Count == 0
        ? AlertQuery.ParseMetric(rule.Query)
        : throw new InvalidOperationException(AlertQuery.MetricSignalsError);

    /// <summary>
    /// <see cref="GroupsAsync"/> for a grouped metric rule: every group's value in the window (up to
    /// <see cref="MetricAggregation.MaxLimit"/>), then at most <paramref name="cap"/> of them, furthest past the threshold
    /// first. Rows that are the same group are one: counts, sums, increases and rates added, the least of mins and the
    /// most of maxes, and of any other value the one furthest past the threshold.
    /// </summary>
    public static async Task<AlertGroupResult> MetricGroupsAsync(
        IMetricQuery metrics, MetricQuery query, AlertOperator op, int cap, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var result = await metrics.RunAsync(query, from, to, now, MetricAggregation.MaxLimit, cancellationToken);
        var groups = new List<(AlertGroupKey Key, double? Value)>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in result.Rows)
        {
            var key = AlertGroupKey.From(result.Columns, row);
            var value = row[^1] is { } cell ? Convert.ToDouble(cell, CultureInfo.InvariantCulture) : (double?)null;
            if (index.TryGetValue(key.Id, out var i))
            {
                var function = query.Function switch
                {
                    // Rates over one range add up like the increases they divide.
                    MetricFunction.Count or MetricFunction.Sum or MetricFunction.Increase or MetricFunction.Rate => AggregateFunction.Sum,
                    MetricFunction.Min => AggregateFunction.Min,
                    MetricFunction.Max => AggregateFunction.Max,
                    _ => AggregateFunction.Avg,
                };
                groups[i] = (groups[i].Key, Combine(function, op, groups[i].Value, value));
            }
            else
            {
                index[key.Id] = groups.Count;
                groups.Add((key, value));
            }
        }

        // Stable: ties keep the store's order (by the group keys).
        var descending = op is AlertOperator.GreaterThan or AlertOperator.GreaterThanOrEqual;
        groups = descending
            ? [.. groups.OrderBy(g => g.Value is null).ThenByDescending(g => g.Value)]
            : [.. groups.OrderBy(g => g.Value is null).ThenBy(g => g.Value)];
        return new AlertGroupResult([.. groups.Take(cap)], result.Truncated || groups.Count > cap);
    }

    /// <summary>An ungrouped rule: one value, the rule's own state.</summary>
    private async Task<bool> EvaluateRuleAsync(
        AlertRule rule, double? value, DateTimeOffset now, Evaluation evaluation, List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var delivered = false;
        if (rule.Groups.Count > 0)
        {
            // It was grouped: its groups resolve (they are no longer evaluated), and the rule's state starts afresh.
            foreach (var group in rule.Groups.OrderBy(g => g.Name, StringComparer.Ordinal).ThenBy(g => g.Id, StringComparer.Ordinal).ToList())
            {
                var (sent, cutShort) = await StepGroupAsync(rule, group, group.ScopeKey, null, met: false, now, evaluation, entries, cancellationToken);
                delivered |= sent;
                if (cutShort)
                {
                    evaluation.CutShort = true;
                    return delivered;
                }

                rule.Groups.Remove(group);
            }

            rule.Status = AlertStatus.Ok;
            rule.FiringSince = null;
            rule.FiringNotified = false;
            rule.GroupsCapped = false;
        }

        rule.LastValue = value;
        rule.LastExpected = evaluation.Anomaly?.Band("")?.Expected;
        var met = Met(evaluation, rule, rule, "", value, now, out var reason);
        if (evaluation.ScopeChanged)
        {
            met = MetThroughNewScope(evaluation, rule, "", met, ref reason);
        }

        var at = entries.Count;
        delivered |= await StepAsync(rule, Series.Of(rule, evaluation), value, met, now, entries, cancellationToken);
        Explain(entries, at, null, reason);
        return delivered;
    }

    /// <summary>A grouped rule: each group on its own, then the rule's state as their summary.</summary>
    private async Task<bool> EvaluateGroupsAsync(
        AlertRule rule, IReadOnlyList<GroupKey> groupBy, double? noEvents, AlertGroupResult result, DateTimeOffset now, Evaluation evaluation,
        List<AlertHistoryEntry> entries,
        CancellationToken cancellationToken)
    {
        var delivered = false;

        // It was ungrouped and firing: its firing resolves (the groups take over), sent to the channels that got it.
        var notified = rule.ChannelStates.Where(l => l.FiringNotified).ToList<IChannelDelivery>();
        if (notified.Count > 0 || (rule.Groups.Count == 0 && rule.Status == AlertStatus.Firing))
        {
            var firingSince = rule.FiringSince;
            foreach (var link in rule.ChannelStates)
            {
                link.FiringNotified = false;
            }

            (rule.Status, rule.FiringSince, rule.FiringNotified) = (AlertStatus.Ok, null, false);
            if (notified.Count == 0 || rule.Muted)
            {
                entries.Add(Entry(rule, null, now, AlertHistoryKind.Resolved, null, notified.Count == 0 ? AlertDelivery.None : AlertDelivery.Muted, null));
            }
            else
            {
                delivered |= await NotifyAsync(
                    rule, Series.Of(rule, evaluation), notified, AlertNotificationKind.Resolved, now, null, reminder: false, entries, cancellationToken, firingSince);
            }
        }

        var columns = groupBy.Select(k => k.ToString()!).Order(StringComparer.Ordinal).ToList();
        var returned = result.Groups.Select(g => g.Key.Id).ToHashSet(StringComparer.Ordinal);
        var expiry = GroupExpiry(rule.Interval);
        var stopped = false;

        // Groups missing from the results first, so the ones dropped make room for new ones. No events, unless the result
        // was capped: then they may be past the cap instead, and are known to be below the threshold only if the last
        // group returned is (and so is no events). An anomaly rule's groups each have their own baseline, so the last one
        // returned says nothing about the others: they are unknown.
        var missingKnown = !result.Capped || (evaluation.Anomaly is null && result.Groups.Count > 0 && !Met(evaluation, rule, "", result.Groups[^1].Value) && !Met(evaluation, rule, "", noEvents));
        var missingValue = result.Capped ? null : noEvents;
        foreach (var group in rule.Groups.Where(g => !returned.Contains(g.Id)).OrderBy(g => g.Name, StringComparer.Ordinal).ThenBy(g => g.Id, StringComparer.Ordinal).ToList())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                stopped = true;
                break;
            }

            // Last in the results of another scope: not in what the rule reads now, whatever the cap leaves out.
            var sameKeys = SameKeys(group, columns);
            var sameScope = group.ScopeKey == rule.RunScopeKey;
            if (!sameKeys || !sameScope || missingKnown)
            {
                // Grouped by other keys than now (the query changed): resolved, and dropped below.
                if (sameKeys && sameScope)
                {
                    group.LastValue = missingValue;
                    group.LastExpected = evaluation.Anomaly?.Band(group.Id)?.Expected;
                }

                string? reason = null;
                var met = sameKeys && sameScope && Met(evaluation, rule, group, group.Id, missingValue, now, out reason);
                if (!sameScope)
                {
                    met = MetThroughNewScope(evaluation, group, group.Id, met, ref reason);
                }

                var at = entries.Count;
                var (sent, cutShort) = await StepGroupAsync(rule, group, group.ScopeKey, sameKeys && sameScope ? missingValue : null, met, now, evaluation, entries, cancellationToken);
                Explain(entries, at, group.Id, reason);
                delivered |= sent;
                if (cutShort)
                {
                    stopped = true;
                    break;
                }
            }

            // Otherwise left out by the cap: its value is unknown, so it keeps its state (a firing group stays firing).
            // Kept while firing, muted, a group that could fire with no events, within its suppression (back, it would
            // fire within it, as an ungrouped rule does) or with a resolve still due to a channel; else dropped, as it
            // would be created again as it is now if it came back. An OK group missing for long is dropped either way
            // once outside its suppression (counted, while a resolve is still due, from when it became due if later, so
            // the step above gives it up and records so first), and so is a muted firing one known to be firing still
            // (no resolve: it is muted), or it would never go (one that fires on no events). One left out by the cap is
            // kept: it may have resolved (and would come back unmuted).
            var expired = now - MissingSince(rule, group) >= expiry;
            if (!sameKeys
                || (group.Status == AlertStatus.Ok && !WithinSuppression(rule, group, now)
                    && (expired || (!group.Muted && (!sameScope || !Met(evaluation, rule, group.Id, noEvents)) && !Unresolved(rule, group)))))
            {
                if (sameKeys && expired && Owed(rule, group).ToList<IChannelDelivery>() is { Count: > 0 } owed)
                {
                    // Not stepped above (left out by the cap), so its resolve still due wasn't given up there: it is now.
                    entries.Add(GiveUp(rule, group, owed, now, group.LastValue, rule.Muted || group.Muted, GivenUp(expiry)));
                }

                rule.Groups.Remove(group);
            }
            else if (group.Status == AlertStatus.Firing && group.Muted && expired && missingKnown)
            {
                entries.Add(Entry(rule, group, now, AlertHistoryKind.Removed, group.LastValue, AlertDelivery.Muted, ExpiredDetail));
                rule.Groups.Remove(group);
            }
        }

        var limit = options.Value.GroupStoreLimit;
        var refused = 0;
        if (!stopped)
        {
            // Room for the new groups: missing OK groups go (those with nothing to keep first, then muted ones, ones
            // within their suppression and ones with a resolve still due; the longest missing first). Firing groups never do.
            var fresh = result.Groups.Count(g => rule.Groups.All(s => s.Id != g.Key.Id));
            var needed = rule.Groups.Count + fresh - limit;
            if (needed > 0)
            {
                foreach (var group in rule.Groups
                    .Where(g => !returned.Contains(g.Id) && g.Status == AlertStatus.Ok)
                    .OrderBy(g => g.Muted || WithinSuppression(rule, g, now) || Unresolved(rule, g)).ThenBy(g => g.LastSeenAt).ThenBy(g => g.Id, StringComparer.Ordinal)
                    .Take(needed).ToList())
                {
                    if (Owed(rule, group).ToList<IChannelDelivery>() is { Count: > 0 } owed)
                    {
                        // Its resolve still due goes with it: given up, and recorded so.
                        entries.Add(GiveUp(rule, group, owed, now, group.LastValue, rule.Muted || group.Muted, DroppedResolveDetail));
                    }

                    rule.Groups.Remove(group);
                }
            }
        }

        var known = rule.Groups.ToDictionary(g => g.Id, StringComparer.Ordinal);
        foreach (var (key, value) in result.Groups)
        {
            if (stopped || cancellationToken.IsCancellationRequested)
            {
                stopped = true;
                break;
            }

            if (!known.TryGetValue(key.Id, out var group))
            {
                if (rule.Groups.Count >= limit)
                {
                    // No room: not tracked, so not notified (the groups before it in the results are further past the threshold).
                    refused++;
                    continue;
                }

                group = new AlertGroupState
                {
                    RuleId = rule.Id,
                    Id = key.Id,
                    Name = key.Name,
                    Values = key.Values,
                    Shortened = [.. key.Shortened],
                    Status = AlertStatus.Ok,
                };
                rule.Groups.Add(group);
                evaluation.Created.Add(group.Id);
            }

            group.LastSeenAt = now;
            group.LastValue = value;
            group.LastExpected = evaluation.Anomaly?.Band(group.Id)?.Expected;
            var met = Met(evaluation, rule, group, group.Id, value, now, out var reason);
            var previous = group.ScopeKey;
            var newScope = previous != rule.RunScopeKey && !evaluation.Created.Contains(group.Id);
            if (newScope)
            {
                met = MetThroughNewScope(evaluation, group, group.Id, met, ref reason);
            }

            group.ScopeKey = rule.RunScopeKey;
            var at = entries.Count;
            var (sent, cutShort) = await StepGroupAsync(rule, group, newScope ? previous : rule.RunScopeKey, value, met, now, evaluation, entries, cancellationToken);
            Explain(entries, at, group.Id, reason);
            if (newScope)
            {
                // What it resolved was fired on through the scope before (as for the rule as a whole).
                foreach (var entry in entries.Skip(at).Where(e => e.Kind == AlertHistoryKind.Resolved))
                {
                    entry.ScopeKey = previous;
                }
            }

            delivered |= sent;
            if (cutShort)
            {
                group.ScopeKey = previous;
                if (newScope)
                {
                    (group.LastValue, group.LastExpected) = (null, null);
                }

                stopped = true;
                break;
            }
        }

        Summarize(rule);
        rule.LastValue = result.Groups.Count > 0 ? result.Groups[0].Value : null;
        var capped = result.Capped || refused > 0;
        if (capped && !rule.GroupsCapped)
        {
            var cap = options.Value.GroupCap;
            LogCapped(rule.Id, cap, limit);
            entries.Add(Entry(
                rule, null, now, AlertHistoryKind.Capped, null, AlertDelivery.None,
                result.Capped
                    ? evaluation.Anomaly is not null
                        ? $"More than {cap} groups: only the {cap} with the {(AlertCondition.OrderOperator(rule) == AlertOperator.LessThan ? "lowest" : "highest")} values are evaluated (Alerts:MaxGroupsPerRule)."
                        : $"More than {cap} groups: only the {cap} furthest past the threshold are evaluated (Alerts:MaxGroupsPerRule)."
                    : $"{limit} groups are tracked, the most a rule keeps (twice Alerts:MaxGroupsPerRule): new groups are evaluated once others resolve or go."));
        }

        // Stopped part way, the groups not reached say nothing about the cap: it stays as it was.
        rule.GroupsCapped = stopped ? rule.GroupsCapped || capped : capped;
        evaluation.CutShort = stopped;
        return delivered;
    }

    /// <summary>A grouped rule's own state from its groups': firing while any group is, since the earliest of them.</summary>
    public static void Summarize(AlertRule rule) => Summarize(rule, rule.Groups.Select(g => (g.Status, g.FiringSince, g.FiringNotified)));

    /// <summary><see cref="Summarize(AlertRule)"/> from <paramref name="groups"/>' states (such as the ones stored now).</summary>
    public static void Summarize(AlertRule rule, IEnumerable<(AlertStatus Status, DateTimeOffset? FiringSince, bool FiringNotified)> groups)
    {
        var firing = groups.Where(g => g.Status == AlertStatus.Firing).ToList();
        rule.Status = firing.Count > 0 ? AlertStatus.Firing : AlertStatus.Ok;
        rule.FiringSince = firing.Min(g => g.FiringSince);
        rule.FiringNotified = firing.Any(g => g.FiringNotified);
    }

    // The keys a stored group is for (its values' names), whatever order the query lists them in. Values of {} (key
    // names too long to keep) say nothing about them: taken as the same, so the group isn't resolved as if they changed.
    private static bool SameKeys(AlertGroupState group, List<string> columns)
    {
        try
        {
            using var values = System.Text.Json.JsonDocument.Parse(group.Values);
            var names = values.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToList();
            return names.Count == 0 || names.SequenceEqual(columns, StringComparer.Ordinal);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    // Whether a series' value meets the rule's condition: its threshold, or (an anomaly rule) a deviation from the series'
    // baseline; while that has no band (learning again after the rule changed, or no longer learned), the series stays
    // as it is (firing: whether it is now).
    private static bool Met(Evaluation evaluation, AlertRule rule, string seriesId, double? value, bool firing = false) => evaluation.Anomaly is { } anomaly
        ? anomaly.Met(seriesId, value, firing)
        : value is { } v && AlertCondition.IsMet(rule.Operator, v, rule.Threshold);

    // Met for a series being stepped, keeping its BandlessSince: an anomaly series with no band stays as it is, but a
    // firing one only until it has had none for GroupExpiry, or at once when the last refresh failed and it has no
    // baseline of the rule's current basis at all (one that may never come): then it resolves, and `reason` says why.
    private static bool Met(
        Evaluation evaluation, AlertRule rule, IAlertSeriesState state, string seriesId, double? value, DateTimeOffset now, out string? reason)
    {
        reason = null;
        if (evaluation.Anomaly is not { } anomaly)
        {
            state.BandlessSince = null;
            return Met(evaluation, rule, seriesId, value);
        }

        if (anomaly.Band(seriesId) is not null)
        {
            state.BandlessSince = null;
            var met = anomaly.Met(seriesId, value, firing: false);
            if (!met && state.Status == AlertStatus.Firing && anomaly.LearnedShift(seriesId, state.FiringSince) is { } shifted)
            {
                // Not a recovery: the level it fired on is now the series' normal.
                reason = evaluation.Reasons[seriesId] =
                    $"The baseline learned the new level as normal: it changed at {AlertMessage.Time(shifted)} and has held since (going back to the old level now fires).";
            }
            else if (!met && state.Status == AlertStatus.Firing && anomaly.Stop(seriesId, state.FiringSince, value) is (var stopped, var learned))
            {
                // Not a recovery either: the count stopped, and has stayed stopped for most of the lookback (learned), or
                // this hour's range takes in 0 (it usually has few, or varies widely).
                reason = evaluation.Reasons[seriesId] = learned
                    ? $"The baseline learned the outage as normal: the count has been at or near 0 since {AlertMessage.Time(stopped)}, most of the lookback (it may have stopped for good)."
                    : $"Not a recovery: the count has been at or near 0 since {AlertMessage.Time(stopped)}, and this hour's usual range takes in 0; it fires again in the hours whose range doesn't while it stays stopped.";
            }

            return met;
        }

        state.BandlessSince ??= now;
        if (state.Status != AlertStatus.Firing)
        {
            return false;
        }

        if (anomaly.RefreshFailed && !anomaly.Learned(seriesId))
        {
            reason = evaluation.Reasons[seriesId] = "No baseline to judge it by: learning it failed (see the rule's baseline).";
            return false;
        }

        var expiry = GroupExpiry(rule.Interval);
        if (now - state.BandlessSince >= expiry)
        {
            reason = evaluation.Reasons[seriesId] = $"No baseline to judge it by for {AlertDuration.Format(expiry)}: the rule changed and is being learned again, or the series is no longer learned.";
            return false;
        }

        return true;
    }

    // Whether a series whose state was read through another scope than the rule reads through now (AlertScopes) meets the
    // condition in what it reads now: one firing resolves otherwise, and `reason` says it may be no recovery; so does one an
    // anomaly rule has no baseline for yet (met: it would stay as it was), as that firing isn't what this scope read.
    private static bool MetThroughNewScope(Evaluation evaluation, IAlertSeriesState state, string seriesId, bool met, ref string? reason)
    {
        met = met && (evaluation.Anomaly is not { } anomaly || anomaly.Band(seriesId) is not null);
        if (!met && state.Status == AlertStatus.Firing)
        {
            reason = evaluation.Reasons[seriesId] = AlertScopes.ScopeChangedReason;
        }

        return met;
    }

    // Puts why a series resolved (reason, if any) on the resolve entries added for it since `at`.
    private static void Explain(List<AlertHistoryEntry> entries, int at, string? groupId, string? reason)
    {
        if (reason is null)
        {
            return;
        }

        foreach (var entry in entries.Skip(at).Where(e => e.Kind == AlertHistoryKind.Resolved && e.GroupId == groupId))
        {
            entry.Detail = Truncate(entry.Detail is null ? reason : $"{reason} {entry.Detail}");
        }
    }

    // Whether an OK group still has a resolve due to a channel of the rule (it failed, or was skipped, when the group resolved).
    private static bool Unresolved(AlertRule rule, AlertGroupState group) => Owed(rule, group).Any();

    // An OK group's channels (of the rule, as linked now) that still have its resolve due.
    private static IEnumerable<AlertGroupChannel> Owed(AlertRule rule, AlertGroupState group) =>
        group.Status == AlertStatus.Ok
            ? group.Channels.Where(c => c.FiringNotified && rule.ChannelStates.Any(l => l.ChannelId == c.ChannelId && l.Revision == c.Revision))
            : [];

    // What a missing group's GroupExpiry counts from: when it was last in the results or, while it still has a resolve
    // due, when the earliest one became due if later; so that resolve is given up (and recorded) before the group is
    // dropped, however long the group was missing before it resolved.
    private static DateTimeOffset MissingSince(AlertRule rule, AlertGroupState group) =>
        Owed(rule, group).Min(c => c.ResolveDueSince) is { } due && due > group.LastSeenAt ? due : group.LastSeenAt;

    // The start of the detail of a resolve given up for the group expiry (GivenUpResolveDetail and the expiry).
    private static string GivenUp(TimeSpan expiry) =>
        $"{GivenUpResolveDetail} {AlertDuration.Format(expiry)}: the resolve still due is not sent to";

    // Gives up a group's resolve still due to the channels of deliveries (muted, due for the group expiry, or the group
    // dropped to make room): no longer due, and the history entry that says so (muted, else failed with failedDetail
    // and the channels' names).
    private static AlertHistoryEntry GiveUp(
        AlertRule rule, AlertGroupState group, List<IChannelDelivery> deliveries, DateTimeOffset now, double? value, bool muted, string failedDetail)
    {
        foreach (var delivery in deliveries)
        {
            delivery.FiringNotified = false;
            if (delivery is AlertGroupChannel channel)
            {
                channel.FiringSince = null;
                channel.ResolveDueSince = null;
                channel.ResolveReason = null;
            }
        }

        return muted
            ? Entry(rule, group, now, AlertHistoryKind.Resolved, value, AlertDelivery.Muted, $"{MutedResolveDetail} {Names(rule, deliveries)}.")
            : Entry(
                rule, group, now, AlertHistoryKind.Resolved, value, AlertDelivery.Failed,
                $"{failedDetail} {Names(rule, deliveries)}.");
    }

    /// <summary>
    /// <see cref="StepAsync"/> for one group. A resolve cut short by a stop puts the group back as it was (so the next
    /// evaluation sends the resolve again) and says so, rather than dropping the other groups' deliveries.
    /// <paramref name="firedScopeKey"/>: the scope the group's state was read through until now; if another than the rule
    /// reads through, a resolve still due no longer says what was learned through it.
    /// </summary>
    private async Task<(bool Delivered, bool CutShort)> StepGroupAsync(
        AlertRule rule, AlertGroupState group, string? firedScopeKey, double? value, bool met, DateTimeOffset now, Evaluation evaluation,
        List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var series = Series.Of(rule, group, firedScopeKey, evaluation);
        if (firedScopeKey != rule.RunScopeKey)
        {
            foreach (var channel in group.Channels.Where(c => c.ResolveReason is not null))
            {
                channel.ResolveReason = AlertScopes.ScopeChangedReason;
            }
        }

        var (status, since, notified, notifiedAt) = (group.Status, group.FiringSince, group.FiringNotified, group.LastNotifiedAt);
        var channels = group.Channels.Select(c => c with { }).ToList();
        try
        {
            return (await StepAsync(rule, series, value, met, now, entries, cancellationToken), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            (group.Status, group.FiringSince, group.FiringNotified, group.LastNotifiedAt) = (status, since, notified, notifiedAt);
            group.Channels = channels;
            return (false, true);
        }
    }

    /// <summary>One series' transition for <paramref name="value"/>, and the notifications it calls for; true if any got out.</summary>
    private async Task<bool> StepAsync(
        AlertRule rule, Series series, double? value, bool met, DateTimeOffset now, List<AlertHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var state = series.State;
        var muted = rule.Muted || series.Group?.Muted == true;
        var delivered = false;

        // A resolve is told to who saw its firing: after a scope change, the value is what another scope reads now.
        var resolvedValue = series.FiredScopeKey == rule.RunScopeKey ? value : null;
        if (met && state.Status != AlertStatus.Firing)
        {
            state.Status = AlertStatus.Firing;
            state.FiringSince = now;
            state.FiringNotified = false;
            var dropped = new List<IChannelDelivery>();
            foreach (var delivery in series.Deliveries)
            {
                // A group's channel that still has the last firing's resolve due and is within its suppression still shows
                // that firing: taken as having got this one (not sent it again now; reminded once the window passes, and
                // sent the resolve when this firing clears, both saying when the firing it shows started) rather than
                // never sent a resolve. Every other channel starts afresh (a resolve still due given up: recorded if
                // muted, else the channel gets this firing instead).
                var showing = series.Group is not null && delivery.FiringNotified && Suppressed(rule, delivery, now);
                if (series.Group is not null && delivery.FiringNotified && !showing && muted)
                {
                    dropped.Add(delivery);
                }

                delivery.FiringNotified = showing;
                state.FiringNotified |= showing;
                if (delivery is AlertGroupChannel channel)
                {
                    // Firing, no resolve is due (one that shows the earlier firing gets it, due afresh, when this clears).
                    channel.ResolveDueSince = null;
                    channel.ResolveReason = null;
                    if (!showing)
                    {
                        channel.FiringSince = null;
                    }
                }
            }

            if (dropped.Count > 0)
            {
                entries.Add(Entry(rule, series.Group, now, AlertHistoryKind.Resolved, resolvedValue, AlertDelivery.Muted, $"{MutedResolveDetail} {Names(rule, dropped)}."));
            }

            var due = Pending(rule, series, now);
            if (muted || !AlertNotifications.AnyConfigured(rule) || due.Count == 0)
            {
                var reason = muted ? AlertDelivery.Muted : !AlertNotifications.AnyConfigured(rule) ? AlertDelivery.None : AlertDelivery.Suppressed;
                entries.Add(Entry(rule, series.Group, now, AlertHistoryKind.Fired, value, reason, null));
            }
            else
            {
                delivered |= await NotifyAsync(rule, series, due, AlertNotificationKind.Firing, now, value, reminder: false, entries, cancellationToken);
            }
        }
        else if (met)
        {
            if (muted || !AlertNotifications.AnyConfigured(rule))
            {
                return false;
            }

            var reminders = rule.SuppressFor > TimeSpan.Zero
                ? [.. series.Deliveries.Where(l => l.FiringNotified && !Suppressed(rule, l, now))]
                : new List<IChannelDelivery>();
            if (Pending(rule, series, now) is { Count: > 0 } pending)
            {
                delivered |= await NotifyAsync(rule, series, pending, AlertNotificationKind.Firing, now, value, reminder: false, entries, cancellationToken);
            }

            if (reminders.Count > 0 && !cancellationToken.IsCancellationRequested)
            {
                delivered |= await NotifyAsync(
                    rule, series, reminders, AlertNotificationKind.Firing, now, value, reminder: true, entries, cancellationToken, shown: Shown(reminders));
            }
        }
        else if (state.Status == AlertStatus.Firing)
        {
            var notified = series.Deliveries.Where(l => l.FiringNotified).ToList();
            var firingSince = state.FiringSince;
            var shown = Shown(notified);
            state.Status = AlertStatus.Ok;
            state.FiringSince = null;
            state.FiringNotified = false;
            foreach (var delivery in series.Deliveries)
            {
                delivery.FiringNotified = false;
                if (delivery is AlertGroupChannel channel)
                {
                    channel.FiringSince = null;
                    channel.ResolveDueSince = null;
                    channel.ResolveReason = null;
                }
            }

            if (notified.Count == 0 || muted)
            {
                entries.Add(Entry(rule, series.Group, now, AlertHistoryKind.Resolved, resolvedValue, notified.Count == 0 ? AlertDelivery.None : AlertDelivery.Muted, null));
            }
            else
            {
                delivered |= await NotifyAsync(
                    rule, series, notified, AlertNotificationKind.Resolved, now, resolvedValue, reminder: false, entries, cancellationToken, firingSince, shown: shown);
            }
        }
        else if (series.Group is not null && series.Deliveries.Where(l => l.FiringNotified).ToList() is { Count: > 0 } unresolved)
        {
            // A group's resolve that a channel didn't get (it failed, or was skipped): sent again (saying when the firing
            // started), unless now muted, or GroupExpiry has passed since it became due (a channel that stays down would
            // cost retries and history on every evaluation); then given up, and recorded so. One due in a state stored
            // before that was kept is taken as due from now.
            var expiry = GroupExpiry(rule.Interval);
            if (!muted)
            {
                foreach (var channel in unresolved.OfType<AlertGroupChannel>().Where(c => c.ResolveDueSince is null))
                {
                    channel.ResolveDueSince = now;
                }
            }

            var givenUp = muted ? unresolved : [.. unresolved.Where(l => l is AlertGroupChannel { ResolveDueSince: { } since } && now - since >= expiry)];
            var due = unresolved.Except(givenUp).ToList();
            var at = entries.Count;
            var givenUpEntry = givenUp.Count > 0 ? GiveUp(rule, series.Group, givenUp, now, resolvedValue, muted, GivenUp(expiry)) : null;
            if (due.Count > 0)
            {
                delivered |= await NotifyAsync(
                    rule, series, due, AlertNotificationKind.Resolved, now, resolvedValue, reminder: false, entries, cancellationToken,
                    due.OfType<AlertGroupChannel>().Min(c => c.FiringSince), resent: true, shown: Shown(due));
            }

            // Recorded (ahead of the resend's entry) only once the resend is done: one a stop cuts short throws, and
            // StepGroupAsync puts the group back as it was, so the give-up is made, and recorded, on the next evaluation.
            if (givenUpEntry is not null)
            {
                entries.Insert(at, givenUpEntry);
            }
        }

        return delivered;
    }

    // The channels' names, as history details list them.
    private static string Names(AlertRule rule, IEnumerable<IChannelDelivery> deliveries) =>
        string.Join(", ", rule.Channels.Where(c => deliveries.Any(l => l.ChannelId == c.Id))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id).Select(c => c.Name));

    // The firing start each of a group's channels was told, where it isn't the group's current firing: one it still shows
    // (kept across a re-fire within its suppression), or one whose resolve is still due. Null if none.
    private static Dictionary<int, DateTimeOffset>? Shown(IEnumerable<IChannelDelivery> deliveries)
    {
        var shown = deliveries.OfType<AlertGroupChannel>().Where(c => c.FiringSince is not null).ToDictionary(c => c.ChannelId, c => c.FiringSince!.Value);
        return shown.Count == 0 ? null : shown;
    }

    /// <summary>The channels that haven't got the current firing and may get it now.</summary>
    private static List<IChannelDelivery> Pending(AlertRule rule, Series series, DateTimeOffset now) =>
        [.. series.Deliveries.Where(l => !l.FiringNotified && !Suppressed(rule, l, now))];

    private static bool Suppressed(AlertRule rule, IChannelDelivery delivery, DateTimeOffset now) =>
        delivery.LastNotifiedAt is { } last && rule.SuppressFor > TimeSpan.Zero && now - last < rule.SuppressFor;

    // Whether a channel of the rule got a firing notification for the group within SuppressFor (so one firing again now
    // would be suppressed).
    private static bool WithinSuppression(AlertRule rule, AlertGroupState group, DateTimeOffset now) =>
        group.Channels.Any(c => Suppressed(rule, c, now) && rule.ChannelStates.Any(l => l.ChannelId == c.ChannelId && l.Revision == c.Revision));

    /// <summary>
    /// Sends to the channels of <paramref name="deliveries"/>, records each outcome (delivery state on the series, the
    /// error on the rule's link) and adds the history entry; true if any got it. A channel that already failed for
    /// another series of this evaluation (<see cref="Evaluation.Failed"/>) is skipped for a firing or reminder: it counts
    /// as failed (a firing stays due) without being tried, and its error stays the one it failed with. A resolve to it
    /// is tried once (no retries) instead, and once that fails too (<see cref="Evaluation.Unreachable"/>) skipped as
    /// well. A group's resolve a channel doesn't get because the channel failed (or was skipped) stays due on it, and is
    /// sent again on the next evaluation (<paramref name="resent"/>); one the channel rejected
    /// (<see cref="DeliveryResult.Rejected"/>) isn't. A resolve sent again is recorded only when it was tried on at least
    /// one channel (the channels skipped listed as such), not if it was skipped for every one, so a channel that stays
    /// down doesn't add an entry per group and evaluation. <paramref name="shown"/>: the channels told another firing
    /// start than the series' (<see cref="AlertNotification.ChannelFiringSince"/>). No start told is from before the rule
    /// read what it reads now (<see cref="AlertScopes.Since"/>), as its channels may be ones of who sees only that.
    /// </summary>
    private async Task<bool> NotifyAsync(
        AlertRule rule,
        Series series,
        List<IChannelDelivery> deliveries,
        AlertNotificationKind kind,
        DateTimeOffset now,
        double? value,
        bool reminder,
        List<AlertHistoryEntry> entries,
        CancellationToken cancellationToken,
        DateTimeOffset? firingSince = null,
        bool resent = false,
        IReadOnlyDictionary<int, DateTimeOffset>? shown = null)
    {
        var evaluation = series.Evaluation;
        var resolve = kind == AlertNotificationKind.Resolved;
        var skip = resolve ? evaluation.Unreachable : evaluation.Failed;
        var ids = deliveries.Select(l => l.ChannelId).Where(id => !skip.Contains(id)).ToHashSet();
        var skipped = rule.Channels.Where(c => skip.Contains(c.Id) && deliveries.Any(l => l.ChannelId == c.Id)).ToList();
        var once = resolve ? ids.Where(evaluation.Failed.Contains).ToHashSet() : [];
        var group = series.Group is { } g ? AlertGroupKey.Of(g) : null;
        shown = shown?.ToDictionary(s => s.Key, s => AlertScopes.Since(rule.RunScopeSince, s.Value)!.Value);
        var reason = !resolve ? null
            : evaluation.Reasons.GetValueOrDefault(series.Group?.Id ?? "") ?? (resent ? deliveries.OfType<AlertGroupChannel>().Select(c => c.ResolveReason).FirstOrDefault(r => r is not null) : null);

        // A resolve a scope change made has no value or range, also when it is sent again.
        var unscoped = resolve && (series.FiredScopeKey != rule.RunScopeKey || reason == AlertScopes.ScopeChangedReason);
        value = unscoped ? null : value;
        var stored = series.Group is not { } created || !evaluation.Created.Contains(created.Id);
        var notification = new AlertNotification(
            kind, rule, value, now, AlertScopes.Since(rule.RunScopeSince, firingSince ?? series.State.FiringSince), reminder, group)
        {
            Gate = gate.For(rule, series.Group?.Id, stored),
            BareGate = resolve ? gate.For(rule, series.Group?.Id, stored, bare: true) : null,
            Withheld = evaluation.Withheld,
            SingleAttempt = once.Count > 0 ? once : null,
            ChannelFiringSince = shown,
            Computed = evaluation.Computed,
            Band = unscoped ? null : evaluation.Anomaly?.Band(series.Group?.Id ?? ""),
            Reason = reason,
        };

        // A group's resolve stays due on a channel that failed (or was skipped): see Unresolved.
        var keepResolve = resolve && series.Group is not null;
        var results = ids.Count == 0 ? [] : await notifications.SendAsync(notification, rule.Channels.Where(c => ids.Contains(c.Id)), cancellationToken);
        foreach (var (channel, result) in results)
        {
            var delivery = deliveries.First(l => l.ChannelId == channel.Id);
            var link = rule.ChannelStates.FirstOrDefault(l => l.ChannelId == channel.Id);
            if (result.Delivered)
            {
                // An error the channel got earlier in this evaluation (rejecting another group's notification) stands.
                if (!evaluation.Erred.Contains(channel.Id))
                {
                    link?.NotificationError = null;
                }

                if (kind == AlertNotificationKind.Firing)
                {
                    delivery.FiringNotified = true;
                    delivery.LastNotifiedAt = now;
                    series.State.FiringNotified = true;
                    if (!result.NothingSent)
                    {
                        // Shown as when a notification last went out: not moved by a reminder an issue channel doesn't take
                        // (the channel's own value is, as it schedules the next reminder).
                        series.State.LastNotifiedAt = now;
                        rule.LastNotifiedAt = now;
                    }

                    if (!reminder && delivery is AlertGroupChannel current)
                    {
                        // Now shows the group's current firing.
                        current.FiringSince = null;
                        current.ResolveDueSince = null;
                        current.ResolveReason = null;
                    }
                }
                else if (resolve)
                {
                    Owe(delivery, false);
                }
            }
            else if (!result.Stopped)
            {
                // A stopped delivery says nothing about the channel: it keeps its state and is tried again later. One that
                // failed isn't tried again for the rest of this evaluation (a resolve once more, then not either); one
                // that rejected this notification (a 400, 413 or 422 for this group's payload) is.
                if (link is not null)
                {
                    (link.NotificationError, link.NotificationErrorScopeKey) = (Truncate(result.Error), resolve ? series.FiredScopeKey : rule.RunScopeKey);
                }

                evaluation.Erred.Add(channel.Id);
                if (!result.Rejected && !evaluation.Failed.Add(channel.Id))
                {
                    evaluation.Unreachable.Add(channel.Id);
                }

                if (resolve)
                {
                    Owe(delivery, keepResolve && !result.Rejected);
                }
            }
            else if (resolve && !cancellationToken.IsCancellationRequested)
            {
                // Stopped as no longer wanted (muted, removed, the channel changed): not sent again.
                Owe(delivery, false);
            }
        }

        if (keepResolve)
        {
            foreach (var channel in skipped)
            {
                Owe(deliveries.First(l => l.ChannelId == channel.Id), true);
            }
        }

        if (kind == AlertNotificationKind.Resolved && cancellationToken.IsCancellationRequested && results.Any(r => r.Result.Stopped))
        {
            // A resolve the stop cut short can't be resumed once the series is saved as OK: drop it, so the next leader
            // sends the resolve again (a repeat for the channels that got it, not a miss for the others).
            cancellationToken.ThrowIfCancellationRequested();
        }

        rule.NotificationError = DescribeErrors(rule);
        if (resent && results.Count == 0)
        {
            // Skipped for every channel: still due, nothing to record.
            return false;
        }

        // Channels that took nothing (an issue channel's reminder or resolve) count neither way: the entry says what the
        // others did, or that there was nothing to send if there are no others.
        var (outcome, error) = AlertNotifications.Summarize(
        [
            .. results.Where(r => !r.Result.NothingSent).Concat(skipped.Select(c => (c, new DeliveryResult(0, SkippedError))))
                .OrderBy(r => r.Item1.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Item1.Id),
        ]);
        var historyKind = kind == AlertNotificationKind.Resolved ? AlertHistoryKind.Resolved
            : reminder ? AlertHistoryKind.Reminder : AlertHistoryKind.Fired;
        var nothingSent = outcome == AlertDelivery.None && results.Count > 0;
        entries.Add(nothingSent
            ? Entry(rule, series.Group, now, historyKind, value, AlertDelivery.None, NothingSentDetail)
            : Entry(rule, series.Group, now, historyKind, value, outcome, error));
        return outcome == AlertDelivery.Sent;

        // Whether the channel has this resolve due: a group's is kept with the start of the firing it told the channel
        // about, so that sending it again says so, and with when it first became due, which its give-up counts from.
        void Owe(IChannelDelivery delivery, bool due)
        {
            delivery.FiringNotified = due;
            if (delivery is AlertGroupChannel channel)
            {
                channel.FiringSince = !due ? null
                    : shown is not null && shown.TryGetValue(channel.ChannelId, out var since) ? since
                    : notification.FiringSince;
                channel.ResolveDueSince = due ? channel.ResolveDueSince ?? now : null;
                channel.ResolveReason = due ? notification.Reason : null;
            }
        }
    }

    private static AlertHistoryEntry Entry(
        AlertRule rule, AlertGroupState? group, DateTimeOffset at, AlertHistoryKind kind, double? value, AlertDelivery delivery, string? detail) =>
        new()
        {
            RuleId = rule.Id,
            At = at,
            Kind = kind,
            Value = value,
            Delivery = delivery,
            Detail = Truncate(detail),
            GroupId = group?.Id,
            GroupName = group?.Name,
            ScopeKey = group is null ? rule.RunScopeKey : group.ScopeKey,
        };

    private static string? Truncate(string? text) =>
        text is { Length: > AlertRule.MaxErrorLength } ? text[..AlertRule.MaxErrorLength] : text;

    [LoggerMessage(LogLevel.Warning, "Alert rule {RuleId} has too many groups: at most {Cap} are evaluated (Alerts:MaxGroupsPerRule) and {Limit} kept")]
    private partial void LogCapped(int ruleId, int cap, int limit);

    /// <summary>
    /// What one series is: the rule itself (its links hold the per-channel delivery) or one of its groups (per-channel
    /// delivery kept with the group, matched to the rule's links by revision, so a channel added again or pointed
    /// somewhere new starts afresh for every group). <paramref name="FiredScopeKey"/>: the scope its state was read through
    /// before this evaluation (<see cref="AlertScopes"/>), so what a resolve now tells of.
    /// </summary>
    private sealed record Series(
        IAlertSeriesState State, IReadOnlyList<IChannelDelivery> Deliveries, AlertGroupState? Group, Evaluation Evaluation, string? FiredScopeKey)
    {
        public static Series Of(AlertRule rule, Evaluation evaluation) =>
            new(rule, rule.ChannelStates, null, evaluation, evaluation.ScopeChanged ? evaluation.PreviousScopeKey : rule.RunScopeKey);

        public static Series Of(AlertRule rule, AlertGroupState group, string? firedScopeKey, Evaluation evaluation)
        {
            group.Channels =
            [
                .. rule.ChannelStates.OrderBy(l => l.ChannelId).Select(l =>
                    group.Channels.FirstOrDefault(c => c.ChannelId == l.ChannelId && c.Revision == l.Revision)
                    ?? new AlertGroupChannel { ChannelId = l.ChannelId, Revision = l.Revision }),
            ];
            return new(group, group.Channels, group, evaluation, firedScopeKey);
        }
    }

    /// <summary>What one evaluation has learned so far, shared by its series.</summary>
    private sealed class Evaluation
    {
        /// <summary>
        /// Channels that failed (other than by rejecting one notification) earlier in this evaluation: skipped for firings
        /// and reminders, tried once for a resolve.
        /// </summary>
        public HashSet<int> Failed { get; } = [];

        /// <summary>Channels of <see cref="Failed"/> that then failed a resolve too: skipped for resolves as well.</summary>
        public HashSet<int> Unreachable { get; } = [];

        /// <summary>Channels that failed or rejected a notification in this evaluation: a later success doesn't clear the error.</summary>
        public HashSet<int> Erred { get; } = [];

        /// <summary>Whether the rule's state was read through another access scope before this evaluation (<see cref="AlertScopes.Enter"/>).</summary>
        public bool ScopeChanged { get; init; }

        /// <summary>The scope the rule's state was read through before this evaluation.</summary>
        public string? PreviousScopeKey { get; init; }

        /// <summary>Set when a stop left groups unevaluated.</summary>
        public bool CutShort { get; set; }

        /// <summary>The channels the rule sends nothing to (<see cref="AlertReads.WithheldAsync"/>).</summary>
        public required IReadOnlySet<int> Withheld { get; init; }

        /// <summary>The groups this evaluation created (not stored yet).</summary>
        public HashSet<string> Created { get; } = new(StringComparer.Ordinal);

        /// <summary>The computed fields the rule's query and signals may use.</summary>
        public ComputedFields? Computed { get; init; }

        /// <summary>
        /// Why series (by id) resolved without a recovery (no baseline to judge them by, a level shift or a stopped count learned as
        /// normal, a rule that reads something else now), for their resolve notifications.
        /// </summary>
        public Dictionary<string, string> Reasons { get; } = new(StringComparer.Ordinal);

        /// <summary>An anomaly rule's baselines, as they judge this evaluation; null for a threshold rule.</summary>
        public AnomalyJudge? Anomaly { get; init; }
    }

    /// <summary>
    /// Judges an anomaly rule's series at one time by their baselines: a series without a baseline of the rule's current
    /// basis, or with too little history (<see cref="AlertRule.AnomalyMinHistory"/>), or whose hour has nothing expected
    /// yet, is learning: no band, and the series stays as it is (it doesn't resolve or fire for it).
    /// </summary>
    private sealed class AnomalyJudge(
        AlertRule rule, IReadOnlyCollection<AlertBaseline>? baselines, ComputedFields computed, TimeSpan lookback, DateTimeOffset now, bool counts)
    {
        /// <summary>How far from a firing's start a level shift its baseline learned may be, to be what it fired on.</summary>
        public static readonly TimeSpan ShiftFiring = AnomalyModel.StopFiring;

        private readonly string _basis = AnomalyBaselines.Basis(rule, computed);
        private readonly Dictionary<string, AlertBaseline> _baselines = Usable(rule, baselines, computed);
        private readonly TimeSpan _minHistory = AnomalyBaselines.MinHistory(rule.AnomalyMinHistory, lookback);

        /// <summary>What the series' baseline expects now; null while it is learning.</summary>
        public AnomalyBand? Band(string seriesId) =>
            _baselines.TryGetValue(seriesId, out var baseline) && AnomalyModel.Ready(baseline, _minHistory)
                ? AnomalyModel.Band(baseline.Slots, now, rule.Window, rule.AnomalySensitivity, counts)
                : null;

        /// <summary>
        /// Whether the last refresh failed for the rule as it is now: not one from before an edit (or a computed field's
        /// redefinition), which hasn't been learned since.
        /// </summary>
        public bool RefreshFailed => rule.BaselineError is not null && rule.BaselineBasis == _basis;

        /// <summary>Whether the series has a baseline of the rule's current basis (ready or not).</summary>
        public bool Learned(string seriesId) => _baselines.ContainsKey(seriesId);

        /// <summary>
        /// Where the series' baseline found the level shift it learned as normal (<see cref="BaselineSlots.ShiftedAt"/>),
        /// when that is what a firing since <paramref name="firingSince"/> fired on: learned after the firing started, and
        /// the shift within <see cref="ShiftFiring"/> of its start. Null otherwise.
        /// </summary>
        public DateTimeOffset? LearnedShift(string seriesId, DateTimeOffset? firingSince) =>
            firingSince is { } since && _baselines.TryGetValue(seriesId, out var baseline) && baseline.Slots.ShiftedAt is { } at
                && baseline.ComputedAt > since && (at - since).Duration() <= ShiftFiring
                ? at
                : null;

        /// <summary>
        /// Where the series' count stopped, when that is why a firing since <paramref name="firingSince"/> now resolves
        /// (<see cref="AnomalyModel.Stop"/>). Null otherwise.
        /// </summary>
        public (DateTimeOffset At, bool Learned)? Stop(string seriesId, DateTimeOffset? firingSince, double? value) =>
            firingSince is { } since && _baselines.TryGetValue(seriesId, out var baseline) && Band(seriesId) is { } band
                ? AnomalyModel.Stop(baseline.Slots, band, since, value)
                : null;

        /// <summary>Whether the series deviates; with no band, <paramref name="firing"/> (it stays as it is).</summary>
        public bool Met(string seriesId, double? value, bool firing) =>
            Band(seriesId) is { } band ? AnomalyModel.Deviates(band, value, rule.AnomalyDirection, rule.AnomalyMinDeviation) : firing;

        private static Dictionary<string, AlertBaseline> Usable(AlertRule rule, IReadOnlyCollection<AlertBaseline>? baselines, ComputedFields computed)
        {
            var basis = AnomalyBaselines.Basis(rule, computed);
            return (baselines ?? []).Where(b => b.Basis == basis).ToDictionary(b => b.SeriesId, StringComparer.Ordinal);
        }
    }
}
