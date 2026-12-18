using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Email;

/// <summary>
/// Email channels: a text + HTML message to the channel's recipients through the SMTP server in
/// <c>Alerts:Email:*</c>. Connection errors, timeouts and 4xx replies are retried with exponential backoff.
/// </summary>
public sealed partial class EmailNotifier(IOptions<AlertOptions> options, TimeProvider time, ILogger<EmailNotifier> logger) : IAlertNotifier
{
    /// <summary>Most recipients per channel.</summary>
    public const int MaxRecipients = 50;

    private readonly EmailOptions _options = options.Value.Email;

    public ChannelKind Kind => ChannelKind.Email;

    /// <summary>
    /// The recipients in <paramref name="text"/> (separated by commas, semicolons or new lines; quote a name that has
    /// a comma: <c>"Doe, Jane" &lt;jane@example.com&gt;</c>), or why they're invalid.
    /// </summary>
    public static (string[] Addresses, string? Error) ParseRecipients(string? text)
    {
        var lines = (text ?? "").Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var addresses = new List<string>();
        foreach (var line in lines)
        {
            if (!InternetAddressList.TryParse(line.Replace(';', ','), out var list))
            {
                return ([], $"“{line}” is not a list of email addresses.");
            }

            foreach (var address in list)
            {
                if (address is not MailboxAddress mailbox || mailbox.Address.IndexOf('@') is < 1 || mailbox.Address.EndsWith('@'))
                {
                    return ([], $"“{address}” is not an email address.");
                }

                addresses.Add(mailbox.ToString());
            }
        }

        return addresses.Count switch
        {
            0 => ([], "Enter at least one email address."),
            > MaxRecipients => ([], $"Use at most {MaxRecipients} addresses."),
            _ => ([.. addresses], null),
        };
    }

    public async Task<DeliveryResult> SendAsync(AlertMessage message, NotificationChannel channel, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        if (!_options.IsConfigured)
        {
            return new DeliveryResult(0, "Email isn't set up on this server (Alerts:Email:Host and From).");
        }

        if (!MailboxAddress.TryParse(_options.From, out var from))
        {
            return new DeliveryResult(0, "Alerts:Email:From is not an email address.");
        }

        var (recipients, invalid) = ParseRecipients(channel.Recipients);
        if (invalid is not null)
        {
            return new DeliveryResult(0, invalid);
        }

        var mime = Compose(message, from, recipients);
        return await DeliveryRetry.RunAsync(
            message.Notification.AttemptsFor(channel, _options.MaxAttempts),
            _options.RetryDelay,
            time,
            ct => AttemptAsync(mime, ct),
            (attempt, error) => LogAttemptFailed(channel.Name, attempt, error),
            gate,
            cancellationToken);
    }

    /// <summary>The sender (<c>Alerts:Email:From</c>), or why this server can't send email.</summary>
    public (MailboxAddress? From, string? Error) Sender()
    {
        if (!_options.IsConfigured)
        {
            return (null, "Email isn't set up on this server (Alerts:Email:Host and From).");
        }

        return MailboxAddress.TryParse(_options.From, out var from) ? (from, null) : (null, "Alerts:Email:From is not an email address.");
    }

    /// <summary>
    /// Sends a composed message (scheduled reports) as alert email is sent: through the SMTP server in
    /// <c>Alerts:Email:*</c>, each attempt within its timeout, connection errors, timeouts and 4xx replies retried with
    /// backoff up to <c>MaxAttempts</c>. <paramref name="destination"/> names it in the log. Failures are returned.
    /// </summary>
    public Task<DeliveryResult> SendMessageAsync(MimeMessage mime, string destination, CancellationToken cancellationToken) =>
        DeliveryRetry.RunAsync(
            _options.MaxAttempts,
            _options.RetryDelay,
            time,
            ct => AttemptAsync(mime, ct),
            (attempt, error) => LogMessageAttemptFailed(destination, attempt, error),
            gate: null,
            cancellationToken);

    /// <summary>The message: subject = the summary line, a plain-text part and an HTML part.</summary>
    public static MimeMessage Compose(AlertMessage m, MailboxAddress from, IEnumerable<string> recipients)
    {
        var mime = new MimeMessage();
        mime.From.Add(from);
        mime.To.AddRange(recipients.Select(MailboxAddress.Parse));
        mime.Subject = m.Summary;
        mime.Body = new BodyBuilder { TextBody = Text(m), HtmlBody = Html(m) }.ToMessageBody();
        return mime;
    }

    private static List<(string Name, string Value)> Facts(AlertMessage m)
    {
        var facts = new List<(string, string)>();
        if (m.Group is { } group)
        {
            facts.Add(("Group", group));
        }

        if (m.Value is { } value)
        {
            facts.Add(("Value", $"{m.ValueName} = {value}"));
        }

        if (m.Expected is { } expected)
        {
            facts.Add(("Expected", $"{expected} (usual range {m.Band})"));
        }

        if (m.Reason is { } reason)
        {
            facts.Add(("Resolved because", reason));
        }

        facts.Add(("Condition", m.Condition));
        facts.Add(("Time", m.At));
        if (m.FiringSince is { } since && m.Kind != AlertNotificationKind.Test)
        {
            facts.Add(("Firing since", since));
        }

        if (m.ErrorGroups is null)
        {
            facts.Add(("Query", m.Query.Length == 0 ? "(all events)" : m.Query));
        }

        if (m.Signals is { } signals)
        {
            facts.Add(("Signals", signals));
        }

        return facts;
    }

