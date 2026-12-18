using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using TellTail.Alerts;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;

namespace TellTail.Server;

/// <summary>
/// Notification channels, shared by alert rules: <c>/api/alerts/channels</c>. Viewers see names and kinds; Editors
/// also see and change the URL, secret, recipients and other settings (URLs of Slack and Teams webhooks are
/// credentials), set the token of the paging and issue kinds (write-only: only whether one is saved is returned),
/// test-send and delete unused channels. Under an access policy (#181), a channel lists only the rules the caller may see,
/// and an Editor changes or deletes only a channel whose rules they all see (<see cref="AlertAccess.MayChangeChannelAsync"/>).
/// </summary>
public static class AlertChannelEndpoints
{
    public static RouteGroupBuilder MapAlertChannelEndpoints(this RouteGroupBuilder alerts)
    {
        var channels = alerts.MapGroup("/channels").WithDataAccess(DataAccess.None);
        channels.MapGet("", List).WithName("ListAlertChannels");

        var manage = channels.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateAlertChannel");
        manage.MapPut("/{id:int}", Update).WithName("UpdateAlertChannel");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteAlertChannel");
        manage.MapPost("/{id:int}/test", Test).WithName("TestAlertChannel");
        return alerts;
    }

    private static async Task<IResult> List(
        NotificationChannelService channels, AlertAccess access, IAuthorizationService authorization, ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var editor = (await authorization.AuthorizeAsync(user, UserAuthentication.EditorPolicy)).Succeeded;
        var visible = await access.VisibleIdsAsync(cancellationToken);
        return TypedResults.Ok((await channels.ListAsync(cancellationToken)).Select(c => ToDto(c, editor, visible)));
    }

    private static async Task<IResult> Create(
        NotificationChannelInput request, NotificationChannelService channels, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (channel, errors) = await channels.CreateAsync(request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        await audit.RecordAsync(AuditActions.ChannelCreate, Target(channel!), $"Kind: {NotificationChannelService.KindName(channel!.Kind)}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/alerts/channels/{channel.Id}", ToDto(channel, editor: true));
    }

    private static async Task<IResult> Update(
        int id, NotificationChannelInput request, NotificationChannelService channels, AlertAccess access, IAuditLog audit, MetadataDbContext db,
        CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await access.MayChangeChannelAsync(id, cancellationToken))
        {
            return AccessControl.Denied(AlertAccess.ChannelDenied);
        }

        var (before, channel, errors) = await channels.UpdateAsync(id, request, await access.ChangedByAsync(cancellationToken), cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (channel is null || before is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.ChannelUpdate, Target(channel), Changes(before, channel), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(channel, editor: true));
    }

    /// <summary>409 with the rules that use it if any do.</summary>
    private static async Task<IResult> Delete(
        int id, NotificationChannelService channels, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await access.MayChangeChannelAsync(id, cancellationToken))
        {
            return AccessControl.Denied(AlertAccess.ChannelDenied);
        }

        var channel = await channels.GetAsync(id, cancellationToken);
        if (channel is not null && await ReportService.TitlesAsync(db, r => r.Channels.Any(c => c.Id == id), cancellationToken) is { Count: > 0 } reports)
        {
            return ReportService.InUse("channel", reports);
        }

        if (channel is null || await channels.DeleteAsync(id, cancellationToken) is not { } result)
        {
            return TypedResults.NotFound();
        }

        if (!result.Deleted)
        {
            // Picked up meanwhile, by a rule or by a report.
            if (result.UsedBy.Count == 0 && await ReportService.TitlesAsync(db, r => r.Channels.Any(c => c.Id == id), cancellationToken) is { Count: > 0 } since)
            {
                return ReportService.InUse("channel", since);
            }

            var usedBy = result.UsedBy.Count > 0 ? $": {string.Join(", ", result.UsedBy)}" : "";
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: $"Rules still notify this channel{usedBy}. Remove it from them first.");
        }

