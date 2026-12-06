using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Data.Forwarding;

namespace TellTail.Server;

/// <summary>An output's settings as one node uses them (the API key included).</summary>
public sealed record OutputSettings(
    int Id, string Name, ForwardingKind Kind, string Url, string? ApiKey, string? ApiKeyHeader, string? Filter, bool Enabled)
{
    public static OutputSettings From(ForwardingOutput output) =>
        new(output.Id, output.Name, output.Kind, output.Url, output.ApiKey, output.ApiKeyHeader, output.Filter, output.Enabled);
}

/// <summary>How a request to an output went.</summary>
public enum SendOutcome
{
    Sent,

    /// <summary>413: the request was too large for the receiver.</summary>
    TooLarge,

    /// <summary>Anything else: retried with back-off.</summary>
    Failed,
}

/// <summary>The outcome, a short error (a status line or network error, never a response body) and the receiver's <c>Retry-After</c>.</summary>
public sealed record SendResult(SendOutcome Outcome, string? Error = null, TimeSpan? RetryAfter = null);

/// <summary>
/// POSTs batches of events to forwarding outputs: no redirects (they would carry the API key elsewhere), no cookies, a
/// timeout per request (<see cref="ForwardingOptions.RequestTimeout"/>). The connection handler is the keyed
/// <see cref="HttpMessageHandler"/> <see cref="HandlerKey"/> (tests replace it).
/// </summary>
public sealed class ForwardingSender : IDisposable
{
    public const string HandlerKey = "TellTail.Forwarding";

    /// <summary>The header an API key goes in when the output names none (as <c>Bearer &lt;key&gt;</c>).</summary>
    public const string DefaultApiKeyHeader = "Authorization";

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _time;

    public ForwardingSender([FromKeyedServices(HandlerKey)] HttpMessageHandler handler, IOptions<ForwardingOptions> options, TimeProvider time)
    {
        _timeout = options.Value.RequestTimeout;
        _time = time;
        _http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TellTail-Forwarding/1.0");
    }

    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(15),
    };

    public async Task<SendResult> SendAsync(OutputSettings output, IReadOnlyList<LogEvent> events, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, output.Url)
        {
            Content = new ByteArrayContent(ForwardingEncoding.Encode(output.Kind, events)),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ForwardingEncoding.ContentType(output.Kind));
        if (!string.IsNullOrEmpty(output.ApiKey))
        {
            var header = string.IsNullOrEmpty(output.ApiKeyHeader) ? DefaultApiKeyHeader : output.ApiKeyHeader;
            var value = header.Equals(DefaultApiKeyHeader, StringComparison.OrdinalIgnoreCase) && !output.ApiKey.Contains(' ')
                ? $"Bearer {output.ApiKey}"
                : output.ApiKey;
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
                return new SendResult(SendOutcome.Failed, $"{line}: redirects are not followed; use the final URL.");
            }

            if (status == StatusCodes.Status413PayloadTooLarge)
            {
                return new SendResult(SendOutcome.TooLarge, line);
            }

            return new SendResult(SendOutcome.Failed, line, status is 429 or 503 ? RetryAfter(response.Headers.RetryAfter) : null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SendResult(SendOutcome.Failed, $"No response within {_timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.");
        }
        catch (HttpRequestException ex)
        {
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

/// <summary>
/// Forwarding metrics (meter <see cref="MeterName"/>), tagged <c>output</c> (the output's name): events sent, failed
/// requests, dropped events (<c>reason</c>) and each output's queue on this node.
/// </summary>
public sealed class ForwardingMetrics
{
    public const string MeterName = "TellTail.Forwarding";

    private readonly Meter _meter;
    private readonly Counter<long> _sent;
    private readonly Counter<long> _failed;
    private readonly Counter<long> _dropped;

    public ForwardingMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        _sent = _meter.CreateCounter<long>("telltail.forwarding.events.sent", "{event}", "Events an output accepted.");
        _failed = _meter.CreateCounter<long>("telltail.forwarding.requests.failed", "{request}", "Requests to an output that failed (retried).");
        _dropped = _meter.CreateCounter<long>("telltail.forwarding.events.dropped", "{event}", "Events not forwarded to an output.");
    }

    internal void Sent(string output, int events) => _sent.Add(events, Tag(output));

    internal void Failed(string output) => _failed.Add(1, Tag(output));

    /// <param name="reason">
    /// <c>queue_full</c> (the queue's size limit, or the hand-off to it: then counted for every enabled output, before its
    /// filter), <c>rejected</c> (413 for a single event),
    /// <c>filter_error</c> (the output's filter is invalid or failed on the event), <c>error</c> (the queue couldn't be
    /// written or read) or <c>damaged</c> (a torn or corrupt record in the queue); the <c>reason</c> tag.
    /// </param>
    internal void Dropped(string output, string reason, long events)
    {
        if (events > 0)
        {
            _dropped.Add(events, Tag(output), new KeyValuePair<string, object?>("reason", reason));
        }
    }

    /// <summary>Gauges read from <paramref name="queues"/> (each output's name, queued bytes, queued events and lag in seconds).</summary>
    internal void ObserveQueues(Func<IEnumerable<(string Output, long Bytes, long Events, double Lag)>> queues)
    {
        _meter.CreateObservableGauge(
            "telltail.forwarding.queue.bytes", () => queues().Select(q => new Measurement<long>(q.Bytes, Tag(q.Output))), "By",
            "Disk space of an output's queue on this node.");
        _meter.CreateObservableGauge(
            "telltail.forwarding.queue.events", () => queues().Select(q => new Measurement<long>(q.Events, Tag(q.Output))), "{event}",
            "Events queued for an output on this node.");
        _meter.CreateObservableGauge(
            "telltail.forwarding.lag", () => queues().Select(q => new Measurement<double>(q.Lag, Tag(q.Output))), "s",
            "Age of the oldest event queued for an output on this node (0 when none).");
    }

    private static KeyValuePair<string, object?> Tag(string output) => new("output", output);
}
