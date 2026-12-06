using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Core.Net;

namespace TellTail.Alerts.Webhooks;

/// <summary>
/// POSTs notification bodies for the HTTP channels (webhook, Slack, Teams). Guarded because the server makes the
/// request: http(s) only, no proxy, no redirects, connects only to addresses <see cref="OutboundAddressPolicy"/> allows
/// (checked on the resolved address), a timeout per attempt and a cap on how much of a response is read.
/// Retries network errors, timeouts, 5xx, 408 and 429 with exponential backoff (<c>Alerts:Webhook:*</c>); a 400, 413 or 422
/// is <see cref="DeliveryResult.Rejected"/> (the body refused, not the channel failing). Senders can narrow both: which
/// statuses refuse the body (<see cref="PayloadTooLarge"/> for the paging and issue kinds, whose 400 and 422 mostly mean
/// the channel is set up wrong), and whether to retry an attempt the receiver may have acted on (a timeout, a 5xx, a
/// connection lost after sending), which would repeat a request that isn't idempotent, such as opening an issue.
/// </summary>
public sealed partial class AlertHttpSender : IDisposable
{
    /// <summary>Most response bytes read (for error messages); the rest is ignored.</summary>
    public const int MaxResponseBytes = 4096;

    private readonly HttpClient _http;
    private readonly WebhookOptions _options;
    private readonly OutboundAddressPolicy _policy;
    private readonly TimeProvider _time;
    private readonly ILogger<AlertHttpSender> _logger;

    public AlertHttpSender(IOptions<AlertOptions> options, TimeProvider time, ILogger<AlertHttpSender> logger)
    {
        _options = options.Value.Webhook;
        _policy = Policy(_options);
        _time = time;
        _logger = logger;
        _http = new HttpClient(CreateHandler(_policy, _options.Timeout), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TellTail-Alerts/1.0");
    }

    /// <summary>The statuses that refuse a webhook's, Slack's or Teams' body: 400, 413 and 422.</summary>
    public static readonly IReadOnlySet<int> BodyRefused = new HashSet<int> { 400, 413, 422 };

    /// <summary>Only 413: for receivers whose 400 and 422 mostly mean the channel is set up wrong (a bad key, project or issue type).</summary>
    public static readonly IReadOnlySet<int> PayloadTooLarge = new HashSet<int> { 413 };

    /// <summary>Attempts per notification (<c>Alerts:Webhook:MaxAttempts</c>).</summary>
    public int MaxAttempts => _options.MaxAttempts;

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

        return _policy.CheckHost(uri);
    }

    /// <summary>
    /// POSTs <paramref name="body"/> as JSON; <paramref name="configure"/> adds headers to each attempt, which
    /// <paramref name="gate"/> (if any) allows first. Makes <paramref name="maxAttempts"/> attempts (default
    /// <c>Alerts:Webhook:MaxAttempts</c>).
    /// </summary>
    /// <param name="rejectedStatuses">The statuses that refuse this body (<see cref="DeliveryResult.Rejected"/>); default <see cref="BodyRefused"/>.</param>
    /// <param name="retryUnsure">
    /// Whether to retry an attempt the receiver may have acted on: a timeout, a 5xx, or a connection lost after the
    /// request went out. False for requests that aren't idempotent; failing to connect, 408 and 429 are still retried.
    /// </param>
    public async Task<DeliveryResult> PostJsonAsync(
        string channel, string url, byte[] body, Action<HttpRequestMessage>? configure, DeliveryGate? gate, CancellationToken cancellationToken,
        int? maxAttempts = null, IReadOnlySet<int>? rejectedStatuses = null, bool retryUnsure = true)
    {
        if (Validate(url, int.MaxValue) is { } invalid)
        {
            return new DeliveryResult(0, invalid);
        }

        // Whether the last attempt's answer refused this body (by default 400, 413, 422), rather than the channel failing.
        var rejected = false;
        var refused = rejectedStatuses ?? BodyRefused;
        var result = await DeliveryRetry.RunAsync(
            maxAttempts ?? _options.MaxAttempts,
            _options.RetryDelay,
            _time,
            async ct =>
            {
                (var error, var retry, rejected) = await AttemptAsync(url, body, configure, refused, retryUnsure, ct);
                return (error, retry);
            },
            (attempt, error) => LogAttemptFailed(channel, attempt, error),
            gate,
            cancellationToken);
        return rejected && result is { Delivered: false, Stopped: false } ? result with { Rejected = true } : result;
    }

    private async Task<(string? Error, bool Retry, bool Rejected)> AttemptAsync(
        string url, byte[] body, Action<HttpRequestMessage>? configure, IReadOnlySet<int> refused, bool retryUnsure, CancellationToken cancellationToken)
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
                return (null, false, false);
            }

            if (status is >= 300 and < 400)
            {
                return ($"HTTP {status}: redirects are not followed; use the final URL.", false, false);
            }

            var text = await ReadSnippetAsync(response, timeout.Token);
            var message = $"HTTP {status}{(text.Length > 0 ? ": " + text : "")}";
            return (message, (status >= 500 && retryUnsure) || status == 429 || status == 408, refused.Contains(status));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The handler's connect timeout (a TimeoutException, shorter than the attempt's) means nothing went out.
            var unsent = ex.InnerException is TimeoutException && !timeout.IsCancellationRequested;
            return ($"No response within {AlertDuration.Format(_options.Timeout)}.", retryUnsure || unsent, false);
        }
        catch (HttpRequestException ex) when (OutboundConnection.Blocked(ex) is { } blocked)
        {
            return (blocked.Message, false, false);
        }
        catch (HttpRequestException ex)
        {
            // Failing to connect means nothing went out; losing the connection later may not.
            var unsent = ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError;
            return (ex.InnerException is SocketException socket ? $"{ex.Message} ({socket.SocketErrorCode})" : ex.Message, retryUnsure || unsent, false);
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

    /// <summary>The address policy for <c>Alerts:Webhook:*</c>.</summary>
    public static OutboundAddressPolicy Policy(WebhookOptions options) => new(options, "Alerts:Webhook", "webhooks");

    /// <summary>
    /// How long connecting (and the TLS handshake) may take: a little less than the attempt's
    /// <paramref name="timeout"/>, so a connection that never opens is told apart from a request that got no answer.
    /// </summary>
    public static TimeSpan ConnectTimeout(TimeSpan timeout) =>
        timeout <= TimeSpan.Zero ? timeout : timeout - TimeSpan.FromTicks(Math.Min(timeout.Ticks / 10, TimeSpan.TicksPerSecond));

    private static SocketsHttpHandler CreateHandler(OutboundAddressPolicy policy, TimeSpan timeout) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = ConnectTimeout(timeout),
        MaxResponseHeadersLength = 64,
        MaxResponseDrainSize = 0,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = (context, cancellationToken) => OutboundConnection.ConnectAsync(policy, context, cancellationToken),
    };

    public void Dispose() => _http.Dispose();

    [LoggerMessage(LogLevel.Warning, "Alert notification to channel {Channel}, attempt {Attempt} failed: {Error}")]
    private partial void LogAttemptFailed(string channel, int attempt, string error);
}
