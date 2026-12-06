using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Alerts.Email;
using TellTail.Alerts.Webhooks;
using TellTail.Data;
using TellTail.Data.Alerts;

namespace TellTail.Alerts;

/// <summary>
/// A channel as submitted for create or update: name and kind always; <c>Url</c> for webhook, Slack and Teams;
/// optional <c>Secret</c> for webhook; <c>Recipients</c> (comma or line separated) for email; <c>PluginInstanceId</c> (a
/// plugin instance with the notifier capability) for plugin.
/// </summary>
public sealed record NotificationChannelInput(string? Name, string? Kind, string? Url, string? Secret, string? Recipients, int? PluginInstanceId = null);

/// <summary>Validates, stores and lists notification channels.</summary>
public sealed class NotificationChannelService(
    MetadataDbContext db,
    AlertHttpSender http,
    AlertNotifications notifications,
    IOptions<AlertOptions> options,
    TimeProvider time,
    IPluginNotifierCheck? plugins = null)
{
    /// <summary>Channel kinds as the API names them.</summary>
    public static string KindName(ChannelKind kind) => kind.ToString().ToLowerInvariant();

    public static ChannelKind? ParseKind(string? text) =>
        Enum.TryParse<ChannelKind>(text?.Trim(), ignoreCase: true, out var kind) && Enum.IsDefined(kind) && !int.TryParse(text, out _) ? kind : null;

    /// <summary>With the rules that use each; by name, ignoring case.</summary>
    public async Task<IReadOnlyList<NotificationChannel>> ListAsync(CancellationToken cancellationToken = default) =>
        [.. (await db.NotificationChannels.AsNoTracking().Include(c => c.Rules).ToListAsync(cancellationToken))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id)];

    public Task<NotificationChannel?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        db.NotificationChannels.AsNoTracking().Include(c => c.Rules).SingleOrDefaultAsync(c => c.Id == id, cancellationToken);

    public async Task<(NotificationChannel? Channel, IReadOnlyDictionary<string, string[]>? Errors)> CreateAsync(
        NotificationChannelInput input, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var channel = new NotificationChannel { Name = "", CreatedAt = now, UpdatedAt = now };
        if (await ApplyAsync(input, channel, cancellationToken) is { } errors)
        {
            return (null, errors);
        }

        db.NotificationChannels.Add(channel);
        await db.SaveChangesAsync(cancellationToken);
        return (channel, null);
    }

    /// <summary>
    /// The channel as read for this update (for the audit entry) and as saved, or the field errors; all null if it
    /// doesn't exist. Runs in the caller's transaction if one is open.
    /// </summary>
    public async Task<(NotificationChannel? Before, NotificationChannel? Channel, IReadOnlyDictionary<string, string[]>? Errors)> UpdateAsync(
        int id, NotificationChannelInput input, CancellationToken cancellationToken = default)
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
            CreatedAt = channel.CreatedAt,
            UpdatedAt = channel.UpdatedAt,
        };
        var (kind, url, recipients, plugin) = (channel.Kind, channel.Url, channel.Recipients, channel.PluginInstanceId);
        if (await ApplyAsync(input, channel, cancellationToken) is { } errors)
        {
            return (null, null, errors);
        }

        channel.UpdatedAt = time.GetUtcNow();
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.SaveChangesAsync(cancellationToken);
        if (channel.Kind != kind || channel.Url != url || channel.Recipients != recipients || channel.PluginInstanceId != plugin)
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

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return (before, channel, null);
    }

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

    private async Task<Dictionary<string, string[]>?> ApplyAsync(NotificationChannelInput input, NotificationChannel channel, CancellationToken cancellationToken)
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
            errors["kind"] = ["Choose webhook, email, slack, teams or plugin."];
        }

        string? url = null, secret = null, recipients = null;
        int? pluginInstanceId = null;
        if (kind is ChannelKind.Webhook or ChannelKind.Slack or ChannelKind.Teams)
        {
            url = input.Url?.Trim() ?? "";
            if (http.Validate(url, NotificationChannel.MaxUrlLength) is { } urlError)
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
        return null;
    }
}
