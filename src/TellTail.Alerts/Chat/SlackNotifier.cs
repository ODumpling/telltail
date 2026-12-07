using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Chat;

/// <summary>Slack channels: an incoming-webhook message with Block Kit blocks and a plain <c>text</c> fallback.</summary>
public sealed class SlackNotifier(AlertHttpSender http) : IAlertNotifier
{
    public ChannelKind Kind => ChannelKind.Slack;

    public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken) =>
        http.PostJsonAsync(
            channel.Name, channel.Url ?? "", JsonSerializer.SerializeToUtf8Bytes(Payload(message)), null, gate, cancellationToken,
            message.Notification.AttemptsFor(channel, http.MaxAttempts));

    public static JsonObject Payload(AlertMessage m)
    {
        var fields = new JsonArray();
        if (m.Group is { } group)
        {
            // From the events: in a code span (no formatting; a backquote, which would end it, shown as ˋ) and verbatim
            // (no links or mentions made of it).
            var field = Field("Group", $"`{Truncate(Escape(group).Replace('`', 'ˋ'), 1900)}`");
            field["verbatim"] = true;
            fields.Add(field);
        }

        if (m.Value is { } value)
        {
            fields.Add(Field("Value", Escape($"{m.ValueName} = {value}")));
        }

        if (m.Expected is { } expected)
        {
            fields.Add(Field("Expected", Escape($"{expected} (usual range {m.Band})")));
        }

        if (m.Reason is { } reason)
        {
            fields.Add(Field("Resolved because", Escape(reason)));
        }

        fields.Add(Field("Condition", Escape(m.Condition)));
        fields.Add(Field("Time", m.At));
        if (m.FiringSince is { } since && m.Kind != AlertNotificationKind.Test)
        {
            fields.Add(Field("Firing since", since));
        }

        if (m.Signals is { } signals)
        {
            fields.Add(Field("Signals", Truncate(Escape(signals), 1900)));
        }

        var blocks = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "header",
                ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = Truncate($"{Icon(m)} {m.Status}: {m.Title}", 150) },
            },
            new JsonObject { ["type"] = "section", ["fields"] = fields },
            new JsonObject
            {
                ["type"] = "section",
                ["text"] = new JsonObject
                {
                    ["type"] = "mrkdwn",
                    ["text"] = m.ErrorGroups is { } groups
                        ? ErrorGroupsText(groups, m.ErrorGroupsFound)
                        : $"*Query*\n```{Truncate(Escape(m.Query.Length == 0 ? "(all events)" : m.Query), 2900)}```",
                },
            },
        };
        if (m.Link is { } link)
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "actions",
                ["elements"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "button",
                        ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = m.LinkLabel },
                        ["url"] = link,
                    },
                },
            });
        }

        return new JsonObject { ["text"] = Escape(m.Summary), ["blocks"] = blocks };
    }

    // One line per group, whole lines only (a cut link would break), then how many more were found than shown.
    private static string ErrorGroupsText(IReadOnlyList<AlertMessageErrorGroup> groups, long count)
    {
        if (groups.Count == 0)
        {
            return "*Error groups*\n(none: a test lists none)";
        }

        var text = new System.Text.StringBuilder("*Error groups*");
        var shown = 0;
        foreach (var line in groups.Select(ErrorGroupLine))
        {
            if (text.Length + line.Length > 2800)
            {
                break;
            }

            text.Append('\n').Append(line);
            shown++;
        }

        if (count > shown)
        {
            text.Append($"\n…and {count - shown} more");
        }

        return text.ToString();
    }

    // `• <link|title> (new)`: the title escaped (a `|` would end the link text, so it is shown as ǀ).
    private static string ErrorGroupLine(AlertMessageErrorGroup g) =>
        g.Link is { } link
            ? $"• <{link}|{Truncate(Escape(g.Title).Replace('|', 'ǀ'), 200)}> ({g.Status})"
            : $"• {Truncate(Escape(g.Title), 200)} ({g.Status}, `{g.Fingerprint}`)";

    private static string Icon(AlertMessage m) => m.Kind switch
    {
        AlertNotificationKind.Firing => "🔴",
        AlertNotificationKind.Resolved => "✅",
        _ => "🧪",
    };

    private static JsonObject Field(string name, string text) => new() { ["type"] = "mrkdwn", ["text"] = $"*{name}*\n{text}" };

    /// <summary>Slack's mrkdwn control characters.</summary>
    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Truncate(string text, int max) => text.Length > max ? text[..(max - 1)] + "…" : text;
}
