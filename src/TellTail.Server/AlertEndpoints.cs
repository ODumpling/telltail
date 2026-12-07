using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using TellTail.Alerts;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;
using TellTail.Data.Computed;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Alert rules: <c>/api/alerts</c>. Viewers read rules, state and history; Editors create, edit, mute, delete and
/// test-send. Rules notify shared channels (<see cref="AlertChannelEndpoints"/>); delivery errors are only shown to
/// Editors (they can echo a channel's URL, which often carries credentials).
/// </summary>
public static class AlertEndpoints
{
    public static RouteGroupBuilder MapAlertEndpoints(this RouteGroupBuilder api)
    {
        var alerts = api.MapGroup("/alerts").RequireAuthorization(UserAuthentication.ViewerPolicy);
        alerts.MapGet("", List).WithName("ListAlerts");
        alerts.MapGet("/{id:int}", Get).WithName("GetAlert");
        alerts.MapGet("/{id:int}/history", History).WithName("GetAlertHistory");
        alerts.MapGet("/{id:int}/groups", Groups).WithName("ListAlertGroups");

        var manage = alerts.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateAlert");
        manage.MapPut("/{id:int}", Update).WithName("UpdateAlert");
        manage.MapPut("/{id:int}/muted", Mute).WithName("MuteAlert");
        manage.MapPut("/{id:int}/groups/{groupId}/muted", MuteGroup).WithName("MuteAlertGroup");
        manage.MapDelete("/{id:int}/groups/{groupId}", DeleteGroup).WithName("DeleteAlertGroup");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteAlert");
        manage.MapPost("/{id:int}/test", Test).WithName("TestAlert");
        alerts.MapAlertChannelEndpoints();
        return api;
    }

    private static async Task<IResult> List(
        AlertRuleService rules, IAuthorizationService authorization, ClaimsPrincipal user, MetadataDbContext db, CancellationToken cancellationToken)
    {
        var editor = await IsEditor(authorization, user);
        var counts = await rules.GroupCountsAsync(cancellationToken: cancellationToken);
        var computed = await db.LoadComputedFieldsAsync(cancellationToken);
        return TypedResults.Ok((await rules.ListAsync(cancellationToken)).Select(r => ToDto(r, editor, counts, computed)));
    }

    private static async Task<IResult> Get(
        int id, AlertRuleService rules, IAuthorizationService authorization, ClaimsPrincipal user, MetadataDbContext db, CancellationToken cancellationToken) =>
        await rules.GetAsync(id, cancellationToken) is { } rule
            ? TypedResults.Ok(ToDto(rule, await IsEditor(authorization, user), await rules.GroupCountsAsync(id, cancellationToken), await db.LoadComputedFieldsAsync(cancellationToken)))
            : TypedResults.NotFound();

    /// <summary>Newest first: <c>limit</c> entries (default 50, at most 200); <c>group</c>: only those about that group.</summary>
    private static async Task<IResult> History(
        int id, AlertRuleService rules, int? limit, string? group, IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (await rules.GetAsync(id, cancellationToken) is null)
        {
            return TypedResults.NotFound();
        }

        var editor = await IsEditor(authorization, user);
        return TypedResults.Ok((await rules.HistoryAsync(id, limit ?? 50, string.IsNullOrEmpty(group) ? null : group, cancellationToken)).Select(e => ToDto(e, editor)));
    }

    /// <summary>A grouped rule's groups with their state, firing first (none for an ungrouped rule).</summary>
    private static async Task<IResult> Groups(int id, AlertRuleService rules, CancellationToken cancellationToken)
    {
        if (await rules.GetAsync(id, cancellationToken) is null)
        {
            return TypedResults.NotFound();
        }

        return TypedResults.Ok((await rules.GroupsAsync(id, cancellationToken)).Select(ToDto));
    }

