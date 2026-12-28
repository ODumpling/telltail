using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Computed;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// A rule as submitted for create or update; every field is required except the channels, the signals and muted.
/// <c>SignalIds</c>: signals that narrow the query (<see cref="SignalFilter.Combine"/>). <c>Kind</c>: <c>query</c> (the
/// default) or <c>errorGroups</c>, which takes only the title, interval, muted, channels and optionally <c>Service</c> and
/// <c>Environment</c> (the query, operator, threshold, window, suppression and signals don't apply and may be left out).
/// <c>Anomaly</c> (query rules only): judge the value against a learned baseline instead of a threshold (<c>Operator</c>
/// and <c>Threshold</c> may then be left out).
/// </summary>
public sealed record AlertRuleInput(
    string? Title,
    string? Query,
    string? Operator,
    double? Threshold,
    string? Window,
    string? Interval,
    string? SuppressFor,
    bool? Muted,
    int[]? ChannelIds,
    int[]? SignalIds = null,
    string? Kind = null,
    string? Service = null,
    string? Environment = null,
    AlertAnomalyInput? Anomaly = null);

/// <summary>
/// An anomaly condition: fire when the value is more than <c>Sensitivity</c> (N, default 3) times the usual spread from
/// what the rule's baseline expects, in <c>Direction</c> (<c>both</c>, the default, <c>above</c> or <c>below</c>), and
/// by at least <c>MinDeviation</c> (default 0); learning (never firing) until the baseline has <c>MinHistory</c>
/// (default 14d, or a day less than the lookback if shorter).
/// </summary>
public sealed record AlertAnomalyInput(double? Sensitivity = null, string? Direction = null, string? MinHistory = null, double? MinDeviation = null);

/// <summary>
/// Field errors for an <see cref="AlertRuleInput"/>; <c>QuerySpan</c> locates a query error. <c>Conflict</c>: the input
/// was valid, but a chosen channel or signal was deleted, or the rule or its channels changed, while the rule was being
/// saved.
/// </summary>
public sealed record AlertRuleErrors(IReadOnlyDictionary<string, string[]> Errors, TextSpan? QuerySpan, bool Conflict = false);

/// <summary>
/// The user saving a rule (#181): the rule runs as them (<see cref="AlertRule.RunAsUserId"/>, through their scope when it
/// runs), so it may only read what <paramref name="Scope"/> lets them; when an access policy restricts them, a query
/// reading a hidden attribute, a metric query their policies keep metrics from (#399) and an error-group rule they can't
/// read error groups for are refused.
/// </summary>
public sealed record AlertRunAs(string UserId, AccessScope Scope);

