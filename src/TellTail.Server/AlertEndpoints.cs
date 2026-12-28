using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;
using TellTail.Data.Computed;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Alert rules: <c>/api/alerts</c>. Viewers read rules, state and history; Editors create, edit, mute, delete,
/// test-send and preview anomaly conditions (only they can save the rule a preview is for). Rules notify shared channels
/// (<see cref="AlertChannelEndpoints"/>); delivery errors are only shown to Editors (they can echo a channel's URL, which
/// often carries credentials).
/// </summary>
public static class AlertEndpoints
{
    public static RouteGroupBuilder MapAlertEndpoints(this RouteGroupBuilder api)
    {
        var alerts = api.MapGroup("/alerts").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.Scoped);
        alerts.MapGet("", List).WithName("ListAlerts");
        alerts.MapGet("/{id:int}", Get).WithName("GetAlert");
        alerts.MapGet("/{id:int}/history", History).WithName("GetAlertHistory");
        alerts.MapGet("/{id:int}/groups", Groups).WithName("ListAlertGroups");
        alerts.MapGet("/{id:int}/anomaly", Anomaly).WithName("GetAlertAnomaly").WithQueryLimits();

        var manage = alerts.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateAlert");
        manage.MapPut("/{id:int}", Update).WithName("UpdateAlert");
        manage.MapPut("/{id:int}/muted", Mute).WithName("MuteAlert");
        manage.MapPut("/{id:int}/groups/{groupId}/muted", MuteGroup).WithName("MuteAlertGroup");
        manage.MapDelete("/{id:int}/groups/{groupId}", DeleteGroup).WithName("DeleteAlertGroup");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteAlert");
        manage.MapPost("/{id:int}/test", Test).WithName("TestAlert");
        manage.MapPost("/preview", Preview).WithName("PreviewAlert").WithQueryLimits();
        alerts.MapAlertChannelEndpoints();
        return api;
    }

    private static async Task<IResult> List(
        AlertRuleService rules, AlertAccess access, IAuthorizationService authorization, ClaimsPrincipal user, MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        var visible = await access.VisibleAsync(await rules.ListAsync(cancellationToken), cancellationToken);
        return TypedResults.Ok(await ToDtosAsync(visible, await IsEditor(authorization, user), rules, db, cancellationToken));
    }

    private static async Task<IResult> Get(
        int id, AlertRuleService rules, AlertAccess access, IAuthorizationService authorization, ClaimsPrincipal user, MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { } view)
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Ok(await ToDtoAsync(view, await IsEditor(authorization, user), rules, db, cancellationToken));
    }

    /// <summary>Newest first: <c>limit</c> entries (default 50, at most 200); <c>group</c>: only those about that group.</summary>
    private static async Task<IResult> History(
        int id, AlertRuleService rules, AlertAccess access, int? limit, string? group, IAuthorizationService authorization, ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { } view)
        {
            return TypedResults.NotFound();
        }

        var editor = await IsEditor(authorization, user);
        return TypedResults.Ok((await rules.HistoryAsync(id, limit ?? 50, string.IsNullOrEmpty(group) ? null : group, view.ScopeKey, cancellationToken))
            .Select(e => ToDto(e, editor)));
    }

    /// <summary>A grouped rule's groups with their state, firing first (none for an ungrouped rule).</summary>
    private static async Task<IResult> Groups(int id, AlertRuleService rules, AlertAccess access, CancellationToken cancellationToken)
    {
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { } view)
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Ok((await rules.GroupsAsync(id, view.ScopeKey, cancellationToken)).Select(g => ToDto(g, view)));
    }

    /// <summary>
    /// An anomaly rule's chart: one series (<c>group</c>: a group's id; default the first) over the last <c>days</c> (1 to 7,
    /// default 3) with its stored baseline's band and the buckets that deviate. 400 for a threshold rule.
    /// </summary>
    private static async Task<IResult> Anomaly(
        int id, string? group, int? days, AlertRuleService rules, AlertAccess access, AlertReads reads, AnomalyBaselines baselines, MetadataDbContext db,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { Rule: var rule } view)
        {
            return TypedResults.NotFound();
        }

        if (rule.Condition != AlertConditionKind.Anomaly)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["condition"] = ["Only anomaly rules have a baseline."] });
        }

        AnomalyQuery query;
        var computed = await db.LoadComputedFieldsAsync(cancellationToken);
        try
        {
            query = AnomalyQuery.Resolve(rule.Query, rule.Signals, computed);
        }
        catch (SignalsTooLargeException ex)
        {
            return QueryLimits.SignalsTooLarge(ex.Message, query: true);
        }
        catch (Exception ex) when (ex is TqlException or InvalidOperationException)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["query"] = [ex.Message] });
        }

        // Read as the rule reads now (its user's scope: for a restricted caller, the one they were let see it by), with the
        // baselines learned through that scope.
        var scope = view.Scope ?? await reads.ScopeAsync(rule, cancellationToken);
        rule.RunScopeKey = view.Scope is null ? await access.KeyAsync(scope, cancellationToken) : view.ScopeKey;
        // Refused as reading it would be (a policy changed since: metrics refused, a name hidden), before the stored
        // baselines could answer with an empty or pending chart (council r3).
        if (query.Metric is { } metric)
        {
            await reads.Store.MetricsFor(scope).CheckAsync(metric, cancellationToken);
        }
        else
        {
            scope.Demand(AccessNeed.Scoped);
            scope.CheckReads(query.Events);
        }

        return TypedResults.Ok(await baselines.ChartAsync(
            db, rule, query, scope, computed, string.IsNullOrEmpty(group) ? null : group, days ?? AnomalyCharts.DefaultDays, time.GetUtcNow(), cancellationToken));
    }

    /// <summary>
    /// Previews an anomaly condition before it is saved: the query's (and signals') baselines learned now from its history
    /// (the lookback, at most <c>Query:MaxRange</c>), and one series over the last <c>days</c> with its band and the
    /// buckets that would have fired. Read-only: nothing is saved.
    /// </summary>
    private static async Task<IResult> Preview(
        AnomalyPreviewRequest request, AnomalyBaselines baselines, AlertAccess access, MetadataDbContext db, IOptions<AlertOptions> options,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var anomaly = request.Anomaly ?? new AlertAnomalyInput();
        if (!AlertDuration.TryParse(request.Window, out var window) || window < AlertRuleService.MinAnomalyWindow || window > AlertRuleService.MaxAnomalyWindow)
        {
            errors["window"] = ["Enter a duration from 1m to 1h."];
        }

        var sensitivity = anomaly.Sensitivity ?? AlertRuleService.DefaultSensitivity;
        if (!double.IsFinite(sensitivity) || sensitivity < AlertRuleService.MinSensitivity || sensitivity > AlertRuleService.MaxSensitivity)
        {
            errors["sensitivity"] = ["Enter a number from 0.5 to 50."];
        }

        var direction = AlertCondition.ParseDirection(anomaly.Direction);
        if (direction is null)
        {
            errors["direction"] = ["Choose above, below or both."];
        }

        var lookback = baselines.Lookback();
        if (!AnomalyBaselines.Usable(lookback))
        {
            errors["anomaly"] = [AnomalyBaselines.UnusableError(lookback)];
        }

        var minHistory = AlertRuleService.DefaultMinHistory(lookback);
        if (anomaly.MinHistory is not null && (!AlertDuration.TryParse(anomaly.MinHistory, out minHistory) || minHistory < AlertRuleService.MinAnomalyHistory))
        {
            errors["minHistory"] = ["Enter a duration of at least 1d."];
        }

        var minDeviation = anomaly.MinDeviation ?? 0;
        if (!double.IsFinite(minDeviation) || minDeviation < 0)
        {
            errors["minDeviation"] = ["Enter 0 or more."];
        }

        var signalIds = (request.SignalIds ?? []).Distinct().ToArray();
        var signals = signalIds.Length is 0 or > Data.Signals.Signal.MaxSelected
            ? []
            : await db.Signals.AsNoTracking().Where(s => signalIds.Contains(s.Id)).ToListAsync(cancellationToken);
        if (signals.Count != signalIds.Length)
        {
            errors["signalIds"] = ["Choose existing signals (at most 50)."];
        }

        AnomalyQuery? query = null;
        try
        {
            query = AnomalyQuery.Resolve(request.Query?.Trim() ?? "", signals, await db.LoadComputedFieldsAsync(cancellationToken));
        }
        catch (TqlException ex)
        {
            errors["query"] = [ex.Message];
        }
        catch (InvalidOperationException ex)
        {
            errors["signalIds"] = [ex.Message];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors, title: "Invalid preview");
        }

        var settings = new AnomalySettings(sensitivity, direction!.Value, minHistory, minDeviation);
        // As the rule would read once saved: as the caller.
        return TypedResults.Ok(await baselines.PreviewAsync(
            query!, await access.CallerAsync(cancellationToken), window, settings, string.IsNullOrEmpty(request.Group) ? null : request.Group, request.Days ?? AnomalyCharts.DefaultDays,
            time.GetUtcNow(), options.Value.GroupCap, cancellationToken));
    }

    private static async Task<IResult> MuteGroup(
        int id, string groupId, MuteRequest request, AlertRuleService rules, AlertAccess access, IAuditLog audit, MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        // Read before the transaction, which doesn't wait for the store (AlertAccess.ReadyAsync).
        await access.ReadyAsync(id, cancellationToken);
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { } view
            || await rules.SetGroupMutedAsync(id, groupId, request.Muted, view.ScopeKey, cancellationToken) is not { } group)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            request.Muted ? AuditActions.AlertGroupMute : AuditActions.AlertGroupUnmute, Target(view.Rule), $"Group: {group.Name}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(group, view));
    }

    /// <summary>
    /// Removes one group of a grouped rule (state, mute, deliveries; no resolve is sent): for a group that is gone for
    /// good but would never resolve, such as one firing on no events. It starts afresh if the results have it again.
    /// </summary>
    private static async Task<IResult> DeleteGroup(
        int id, string groupId, AlertRuleService rules, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // Read before the transaction, which doesn't wait for the store (AlertAccess.ReadyAsync).
        await access.ReadyAsync(id, cancellationToken);
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { } view
            || await rules.DeleteGroupAsync(id, groupId, view.ScopeKey, cancellationToken) is not { } group)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AlertGroupDelete, Target(view.Rule), $"Group: {group.Name}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> Create(
        AlertRuleInput request, AlertRuleService rules, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        var runAs = await access.RunAsAsync(cancellationToken);
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (rule, errors) = await rules.CreateAsync(request, runAs, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        var signals = rule!.Signals.Count > 0 ? $"; signals: {string.Join(", ", rule.Signals.Select(s => s.Title).Order())}" : "";
        var anomaly = rule.Condition == AlertConditionKind.Anomaly ? $"; anomaly: {AlertCondition.Describe(rule, "value")}" : "";
        var created = rule.Kind == AlertRuleKind.ErrorGroups ? "Error groups: " + ErrorGroupAlerts.Describe(rule) : $"Query: {rule.Query}{signals}{anomaly}";
        await audit.RecordAsync(AuditActions.AlertCreate, Target(rule), created, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/alerts/{rule.Id}", await SavedAsync(rule.Id, rules, access, db, cancellationToken));
    }

    private static async Task<IResult> Update(
        int id, AlertRuleInput request, AlertRuleService rules, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // A restricted Editor changes only rules they can see; the rule then runs as whoever saves it (RunAs in the answer).
        var runAs = await access.RunAsAsync(cancellationToken);
        // Read before the transaction, which doesn't wait for the store (AlertAccess.ReadyAsync).
        await access.ReadyAsync(id, cancellationToken);
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is null)
        {
            return TypedResults.NotFound();
        }

        var (before, rule, errors) = await rules.UpdateAsync(id, request, runAs, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (rule is null || before is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AlertUpdate, Target(rule), Changes(before, rule), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(await SavedAsync(id, rules, access, db, cancellationToken));
    }

    // The rule just saved, as its Editor sees it (read afresh: not the tracked one, whose state would be cut to it). Null
    // when it went meanwhile, or the caller may no longer see it.
    private static async Task<AlertRuleDto?> SavedAsync(int id, AlertRuleService rules, AlertAccess access, MetadataDbContext db, CancellationToken cancellationToken) =>
        await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is { } view
            ? await ToDtoAsync(view, editor: true, rules, db, cancellationToken)
            : null;

    private static async Task<IResult> Mute(
        int id, MuteRequest request, AlertRuleService rules, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // Read before the transaction, which doesn't wait for the store (AlertAccess.ReadyAsync).
        await access.ReadyAsync(id, cancellationToken);
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is null
            || await rules.SetMutedAsync(id, request.Muted, cancellationToken) is not { } rule)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(request.Muted ? AuditActions.AlertMute : AuditActions.AlertUnmute, Target(rule), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(await SavedAsync(id, rules, access, db, cancellationToken));
    }

    private static async Task<IResult> Delete(
        int id, AlertRuleService rules, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { } view || !await rules.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AlertDelete, Target(view.Rule), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static AuditTarget Target(AlertRule rule) =>
        new(AuditTargets.Alert, rule.Id.ToString(CultureInfo.InvariantCulture), rule.Title);

    /// <summary>Names of the changed settings, and channels and signals by name (never channel URLs or secrets).</summary>
    private static string Changes(AlertRule before, AlertRule after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("title", before.Title != after.Title),
            ("kind", before.Kind != after.Kind),
            ("service", before.ErrorGroupService != after.ErrorGroupService),
            ("environment", before.ErrorGroupEnvironment != after.ErrorGroupEnvironment),
            ("query", before.Query != after.Query),
            ("condition", before.Condition != after.Condition || before.Operator != after.Operator || !before.Threshold.Equals(after.Threshold)),
            ("anomaly", after.Condition == AlertConditionKind.Anomaly && before.Condition == AlertConditionKind.Anomaly
                && (!before.AnomalySensitivity.Equals(after.AnomalySensitivity) || before.AnomalyDirection != after.AnomalyDirection
                    || before.AnomalyMinHistory != after.AnomalyMinHistory || !before.AnomalyMinDeviation.Equals(after.AnomalyMinDeviation))),
            ("window", before.Window != after.Window),
            ("interval", before.Interval != after.Interval),
            ("suppression", before.SuppressFor != after.SuppressFor),
            ("muted", before.Muted != after.Muted),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        var added = after.Channels.Where(c => before.Channels.All(b => b.Id != c.Id)).Select(c => c.Name).Order().ToList();
        var removed = before.Channels.Where(c => after.Channels.All(a => a.Id != c.Id)).Select(c => c.Name).Order().ToList();
        var addedSignals = after.Signals.Where(s => before.Signals.All(b => b.Id != s.Id)).Select(s => s.Title).Order().ToList();
        var removedSignals = before.Signals.Where(s => after.Signals.All(a => a.Id != s.Id)).Select(s => s.Title).Order().ToList();
        var parts = new List<string>();
        if (changed.Count > 0)
        {
            parts.Add($"Changed {string.Join(", ", changed)}");
        }

        foreach (var (label, names) in new[]
        {
            ("Added channels", added), ("Removed channels", removed), ("Added signals", addedSignals), ("Removed signals", removedSignals),
        })
        {
            if (names.Count > 0)
            {
                parts.Add($"{label}: {string.Join(", ", names)}");
            }
        }

        return parts.Count == 0 ? "No change" : string.Join("; ", parts);
    }

    /// <summary>Sends a test notification to the rule's channels; 400 if it has none.</summary>
    private static async Task<IResult> Test(
        int id, AlertRuleService rules, AlertAccess access, AlertRunner runner, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await access.ViewAsync(await rules.GetAsync(id, cancellationToken), cancellationToken) is not { Rule: var rule })
        {
            return TypedResults.NotFound();
        }

        if (!AlertNotifications.AnyConfigured(rule))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["channelIds"] = ["Add a channel and save first."] });
        }

        if (await runner.TestAsync(id, cancellationToken) is not { } entry)
        {
            return TypedResults.NotFound();
        }

        // The delivery outcome only: the detail can echo a channel's URL.
        await audit.RecordAsync(
            AuditActions.AlertTest,
            Target(rule),
            $"Test notification: {entry.Delivery.ToString().ToLower(CultureInfo.InvariantCulture)}",
            entry.Delivery == AlertDelivery.Failed ? AuditOutcome.Failure : AuditOutcome.Success,
            cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(entry, editor: true));
    }

    /// <summary>
    /// 400 with the field errors; 409 if a chosen channel or signal was deleted, or the rule or its channels changed,
    /// while the rule was being saved.
    /// </summary>
    private static IResult Invalid(AlertRuleErrors errors) => errors.Conflict
        ? TypedResults.Problem(new HttpValidationProblemDetails(errors.Errors)
        {
            Status = StatusCodes.Status409Conflict,
            Title = errors.Errors.ContainsKey("signalIds") ? "The rule's signals changed meanwhile." : "The rule's channels changed meanwhile.",
        })
        : TypedResults.ValidationProblem(
            errors.Errors,
            title: "Invalid alert rule",
            extensions: errors.QuerySpan is { } span
                ? new Dictionary<string, object?> { ["position"] = span.Start, ["length"] = span.Length }
                : null);

    private static async Task<bool> IsEditor(IAuthorizationService authorization, ClaimsPrincipal user) =>
        (await authorization.AuthorizeAsync(user, UserAuthentication.EditorPolicy)).Succeeded;

    private static async Task<AlertRuleDto> ToDtoAsync(AlertView view, bool editor, AlertRuleService rules, MetadataDbContext db, CancellationToken cancellationToken) =>
        (await ToDtosAsync([view], editor, rules, db, cancellationToken))[0];

    private static async Task<IReadOnlyList<AlertRuleDto>> ToDtosAsync(
        IReadOnlyList<AlertView> views, bool editor, AlertRuleService rules, MetadataDbContext db, CancellationToken cancellationToken)
    {
        if (views.Count == 0)
        {
            return [];
        }

        var shown = views.Select(v => v.Rule).ToList();
        var counts = await rules.GroupCountsAsync(shown, ownScope: views[0].Scope is not null, cancellationToken);
        var computed = await db.LoadComputedFieldsAsync(cancellationToken);
        var baselines = await rules.BaselinesAsync(shown.Count == 1 ? shown[0].Id : null, cancellationToken);
        var runners = editor ? await RunnerNamesAsync(db, shown, cancellationToken) : new Dictionary<string, string>();
        return [.. shown.Select(r => ToDto(r, editor, counts, computed, baselines, (rules.AnomalyLookback, rules.RestrictedAnomalyLookback), runners))];
    }

    private static AlertRuleDto ToDto(
        AlertRule rule,
        bool editor,
        IReadOnlyDictionary<int, (int Count, int Firing)> groupCounts,
        ComputedFields computed,
        IReadOnlyDictionary<int, List<(string Basis, DateTimeOffset ComputedAt, DateTimeOffset HistoryFrom, DateTimeOffset LearnedFrom, bool Shortened)>> baselines,
        (TimeSpan All, TimeSpan Restricted) lookback,
        IReadOnlyDictionary<string, string> runners)
    {
        var groups = AlertQuery.IsGrouped(rule.Query, computed)
            ? new AlertGroupsDto(groupCounts.GetValueOrDefault(rule.Id).Count, groupCounts.GetValueOrDefault(rule.Id).Firing, rule.GroupsCapped)
            : null;
        // From the channels' current errors: a channel's clears when it is pointed somewhere new.
        var error = AlertEvaluator.DescribeErrors(rule);
        return new(
        rule.Id,
        rule.Title,
        rule.Query,
        AlertCondition.Symbol(rule.Operator),
        rule.Threshold,
        AlertDuration.Format(rule.Window),
        AlertDuration.Format(rule.Interval),
        AlertDuration.Format(rule.SuppressFor),
        rule.Muted,
        [.. rule.Channels.Select(c => c.Id).Order()],
        [.. rule.Signals.Select(s => s.Id).Order()],
        new AlertStateDto(
            rule.Status == AlertStatus.Firing ? "firing" : "ok",
            rule.LastEvaluatedAt,
            rule.LastValue,
            rule.LastError,
            rule.FiringSince,
            rule.LastNotifiedAt,
            editor || error is null ? error : ViewerDeliveryError(rule),
            groups,
            rule.Condition == AlertConditionKind.Anomaly && groups is null ? rule.LastExpected : null),
        rule.CreatedAt,
        rule.UpdatedAt,
        rule.Kind == AlertRuleKind.ErrorGroups ? "errorGroups" : "query",
        rule.ErrorGroupService,
        rule.ErrorGroupEnvironment,
        rule.Condition == AlertConditionKind.Anomaly ? AnomalyDto(rule, baselines.GetValueOrDefault(rule.Id) ?? [], computed, rule.RunScopeKey is null ? lookback.All : lookback.Restricted) : null,
        rule.RunAsUserId is { } runner ? runners.GetValueOrDefault(runner) : null);
    }

    // The user names of who the rules run as, by user id (those gone are missing).
    private static async Task<IReadOnlyDictionary<string, string>> RunnerNamesAsync(MetadataDbContext db, IEnumerable<AlertRule> rules, CancellationToken cancellationToken)
    {
        var ids = rules.Select(r => r.RunAsUserId).OfType<string>().Distinct().ToList();
        return ids.Count == 0
            ? new Dictionary<string, string>()
            : await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.UserName ?? "", cancellationToken);
    }

    /// <summary>An anomaly rule's settings and how far its baselines have got.</summary>
    private static AlertAnomalyDto AnomalyDto(
        AlertRule rule, List<(string Basis, DateTimeOffset ComputedAt, DateTimeOffset HistoryFrom, DateTimeOffset LearnedFrom, bool Shortened)> stored, ComputedFields computed, TimeSpan lookback)
    {
        var basis = AnomalyBaselines.Basis(rule, computed);
        var minHistory = AnomalyBaselines.MinHistory(rule.AnomalyMinHistory, lookback);
        var usable = stored.Where(b => b.Basis == basis).ToList();

        // The last refresh's error, if it was for the rule as it is now (not before an edit).
        var error = rule.BaselineBasis == basis ? rule.BaselineError : null;
        var ready = usable.Count(b => AnomalyModel.Ready(b.ComputedAt, b.HistoryFrom, minHistory));
        var status = usable.Count == 0
            ? error is not null ? "error" : rule.BaselineRefreshedAt is null || rule.BaselineBasis != basis ? "pending" : "none"
            : ready > 0 ? "ready" : "learning";
        return new AlertAnomalyDto(
            rule.AnomalySensitivity,
            AlertCondition.Name(rule.AnomalyDirection),
            AlertDuration.Format(rule.AnomalyMinHistory),
            rule.AnomalyMinDeviation,
            new AnomalyBaselineDto(
                status,
                rule.BaselineRefreshedAt,
                error,
                usable.Count,
                ready,
                ready == 0 && usable.Count > 0 ? usable.Min(b => b.HistoryFrom) + minHistory : null,
                usable.Count > 0 ? usable.Max(b => b.LearnedFrom) : null,
                usable.Any(b => b.Shortened),
                minHistory > TimeSpan.Zero && minHistory < rule.AnomalyMinHistory ? AlertDuration.Format(minHistory) : null));
    }

    /// <summary>What Viewers see instead of a delivery error (which can echo a channel's URL).</summary>
    internal const string DeliveryFailed = "Delivery failed.";

    /// <summary>The rule's delivery error as Viewers see it: whether every channel failed, or only some (as in history).</summary>
    private static string ViewerDeliveryError(AlertRule rule)
    {
        var failed = rule.ChannelStates.Count(l => l.NotificationError is not null);
        return failed > 0 && failed < rule.ChannelStates.Count ? SomeDeliveriesFailed : DeliveryFailed;
    }

    /// <summary>What Viewers see when some of a rule's channels failed.</summary>
    internal const string SomeDeliveriesFailed = "Delivery failed for some channels.";

    // A group (not tracked) as the rule's caller sees it: one restricted, nothing from before the rule read through its scope.
    private static AlertGroupDto ToDto(AlertGroupState group, AlertView view)
    {
        if (view.Scope is not null)
        {
            AlertScopes.ShowOnly(group, view.Rule.RunScopeSince);
        }

        return new(
            group.Id,
            group.Name,
            JsonElement.Parse(group.Values),
            group.Status == AlertStatus.Firing ? "firing" : "ok",
            group.LastValue,
            group.LastSeenAt,
            group.FiringSince,
            group.LastNotifiedAt,
            group.Muted,
            group.LastExpected);
    }

    private static AlertHistoryDto ToDto(AlertHistoryEntry entry, bool editor) => new(
        entry.Id,
        entry.At,
        entry.Kind.ToString().ToLower(CultureInfo.InvariantCulture),
        entry.Value,
        entry.Delivery.ToString().ToLower(CultureInfo.InvariantCulture),
        editor || entry.Detail is null || entry.Delivery is not (AlertDelivery.Failed or AlertDelivery.Sent) ? entry.Detail
            : entry.Delivery == AlertDelivery.Failed ? DeliveryFailed : SomeDeliveriesFailed,
        entry.GroupId,
        entry.GroupName);

    public sealed record MuteRequest(bool Muted);

    /// <param name="Window">The rule's window: 1m to 1h.</param>
    /// <param name="Group">The group to show (an id from the response's <c>groups</c>); default the one with the most history.</param>
    /// <param name="Days">How many days to show: 1 to 7 (default 3).</param>
    public sealed record AnomalyPreviewRequest(
        string? Query, string? Window, AlertAnomalyInput? Anomaly, int[]? SignalIds = null, string? Group = null, int? Days = null);

    /// <param name="ChannelIds">The channels notified (see <c>GET /api/alerts/channels</c>).</param>
    /// <param name="SignalIds">The signals narrowing the query (OR within a group, AND across groups).</param>
    /// <param name="Kind"><c>query</c>, or <c>errorGroups</c> (new or regressed error groups; no query, condition, window or signals).</param>
    /// <param name="Service">An error-group rule's service; null for any (and for a query rule).</param>
    /// <param name="Environment">An error-group rule's environment; null for any (and for a query rule).</param>
    /// <param name="Anomaly">An anomaly rule's settings and baseline state; null for a threshold rule.</param>
    /// <param name="RunAs">
    /// Who the rule reads as (#181): the user who last saved it, as saving it makes it read as the one who saves. Null when
    /// it reads everything (saved with sign-in off, or before access policies), when that user is gone, and for Viewers.
    /// </param>
    public sealed record AlertRuleDto(
        int Id,
        string Title,
        string Query,
        string Operator,
        double Threshold,
        string Window,
        string Interval,
        string SuppressFor,
        bool Muted,
        int[] ChannelIds,
        int[] SignalIds,
        AlertStateDto State,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        string Kind = "query",
        string? Service = null,
        string? Environment = null,
        AlertAnomalyDto? Anomaly = null,
        string? RunAs = null);

    /// <param name="Direction"><c>both</c>, <c>above</c> or <c>below</c>.</param>
    /// <param name="MinHistory">How much history its baseline needs before it fires (<c>14d</c>).</param>
    public sealed record AlertAnomalyDto(double Sensitivity, string Direction, string MinHistory, double MinDeviation, AnomalyBaselineDto Baseline);

    /// <param name="Status">
    /// <c>pending</c> (not learned yet, or not since the query, window or signals changed), <c>learning</c> (too little
    /// history: no series can fire yet), <c>ready</c> (at least one series can fire), <c>none</c> (no history to learn from) or
    /// <c>error</c> (the last refresh failed and there are no baselines).
    /// </param>
    /// <param name="RefreshedAt">When the baseline job last learned (or tried to learn) the rule's baselines.</param>
    /// <param name="Error">Why the last refresh failed; null if it succeeded.</param>
    /// <param name="Series">Baselines learned: one, or one per group (at most <c>Alerts:MaxGroupsPerRule</c>).</param>
    /// <param name="Ready">Of those, how many have enough history to fire.</param>
    /// <param name="ReadyAt">While learning: when the first will have enough history.</param>
    /// <param name="LearnedFrom">
    /// The latest start of what the baselines were learned from (the least history any was learned from); null if none.
    /// </param>
    /// <param name="Shortened">
    /// A series had more history than <c>Alerts:Anomaly:MaxRows</c> rows: its oldest was left out (it is ready only if at
    /// least two weeks, or the least history, were read).
    /// </param>
    /// <param name="Needs">
    /// The least history its baselines need now, where that is less than the rule's <c>MinHistory</c>: no more can be read
    /// (<c>Query:MaxRange</c>, or <c>Storage:Archive:After</c> for a rule read under access policies, which leave archived
    /// data out). Null where it needs all of it.
    /// </param>
    public sealed record AnomalyBaselineDto(
        string Status, DateTimeOffset? RefreshedAt, string? Error, int Series, int Ready, DateTimeOffset? ReadyAt, DateTimeOffset? LearnedFrom, bool Shortened, string? Needs);

    /// <param name="Status"><c>ok</c> or <c>firing</c> (a grouped rule: firing while any group is).</param>
    /// <param name="LastValue">A grouped rule: the value of the group furthest past the threshold.</param>
    /// <param name="Groups">A grouped rule's groups in brief; null for an ungrouped rule.</param>
    /// <param name="LastExpected">An ungrouped anomaly rule: what its baseline expected at the last evaluation (null while learning).</param>
    public sealed record AlertStateDto(
        string Status,
        DateTimeOffset? LastEvaluatedAt,
        double? LastValue,
        string? LastError,
        DateTimeOffset? FiringSince,
        DateTimeOffset? LastNotifiedAt,
        string? NotificationError,
        AlertGroupsDto? Groups = null,
        double? LastExpected = null);

    /// <param name="Count">Groups tracked (at most twice <c>Alerts:MaxGroupsPerRule</c>).</param>
    /// <param name="Capped">
    /// The last evaluation returned more groups than <c>Alerts:MaxGroupsPerRule</c>, or had more new ones than the rule can keep.
    /// </param>
    public sealed record AlertGroupsDto(int Count, int Firing, bool Capped);

    /// <param name="Id">Stable for the group's key (a hash of its key columns and values).</param>
    /// <param name="Name">The group in words: <c>@Service = checkout</c>; a missing value reads <c>(none)</c>.</param>
    /// <param name="Values">The key: column name → value (null when missing).</param>
    /// <param name="Status"><c>ok</c> or <c>firing</c>.</param>
    /// <param name="LastSeenAt">The last evaluation whose results had this group.</param>
    public sealed record AlertGroupDto(
        string Id,
        string Name,
        JsonElement Values,
        string Status,
        double? LastValue,
        DateTimeOffset LastSeenAt,
        DateTimeOffset? FiringSince,
        DateTimeOffset? LastNotifiedAt,
        bool Muted,
        double? LastExpected = null);

    /// <param name="Kind"><c>fired</c>, <c>reminder</c>, <c>resolved</c>, <c>error</c>, <c>test</c>, <c>capped</c> or <c>removed</c>.</param>
    /// <param name="Delivery"><c>none</c>, <c>sent</c>, <c>failed</c>, <c>muted</c> or <c>suppressed</c>.</param>
    /// <param name="GroupId">The group of a grouped rule the entry is about; null for the rule as a whole.</param>
    /// <param name="GroupName">That group in words.</param>
    public sealed record AlertHistoryDto(
        long Id, DateTimeOffset At, string Kind, double? Value, string Delivery, string? Detail, string? GroupId = null, string? GroupName = null);
}
