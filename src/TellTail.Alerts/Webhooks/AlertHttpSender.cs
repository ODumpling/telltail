using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TellTail.Alerts.Webhooks;

/// <summary>
/// POSTs notification bodies for the HTTP channels (webhook, Slack, Teams). Guarded because the server makes the
/// request: http(s) only, no proxy, no redirects, connects only to addresses <see cref="WebhookAddressPolicy"/> allows
/// (checked on the resolved address), a timeout per attempt and a cap on how much of a response is read.
/// Retries network errors, timeouts, 5xx, 408 and 429 with exponential backoff (<c>Alerts:Webhook:*</c>).
/// </summary>
public sealed partial class AlertHttpSender : IDisposable
{
    /// <summary>Most response bytes read (for error messages); the rest is ignored.</summary>
    public const int MaxResponseBytes = 4096;

    private readonly HttpClient _http;
    private readonly WebhookOptions _options;
    private readonly WebhookAddressPolicy _policy;
    private readonly TimeProvider _time;
    private readonly ILogger<AlertHttpSender> _logger;

    public AlertHttpSender(IOptions<AlertOptions> options, TimeProvider time, ILogger<AlertHttpSender> logger)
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

    /// <summary>
    /// Null if <paramref name="url"/> can be saved: absolute http(s), at most <paramref name="maxLength"/> characters,
    /// and if the host is an IP address, one the policy allows. Host names are checked when sending.
    /// </summary>
    public string? Validate(string url, int maxLength)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "Enter an absolute http:// or https:// URL.";
        }

        if (url.Length > maxLength)
        {
            return $"Use at most {maxLength} characters.";
        }

        return IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var ip) ? _policy.Check(ip) : null;
    }

    /// <summary>
    /// POSTs <paramref name="body"/> as JSON; <paramref name="configure"/> adds headers to each attempt, which
    /// <paramref name="gate"/> (if any) allows first.
    /// </summary>
    public async Task<DeliveryResult> PostJsonAsync(
        string channel, string url, byte[] body, Action<HttpRequestMessage>? configure, DeliveryGate? gate, CancellationToken cancellationToken)
    {
        if (Validate(url, int.MaxValue) is { } invalid)
        {
            return new DeliveryResult(0, invalid);
        }

        return await DeliveryRetry.RunAsync(
            _options.MaxAttempts,
            _options.RetryDelay,
            _time,
            ct => AttemptAsync(url, body, configure, ct),
            (attempt, error) => LogAttemptFailed(channel, attempt, error),
            gate,
            cancellationToken);
    }

    private async Task<(string? Error, bool Retry)> AttemptAsync(
        string url, byte[] body, Action<HttpRequestMessage>? configure, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        configure?.Invoke(request);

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
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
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

    [LoggerMessage(LogLevel.Warning, "Alert notification to channel {Channel}, attempt {Attempt} failed: {Error}")]
    private partial void LogAttemptFailed(string channel, int attempt, string error);
}

/// <summary>The host resolved only to addresses <see cref="WebhookAddressPolicy"/> blocks.</summary>
public sealed class WebhookBlockedException(string message) : IOException(message);
