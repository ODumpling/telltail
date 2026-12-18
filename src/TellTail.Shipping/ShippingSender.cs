using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using TellTail.Core.Events;
using TellTail.Core.Net;

namespace TellTail.Shipping;

/// <summary>How a request to a receiver went.</summary>
public enum SendOutcome
{
    Sent,

    /// <summary>413: the request was too large for the receiver.</summary>
    TooLarge,

    /// <summary>Anything else: retried with back-off.</summary>
    Failed,

    /// <summary>The receiver refused the batch for good (only a plugin output answering <c>retry: false</c>): dropped, not retried.</summary>
    Rejected,
}

/// <summary>
/// The outcome, a short error (a status line or network error, never a response body), the receiver's <c>Retry-After</c>
/// and the HTTP status of a refused request (null when there was no response).
/// </summary>
public sealed record SendResult(SendOutcome Outcome, string? Error = null, TimeSpan? RetryAfter = null, int? Status = null);

/// <summary>
/// POSTs batches of events to a receiver (<see cref="ShippingTarget"/>): no redirects (they would carry the API key
/// elsewhere), no cookies, a timeout per request. Used by the server's event forwarding and by the agent.
/// </summary>
public sealed class ShippingSender : IDisposable
{
    /// <summary>The header an API key goes in when the target names none (as <c>Bearer &lt;key&gt;</c>).</summary>
    public const string DefaultApiKeyHeader = "Authorization";

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;

    /// <param name="handler">The connection handler, not disposed with the sender (see <see cref="CreateHandler"/>).</param>
    /// <param name="timeout">How long one request may take before it is abandoned (and reported as failed).</param>
    /// <param name="userAgent">The <c>User-Agent</c> product, such as <c>TellTail-Forwarding/1.0</c>.</param>
    public ShippingSender(HttpMessageHandler handler, TimeSpan timeout, TimeProvider time, string userAgent)
    {
        _timeout = timeout;
        _time = time;
        _http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(15),
    };

    public async Task<SendResult> SendAsync(ShippingTarget target, IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, target.Url)
        {
            Content = new ByteArrayContent(ForwardingEncoding.Encode(target.Kind, events)),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ForwardingEncoding.ContentType(target.Kind));
        if (!string.IsNullOrEmpty(target.ApiKey))
        {
            var header = string.IsNullOrEmpty(target.ApiKeyHeader) ? DefaultApiKeyHeader : target.ApiKeyHeader;
            var value = header.Equals(DefaultApiKeyHeader, StringComparison.OrdinalIgnoreCase) && !target.ApiKey.Contains(' ')
                ? $"Bearer {target.ApiKey}"
                : target.ApiKey;
            request.Headers.TryAddWithoutValidation(header, value);
        }

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new SendResult(SendOutcome.Sent);
            }

            var line = $"HTTP {status}{(string.IsNullOrWhiteSpace(response.ReasonPhrase) ? "" : $" {Short(response.ReasonPhrase)}")}";
            if (status is >= 300 and < 400)
            {
                return new SendResult(SendOutcome.Failed, $"{line}: redirects are not followed; use the final URL.", Status: status);
            }

            if (status == (int)HttpStatusCode.RequestEntityTooLarge)
            {
                return new SendResult(SendOutcome.TooLarge, line, Status: status);
            }

            return new SendResult(SendOutcome.Failed, line, status is 429 or 503 ? RetryAfter(response.Headers.RetryAfter) : null, status);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SendResult(SendOutcome.Failed, $"No response within {_timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.");
        }
        catch (HttpRequestException ex)
        {
            // Not "an error occurred while sending": the address is one this server may not reach.
            if (OutboundConnection.Blocked(ex) is { } blocked)
            {
                return new SendResult(SendOutcome.Failed, Short(blocked.Message));
            }

            return new SendResult(SendOutcome.Failed, ex.InnerException is SocketException socket ? $"{Short(ex.Message)} ({socket.SocketErrorCode})" : Short(ex.Message));
        }
    }

    /// <summary>The wait the receiver asks for (zero for a date in the past); the sender waits at least its own back-off.</summary>
    private TimeSpan? RetryAfter(RetryConditionHeaderValue? header) => header switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - _time.GetUtcNow() is var wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero,
        _ => null,
    };

    private static string Short(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    public void Dispose() => _http.Dispose();
}