    private static string Headline(AlertMessage m) => m.Kind switch
    {
        AlertNotificationKind.Firing => m.Notification.Reminder ? $"{m.Title} is still firing." : $"{m.Title} is firing.",
        AlertNotificationKind.Resolved => $"{m.Title} has resolved.",
        _ => $"Test notification for {m.Title}.",
    };

    public static string Text(AlertMessage m)
    {
        var text = new StringBuilder().Append(Headline(m)).Append("\n\n");
        foreach (var (name, value) in Facts(m))
        {
            text.Append(name).Append(": ").Append(value).Append('\n');
        }

        if (m.ErrorGroups is { Count: > 0 } groups)
        {
            text.Append("\nError groups:\n");
            foreach (var g in groups)
            {
                text.Append("- ").Append(g.Title).Append(" (").Append(g.Status)
                    .Append(g.Link is { } at ? $"): {at}" : $", {g.Fingerprint})").Append('\n');
            }

            if (m.ErrorGroupsFound > groups.Count)
            {
                text.Append(CultureInfo.InvariantCulture, $"- …and {m.ErrorGroupsFound - groups.Count} more\n");
            }
        }

        if (m.Link is { } link)
        {
            text.Append('\n').Append(m.LinkLabel).Append(": ").Append(link).Append('\n');
        }

        return text.Append("\n-- \nSent by TellTail\n").ToString();
    }

    public static string Html(AlertMessage m)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var color = m.Kind switch
        {
            AlertNotificationKind.Firing => "#b91c1c",
            AlertNotificationKind.Resolved => "#15803d",
            _ => "#1d4ed8",
        };
        var html = new StringBuilder()
            .Append("<!DOCTYPE html>\n<html><body style=\"font-family: system-ui, sans-serif; font-size: 14px; color: #111;\">\n")
            .Append($"<h2 style=\"margin: 0 0 12px; color: {color};\">{E(m.Status)}: {E(m.Title)}</h2>\n")
            .Append("<table style=\"border-collapse: collapse;\">\n");
        foreach (var (name, value) in Facts(m))
        {
            var style = name == "Query" ? " style=\"font-family: ui-monospace, monospace;\"" : "";
            html.Append($"<tr><th style=\"text-align: left; padding: 2px 16px 2px 0; color: #555;\">{E(name)}</th><td{style}>{E(value)}</td></tr>\n");
        }

        html.Append("</table>\n");
        if (m.ErrorGroups is { Count: > 0 } groups)
        {
            html.Append("<p style=\"margin: 12px 0 4px; color: #555;\"><b>Error groups</b></p>\n<ul style=\"margin: 0; padding-left: 20px;\">\n");
            foreach (var g in groups)
            {
                var title = g.Link is { } at ? $"<a href=\"{E(at)}\">{E(g.Title)}</a>" : $"{E(g.Title)} <code>{E(g.Fingerprint)}</code>";
                html.Append($"<li>{title} ({E(g.Status)})</li>\n");
            }

            if (m.ErrorGroupsFound > groups.Count)
            {
                html.Append(CultureInfo.InvariantCulture, $"<li>…and {m.ErrorGroupsFound - groups.Count} more</li>\n");
            }

            html.Append("</ul>\n");
        }

        if (m.Link is { } link)
        {
            html.Append($"<p><a href=\"{E(link)}\">{E(m.LinkLabel)}</a></p>\n");
        }

        return html.Append("<p style=\"color: #777; font-size: 12px;\">Sent by TellTail</p>\n</body></html>\n").ToString();
    }

    private async Task<(string? Error, bool Retry)> AttemptAsync(MimeMessage mime, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        using var client = new SmtpClient { Timeout = (int)Math.Min(int.MaxValue, _options.Timeout.TotalMilliseconds) };
        try
        {
            await client.ConnectAsync(_options.Host!.Trim(), _options.Port, _options.Security, timeout.Token);
            if (!string.IsNullOrEmpty(_options.UserName))
            {
                await client.AuthenticateAsync(_options.UserName, _options.Password ?? "", timeout.Token);
            }

            await client.SendAsync(mime, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ($"No response within {AlertDuration.Format(_options.Timeout)}.", true);
        }
        catch (AuthenticationException ex)
        {
            return ($"SMTP sign-in failed: {ex.Message}", false);
        }
        catch (SslHandshakeException ex)
        {
            return ($"TLS failed: {FirstLine(ex.Message)}", false);
        }
        catch (SmtpCommandException ex)
        {
            var code = (int)ex.StatusCode;
            return ($"SMTP {code}: {ex.Message}", code is >= 400 and < 500);
        }
        catch (Exception ex) when (ex is SmtpProtocolException or IOException or SocketException or ServiceNotConnectedException or TimeoutException)
        {
            return (ex is SocketException socket ? $"{ex.Message} ({socket.SocketErrorCode})" : ex.Message, true);
        }

        // Sent: a failed goodbye must not send it again.
        try
        {
            await client.DisconnectAsync(quit: true, timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or SmtpProtocolException or SmtpCommandException or ServiceNotConnectedException)
        {
        }

        return (null, false);
    }

    private static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();

    [LoggerMessage(LogLevel.Warning, "Alert email to channel {Channel}, attempt {Attempt} failed: {Error}")]
    private partial void LogAttemptFailed(string channel, int attempt, string error);

    [LoggerMessage(LogLevel.Warning, "Email of {Destination}, attempt {Attempt} failed: {Error}")]
    private partial void LogMessageAttemptFailed(string destination, int attempt, string error);
}