        await audit.RecordAsync(AuditActions.ChannelDelete, Target(channel), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>Sends a test notification to the saved channel.</summary>
    private static async Task<IResult> Test(int id, NotificationChannelService channels, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (await channels.GetAsync(id, cancellationToken) is not { } channel)
        {
            return TypedResults.NotFound();
        }

        var (delivery, error) = await channels.TestAsync(channel, cancellationToken);
        var delivered = delivery == AlertDelivery.Sent;

        // The outcome only: the error can echo the channel's URL.
        await audit.RecordAsync(
            AuditActions.ChannelTest,
            Target(channel),
            $"Test notification: {(delivered ? "sent" : "failed")}",
            delivered ? AuditOutcome.Success : AuditOutcome.Failure,
            cancellationToken: cancellationToken);
        return TypedResults.Ok(new ChannelTestDto(delivered, error));
    }

    private static AuditTarget Target(NotificationChannel channel) =>
        new(AuditTargets.Channel, channel.Id.ToString(CultureInfo.InvariantCulture), channel.Name);

    /// <summary>Names of the changed settings; never their values (URLs and secrets carry credentials).</summary>
    private static string Changes(NotificationChannel before, NotificationChannel after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("name", before.Name != after.Name),
            ("kind", before.Kind != after.Kind),
            ("URL", before.Url != after.Url),
            ("secret", before.Secret != after.Secret),
            ("recipients", before.Recipients != after.Recipients),
            ("plugin instance", before.PluginInstanceId != after.PluginInstanceId),
            ("token", before.Token != after.Token),
            (after.Kind == ChannelKind.Opsgenie ? "priority" : "severity", before.Severity != after.Severity),
            (after.Kind == ChannelKind.GitHub ? "repository" : "project", before.Project != after.Project),
            ("issue type", before.IssueType != after.IssueType),
            ("labels", before.Labels != after.Labels),
            ("username", before.Username != after.Username),
            ("title template", before.TitleTemplate != after.TitleTemplate),
            ("body template", before.BodyTemplate != after.BodyTemplate),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        return changed.Count == 0 ? "No change" : $"Changed {string.Join(", ", changed)}";
    }

    private static IResult Invalid(IReadOnlyDictionary<string, string[]> errors) =>
        TypedResults.ValidationProblem(errors, title: "Invalid channel");

    // visible: the rules the caller may see (null: all), the only ones listed.
    private static ChannelDto ToDto(NotificationChannel channel, bool editor, IReadOnlySet<int>? visible = null) => new(
        channel.Id,
        channel.Name,
        NotificationChannelService.KindName(channel.Kind),
        editor ? channel.Url : null,
        editor ? channel.Secret : null,
        editor ? channel.Recipients : null,
        editor ? channel.PluginInstanceId : null,
        editor ? channel.Token is not null : null,
        editor ? channel.Severity : null,
        editor ? channel.Project : null,
        editor ? channel.IssueType : null,
        editor ? channel.Labels : null,
        editor ? channel.Username : null,
        editor ? channel.TitleTemplate : null,
        editor ? channel.BodyTemplate : null,
        editor ? NotificationChannelService.MissingSecret(channel) : null,
        [.. channel.Rules.Select(r => r.Id).Where(id => visible?.Contains(id) != false).Order()],
        channel.CreatedAt,
        channel.UpdatedAt);

    /// <param name="Kind">
    /// <c>webhook</c>, <c>email</c>, <c>slack</c>, <c>teams</c>, <c>plugin</c>, <c>pagerduty</c>, <c>opsgenie</c>,
    /// <c>github</c> or <c>jira</c>.
    /// </param>
    /// <param name="Url">Webhook, Slack, Teams; the API address of the paging and issue kinds (null: the default); null for Viewers.</param>
    /// <param name="Secret">Webhook signing secret; null for Viewers.</param>
    /// <param name="Recipients">Email, comma-separated; null for Viewers.</param>
    /// <param name="PluginInstanceId">Plugin: the plugin instance that delivers; null for Viewers.</param>
    /// <param name="HasToken">Whether a token is saved (paging and issue kinds; the token is never returned); null for Viewers.</param>
    /// <param name="Severity">PagerDuty severity or Opsgenie priority; null for Viewers.</param>
    /// <param name="Project">GitHub repository (<c>owner/repo</c>) or Jira project key; null for Viewers.</param>
    /// <param name="IssueType">Jira issue type; null for Viewers.</param>
    /// <param name="Labels">GitHub and Jira labels, comma-separated; null for Viewers.</param>
    /// <param name="Username">Jira account email (basic authentication); null for Viewers.</param>
    /// <param name="TitleTemplate">Paging and issue kinds; null for the default (and for Viewers).</param>
    /// <param name="BodyTemplate">Paging and issue kinds; null for the default (and for Viewers).</param>
    /// <param name="NeedsSecret">
    /// The secret the channel still needs before it can deliver (<c>url</c> or <c>token</c>): imported from a template,
    /// which never carries secrets; null if none (and for Viewers).
    /// </param>
    /// <param name="RuleIds">Rules that notify this channel (of those the caller may see, under an access policy).</param>
    public sealed record ChannelDto(
        int Id,
        string Name,
        string Kind,
        string? Url,
        string? Secret,
        string? Recipients,
        int? PluginInstanceId,
        bool? HasToken,
        string? Severity,
        string? Project,
        string? IssueType,
        string? Labels,
        string? Username,
        string? TitleTemplate,
        string? BodyTemplate,
        string? NeedsSecret,
        int[] RuleIds,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    /// <param name="Error">Why it failed (Editors only reach this endpoint).</param>
    public sealed record ChannelTestDto(bool Delivered, string? Error);
}
