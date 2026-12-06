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
/// the body are escaped (<see cref="Escape"/>) so they show as typed: no links, images, HTML or mentions.
/// </summary>
public sealed class GitHubIssueNotifier(AlertHttpSender http) : IAlertNotifier
{
    public const string DefaultUrl = "https://api.github.com";

    // GitHub's limits.
    public const int MaxTitleLength = 256;
    public const int MaxBodyLength = 65536;

    // Markdown's markup characters: inline (emphasis, code, links, images, HTML, entities, tables, strikethrough, math)
    // and, at the start of a line, block (headings, lists, quotes, rules).
    private const string Markup = "\\`*_[]()!<>#|~&$+-=.";

    public ChannelKind Kind => ChannelKind.GitHub;

    public Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        if (!IssueNotifier.Opens(message))
        {
            return Task.FromResult(IssueNotifier.NothingToSend);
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
            message.Notification.AttemptsFor(channel, http.MaxAttempts),
            AlertHttpSender.PayloadTooLarge,
            retryUnsure: false);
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

    /// <summary>
    /// A value for the body (Markdown): the rule's query as a code span (on one line), which shows it exactly as written
    /// and mentions nobody; the link as it is; any other value with a backslash before each Markdown markup character and
    /// a zero-width space after each <c>@</c>, so <c>[text](url)</c> stays text and <c>@Level</c> mentions nobody.
    /// </summary>
    public static string Escape(string placeholder, string value)
    {
        if (placeholder == "link")
        {
            return value;
        }

        if (placeholder == "rule.query")
        {
            return CodeSpan(value.ReplaceLineEndings(" "));
        }

        var escaped = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (Markup.Contains(c, StringComparison.Ordinal))
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
            if (c == '@')
            {
                escaped.Append('​');
            }
        }

        return escaped.ToString();
    }

    /// <summary>
    /// <paramref name="text"/> (one line) as a Markdown code span: fenced by one more backtick than its longest run of
    /// them, with a space inside each fence when it starts or ends with a backtick or a space (Markdown takes one off).
    /// </summary>
    public static string CodeSpan(string text)
    {
        int longest = 0, run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }

        var fence = new string('`', longest + 1);
        var pad = text.StartsWith('`') || text.EndsWith('`') || (text.StartsWith(' ') && text.EndsWith(' ')) ? " " : "";
        return $"{fence}{pad}{text}{pad}{fence}";
    }
}