/// <summary>Validates, stores and lists alert rules and their history.</summary>
public sealed class AlertRuleService(
    MetadataDbContext db, TimeProvider time, IOptions<AlertOptions> options, IOptions<QueryLimitOptions> limits, IOptions<StorageOptions> storage)
{
    /// <summary>Most channels per rule.</summary>
    public const int MaxChannels = 20;

    public static readonly TimeSpan MinWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(1);
    public static readonly TimeSpan MaxSuppress = TimeSpan.FromDays(30);

    /// <summary>An anomaly rule's window: 1m to 1h (its baseline has hourly slots, each learned from window-wide values).</summary>
    public static readonly TimeSpan MinAnomalyWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxAnomalyWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// How much history a rule run as a restricted user reads, when the embedded store's archive keeps the rest from them
    /// (<c>Storage:Archive:RestrictedReads</c> off, #430): what stays local, <c>Storage:Archive:After</c>, less a day (the oldest local
    /// events can be a little newer than that, until the next archive pass). Null otherwise.
    /// </summary>
    private TimeSpan? LocalHistory => storage.Value is { Archive: { RestrictedReads: false } archive } settings
        && !string.IsNullOrWhiteSpace(archive.Bucket)
        && settings.Provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase)
            ? archive.After - TimeSpan.FromDays(1)
            : null;

    /// <summary>Least <see cref="AlertRule.AnomalyMinHistory"/>; at most <see cref="AnomalyBaselines.MaxMinHistory"/>.</summary>
    public static readonly TimeSpan MinAnomalyHistory = TimeSpan.FromDays(1);

    /// <summary>
    /// The default <see cref="AlertRule.AnomalyMinHistory"/>: two weeks (or <see cref="AnomalyBaselines.MaxMinHistory"/> if
    /// less), so every hour of the week is learned from two weeks before the rule fires (with less, an hour learns from
    /// the same hour of other days, which can't tell a weekly pattern from an anomaly).
    /// </summary>
    public static readonly TimeSpan DefaultAnomalyHistory = TimeSpan.FromDays(14);

    /// <summary><see cref="DefaultAnomalyHistory"/> with this lookback.</summary>
    public static TimeSpan DefaultMinHistory(TimeSpan lookback) => AnomalyBaselines.MinHistory(DefaultAnomalyHistory, lookback);

    /// <summary>How far back anomaly baselines learn on this server (<see cref="AnomalyBaselines.Lookback(AlertOptions, QueryLimitOptions)"/>).</summary>
    public TimeSpan AnomalyLookback => AnomalyBaselines.Lookback(options.Value, limits.Value);

    public const double DefaultSensitivity = 3;
    public const double MinSensitivity = 0.5;
    public const double MaxSensitivity = 50;

    /// <summary>With their channels, each channel's delivery state and their signals.</summary>
    public async Task<IReadOnlyList<AlertRule>> ListAsync(CancellationToken cancellationToken = default) =>
        await db.AlertRules.AsNoTracking().Include(r => r.Channels).Include(r => r.ChannelStates).Include(r => r.Signals).AsSplitQuery()
            .OrderBy(r => r.Title).ThenBy(r => r.Id).ToListAsync(cancellationToken);

    /// <summary>With its channels, each channel's delivery state and its signals.</summary>
    public Task<AlertRule?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.AlertRules.AsNoTracking().Include(r => r.Channels).Include(r => r.ChannelStates).Include(r => r.Signals).AsSplitQuery()
            .SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <summary>
    /// Newest first; only the entries about group <paramref name="groupId"/>, if given, and with
    /// <paramref name="scopeKey"/> only those read through that scope (what a user an access policy restricts is shown of
    /// a rule: the scope it reads through now).
    /// </summary>
    public async Task<IReadOnlyList<AlertHistoryEntry>> HistoryAsync(
        int id, int limit, string? groupId = null, string? scopeKey = null, CancellationToken cancellationToken = default) =>
        await db.AlertHistory.AsNoTracking()
            .Where(h => h.RuleId == id && (groupId == null || h.GroupId == groupId))
            .Where(h => scopeKey == null || h.ScopeKey == scopeKey)
            .OrderByDescending(h => h.Id)
            .Take(Math.Clamp(limit, 1, AlertRunner.MaxHistory)).ToListAsync(cancellationToken);

    /// <summary>A grouped rule's groups (with <paramref name="scopeKey"/> only those read through that scope): firing first, then by name.</summary>
    public async Task<IReadOnlyList<AlertGroupState>> GroupsAsync(int id, string? scopeKey = null, CancellationToken cancellationToken = default) =>
        [.. (await db.AlertGroups.AsNoTracking().Where(g => g.RuleId == id && (scopeKey == null || g.ScopeKey == scopeKey)).ToListAsync(cancellationToken))
            .OrderBy(g => g.Status == AlertStatus.Firing ? 0 : 1).ThenBy(g => g.Name, StringComparer.Ordinal).ThenBy(g => g.Id, StringComparer.Ordinal)];

    /// <summary>
    /// How many groups each of <paramref name="rules"/> has, and how many of them are firing (rules without groups are left
    /// out); with <paramref name="ownScope"/> only those read through the scope of its <see cref="AlertRule.RunScopeKey"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, (int Count, int Firing)>> GroupCountsAsync(
        IReadOnlyList<AlertRule> rules, bool ownScope = false, CancellationToken cancellationToken = default)
    {
        var id = rules.Count == 1 ? rules[0].Id : (int?)null;
        var scopes = rules.ToDictionary(r => r.Id, r => r.RunScopeKey);
        return (await db.AlertGroups.AsNoTracking().Where(g => id == null || g.RuleId == id)
                .GroupBy(g => new { g.RuleId, g.ScopeKey })
                .Select(g => new { g.Key.RuleId, g.Key.ScopeKey, Count = g.Count(), Firing = g.Count(x => x.Status == AlertStatus.Firing) })
                .ToListAsync(cancellationToken))
            .Where(g => scopes.TryGetValue(g.RuleId, out var scope) && (!ownScope || g.ScopeKey == scope))
            .GroupBy(g => g.RuleId)
            .ToDictionary(g => g.Key, g => (g.Sum(x => x.Count), g.Sum(x => x.Firing)));
    }

    /// <summary>
    /// Each anomaly rule's stored baselines in brief (no slots), by rule: what they were learned for, when, from when
    /// their history starts (for being ready) and from when they were learned (later where older history was left out).
    /// </summary>
    public async Task<IReadOnlyDictionary<int, List<(string Basis, DateTimeOffset ComputedAt, DateTimeOffset HistoryFrom, DateTimeOffset LearnedFrom, bool Shortened)>>> BaselinesAsync(
        int? id = null, CancellationToken cancellationToken = default) =>
        (await db.AlertBaselines.AsNoTracking().Where(b => id == null || b.RuleId == id)
            .Select(b => new { b.RuleId, b.Basis, b.ComputedAt, b.HistoryFrom, b.LearnedFrom, b.Shortened })
            .ToListAsync(cancellationToken))
        .GroupBy(b => b.RuleId)
        .ToDictionary(g => g.Key, g => g.Select(b => (b.Basis, b.ComputedAt, b.HistoryFrom, b.LearnedFrom, b.Shortened)).ToList());

    /// <summary>Mutes or unmutes one group of a rule; null if the rule or group doesn't exist (with <paramref name="scopeKey"/>: read through that scope).</summary>
    public async Task<AlertGroupState?> SetGroupMutedAsync(int id, string groupId, bool muted, string? scopeKey = null, CancellationToken cancellationToken = default)
    {
        var updated = await db.AlertGroups.Where(g => g.RuleId == id && g.Id == groupId && (scopeKey == null || g.ScopeKey == scopeKey))
            .ExecuteUpdateAsync(set => set.SetProperty(g => g.Muted, muted), cancellationToken);
        return updated == 0 ? null : await db.AlertGroups.AsNoTracking().SingleOrDefaultAsync(g => g.RuleId == id && g.Id == groupId, cancellationToken);
    }

    /// <summary>What the history records for a group an Editor removed.</summary>
    public const string GroupRemovedDetail = "Removed by an Editor; no resolve is sent.";

    /// <summary>
    /// Removes one group of a rule (its state, mute and deliveries; no resolve is sent, and the group starts afresh if
    /// the results have it again), records that in the history and summarizes the rule's state from the groups left;
    /// null if the rule or group doesn't exist (with <paramref name="scopeKey"/>: read through that scope), or went meanwhile.
    /// </summary>
    public async Task<AlertGroupState?> DeleteGroupAsync(int id, string groupId, string? scopeKey = null, CancellationToken cancellationToken = default)
    {
        var rule = await db.AlertRules.Include(r => r.Groups).AsSingleQuery().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule?.Groups.FirstOrDefault(g => g.Id == groupId && (scopeKey == null || g.ScopeKey == scopeKey)) is not { } group)
        {
            return null;
        }

        db.AlertGroups.Remove(group);
        rule.Groups.Remove(group);
        AlertEvaluator.Summarize(rule);
        db.AlertHistory.Add(new AlertHistoryEntry
        {
            RuleId = id,
            At = time.GetUtcNow(),
            Kind = AlertHistoryKind.Removed,
            Value = group.LastValue,
            Delivery = AlertDelivery.None,
            Detail = GroupRemovedDetail,
            GroupId = group.Id,
            GroupName = group.Name,
            ScopeKey = group.ScopeKey,
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Dropped by the scheduler meanwhile.
            return null;
        }

        return group;
    }

    /// <summary>The new rule, or why the input is invalid; it reads everything.</summary>
    public Task<(AlertRule? Rule, AlertRuleErrors? Errors)> CreateAsync(AlertRuleInput input, CancellationToken cancellationToken = default) =>
        CreateAsync(input, null, cancellationToken);

    /// <summary>The new rule, run as <paramref name="runAs"/> (null: it reads everything), or why the input is invalid.</summary>
    public async Task<(AlertRule? Rule, AlertRuleErrors? Errors)> CreateAsync(AlertRuleInput input, AlertRunAs? runAs, CancellationToken cancellationToken = default)
    {
        // One that uses computed fields is checked and saved holding their lock, so none it uses goes meanwhile.
        await using var locked = ComputedFieldStore.UseComputedFields(input.Query) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        var now = time.GetUtcNow();
        var rule = new AlertRule { Title = "", Query = "", CreatedAt = now };
        if (await ApplyAsync(input, rule, runAs, cancellationToken) is { } errors)
        {
            return (null, errors);
        }

        rule.UpdatedAt = now;
        db.AlertRules.Add(rule);
        return await SaveAsync(rule, locked, cancellationToken);
    }

    /// <summary>
    /// Replaces the rule's settings (its state is kept; it is evaluated again on the next scheduler pass). Also returns
    /// the rule as read for this update (for the audit entry). All null if it doesn't exist.
    /// </summary>
    public Task<(AlertRule? Before, AlertRule? Rule, AlertRuleErrors? Errors)> UpdateAsync(
        int id, AlertRuleInput input, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, input, null, cancellationToken);

    /// <summary><see cref="UpdateAsync(int, AlertRuleInput, CancellationToken)"/>, the rule run as <paramref name="runAs"/> from now on (null: it reads everything).</summary>
    public async Task<(AlertRule? Before, AlertRule? Rule, AlertRuleErrors? Errors)> UpdateAsync(
        int id, AlertRuleInput input, AlertRunAs? runAs, CancellationToken cancellationToken = default)
    {
        await using var locked = ComputedFieldStore.UseComputedFields(input.Query) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        var rule = await db.AlertRules.Include(r => r.Channels).Include(r => r.ChannelStates).Include(r => r.Signals).AsSplitQuery()
            .SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule is null)
        {
            return (null, null, null);
        }

        // As read for this update, for the audit entry: its settings and channels (ApplyAsync changes the list in place).
        var before = new AlertRule
        {
            Id = rule.Id,
            Title = rule.Title,
            Query = rule.Query,
            Condition = rule.Condition,
            Kind = rule.Kind,
            ErrorGroupService = rule.ErrorGroupService,
            ErrorGroupEnvironment = rule.ErrorGroupEnvironment,
            Operator = rule.Operator,
            Threshold = rule.Threshold,
            AnomalySensitivity = rule.AnomalySensitivity,
            AnomalyDirection = rule.AnomalyDirection,
            AnomalyMinHistory = rule.AnomalyMinHistory,
            AnomalyMinDeviation = rule.AnomalyMinDeviation,
            Window = rule.Window,
            Interval = rule.Interval,
            SuppressFor = rule.SuppressFor,
            Muted = rule.Muted,
            Channels = [.. rule.Channels],
            Signals = [.. rule.Signals],
        };
        if (await ApplyAsync(input, rule, runAs, cancellationToken) is { } errors)
        {
            return (null, null, errors);
        }

        // A new channel gets a link of its own that hasn't seen the current firing: the scheduler sends it just to
        // that channel. The others keep their state.
        rule.UpdatedAt = time.GetUtcNow();
        rule.LastEvaluatedAt = null;
        var (saved, saveErrors) = await SaveAsync(rule, locked, cancellationToken);
        if (saveErrors is null && before.Condition == AlertConditionKind.Anomaly && saved!.Condition != AlertConditionKind.Anomaly)
        {
            // No longer an anomaly rule: its baselines go, after it is saved as such, so a refresh saving them meanwhile
            // (it saves only for an anomaly rule) leaves none behind.
            await db.AlertBaselines.Where(b => b.RuleId == saved.Id).ExecuteDeleteAsync(cancellationToken);
        }

        return saveErrors is null ? (before, saved, null) : (null, null, saveErrors);
    }

    /// <summary>
    /// Saves a created or updated rule; a conflict if a chosen channel or signal was deleted after it was checked, or
    /// the rule or its channels changed meanwhile.
    /// </summary>
    private async Task<(AlertRule? Rule, AlertRuleErrors? Errors)> SaveAsync(AlertRule rule, ComputedFieldLock? locked, CancellationToken cancellationToken)
    {
        var channelIds = rule.Channels.Select(c => c.Id).ToArray();
        var signalIds = rule.Signals.Select(s => s.Id).ToArray();

        // A new link never reuses the revision of one removed before (a delivery to it may still be in flight).
        db.ChangeTracker.DetectChanges();
        foreach (var link in db.ChangeTracker.Entries<AlertRuleChannel>().Where(e => e.State == EntityState.Added))
        {
            link.Entity.Revision = Random.Shared.Next(1, 1 << 30);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (locked is not null)
            {
                await locked.CommitAsync(cancellationToken);
            }

            return (rule, null);
        }
        catch (DbUpdateException ex)
        {
            // A chosen channel or signal was deleted, or the rule's channels changed (a channel's receiver was edited)
            // meanwhile.
            var gone = await MissingChannelAsync(channelIds, cancellationToken);
            var signalGone = !gone && await MissingSignalAsync(signalIds, cancellationToken);
            if (!gone && !signalGone && ex is not DbUpdateConcurrencyException)
            {
                throw;
            }

            db.ChangeTracker.Clear();
            return (null, new AlertRuleErrors(
                signalGone
                    ? new Dictionary<string, string[]> { ["signalIds"] = [SignalGone] }
                    : new Dictionary<string, string[]> { ["channelIds"] = [gone ? ChannelGone : ChannelsChanged] },
                null,
                Conflict: true));
        }
    }

    private async Task<bool> MissingChannelAsync(int[] ids, CancellationToken cancellationToken) =>
        ids.Length > 0 && await db.NotificationChannels.CountAsync(c => ids.Contains(c.Id), cancellationToken) < ids.Length;

    private async Task<bool> MissingSignalAsync(int[] ids, CancellationToken cancellationToken) =>
        ids.Length > 0 && await db.Signals.CountAsync(s => ids.Contains(s.Id), cancellationToken) < ids.Length;

    private const string ChannelGone = "A chosen channel no longer exists; reload and choose again.";

    private const string SignalGone = "A chosen signal no longer exists; reload and choose again.";

    private const string ChannelsChanged = "The rule or its channels changed meanwhile; reload and try again.";

    /// <summary>Mutes or unmutes; null if the rule doesn't exist.</summary>
    public async Task<AlertRule?> SetMutedAsync(int id, bool muted, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var updated = await db.AlertRules.Where(r => r.Id == id)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.Muted, muted).SetProperty(r => r.UpdatedAt, now), cancellationToken);
        return updated == 0 ? null : await GetAsync(id, cancellationToken);
    }

    /// <summary>Deletes the rule and its history; false if it doesn't exist.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        await db.AlertRules.Where(r => r.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>What a restricted user can't save a rule for: refused for an error-group rule.</summary>
    public const string ErrorGroupsDenied = "Error-group rules aren't available to you: an access policy limits what you can read.";

    /// <summary>What a restricted user can't save a rule for: refused for a metric query when their scope refuses metrics.</summary>
    public const string MetricsDenied =
        "Metric rules aren't available to you: an access policy filters on more than where data was sent from (service, environment, resource attributes).";

    /// <summary>
    /// Adds what a rule run as <paramref name="scope"/> can't read to <paramref name="errors"/>: an error-group rule with
    /// a row filter or hiding what error groups are made from, a metric query when the scope refuses metrics, or a query or chosen signal reading a hidden
    /// attribute. Returns where in the query.
    /// </summary>
    private static TextSpan? CheckRunAs(
        AccessScope scope, bool errorGroupRule, string query, ComputedFields? computed, List<Signal> signals, Dictionary<string, string[]> errors)
    {
        if (scope.Problem is { } problem)
        {
            errors[errorGroupRule ? "kind" : "query"] = [problem];
            return null;
        }

        if (errorGroupRule)
        {
            if (scope.FiltersRows || AccessScope.ErrorGroupSources.Any(scope.HidesAttribute))
            {
                errors["kind"] = [ErrorGroupsDenied];
            }

            return null;
        }

        if (AlertQuery.IsMetric(query))
        {
            // Read through the scope (#399): refused when it filters on more than what is fixed per series.
            if (!scope.Permits(AccessNeed.Series, []))
            {
                errors["query"] = [MetricsDenied];
                return null;
            }

            try
            {
                scope.CheckReads(AlertQuery.ParseMetric(query));
            }
            catch (TqlException ex)
            {
                errors["query"] = [ex.Message];
                return ex.Span;
            }

            return null;
        }

        var parsed = AlertQuery.Parse(query, computed);
        try
        {
            scope.CheckReads(parsed);
        }
        catch (TqlException ex)
        {
            errors["query"] = [ex.Message];
            return ex.Span;
        }

        if (signals.Count > 0 && !errors.ContainsKey("signalIds") && SignalFilter.Narrow(signals, parsed, computed).Query is { } narrowed)
        {
            try
            {
                scope.CheckReads(narrowed);
            }
            catch (TqlException ex)
            {
                errors["signalIds"] = [$"A chosen signal can't be used: {ex.Message}"];
            }
        }

        return null;
    }

    /// <summary>Copies valid input onto <paramref name="rule"/>; returns the errors instead if any field is invalid.</summary>
    private async Task<AlertRuleErrors?> ApplyAsync(AlertRuleInput input, AlertRule rule, AlertRunAs? runAs, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        TextSpan? querySpan = null;

        var title = input.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > AlertRule.MaxTitleLength || title.Contains('\0'))
        {
            errors["title"] = [$"Enter a title of 1–{AlertRule.MaxTitleLength} characters."];
        }

        AlertRuleKind? kind = input.Kind switch
        {
            null or "" or "query" => AlertRuleKind.Query,
            "errorGroups" => AlertRuleKind.ErrorGroups,
            _ => null,
        };
        if (kind is null)
        {
            errors["kind"] = ["Use query or errorGroups."];
        }

        // An error-group rule has no query, condition, window, suppression or signals: what it is sent with is left out.
        var errorGroupRule = kind == AlertRuleKind.ErrorGroups;
        var query = errorGroupRule ? "" : input.Query?.Trim() ?? "";
        var computed = errorGroupRule ? null : await db.LoadComputedFieldsAsync(cancellationToken);
        if (!errorGroupRule)
        {
            try
            {
                AlertQuery.Validate(query, computed);
            }
            catch (TqlException ex)
            {
                errors["query"] = [ex.Message];
                querySpan = ex.Span;
            }
        }

        // An anomaly condition is for query rules; it has no threshold: one sent is kept (so switching back restores
        // it), else > 0.
        var anomaly = errorGroupRule ? null : input.Anomaly;
        if (errorGroupRule && input.Anomaly is not null)
        {
            errors["anomaly"] = ["An error-group rule has no anomaly condition."];
        }

        var op = errorGroupRule ? AlertOperator.GreaterThan : AlertCondition.Parse(input.Operator);
        if (op is null && anomaly is null)
        {
            errors["operator"] = ["Choose >, >=, < or <=."];
        }

        var threshold = errorGroupRule ? 0 : (input.Threshold is { } given && double.IsFinite(given) ? given : (double?)null);
        if (threshold is null && anomaly is null)
        {
            errors["threshold"] = ["Enter a number."];
        }

        var interval = Duration(input.Interval, "interval", MinInterval, MaxInterval, errors);
        var window = errorGroupRule ? interval
            : anomaly is null ? Duration(input.Window, "window", MinWindow, MaxWindow, errors)
            : Duration(input.Window, "window", MinAnomalyWindow, MaxAnomalyWindow, errors, " An anomaly rule's baseline learns hour by hour, so its window is at most 1h.");
        var lookback = AnomalyBaselines.Lookback(options.Value, limits.Value);
        var sensitivity = anomaly?.Sensitivity ?? DefaultSensitivity;
        var direction = AlertCondition.ParseDirection(anomaly?.Direction);
        var minHistory = anomaly?.MinHistory is null ? DefaultMinHistory(lookback) : default;
        var minDeviation = anomaly?.MinDeviation ?? 0;
        if (anomaly is not null && !AnomalyBaselines.Usable(lookback))
        {
            errors["anomaly"] = [AnomalyBaselines.UnusableError(lookback)];
        }
        else if (anomaly is not null)
        {
            if (!double.IsFinite(sensitivity) || sensitivity < MinSensitivity || sensitivity > MaxSensitivity)
            {
                errors["sensitivity"] = [$"Enter a number from {MinSensitivity.ToString(CultureInfo.InvariantCulture)} to {MaxSensitivity.ToString(CultureInfo.InvariantCulture)}."];
            }

            if (direction is null)
            {
                errors["direction"] = ["Choose above, below or both."];
            }

            if (anomaly.MinHistory is not null)
            {
                minHistory = Duration(
                    anomaly.MinHistory, "minHistory", MinAnomalyHistory, AnomalyBaselines.MaxMinHistory(lookback), errors,
                    " The baseline learns from at most the last Alerts:Anomaly:Lookback (and Query:MaxRange) of history, and a series needs a day of that to start in.");
            }

            if (!double.IsFinite(minDeviation) || minDeviation < 0)
            {
                errors["minDeviation"] = ["Enter 0 or more."];
            }
        }

        // A restricted owner's rule reads no archived segment (#430): its baseline can't learn from more history than stays
        // local, so it would stay learning for good. A default least history is cut to that; a longer one asked for is refused.
        if (anomaly is not null && !errors.ContainsKey("minHistory") && runAs is { Scope.IsRestricted: true } && LocalHistory is { } local && minHistory > local)
        {
            if (anomaly.MinHistory is null && local >= MinAnomalyHistory)
            {
                minHistory = local;
            }
            else
            {
                var after = AlertDuration.Format(local + TimeSpan.FromDays(1));
                errors["minHistory"] = [
                    $"Your access policies keep data archived in object storage (older than {after}, Storage:Archive:After) from this rule, so "
                    + (local >= MinAnomalyHistory
                        ? $"its baseline learns from at most {AlertDuration.Format(local)} of history: set at most that"
                        : "its baseline can't learn enough history")
                    + ", or ask an Admin about Storage:Archive:RestrictedReads."];
            }
        }

        var suppress = errorGroupRule ? TimeSpan.Zero : Duration(input.SuppressFor, "suppressFor", TimeSpan.Zero, MaxSuppress, errors);
        var service = errorGroupRule ? Filter(input.Service, "service", errors) : null;
        var environment = errorGroupRule ? Filter(input.Environment, "environment", errors) : null;

        var ids = (input.ChannelIds ?? []).Distinct().ToArray();
        var channels = ids.Length == 0 ? [] : await db.NotificationChannels.Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken);
        if (ids.Length > MaxChannels)
        {
            errors["channelIds"] = [$"Choose at most {MaxChannels} channels."];
        }
        else if (channels.Count != ids.Length)
        {
            errors["channelIds"] = [ChannelGone];
        }

        var signalIds = (input.SignalIds ?? []).Distinct().ToArray();
        var signals = signalIds.Length == 0 || signalIds.Length > Signal.MaxSelected || errorGroupRule
            ? []
            : await db.Signals.Where(s => signalIds.Contains(s.Id)).ToListAsync(cancellationToken);
        if (errorGroupRule && signalIds.Length > 0)
        {
            errors["signalIds"] = ["An error-group rule takes no signals; narrow it by service or environment."];
        }
        else if (signalIds.Length > Signal.MaxSelected)
        {
            errors["signalIds"] = [$"Choose at most {Signal.MaxSelected} signals."];
        }
        else if (signals.Count != signalIds.Length)
        {
            errors["signalIds"] = [SignalGone];
        }
        else if (signalIds.Length > 0 && AlertQuery.IsMetric(query))
        {
            errors["signalIds"] = [AlertQuery.MetricSignalsError];
        }
        else if (signals.Count > 0 && !errors.ContainsKey("query")
            && SignalFilter.Narrow(signals, AlertQuery.Parse(query, computed), computed) is { TooLarge: true, Error: { } tooLarge })
        {
            // Combined as the evaluator will; a signal edited larger later fails the rule's evaluations instead.
            errors["signalIds"] = [tooLarge];
        }

        if (runAs is { Scope.IsRestricted: true } && !errors.ContainsKey("query"))
        {
            querySpan = CheckRunAs(runAs.Scope, errorGroupRule, query, computed, signals, errors) ?? querySpan;
        }

        if (errors.Count > 0)
        {
            return new AlertRuleErrors(errors, querySpan);
        }

        if (rule.Kind != kind!.Value)
        {
            // Another kind of rule now: its state starts afresh (and an error-group rule reads from now on).
            (rule.Status, rule.FiringSince, rule.FiringNotified, rule.LastValue, rule.LastError) = (AlertStatus.Ok, null, false, null, null);
            rule.ErrorGroupsCheckedUntil = null;
            foreach (var link in rule.ChannelStates)
            {
                link.FiringNotified = false;
            }
        }

        // Run as who saved it (AlertReads), who accepts its channels as they are (WithheldAsync). Its state stays the one of
        // the scope it was read through, until an evaluation reads it through this one (AlertScopes); a new one has none yet.
        rule.RunAsUserId = runAs?.UserId;
        if (rule.Id == 0)
        {
            rule.RunScopeKey = runAs is null ? null : AlertScopes.KeyOf(runAs.Scope);
        }

        foreach (var link in rule.ChannelStates)
        {
            (link.ChangedByUserId, link.ChangedUnderPolicies) = (null, null);
        }

        rule.Kind = kind.Value;
        rule.ErrorGroupService = service;
        rule.ErrorGroupEnvironment = environment;
        rule.ErrorGroupsCheckedUntil = errorGroupRule ? rule.ErrorGroupsCheckedUntil ?? ErrorGroupAlerts.Start(time.GetUtcNow()) : null;
        rule.Title = title;
        rule.Query = query;
        rule.Operator = op ?? AlertOperator.GreaterThan;
        rule.Threshold = threshold ?? 0;
        if (anomaly is null)
        {
            if (rule.Condition == AlertConditionKind.Anomaly)
            {
                // No longer an anomaly rule: its baselines go once it is saved (see UpdateAsync).
                (rule.BaselineRefreshedAt, rule.BaselineBasis, rule.BaselineError, rule.LastExpected) = (null, null, null, null);
            }

            rule.Condition = AlertConditionKind.Threshold;
        }
        else
        {
            rule.Condition = AlertConditionKind.Anomaly;
            rule.AnomalySensitivity = sensitivity;
            rule.AnomalyDirection = direction!.Value;
            rule.AnomalyMinHistory = minHistory;
            rule.AnomalyMinDeviation = minDeviation;
        }

        rule.Window = window;
        rule.Interval = interval;
        rule.SuppressFor = suppress;
        rule.Muted = input.Muted ?? false;
        rule.Channels.RemoveAll(c => !ids.Contains(c.Id));
        rule.Channels.AddRange(channels.Where(c => !rule.Channels.Any(existing => existing.Id == c.Id)));
        rule.Signals.RemoveAll(s => !signalIds.Contains(s.Id));
        rule.Signals.AddRange(signals.Where(s => !rule.Signals.Any(existing => existing.Id == s.Id)));
        return null;
    }

    // An error-group rule's service or environment: trimmed, none if empty.
    private static string? Filter(string? text, string field, Dictionary<string, string[]> errors)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (value.Length > AlertRule.MaxErrorGroupFilterLength || value.Any(char.IsControl))
        {
            errors[field] = [$"Enter at most {AlertRule.MaxErrorGroupFilterLength} characters, without control characters."];
        }

        return value;
    }

    private static TimeSpan Duration(string? text, string field, TimeSpan min, TimeSpan max, Dictionary<string, string[]> errors, string why = "")
    {
        if (AlertDuration.TryParse(text, out var duration) && duration >= min && duration <= max)
        {
            return duration;
        }

        errors[field] = [$"Enter a duration from {AlertDuration.Format(min)} to {AlertDuration.Format(max)}, such as 30s, 5m, 1h or 1d.{why}"];
        return default;
    }
}
