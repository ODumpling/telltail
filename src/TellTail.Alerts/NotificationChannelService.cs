using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Alerts.Email;
using TellTail.Alerts.Issues;
using TellTail.Alerts.Paging;
using TellTail.Alerts.Webhooks;
using TellTail.Core.Net;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// A channel as submitted for create or update: name and kind always; <c>Url</c> for webhook, Slack and Teams;
/// optional <c>Secret</c> for webhook; <c>Recipients</c> (comma or line separated) for email; <c>PluginInstanceId</c> (a
/// plugin instance with the notifier capability) for plugin. The paging and issue kinds take <c>Token</c> (null keeps the
/// saved one of a channel of the same kind), <c>Url</c> (optional API address; Jira's site, required), <c>Severity</c>
/// (PagerDuty severity, Opsgenie priority), <c>Project</c> (GitHub <c>owner/repo</c>, Jira project key),
/// <c>IssueType</c> and <c>Username</c> (Jira), <c>Labels</c> (GitHub, Jira) and the templates.
/// </summary>
public sealed record NotificationChannelInput(
    string? Name,
    string? Kind,
    string? Url,
    string? Secret,
    string? Recipients,
    int? PluginInstanceId = null,
    string? Token = null,
    string? Severity = null,
    string? Project = null,
    string? IssueType = null,
    string? Labels = null,
    string? Username = null,
    string? TitleTemplate = null,
    string? BodyTemplate = null);

