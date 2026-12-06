using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Issues;

/// <summary>
/// Jira channels: creates an issue (<c>POST {site}/rest/api/2/issue</c>, which Jira Cloud and Data Center both take) in
/// the channel's project, of its issue type, with the rendered title (<c>summary</c>) and body (<c>description</c>, wiki
/// markup) and its labels, once per firing (<see cref="IssueNotifier.Opens"/>). Signs in with the account email and API
/// token (basic) when the channel has a username, else with the token as a bearer personal access token. Values in the
/// description are escaped so they can't make links, mentions or macros.
/// </summary>
public sealed class JiraNotifier(AlertHttpSender http) : IAlertNotifier
{
    public const string DefaultIssueType = "Task";

    // Jira's limits.
    public const int MaxSummaryLength = 255;
    public const int MaxDescriptionLength = 32767;

    public ChannelKind Kind => ChannelKind.Jira;

    public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        if (!IssueNotifier.Opens(message))
        {
            return Task.FromResult(IssueNotifier.Skipped);
        }

        var authorization = string.IsNullOrEmpty(channel.Username)
            ? $"Bearer {channel.Token}"
            : $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{channel.Username}:{channel.Token}"))}";
        return http.PostJsonAsync(
            channel.Name,
            $"{(channel.Url ?? "").TrimEnd('/')}/rest/api/2/issue",
            JsonSerializer.SerializeToUtf8Bytes(Payload(message, channel)),
            request =>
            {
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
            },
            gate,
            cancellationToken,
            message.Notification.AttemptsFor(channel, http.MaxAttempts));
    }

    public static JsonObject Payload(AlertMessage m, NotificationChannel channel)
    {
        // A summary is one line.
        var title = AlertTemplate.Render(channel.TitleTemplate ?? AlertTemplate.DefaultIssueTitle, m).ReplaceLineEndings(" ");
        var fields = new JsonObject
        {
            ["project"] = new JsonObject { ["key"] = channel.Project },
            ["issuetype"] = new JsonObject { ["name"] = string.IsNullOrEmpty(channel.IssueType) ? DefaultIssueType : channel.IssueType },
            ["summary"] = AlertTemplate.Truncate(title.Length > 0 ? title : m.Title, MaxSummaryLength),
            ["description"] = AlertTemplate.Truncate(AlertTemplate.Render(channel.BodyTemplate ?? AlertTemplate.DefaultBody, m, Escape), MaxDescriptionLength),
        };
        if (IssueNotifier.Labels(channel.Labels) is { Length: > 0 } labels)
        {
            fields["labels"] = new JsonArray([.. labels.Select(l => (JsonNode)l)]);
        }

        return new JsonObject { ["fields"] = fields };
    }

    /// <summary>
    /// A value for the description: a backslash before the wiki markup characters that start links, mentions and macros
    /// (<c>[ ] { }</c>), and a zero-width space after each backslash of its own (two would be a line break, and would
    /// undo the escape). Links as they are.
    /// </summary>
    public static string Escape(string placeholder, string value)
    {
        if (placeholder == "link")
        {
            return value;
        }

        var escaped = new StringBuilder(value.Length + 4);
        foreach (var c in value)
        {
            if (c is '[' or ']' or '{' or '}')
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
            if (c == '\\')
            {
                escaped.Append('​');
            }
        }

        return escaped.ToString();
    }
}
