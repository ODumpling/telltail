using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using TellTail.Alerts;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;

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

        var manage = alerts.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateAlert");
        manage.MapPut("/{id:int}", Update).WithName("UpdateAlert");
        manage.MapPut("/{id:int}/muted", Mute).WithName("MuteAlert");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteAlert");
        manage.MapPost("/{id:int}/test", Test).WithName("TestAlert");
        alerts.MapAlertChannelEndpoints();
        return api;
    }

    private static async Task<IResult> List(
        AlertRuleService rules, IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var editor = await IsEditor(authorization, user);
        return TypedResults.Ok((await rules.ListAsync(cancellationToken)).Select(r => ToDto(r, editor)));
    }

    private static async Task<IResult> Get(
        int id, AlertRuleService rules, IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        await rules.GetAsync(id, cancellationToken) is { } rule
            ? TypedResults.Ok(ToDto(rule, await IsEditor(authorization, user)))
            : TypedResults.NotFound();

    private static async Task<IResult> History(
        int id, AlertRuleService rules, int? limit, IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        if (await rules.GetAsync(id, cancellationToken) is null)
        {
            return TypedResults.NotFound();
        }

        var editor = await IsEditor(authorization, user);
        return TypedResults.Ok((await rules.HistoryAsync(id, limit ?? 50, cancellationToken)).Select(e => ToDto(e, editor)));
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
        await audit.RecordAsync(AuditActions.AlertCreate, Target(rule), $"Query: {rule.Query}{signals}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/alerts/{rule.Id}", ToDto(rule, editor: true));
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
        return TypedResults.Ok(ToDto(rule, editor: true));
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
        return TypedResults.Ok(ToDto(rule, editor: true));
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

    private static AlertRuleDto ToDto(AlertRule rule, bool editor)
    {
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
            editor || error is null ? error : ViewerDeliveryError(rule)),
        rule.CreatedAt,
        rule.UpdatedAt);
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

    private static AlertHistoryDto ToDto(AlertHistoryEntry entry, bool editor) => new(
        entry.Id,
        entry.At,
        entry.Kind.ToString().ToLower(CultureInfo.InvariantCulture),
        entry.Value,
        entry.Delivery.ToString().ToLower(CultureInfo.InvariantCulture),
        editor || entry.Detail is null || entry.Delivery is not (AlertDelivery.Failed or AlertDelivery.Sent) ? entry.Detail
            : entry.Delivery == AlertDelivery.Failed ? DeliveryFailed : SomeDeliveriesFailed);

    public sealed record MuteRequest(bool Muted);

    /// <param name="ChannelIds">The channels notified (see <c>GET /api/alerts/channels</c>).</param>
    /// <param name="SignalIds">The signals narrowing the query (OR within a group, AND across groups).</param>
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
        DateTimeOffset UpdatedAt);

    /// <param name="Status"><c>ok</c> or <c>firing</c>.</param>
    public sealed record AlertStateDto(
        string Status,
        DateTimeOffset? LastEvaluatedAt,
        double? LastValue,
        string? LastError,
        DateTimeOffset? FiringSince,
        DateTimeOffset? LastNotifiedAt,
        string? NotificationError);

    /// <param name="Kind"><c>fired</c>, <c>reminder</c>, <c>resolved</c>, <c>error</c> or <c>test</c>.</param>
    /// <param name="Delivery"><c>none</c>, <c>sent</c>, <c>failed</c>, <c>muted</c> or <c>suppressed</c>.</param>
    public sealed record AlertHistoryDto(long Id, DateTimeOffset At, string Kind, double? Value, string Delivery, string? Detail);
}
