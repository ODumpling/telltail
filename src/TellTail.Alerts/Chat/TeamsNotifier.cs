using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Chat;

/// <summary>
/// Microsoft Teams channels: a message with one Adaptive Card, which both Teams incoming webhooks and workflow
/// ("When a Teams webhook request is received") webhooks accept. Card text is markdown, so text from the rule is
/// escaped (<see cref="Escape"/>).
/// </summary>
public sealed class TeamsNotifier(AlertHttpSender http) : IAlertNotifier
{
    public ChannelKind Kind => ChannelKind.Teams;

    public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken) =>
        http.PostJsonAsync(
            channel.Name, channel.Url ?? "", JsonSerializer.SerializeToUtf8Bytes(Payload(message)), null, gate, cancellationToken,
            message.Notification.AttemptsFor(channel, http.MaxAttempts));

    public static JsonObject Payload(AlertMessage m)
    {
        var facts = new JsonArray();
        if (m.Group is { } group)
        {
            facts.Add(Fact("Group", Escape(group)));
        }

        if (m.Value is { } value)
        {
            facts.Add(Fact("Value", Escape($"{m.ValueName} = {value}")));
        }

        if (m.Expected is { } expected)
        {
            facts.Add(Fact("Expected", Escape($"{expected} (usual range {m.Band})")));
        }

        facts.Add(Fact("Condition", Escape(m.Condition)));
        facts.Add(Fact("Time", m.At));
        if (m.FiringSince is { } since && m.Kind != AlertNotificationKind.Test)
        {
            facts.Add(Fact("Firing since", since));
        }

        if (m.Signals is { } signals)
        {
            facts.Add(Fact("Signals", Escape(signals)));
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
                    ["text"] = $"{m.Status}: {Escape(m.Title)}",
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
                    ["text"] = m.Query.Length == 0 ? "(all events)" : Escape(m.Query),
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

    /// <summary>
    /// <paramref name="text"/> as literal Adaptive Card markdown: a backslash before each character that can start
    /// emphasis, code, a link or a tag, and before what would start a list at the start of a line.
    /// </summary>
    public static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length + 8);
        var lineStart = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (lineStart && c is not (' ' or '\t'))
            {
                lineStart = false;
                var digits = i;
                while (digits < text.Length && char.IsAsciiDigit(text[digits]))
                {
                    digits++;
                }

                if (digits > i && digits < text.Length && text[digits] is '.' or ')' && SpaceOrEnd(text, digits + 1))
                {
                    // "1. " → "1\. "
                    escaped.Append(text, i, digits - i).Append('\\').Append(text[digits]);
                    i = digits;
                    continue;
                }

                if (c is '-' or '+' && SpaceOrEnd(text, i + 1))
                {
                    escaped.Append('\\').Append(c);
                    continue;
                }
            }

            if (MarkdownChars.Contains(c))
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
            lineStart |= c is '\n' or '\r';
        }

        return escaped.ToString();
    }

    private const string MarkdownChars = "\\*_~`[]<";

    private static bool SpaceOrEnd(string text, int i) => i >= text.Length || text[i] is ' ' or '\t';
}
