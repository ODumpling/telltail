using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Data.Alerts;

namespace TellTail.Alerts.Webhooks;

/// <summary>
/// POSTs a JSON payload to the rule's <see cref="AlertRule.WebhookUrl"/>. Guarded because the server makes the
/// request: http(s) only, no proxy, no redirects, connects only to addresses <see cref="WebhookAddressPolicy"/> allows
/// (checked on the resolved address), a timeout per attempt and a cap on how much of a response is read.
/// Retries network errors, timeouts, 5xx and 429 with exponential backoff. With a secret, signs
/// <c>{timestamp}.{body}</c> with HMAC-SHA256: headers <see cref="TimestampHeader"/> and <see cref="SignatureHeader"/>
/// (<c>sha256=&lt;hex&gt;</c>).
/// </summary>
public sealed partial class WebhookNotifier : IAlertNotifier, IDisposable
{
    public const string SignatureHeader = "X-TellTail-Signature";
    public const string TimestampHeader = "X-TellTail-Timestamp";
    public const string EventHeader = "X-TellTail-Event";
    public const string DeliveryHeader = "X-TellTail-Delivery";

    /// <summary>Most response bytes read (for error messages); the rest is ignored.</summary>
    public const int MaxResponseBytes = 4096;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly HttpClient _http;
    private readonly WebhookOptions _options;
    private readonly WebhookAddressPolicy _policy;
    private readonly TimeProvider _time;
    private readonly ILogger<WebhookNotifier> _logger;

