using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using TellTail.Alerts;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;

namespace TellTail.Server;

/// <summary>
/// Alert rules: <c>/api/alerts</c>. Viewers read rules, state and history; Editors create, edit, mute, delete and
/// test-send. Webhook URL, secret and delivery errors are only shown to Editors (they often carry credentials).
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

    private static async Task<IResult> Create(AlertRuleInput request, AlertRuleService rules, IAuditLog audit, CancellationToken cancellationToken)
    {
        var (rule, errors) = await rules.CreateAsync(request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        await audit.RecordAsync(AuditActions.AlertCreate, Target(rule!), $"Query: {rule!.Query}", cancellationToken: cancellationToken);
        return TypedResults.Created($"/api/alerts/{rule.Id}", ToDto(rule, editor: true));
    }

    private static async Task<IResult> Update(
        int id, AlertRuleInput request, AlertRuleService rules, IAuditLog audit, CancellationToken cancellationToken)
    {
        var before = await rules.GetAsync(id, cancellationToken);
        var (rule, errors) = await rules.UpdateAsync(id, request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (rule is null || before is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AlertUpdate, Target(rule), Changes(before, rule), cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(rule, editor: true));
    }

    private static async Task<IResult> Mute(int id, MuteRequest request, AlertRuleService rules, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await rules.SetMutedAsync(id, request.Muted, cancellationToken) is not { } rule)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(request.Muted ? AuditActions.AlertMute : AuditActions.AlertUnmute, Target(rule), cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(rule, editor: true));
    }

    private static async Task<IResult> Delete(int id, AlertRuleService rules, IAuditLog audit, CancellationToken cancellationToken)
    {
        var rule = await rules.GetAsync(id, cancellationToken);
        if (rule is null || !await rules.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.AlertDelete, Target(rule), cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    private static AuditTarget Target(AlertRule rule) =>
        new(AuditTargets.Alert, rule.Id.ToString(CultureInfo.InvariantCulture), rule.Title);

    /// <summary>Names of the changed settings; never the webhook URL or secret themselves (they often carry credentials).</summary>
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
            ("webhook URL", before.WebhookUrl != after.WebhookUrl),
            ("webhook secret", before.WebhookSecret != after.WebhookSecret),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        return changed.Count == 0 ? "No change" : $"Changed {string.Join(", ", changed)}";
    }

    /// <summary>Sends a test notification with the saved settings; 400 if the rule has no notifier set up.</summary>
    private static async Task<IResult> Test(
        int id, AlertRuleService rules, AlertRunner runner, AlertNotifications notifications, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await rules.GetAsync(id, cancellationToken) is not { } rule)
        {
            return TypedResults.NotFound();
        }

        if (!notifications.AnyConfigured(rule))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["webhookUrl"] = ["Add a webhook URL and save first."] });
        }

        if (await runner.TestAsync(id, cancellationToken) is not { } entry)
        {
            return TypedResults.NotFound();
        }

        // The delivery outcome only: the detail can echo the receiver's URL.
        await audit.RecordAsync(
            AuditActions.AlertTest,
            Target(rule),
            $"Test notification: {entry.Delivery.ToString().ToLower(CultureInfo.InvariantCulture)}",
            entry.Delivery == AlertDelivery.Failed ? AuditOutcome.Failure : AuditOutcome.Success,
            cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(entry, editor: true));
    }

    private static IResult Invalid(AlertRuleErrors errors) =>
        TypedResults.ValidationProblem(
            errors.Errors,
            title: "Invalid alert rule",
            extensions: errors.QuerySpan is { } span
                ? new Dictionary<string, object?> { ["position"] = span.Start, ["length"] = span.Length }
                : null);

    private static async Task<bool> IsEditor(IAuthorizationService authorization, ClaimsPrincipal user) =>
        (await authorization.AuthorizeAsync(user, UserAuthentication.EditorPolicy)).Succeeded;

    private static AlertRuleDto ToDto(AlertRule rule, bool editor) => new(
        rule.Id,
        rule.Title,
        rule.Query,
        AlertCondition.Symbol(rule.Operator),
        rule.Threshold,
        AlertDuration.Format(rule.Window),
        AlertDuration.Format(rule.Interval),
        AlertDuration.Format(rule.SuppressFor),
        rule.Muted,
        rule.WebhookUrl is not null,
        editor ? rule.WebhookUrl : null,
        editor ? rule.WebhookSecret : null,
        new AlertStateDto(
            rule.Status == AlertStatus.Firing ? "firing" : "ok",
            rule.LastEvaluatedAt,
            rule.LastValue,
            rule.LastError,
            rule.FiringSince,
            rule.LastNotifiedAt,
            editor || rule.NotificationError is null ? rule.NotificationError : DeliveryFailed),
        rule.CreatedAt,
        rule.UpdatedAt);

    /// <summary>What Viewers see instead of a delivery error (which can name the receiver or echo its URL).</summary>
    private const string DeliveryFailed = "Delivery failed.";

    private static AlertHistoryDto ToDto(AlertHistoryEntry entry, bool editor) => new(
        entry.Id,
        entry.At,
        entry.Kind.ToString().ToLower(CultureInfo.InvariantCulture),
        entry.Value,
        entry.Delivery.ToString().ToLower(CultureInfo.InvariantCulture),
        editor || entry.Delivery != AlertDelivery.Failed ? entry.Detail : DeliveryFailed);

    public sealed record MuteRequest(bool Muted);

    /// <param name="WebhookUrl">Null for Viewers (see <c>HasWebhook</c>).</param>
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
        bool HasWebhook,
        string? WebhookUrl,
        string? WebhookSecret,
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