    private static async Task<IResult> MuteGroup(
        int id, string groupId, MuteRequest request, AlertRuleService rules, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await rules.GetAsync(id, cancellationToken) is not { } rule
            || await rules.SetGroupMutedAsync(id, groupId, request.Muted, cancellationToken) is not { } group)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            request.Muted ? AuditActions.AlertGroupMute : AuditActions.AlertGroupUnmute, Target(rule), $"Group: {group.Name}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(group));
    }

    /// <summary>
    /// Removes one group of a grouped rule (state, mute, deliveries; no resolve is sent): for a group that is gone for
    /// good but would never resolve, such as one firing on no events. It starts afresh if the results have it again.
    /// </summary>
    private static async Task<IResult> DeleteGroup(
        int id, string groupId, AlertRuleService rules, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await rules.GetAsync(id, cancellationToken) is not { } rule
            || await rules.DeleteGroupAsync(id, groupId, cancellationToken) is not { } group)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AlertGroupDelete, Target(rule), $"Group: {group.Name}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> Create(
        AlertRuleInput request, AlertRuleService rules, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (rule, errors) = await rules.CreateAsync(request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        var signals = rule!.Signals.Count > 0 ? $"; signals: {string.Join(", ", rule.Signals.Select(s => s.Title).Order())}" : "";
        var created = rule.Kind == AlertRuleKind.ErrorGroups ? "Error groups: " + ErrorGroupAlerts.Describe(rule) : $"Query: {rule.Query}{signals}";
        await audit.RecordAsync(AuditActions.AlertCreate, Target(rule), created, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/alerts/{rule.Id}", ToDto(rule, editor: true, await rules.GroupCountsAsync(rule.Id, cancellationToken), await db.LoadComputedFieldsAsync(cancellationToken)));
    }

    private static async Task<IResult> Update(
        int id, AlertRuleInput request, AlertRuleService rules, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (before, rule, errors) = await rules.UpdateAsync(id, request, cancellationToken);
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
        return TypedResults.Ok(ToDto(rule, editor: true, await rules.GroupCountsAsync(rule.Id, cancellationToken), await db.LoadComputedFieldsAsync(cancellationToken)));
    }

    private static async Task<IResult> Mute(
        int id, MuteRequest request, AlertRuleService rules, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await rules.SetMutedAsync(id, request.Muted, cancellationToken) is not { } rule)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(request.Muted ? AuditActions.AlertMute : AuditActions.AlertUnmute, Target(rule), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(rule, editor: true, await rules.GroupCountsAsync(rule.Id, cancellationToken), await db.LoadComputedFieldsAsync(cancellationToken)));
    }

    private static async Task<IResult> Delete(int id, AlertRuleService rules, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var rule = await rules.GetAsync(id, cancellationToken);
        if (rule is null || !await rules.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AlertDelete, Target(rule), cancellationToken: cancellationToken);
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
            ("condition", before.Operator != after.Operator || !before.Threshold.Equals(after.Threshold)),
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
        int id, AlertRuleService rules, AlertRunner runner, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await rules.GetAsync(id, cancellationToken) is not { } rule)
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

    private static AlertRuleDto ToDto(AlertRule rule, bool editor, IReadOnlyDictionary<int, (int Count, int Firing)> groupCounts, ComputedFields computed)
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
            groups),
        rule.CreatedAt,
        rule.UpdatedAt,
        rule.Kind == AlertRuleKind.ErrorGroups ? "errorGroups" : "query",
        rule.ErrorGroupService,
        rule.ErrorGroupEnvironment);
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

    private static AlertGroupDto ToDto(AlertGroupState group) => new(
        group.Id,
        group.Name,
        JsonElement.Parse(group.Values),
        group.Status == AlertStatus.Firing ? "firing" : "ok",
        group.LastValue,
        group.LastSeenAt,
        group.FiringSince,
        group.LastNotifiedAt,
        group.Muted);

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

    /// <param name="ChannelIds">The channels notified (see <c>GET /api/alerts/channels</c>).</param>
    /// <param name="SignalIds">The signals narrowing the query (OR within a group, AND across groups).</param>
    /// <param name="Kind"><c>query</c>, or <c>errorGroups</c> (new or regressed error groups; no query, condition, window or signals).</param>
    /// <param name="Service">An error-group rule's service; null for any (and for a query rule).</param>
    /// <param name="Environment">An error-group rule's environment; null for any (and for a query rule).</param>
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
        string? Environment = null);

    /// <param name="Status"><c>ok</c> or <c>firing</c> (a grouped rule: firing while any group is).</param>
    /// <param name="LastValue">A grouped rule: the value of the group furthest past the threshold.</param>
    /// <param name="Groups">A grouped rule's groups in brief; null for an ungrouped rule.</param>
    public sealed record AlertStateDto(
        string Status,
        DateTimeOffset? LastEvaluatedAt,
        double? LastValue,
        string? LastError,
        DateTimeOffset? FiringSince,
        DateTimeOffset? LastNotifiedAt,
        string? NotificationError,
        AlertGroupsDto? Groups = null);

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
        bool Muted);

    /// <param name="Kind"><c>fired</c>, <c>reminder</c>, <c>resolved</c>, <c>error</c>, <c>test</c>, <c>capped</c> or <c>removed</c>.</param>
    /// <param name="Delivery"><c>none</c>, <c>sent</c>, <c>failed</c>, <c>muted</c> or <c>suppressed</c>.</param>
    /// <param name="GroupId">The group of a grouped rule the entry is about; null for the rule as a whole.</param>
    /// <param name="GroupName">That group in words.</param>
    public sealed record AlertHistoryDto(
        long Id, DateTimeOffset At, string Kind, double? Value, string Delivery, string? Detail, string? GroupId = null, string? GroupName = null);
}