    public WebhookNotifier(IOptions<AlertOptions> options, TimeProvider time, ILogger<WebhookNotifier> logger)
    {
        _options = options.Value.Webhook;
        _policy = new WebhookAddressPolicy(_options);
        _time = time;
        _logger = logger;
        _http = new HttpClient(CreateHandler(_policy, _options.Timeout), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TellTail-Alerts/1.0");
    }

    public string Name => "Webhook";

    public bool IsConfigured(AlertRule rule) => !string.IsNullOrEmpty(rule.WebhookUrl);

    /// <summary>
    /// Null if <paramref name="url"/> can be saved as a webhook: absolute http(s), and if the host is an IP address,
    /// one the policy allows. Host names are checked when sending.
    /// </summary>
    public string? Validate(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "Enter an absolute http:// or https:// URL.";
        }

        if (url.Length > AlertRule.MaxUrlLength)
        {
            return $"Use at most {AlertRule.MaxUrlLength} characters.";
        }

        return IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) ? _policy.Check(ip) : null;
    }

    public async Task<NotifierResult> SendAsync(AlertNotification notification, CancellationToken cancellationToken)
    {
        var rule = notification.Rule;
        var url = rule.WebhookUrl!;
        if (Validate(url) is { } invalid)
        {
            return new NotifierResult(Name, 0, invalid);
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(Payload(notification), Json);
        var delivery = Guid.CreateVersion7().ToString();
        var attempts = Math.Max(1, _options.MaxAttempts);
        string? error = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (attempt > 1)
            {
                await Task.Delay(_options.RetryDelay * Math.Pow(2, attempt - 2), _time, cancellationToken);
            }

            bool retry;
            (error, retry) = await AttemptAsync(url, body, rule.WebhookSecret, notification.Kind, delivery, cancellationToken);
            if (error is null)
            {
                return new NotifierResult(Name, attempt, null);
            }

            LogAttemptFailed(rule.Id, attempt, error);
            if (!retry)
            {
                return new NotifierResult(Name, attempt, error);
            }
        }

        return new NotifierResult(Name, attempts, attempts > 1 ? $"{error} (after {attempts} attempts)" : error);
    }

    private async Task<(string? Error, bool Retry)> AttemptAsync(
        string url, byte[] body, string? secret, AlertNotificationKind kind, string delivery, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        request.Headers.Add(EventHeader, kind.ToString().ToLowerInvariant());
        request.Headers.Add(DeliveryHeader, delivery);
        if (!string.IsNullOrEmpty(secret))
        {
            var timestamp = _time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            request.Headers.Add(TimestampHeader, timestamp);
            request.Headers.Add(SignatureHeader, Sign(secret, timestamp, body));
        }

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return (null, false);
            }

            if (status is >= 300 and < 400)
            {
                return ($"HTTP {status}: redirects are not followed; use the final URL.", false);
            }

            var text = await ReadSnippetAsync(response, timeout.Token);
            var message = $"HTTP {status}{(text.Length > 0 ? ": " + text : "")}";
            return (message, status >= 500 || status == 429 || status == 408);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ($"No response within {AlertDuration.Format(_options.Timeout)}.", true);
        }
        catch (HttpRequestException ex) when (Blocked(ex) is { } blocked)
        {
            return (blocked.Message, false);
        }
        catch (HttpRequestException ex)
        {
            return (ex.InnerException is SocketException socket ? $"{ex.Message} ({socket.SocketErrorCode})" : ex.Message, true);
        }
    }

    /// <summary><c>sha256=</c> + lowercase hex HMAC-SHA256 of <c>{timestamp}.{body}</c>.</summary>
    public static string Sign(string secret, string timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message));
    }

    /// <summary>The JSON body: generic fields plus a one-line <c>text</c> summary for chat-style receivers.</summary>
    public static object Payload(AlertNotification n)
    {
        var rule = n.Rule;
        var valueName = SafeValueName(rule.Query);
        var condition = AlertCondition.Describe(rule, valueName);
        var value = n.Value?.ToString(CultureInfo.InvariantCulture) ?? "no value";
        var text = n.Kind switch
        {
            AlertNotificationKind.Firing => $"[FIRING] {rule.Title}: {valueName} = {value} ({condition}){(n.Reminder ? ", still firing" : "")}",
            AlertNotificationKind.Resolved => $"[RESOLVED] {rule.Title}: {valueName} = {value} ({condition})",
            _ => $"[TEST] {rule.Title}: test notification from TellTail",
        };
        return new
        {
            status = n.Kind.ToString().ToLowerInvariant(),
            reminder = n.Reminder,
            text,
            rule = new { id = rule.Id, title = rule.Title, query = rule.Query, condition },
            value = n.Value,
            @operator = AlertCondition.Symbol(rule.Operator),
            threshold = rule.Threshold,
            window = AlertDuration.Format(rule.Window),
            firingSince = n.FiringSince,
            at = n.At,
        };
    }

    private static string SafeValueName(string query)
    {
        try
        {
            return AlertQuery.Parse(query).Aggregates[0].ToString();
        }
        catch (Query.TqlException)
        {
            return "value";
        }
    }

    private static async Task<string> ReadSnippetAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[MaxResponseBytes];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken)) > 0)
            {
                read += n;
            }

            var text = Encoding.UTF8.GetString(buffer, 0, read).ReplaceLineEndings(" ").Trim();
            return text.Length > 200 ? text[..200] + "…" : text;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return "";
        }
    }

    private static WebhookBlockedException? Blocked(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is WebhookBlockedException blocked)
            {
                return blocked;
            }
        }

        return null;
    }

    private static SocketsHttpHandler CreateHandler(WebhookAddressPolicy policy, TimeSpan timeout) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = timeout,
        MaxResponseHeadersLength = 64,
        MaxResponseDrainSize = 0,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host.Trim('[', ']');
            var addresses = IPAddress.TryParse(host, out var literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(host, cancellationToken);
            var allowed = addresses.Where(a => policy.Check(a) is null).ToArray();
            if (allowed.Length == 0)
            {
                var reason = addresses.Length == 0 ? $"{host} did not resolve." : policy.Check(addresses[0]);
                throw new WebhookBlockedException($"Blocked: {reason}");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    public void Dispose() => _http.Dispose();

    [LoggerMessage(LogLevel.Warning, "Webhook for alert rule {RuleId}, attempt {Attempt} failed: {Error}")]
    private partial void LogAttemptFailed(int ruleId, int attempt, string error);
}

/// <summary>The webhook's host resolved only to addresses <see cref="WebhookAddressPolicy"/> blocks.</summary>
public sealed class WebhookBlockedException(string message) : IOException(message);
