using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TellTail.Alerts.Webhooks;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Issues;

/// <summary>
/// GitHub channels: opens an issue in the channel's repository (<c>POST {api}/repos/{owner}/{repo}/issues</c>, the API at
/// <see cref="DefaultUrl"/> or a GitHub Enterprise Server's <c>https://host/api/v3</c>) with the channel's token, the
/// rendered title and body and the channel's labels, once per firing (<see cref="IssueNotifier.Opens"/>). Values in
/// the body can't mention anyone: an <c>@</c> in them is followed by a zero-width space.
/// </summary>
public sealed class GitHubIssueNotifier(AlertHttpSender http) : IAlertNotifier
{
    public const string DefaultUrl = "https://api.github.com";

    // GitHub's limits.
    public const int MaxTitleLength = 256;
    public const int MaxBodyLength = 65536;

    public ChannelKind Kind => ChannelKind.GitHub;

    public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        if (!IssueNotifier.Opens(message))
        {
            return Task.FromResult(IssueNotifier.Skipped);
        }

        var root = (string.IsNullOrEmpty(channel.Url) ? DefaultUrl : channel.Url).TrimEnd('/');
        return http.PostJsonAsync(
            channel.Name,
            $"{root}/repos/{channel.Project}/issues",
            JsonSerializer.SerializeToUtf8Bytes(Payload(message, channel)),
            request =>
            {
                request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {channel.Token}");
                request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            },
            gate,
            cancellationToken,
            message.Notification.AttemptsFor(channel, http.MaxAttempts));
    }

    public static JsonObject Payload(AlertMessage m, NotificationChannel channel)
    {
        var title = AlertTemplate.Render(channel.TitleTemplate ?? AlertTemplate.DefaultIssueTitle, m);
        var body = new JsonObject
        {
            ["title"] = AlertTemplate.Truncate(title.Length > 0 ? title : m.Title, MaxTitleLength),
            ["body"] = AlertTemplate.Truncate(AlertTemplate.Render(channel.BodyTemplate ?? AlertTemplate.DefaultBody, m, Escape), MaxBodyLength),
        };
        if (IssueNotifier.Labels(channel.Labels) is { Length: > 0 } labels)
        {
            body["labels"] = new JsonArray([.. labels.Select(l => (JsonNode)l)]);
        }

        return body;
    }

    /// <summary>A value for the body: <c>@</c> followed by a zero-width space, so <c>@Level</c> mentions nobody. Links as they are.</summary>
    public static string Escape(string placeholder, string value) =>
        placeholder == "link" ? value : new StringBuilder(value).Replace("@", "@​").ToString();
}