/// <summary>Validates, stores and lists notification channels.</summary>
public sealed partial class NotificationChannelService(
    MetadataDbContext db,
    AlertHttpSender http,
    AlertNotifications notifications,
    IOptions<AlertOptions> options,
    TimeProvider time,
    IPluginNotifierCheck? plugins = null)
{
    /// <summary>Channel kinds as the API names them.</summary>
    public static string KindName(ChannelKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>The kinds that page (trigger and resolve by a dedup key).</summary>
    public static bool IsPaging(ChannelKind kind) => kind is ChannelKind.PagerDuty or ChannelKind.Opsgenie;

    /// <summary>The kinds that open an issue per firing.</summary>
    public static bool IsIssue(ChannelKind kind) => kind is ChannelKind.GitHub or ChannelKind.Jira;

    /// <summary>The kinds with a token and templates.</summary>
    public static bool UsesToken(ChannelKind kind) => IsPaging(kind) || IsIssue(kind);

    public static ChannelKind? ParseKind(string? text) =>
        Enum.TryParse<ChannelKind>(text?.Trim(), ignoreCase: true, out var kind) && Enum.IsDefined(kind) && !int.TryParse(text, out _) ? kind : null;

    /// <summary>With the rules that use each; by name, ignoring case.</summary>
    public async Task<IReadOnlyList<NotificationChannel>> ListAsync(CancellationToken cancellationToken = default) =>
        [.. (await db.NotificationChannels.AsNoTracking().Include(c => c.Rules).ToListAsync(cancellationToken))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id)];

    public Task<NotificationChannel?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.NotificationChannels.AsNoTracking().Include(c => c.Rules).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    /// <summary>
    /// The secret a channel still needs before it can deliver (<c>url</c>: webhook, Slack, Teams, and Jira, whose site
    /// address can hold a key; <c>token</c>: the paging and issue kinds), or null. Only a template import saves a
    /// channel without it (see <see cref="CreateAsync(NotificationChannelInput, bool, CancellationToken)"/>); deliveries
    /// to it fail until an Editor enters it.
    /// </summary>
    public static string? MissingSecret(NotificationChannel channel) => channel.Kind switch
    {
        ChannelKind.Webhook or ChannelKind.Slack or ChannelKind.Teams or ChannelKind.Jira when string.IsNullOrEmpty(channel.Url) => "url",
        var kind when UsesToken(kind) && string.IsNullOrEmpty(channel.Token) => "token",
        _ => null,
    };

    public Task<(NotificationChannel? Channel, IReadOnlyDictionary<string, string[]>? Errors)> CreateAsync(
        NotificationChannelInput input, CancellationToken cancellationToken = default) => CreateAsync(input, secretsOptional: false, cancellationToken);

    /// <summary>
    /// <paramref name="secretsOptional"/> (template imports, which never carry secrets): a missing URL (webhook, Slack,
    /// Teams, Jira) or token (paging and issue kinds) is saved as missing instead of refused (<see cref="MissingSecret"/>).
    /// </summary>
    public async Task<(NotificationChannel? Channel, IReadOnlyDictionary<string, string[]>? Errors)> CreateAsync(
        NotificationChannelInput input, bool secretsOptional, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var channel = new NotificationChannel { Name = "", CreatedAt = now, UpdatedAt = now };
        if (await ApplyAsync(input, channel, secretsOptional, cancellationToken) is { } errors)
        {
            return (null, errors);
        }

        db.NotificationChannels.Add(channel);
        await db.SaveChangesAsync(cancellationToken);
        return (channel, null);
    }

    /// <summary>
    /// The channel as read for this update (for the audit entry) and as saved, or the field errors; all null if it
    /// doesn't exist. Runs in the caller's transaction if one is open. <paramref name="changedBy"/>: the user changing it
    /// when an access policy restricts them, recorded for the rules it notifies when it now delivers somewhere else
    /// (<see cref="AlertRuleChannel.ChangedByUserId"/>); null for anyone else, whose change clears that.
    /// </summary>
    public Task<(NotificationChannel? Before, NotificationChannel? Channel, IReadOnlyDictionary<string, string[]>? Errors)> UpdateAsync(
        int id, NotificationChannelInput input, AlertRunAs? changedBy = null, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, input, secretsOptional: false, changedBy, cancellationToken);

    /// <summary>As <see cref="UpdateAsync(int, NotificationChannelInput, AlertRunAs, CancellationToken)"/>; <paramref name="secretsOptional"/> as for create.</summary>
    public async Task<(NotificationChannel? Before, NotificationChannel? Channel, IReadOnlyDictionary<string, string[]>? Errors)> UpdateAsync(
        int id, NotificationChannelInput input, bool secretsOptional, AlertRunAs? changedBy = null, CancellationToken cancellationToken = default)
    {
        var channel = await db.NotificationChannels.Include(c => c.Rules).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (channel is null)
        {
            return (null, null, null);
        }

        var before = new NotificationChannel
        {
            Id = channel.Id,
            Name = channel.Name,
            Kind = channel.Kind,
            Url = channel.Url,
            Secret = channel.Secret,
            Recipients = channel.Recipients,
            PluginInstanceId = channel.PluginInstanceId,
            Token = channel.Token,
            Severity = channel.Severity,
            Project = channel.Project,
            IssueType = channel.IssueType,
            Labels = channel.Labels,
            Username = channel.Username,
            TitleTemplate = channel.TitleTemplate,
            BodyTemplate = channel.BodyTemplate,
            CreatedAt = channel.CreatedAt,
            UpdatedAt = channel.UpdatedAt,
        };
        if (await ApplyAsync(input, channel, secretsOptional, cancellationToken) is { } errors)
        {
            return (null, null, errors);
        }

        channel.UpdatedAt = time.GetUtcNow();
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.SaveChangesAsync(cancellationToken);
        if (NewReceiver(before, channel))
        {
            // A new receiver hasn't seen its rules' current firings: each rule notifies it afresh (and doesn't send it a
            // resolve it can't match). The new revision stops a delivery to the old receiver that is waiting to retry,
            // and keeps its outcome from being saved over this.
            await db.Set<AlertRuleChannel>().Where(l => l.ChannelId == id).ExecuteUpdateAsync(
                set => set
                    .SetProperty(l => l.FiringNotified, false)
                    .SetProperty(l => l.LastNotifiedAt, (DateTimeOffset?)null)
                    .SetProperty(l => l.NotificationError, (string?)null)
                    .SetProperty(l => l.Revision, l => l.Revision + 1),
                cancellationToken);
        }

        if (changedBy is null || NewReceiver(before, channel))
        {
            var (user, policies) = (changedBy?.UserId, changedBy?.Scope.PolicyKeys.ToList());
            await db.Set<AlertRuleChannel>().Where(l => l.ChannelId == id).ExecuteUpdateAsync(
                set => set.SetProperty(l => l.ChangedByUserId, user).SetProperty(l => l.ChangedUnderPolicies, policies), cancellationToken);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return (before, channel, null);
    }

    /// <summary>
    /// Whether <paramref name="after"/> delivers somewhere else than <paramref name="before"/>: another kind, URL (the
    /// service's own when none), recipients, plugin instance, repository or project, or (PagerDuty, Opsgenie) key, which
    /// picks the service or team.
    /// </summary>
    private static bool NewReceiver(NotificationChannel before, NotificationChannel after) =>
        before.Kind != after.Kind || ApiUrl(before.Kind, before.Url) != ApiUrl(after.Kind, after.Url) || before.Recipients != after.Recipients
        || before.PluginInstanceId != after.PluginInstanceId || before.Project != after.Project
        || (IsPaging(after.Kind) && before.Token != after.Token);

    /// <summary>
    /// Where a channel of <paramref name="kind"/> with <paramref name="url"/> sends to: the URL, or the service's own
    /// address when it has none (paging and GitHub channels); for the other kinds, the URL.
    /// </summary>
    public static string? ApiUrl(ChannelKind kind, string? url) => string.IsNullOrEmpty(url)
        ? kind switch
        {
            ChannelKind.PagerDuty => PagerDutyNotifier.DefaultUrl,
            ChannelKind.Opsgenie => OpsgenieNotifier.DefaultUrl,
            ChannelKind.GitHub => GitHubIssueNotifier.DefaultUrl,
            _ => url,
        }
        : url;

    /// <summary>
    /// Deletes an unused channel: <c>Deleted</c> false and <c>UsedBy</c> the rule titles if rules still use it;
    /// null if it doesn't exist.
    /// </summary>
    public async Task<(bool Deleted, IReadOnlyList<string> UsedBy)?> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var channel = await db.NotificationChannels.Include(c => c.Rules).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (channel is null)
        {
            return null;
        }

        if (channel.Rules.Count > 0)
        {
            return (false, [.. channel.Rules.Select(r => r.Title).Order(StringComparer.OrdinalIgnoreCase)]);
        }

        db.NotificationChannels.Remove(channel);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A rule picked it up meanwhile.
            return (false, []);
        }

        return (true, []);
    }

    /// <summary>Sends a test notification (for a made-up rule) to the channel as saved.</summary>
    public async Task<(AlertDelivery Delivery, string? Error)> TestAsync(NotificationChannel channel, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var rule = new AlertRule
        {
            Title = "Test from TellTail",
            Query = "",
            Operator = AlertOperator.GreaterThan,
            Threshold = 0,
            Window = TimeSpan.FromMinutes(5),
            Channels = [channel],
        };
        return await notifications.SendAsync(new AlertNotification(AlertNotificationKind.Test, rule, null, now, null), cancellationToken);
    }

    private async Task<Dictionary<string, string[]>?> ApplyAsync(
        NotificationChannelInput input, NotificationChannel channel, bool secretsOptional, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var name = input.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > NotificationChannel.MaxNameLength || name.Contains('\0'))
        {
            errors["name"] = [$"Enter a name of 1–{NotificationChannel.MaxNameLength} characters."];
        }

        var kind = ParseKind(input.Kind);
        if (kind is null)
        {
            errors["kind"] = ["Choose webhook, email, slack, teams, plugin, pagerduty, opsgenie, github or jira."];
        }

        string? url = null, secret = null, recipients = null;
        int? pluginInstanceId = null;
        if (kind is ChannelKind.Webhook or ChannelKind.Slack or ChannelKind.Teams)
        {
            url = input.Url?.Trim() ?? "";
            if (url.Length == 0 && secretsOptional)
            {
                url = null;
            }
            else if (http.Validate(url, NotificationChannel.MaxUrlLength) is { } urlError)
            {
                errors["url"] = [urlError];
            }
        }

        if (kind is ChannelKind.Webhook && !string.IsNullOrEmpty(input.Secret))
        {
            secret = input.Secret;
            if (secret.Length > NotificationChannel.MaxSecretLength || secret.Contains('\0'))
            {
                errors["secret"] = [$"Use at most {NotificationChannel.MaxSecretLength} characters."];
            }
        }

        if (kind is ChannelKind.Email)
        {
            if (!options.Value.Email.IsConfigured)
            {
                errors["kind"] = ["Email isn't set up on this server: set Alerts:Email:Host and Alerts:Email:From."];
            }

            var (addresses, recipientsError) = EmailNotifier.ParseRecipients(input.Recipients);
            recipients = string.Join(", ", addresses);
            if (recipientsError is not null || recipients.Length > NotificationChannel.MaxRecipientsLength)
            {
                errors["recipients"] = [recipientsError ?? $"Use at most {NotificationChannel.MaxRecipientsLength} characters."];
            }
        }

        if (kind is ChannelKind.Plugin)
        {
            pluginInstanceId = input.PluginInstanceId;
            var pluginError = plugins is null
                ? "Plugins aren't available on this server."
                : await plugins.CheckNotifierAsync(pluginInstanceId, cancellationToken);
            if (pluginError is not null)
            {
                errors["pluginInstanceId"] = [pluginError];
            }
        }

        if (kind is { } api && UsesToken(api))
        {
            // Optional except for Jira (the site): empty means the service's own address. A template import may leave
            // Jira's out (its address can hold a key): the channel is saved needing it (MissingSecret).
            url = input.Url?.Trim() is { Length: > 0 } entered ? entered.TrimEnd('/') : null;
            if (url is null && api == ChannelKind.Jira && !secretsOptional)
            {
                errors["url"] = ["Enter your Jira site's address, such as https://example.atlassian.net."];
            }
            else if (url is not null && (http.Validate(url, NotificationChannel.MaxUrlLength) ?? PlainHttp(url) ?? SignIn(url)) is { } urlError)
            {
                errors["url"] = [urlError];
            }
        }

        var settings = kind is { } k && UsesToken(k) ? Settings(input, channel, k, url, secretsOptional, errors) : new ChannelSettings();

        if (errors.Count > 0)
        {
            return errors;
        }

        channel.Name = name;
        channel.Kind = kind!.Value;
        channel.Url = url;
        channel.Secret = secret;
        channel.Recipients = recipients;
        channel.PluginInstanceId = pluginInstanceId;
        channel.Token = settings.Token;
        channel.Severity = settings.Severity;
        channel.Project = settings.Project;
        channel.IssueType = settings.IssueType;
        channel.Labels = settings.Labels;
        channel.Username = settings.Username;
        channel.TitleTemplate = settings.TitleTemplate;
        channel.BodyTemplate = settings.BodyTemplate;
        return null;
    }

    /// <summary>The settings of the paging and issue kinds.</summary>
    private sealed record ChannelSettings(
        string? Token = null,
        string? Severity = null,
        string? Project = null,
        string? IssueType = null,
        string? Labels = null,
        string? Username = null,
        string? TitleTemplate = null,
        string? BodyTemplate = null);

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex GitHubRepository();

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{0,99}$")]
    private static partial Regex JiraProjectKey();

    /// <summary>
    /// Null if a paging or issue channel's own <paramref name="url"/> (valid http(s)) may be used: https, or http to
    /// <c>localhost</c> or a loopback or private IP address, so the token doesn't cross the internet in the clear.
    /// </summary>
    private static string? PlainHttp(string url)
    {
        var uri = new Uri(url);
        return uri.Scheme == Uri.UriSchemeHttps
            || uri.IsLoopback
            || (IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) && OutboundAddressPolicy.IsLocalNetwork(ip))
            ? null
            : "Use an https:// URL (http:// only to localhost or a private IP address): the token is sent with each request.";
    }

    /// <summary>
    /// Null if a paging or issue channel's own <paramref name="url"/> (valid http(s)) holds no user name or password:
    /// these channels sign in with their token, and the URL isn't a secret (it is shown to Editors and exported).
    /// </summary>
    private static string? SignIn(string url) =>
        new Uri(url).UserInfo.Length == 0 ? null : "Leave the user name and password out of the URL: the channel signs in with its token.";

    /// <summary>The settings of a paging or issue channel, checked; errors go in <paramref name="errors"/>.</summary>
    private static ChannelSettings Settings(
        NotificationChannelInput input, NotificationChannel channel, ChannelKind kind, string? url, bool secretsOptional, Dictionary<string, string[]> errors)
    {
        // Write-only: left out (null), the saved token is kept, but only for the same kind sending to the same address:
        // changing where it goes takes the token again, so a channel's token can't be redirected to another server.
        var saved = channel.Id != 0 && channel.Kind == kind && ApiUrl(channel.Kind, channel.Url) == ApiUrl(kind, url);
        var token = input.Token is null && saved ? channel.Token : input.Token?.Trim();
        if (string.IsNullOrEmpty(token) && secretsOptional)
        {
            token = null;
        }
        else if (string.IsNullOrEmpty(token) && input.Token is null && channel.Id != 0 && channel.Kind == kind && !saved)
        {
            errors["token"] = ["Enter the token again: it is sent to the new address."];
        }
        else if (string.IsNullOrEmpty(token))
        {
            errors["token"] = [kind switch
            {
                ChannelKind.PagerDuty => "Enter the integration's routing key.",
                ChannelKind.Opsgenie => "Enter the API integration's key.",
                ChannelKind.GitHub => "Enter a token that can create issues in the repository.",
                _ => "Enter an API token (with the account email) or a personal access token.",
            }];
        }
        else if (token.Length > NotificationChannel.MaxTokenLength || token.Any(char.IsControl))
        {
            errors["token"] = [$"Use at most {NotificationChannel.MaxTokenLength} characters, without line breaks or control characters."];
        }

        string? severity = null;
        if (IsPaging(kind))
        {
            var allowed = kind == ChannelKind.PagerDuty ? PagerDutyNotifier.Severities : OpsgenieNotifier.Priorities;
            var entered = input.Severity?.Trim();
            severity = string.IsNullOrEmpty(entered) ? allowed[0] : allowed.FirstOrDefault(s => s.Equals(entered, StringComparison.OrdinalIgnoreCase));
            if (severity is null)
            {
                errors["severity"] = [$"Choose {string.Join(", ", allowed.Order(StringComparer.Ordinal).SkipLast(1))} or {allowed.Order(StringComparer.Ordinal).Last()}."];
            }
        }

        string? project = null, issueType = null, labels = null, username = null;
        if (kind == ChannelKind.GitHub)
        {
            project = input.Project?.Trim();
            if (project is null || !GitHubRepository().IsMatch(project) || project.Split('/')[1] is "." or "..")
            {
                errors["project"] = ["Enter the repository as owner/name."];
            }
        }

        if (kind == ChannelKind.Jira)
        {
            project = input.Project?.Trim().ToUpperInvariant();
            if (project is null || !JiraProjectKey().IsMatch(project))
            {
                errors["project"] = ["Enter the project key, such as OPS."];
            }

            issueType = input.IssueType?.Trim() is { Length: > 0 } type ? type : JiraNotifier.DefaultIssueType;
            if (issueType.Length > NotificationChannel.MaxIssueTypeLength || issueType.Any(char.IsControl))
            {
                errors["issueType"] = [$"Use at most {NotificationChannel.MaxIssueTypeLength} characters on one line."];
            }

            username = input.Username?.Trim() is { Length: > 0 } user ? user : null;
            if (username is not null && (username.Length > NotificationChannel.MaxUsernameLength || username.Any(char.IsControl) || username.Contains(':')))
            {
                errors["username"] = [$"Enter the account's email (at most {NotificationChannel.MaxUsernameLength} characters), or leave it empty for a personal access token."];
            }
        }

        if (IsIssue(kind))
        {
            var list = IssueNotifier.Labels(input.Labels);
            labels = list.Length == 0 ? null : string.Join(", ", list);
            if (list.Length > MaxLabels || labels?.Length > NotificationChannel.MaxLabelsLength || list.Any(l => l.Length > MaxLabelLength || l.Any(char.IsControl) || (kind == ChannelKind.Jira && l.Any(char.IsWhiteSpace))))
            {
                errors["labels"] = [kind == ChannelKind.Jira
                    ? $"Use at most {MaxLabels} labels of at most {MaxLabelLength} characters each ({NotificationChannel.MaxLabelsLength} in all), without spaces, separated by commas."
                    : $"Use at most {MaxLabels} labels of at most {MaxLabelLength} characters each ({NotificationChannel.MaxLabelsLength} in all), separated by commas."];
            }
        }

        var title = Template(input.TitleTemplate, "titleTemplate", NotificationChannel.MaxTitleTemplateLength, errors);
        var body = Template(input.BodyTemplate, "bodyTemplate", NotificationChannel.MaxBodyTemplateLength, errors);
        return new ChannelSettings(token, severity, project, issueType, labels, username, title, body);
    }

    /// <summary>Most labels a channel adds to issues, and the longest (GitHub's limit).</summary>
    public const int MaxLabels = 20;

    public const int MaxLabelLength = 50;

    /// <summary>A template as saved (null: the default), with lines ending in <c>\n</c>; errors go in <paramref name="errors"/>.</summary>
    private static string? Template(string? text, string field, int maxLength, Dictionary<string, string[]> errors)
    {
        var template = text?.ReplaceLineEndings("\n").Trim();
        if (string.IsNullOrEmpty(template))
        {
            return null;
        }

        if (template.Length > maxLength || template.Contains('\0'))
        {
            errors[field] = [$"Use at most {maxLength} characters."];
        }
        else if (AlertTemplate.Validate(template) is { } error)
        {
            errors[field] = [error];
        }

        return template;
    }
}
