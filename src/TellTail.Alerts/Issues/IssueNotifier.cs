namespace TellTail.Alerts.Issues;

/// <summary>What the issue kinds (GitHub, Jira) have in common.</summary>
public static class IssueNotifier
{
    /// <summary>
    /// Whether <paramref name="message"/> opens an issue: a firing (not a reminder: one issue per firing) or a test.
    /// Reminders and resolves aren't sent to issue channels: <see cref="NothingToSend"/>, so the rule's state moves on as
    /// for any channel, while the history and the rule's last notified time go by its other channels.
    /// </summary>
    public static bool Opens(AlertMessage message) =>
        message.Kind == AlertNotificationKind.Test || (message.Kind == AlertNotificationKind.Firing && !message.Notification.Reminder);

    /// <summary>The labels of a channel (comma-separated), trimmed, without empty ones.</summary>
    public static string[] Labels(string? labels) =>
        [.. (labels ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)];

    /// <summary>A delivery that sent nothing because the issue kinds don't send this notification.</summary>
    public static readonly DeliveryResult NothingToSend = new(0, null, NothingSent: true);
}
