using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TellTail.Plugins;

namespace TellTail.Plugins.Webhook;

/// <summary>
/// The built-in webhook alert channel, re-implemented as a plugin. Notifications: the notification's <c>message</c> (the
/// built-in channel's JSON body, byte for byte) POSTed as <c>application/json</c> with <c>X-TellTail-Event</c> and
/// <c>X-TellTail-Delivery</c>, and with a secret <c>X-TellTail-Timestamp</c> and <c>X-TellTail-Signature</c>
/// (<c>sha256=</c> + hex HMAC-SHA256 of <c>{timestamp}.{body}</c>). Events (output): newline-delimited CLEF, signed the
/// same way, with <c>X-TellTail-Event: events</c>. No redirects are followed. Network errors, timeouts, 408, 429 and 5xx
/// are retried by the server; other statuses fail notifications for good (400, 413 and 422 answer <c>tooLarge</c>, a
/// refusal of that notification only, as the built-in channel takes them), while forwarded events are always retried (as
/// forwarding retries HTTP outputs: an output answering <c>retry: false</c> would have its batch dropped), except that a
/// 413 answers <c>tooLarge</c>, so forwarding splits the batch as it does for an HTTP output.
/// </summary>
/// <remarks>
/// Unlike the built-in channel this plugin doesn't restrict which addresses it connects to: plugins run as trusted code on
/// the host.
/// </remarks>
public sealed class WebhookPlugin : INotifierPlugin, IOutputPlugin, IDisposable
{
    public const string SignatureHeader = "X-TellTail-Signature";
    public const string TimestampHeader = "X-TellTail-Timestamp";
    public const string EventHeader = "X-TellTail-Event";
    public const string DeliveryHeader = "X-TellTail-Delivery";

    /// <summary>Longest timeout: below the server's default <c>Plugins:RequestTimeout</c> (30 s), so the plugin answers first.</summary>
    public const int MaxTimeoutSeconds = 25;

    private readonly Uri _url;
    private readonly string? _secret;
    private readonly HttpClient _http;

    public WebhookPlugin(PluginSettings settings)
    {
        var url = settings.GetString("url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("url: enter an absolute http:// or https:// URL.");
        }

        _url = uri;
        _secret = settings.GetString("secret") is { Length: > 0 } secret ? secret : null;
        var timeout = settings.GetNumber("timeoutSeconds") is { } seconds && seconds > 0 ? TimeSpan.FromSeconds(Math.Min(seconds, MaxTimeoutSeconds)) : TimeSpan.FromSeconds(10);
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
        {
            Timeout = timeout,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TellTail-Alerts/1.0");
    }

    public Task NotifyAsync(PluginNotification notification, CancellationToken cancellationToken) =>
        PostAsync(
            notification.MessageUtf8,
            new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" },
            notification.Kind,
            notification.Delivery,
            notification.Timestamp,
            alwaysRetry: false,
            cancellationToken);

    public Task SendAsync(IReadOnlyList<JsonElement> events, CancellationToken cancellationToken)
    {
        var body = new MemoryStream();
        foreach (var e in events)
        {
            body.Write(Encoding.UTF8.GetBytes(e.GetRawText()));
            body.WriteByte((byte)'\n');
        }

        return PostAsync(
            body.ToArray(),
            new MediaTypeHeaderValue("application/vnd.serilog.clef"),
            "events",
            Guid.CreateVersion7().ToString(),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            alwaysRetry: true,
            cancellationToken);
    }

    /// <summary><c>sha256=</c> + lowercase hex HMAC-SHA256 of <c>{timestamp}.{body}</c> (as the built-in webhook signs).</summary>
    public static string Sign(string secret, string timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message));
    }

    public void Dispose() => _http.Dispose();

    private async Task PostAsync(
        byte[] body, MediaTypeHeaderValue contentType, string kind, string delivery, long timestamp, bool alwaysRetry,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = contentType;
        request.Headers.Add(EventHeader, kind);
        request.Headers.Add(DeliveryHeader, delivery);
        if (_secret is not null)
        {
            var text = timestamp.ToString(CultureInfo.InvariantCulture);
            request.Headers.Add(TimestampHeader, text);
            request.Headers.Add(SignatureHeader, Sign(_secret, text, body));
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PluginRpcException(PluginErrorCodes.Failed, $"No response within {_http.Timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.");
        }
        catch (HttpRequestException ex)
        {
            throw new PluginRpcException(PluginErrorCodes.Failed, ex.Message);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            if (status is >= 300 and < 400)
            {
                throw new PluginRpcException(PluginErrorCodes.Failed, $"HTTP {status}: redirects are not followed; use the final URL.", retry: alwaysRetry);
            }

            if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge && alwaysRetry)
            {
                // Forwarded events: the server sends fewer per request (an event too large alone is dropped).
                throw new PluginRpcException(PluginErrorCodes.Failed, $"HTTP {status}", retry: true, tooLarge: true);
            }

            if (!alwaysRetry && status is 400 or 413 or 422)
            {
                // A notification the receiver refused itself, as the built-in channel classifies it: not retried, and a
                // refusal of this payload only (a grouped rule's other groups are still sent to the channel).
                throw new PluginRpcException(PluginErrorCodes.Failed, $"HTTP {status}", retry: false, tooLarge: true);
            }

            var retry = alwaysRetry || status >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;
            throw new PluginRpcException(PluginErrorCodes.Failed, $"HTTP {status}", retry);
        }
    }
}
