namespace TellTail.Alerts.Paging;

/// <summary>
/// The key paging channels deduplicate a rule's (or a group's) alert by: <c>telltail-rule-{rule id}</c>, with
/// <c>-group-{group id}</c> for a group of a grouped rule. Both ids are stored, so the key is the same on every node and
/// after restarts: a trigger with it updates the open alert, a resolve closes it. A test gets a key of its own.
/// </summary>
public static class AlertDedupKey
{
    public static string For(AlertNotification notification) => notification switch
    {
        { Kind: AlertNotificationKind.Test } => $"telltail-test-{Guid.CreateVersion7():N}",
        { Group: { } group } => $"telltail-rule-{notification.Rule.Id}-group-{group.Id}",
        _ => $"telltail-rule-{notification.Rule.Id}",
    };
}
