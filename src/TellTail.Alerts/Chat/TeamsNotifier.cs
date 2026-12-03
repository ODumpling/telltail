using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Chat;

/// <summary>
/// Microsoft Teams channels: a message with one Adaptive Card, which both Teams incoming webhooks and workflow
/// ("When a Teams webhook request is received") webhooks accept.
/// </summary>
public sealed class TeamsNotifier(AlertHttpSender http) : IAlertNotifier
{
    public ChannelKind Kind => ChannelKind.Teams;

    public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, CancellationToken cancellationToken) =>
        http.PostJsonAsync(channel.Name, channel.Url ?? "", JsonSerializer.SerializeToUtf8Bytes(Payload(message)), null, cancellationToken);

    public static JsonObject Payload(AlertMessage m)
    {
        var facts = new JsonArray();
        if (m.Value is { } value)
        {
            facts.Add(Fact("Value", $"{m.ValueName} = {value}"));
        }

        facts.Add(Fact("Condition", m.Condition));
        facts.Add(Fact("Time", m.At));
        if (m.FiringSince is { } since && m.Kind != AlertNotificationKind.Test)
        {
            facts.Add(Fact("Firing since", since));
        }

        var card = new JsonObject
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["msteams"] = new JsonObject { ["width"] = "Full" },
            ["body"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "TextBlock",
                    ["text"] = $"{m.Status}: {m.Title}",
                    ["size"] = "Large",
                    ["weight"] = "Bolder",
                    ["color"] = m.Kind switch
                    {
                        AlertNotificationKind.Firing => "Attention",
                        AlertNotificationKind.Resolved => "Good",
                        _ => "Accent",
                    },
                    ["wrap"] = true,
                },
                new JsonObject { ["type"] = "FactSet", ["facts"] = facts },
                new JsonObject
                {
                    ["type"] = "TextBlock",
                    ["text"] = m.Query.Length == 0 ? "(all events)" : m.Query,
                    ["fontType"] = "Monospace",
                    ["isSubtle"] = true,
                    ["wrap"] = true,
                },
            },
        };
        if (m.Link is { } link)
        {
            card["actions"] = new JsonArray { new JsonObject { ["type"] = "Action.OpenUrl", ["title"] = "Open events", ["url"] = link } };
        }

        return new JsonObject
        {
            ["type"] = "message",
            ["summary"] = m.Summary,
            ["attachments"] = new JsonArray
            {
                new JsonObject { ["contentType"] = "application/vnd.microsoft.card.adaptive", ["content"] = card },
            },
        };
    }

    private static JsonObject Fact(string title, string value) => new() { ["title"] = title, ["value"] = value };
}
