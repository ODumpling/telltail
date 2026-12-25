using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Net;
using TellTail.Data;
using TellTail.Data.HttpChecks;
using TellTail.Ingest;

namespace TellTail.Server;

/// <summary>What a check run found (the events' <c>Outcome</c>).</summary>
public static class HttpCheckOutcome
{
    /// <summary>The expected status (and body, if set).</summary>
    public const string Ok = "ok";

    /// <summary>A response with a status code that isn't expected.</summary>
    public const string Status = "status";

    /// <summary>The expected status, but the body doesn't contain or match the expected text.</summary>
    public const string Body = "body";

    /// <summary>No complete response within the check's timeout.</summary>
    public const string Timeout = "timeout";

    /// <summary>The host name didn't resolve.</summary>
    public const string Dns = "dns";

    /// <summary>The connection was refused, reset or couldn't be made.</summary>
    public const string Connect = "connect";

    /// <summary>The TLS handshake failed (e.g. an untrusted or expired certificate, or a name mismatch).</summary>
    public const string Tls = "tls";

    /// <summary>The address is one checks may not reach (<c>HttpChecks:AllowLoopback</c>, <c>AllowPrivateNetworks</c>, ...).</summary>
    public const string Blocked = "blocked";

    /// <summary>Too many redirects, or one to a URL that can't be followed.</summary>
    public const string Redirect = "redirect";

    /// <summary>Any other failure (e.g. the connection closed mid-response).</summary>
    public const string Error = "error";
}

/// <summary>One run of a check.</summary>
/// <param name="StatusCode">The final response's status; null without a response.</param>
/// <param name="DurationMs">From the start of the request to the end of the response or the first 64 KiB of its body (or the failure).</param>
/// <param name="Error">Why it failed; null on success. Never the response body.</param>
/// <param name="CertificateExpiresInDays">The last hop is HTTPS: whole days until its server certificate's expiry (negative once expired).</param>
public sealed record HttpCheckResult(
    DateTimeOffset At,
    bool Success,
    string Outcome,
    int? StatusCode,
    int DurationMs,
    string? Error,
    int? CertificateExpiresInDays);

/// <summary>
/// Runs a check and stores the run as an event (through the ingest filters, default redaction rules and ingest queue, as
/// for any event without an API key), then saves the latest result on the check: when its outcome changes, else at most
/// once a minute per check and node (a run by hand always saves).
/// </summary>
/// <remarks>
/// Every run uses a new connection (no pooling: the latency includes connecting, and the TLS certificate is seen each
/// time), no proxy and no cookies, connects only to addresses <see cref="OutboundAddressPolicy"/> allows (checked on the
/// resolved address of every connection, redirects included), and reads the final response to its end or to the first
/// <see cref="MaxResponseBytes"/> of its body (never more). Redirects (when followed) keep the method and body for 307
/// and 308 and become GET for 303 (and 301/302 after POST); the check's headers, and a body, go only to the URL's own
/// origin (a 307/308 that would resend a body to another origin isn't followed). Only methods in
/// <see cref="HttpCheckOptions.AllowedMethods"/> are sent.
/// </remarks>
public sealed partial class HttpCheckRunner(
    IngestQueue queue,
    IngestFilters filters,
    IngestRedaction redaction,
    IServiceScopeFactory scopes,
    MetadataRestoreGate restores,
    IOptions<HttpCheckOptions> options,
    IOptions<IngestOptions> ingestOptions,
    TimeProvider time,
    ILogger<HttpCheckRunner> logger)
{
    /// <summary>Most response body bytes read (and matched against the expected body); the rest is never read.</summary>
    public const int MaxResponseBytes = 64 * 1024;

    /// <summary>Most redirects a check follows.</summary>
    public const int MaxRedirects = 5;

    /// <summary>The events' <c>@Service</c>.</summary>
    public const string Service = "telltail.httpcheck";

    public const string SuccessTemplate = "HTTP check {CheckName} OK: {StatusCode} in {DurationMs} ms";
    public const string FailureTemplate = "HTTP check {CheckName} failed ({Outcome}): {Error}";

    /// <summary>Properties every check event has (a check's own properties can't use these names).</summary>
    public static readonly IReadOnlySet<string> ReservedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CheckId", "CheckName", "Url", "Method", "StatusCode", "DurationMs", "Success", "Outcome", "Error", "CertificateExpiresInDays",
    };

    private static readonly TimeSpan SaveEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private readonly OutboundAddressPolicy _policy = Policy(options.Value);
    private readonly ConcurrentDictionary<int, (int Version, string Outcome, DateTimeOffset At)> _saved = new();
    private readonly ConcurrentDictionary<int, Regex> _patterns = new();
    private readonly IReadOnlySet<string> _allowedMethods =
        HttpCheckOptions.ParseMethods(options.Value.AllowedMethods) ?? HttpCheckOptions.ParseMethods(new HttpCheckOptions().AllowedMethods)!;

    /// <summary>The methods checks may use on this server (<c>HttpChecks:AllowedMethods</c>).</summary>
    public IReadOnlySet<string> AllowedMethods => _allowedMethods;

    /// <summary>The address policy for <c>HttpChecks:*</c>.</summary>
    public static OutboundAddressPolicy Policy(HttpCheckOptions options) => new(options, "HttpChecks", "HTTP checks");

    /// <summary>Null if checks may reach <paramref name="uri"/>'s host as far as can be told before connecting (an IP address), else why not.</summary>
    public string? CheckHost(Uri uri) => _policy.CheckHost(uri);

    /// <summary>Why a check can't use <paramref name="method"/> (not in <c>HttpChecks:AllowedMethods</c>).</summary>
    public static string MethodNotAllowed(string method) =>
        $"{method} isn't allowed on this server; an admin can allow it with HttpChecks:AllowedMethods.";

    /// <summary>
    /// Runs <paramref name="check"/>, stores the event and saves the latest result. Storing and saving are logged when
    /// they fail, not thrown: the run's result stands either way.
    /// </summary>
    /// <param name="readIn">
    /// <see cref="MetadataRestoreGate.Generation"/> taken before <paramref name="check"/> was read: the result isn't saved
    /// if the metadata was restored since.
    /// </param>
    /// <param name="manual">Run by hand: the result is always saved.</param>
    public async Task<HttpCheckResult> RunAsync(HttpCheck check, long readIn, bool manual, CancellationToken cancellationToken)
    {
        var result = await ExecuteAsync(check, cancellationToken);
        try
        {
            await StoreAsync(check, result, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogStoreFailed(ex, check.Name);
        }

        try
        {
            await SaveAsync(check, readIn, result, manual, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogSaveFailed(ex, check.Name);
        }

        return result;
    }

    /// <summary>Makes the request and judges the response; doesn't store anything.</summary>
    public async Task<HttpCheckResult> ExecuteAsync(HttpCheck check, CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        var started = time.GetTimestamp();
        var timeout = TimeSpan.FromSeconds(check.TimeoutSeconds);
        var tls = new TlsSeen();
        var url = new Uri(check.Url);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        int Elapsed() => (int)Math.Min(int.MaxValue, Math.Round(time.GetElapsedTime(started).TotalMilliseconds));

        // The certificate is the last hop's, and only when that hop is HTTPS. The duration is up to now unless given.
        HttpCheckResult Finish(string outcome, int? status, string? error, int? durationMs = null) => new(
            at,
            outcome == HttpCheckOutcome.Ok,
            outcome,
            status,
            durationMs ?? Elapsed(),
            error is null ? null : Truncate(error, HttpCheck.MaxErrorLength),
            url.Scheme == Uri.UriSchemeHttps && tls.NotAfter is { } notAfter ? (int)Math.Floor((notAfter - time.GetUtcNow()).TotalDays) : null);

        if (!_allowedMethods.Contains(check.Method))
        {
            return Finish(HttpCheckOutcome.Blocked, null, $"Blocked: {MethodNotAllowed(check.Method)}");
        }

        int? status = null;
        try
        {
            using var handler = CreateHandler(_policy, tls);
            using var client = new HttpMessageInvoker(handler, disposeHandler: false);
            var origin = url;
            var method = check.Method;
            var body = check.Body;
            for (var hop = 0; ; hop++)
            {
                (status, tls.NotAfter, tls.Errors) = (null, null, null);
                if (_policy.CheckHost(url) is { } blocked)
                {
                    return Finish(HttpCheckOutcome.Blocked, null, $"Blocked: {blocked}");
                }

                using var request = CreateRequest(check, url, method, body, SameOrigin(url, origin));
                using var response = await client.SendAsync(request, deadline.Token);
                status = (int)response.StatusCode;
                if (check.FollowRedirects && IsRedirect(response.StatusCode))
                {
                    if (response.Headers.Location is not { } location)
                    {
                        return Finish(HttpCheckOutcome.Redirect, status, $"HTTP {status} without a Location header.");
                    }

                    if (hop == MaxRedirects)
                    {
                        return Finish(HttpCheckOutcome.Redirect, status, $"More than {MaxRedirects} redirects.");
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                    {
                        return Finish(HttpCheckOutcome.Redirect, status, $"HTTP {status} redirects to a {next.Scheme} URL, which can't be followed.");
                    }

                    if (response.StatusCode == HttpStatusCode.SeeOther
                        || (method == "POST" && response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found))
                    {
                        method = method == "HEAD" ? "HEAD" : "GET";
                        body = null;
                    }

                    // 307 and 308 resend the body; like the headers, it goes only to the check's own origin (dropping it
                    // would change the request).
                    if (body is not null && !SameOrigin(next, origin))
                    {
                        return Finish(HttpCheckOutcome.Redirect, status, $"HTTP {status} redirects to another origin with a request body; not followed.");
                    }

                    url = new UriBuilder(next) { Fragment = "" }.Uri;
                    continue;
                }

                // The response to its end, or to the first MaxResponseBytes of its body, within the timeout: a stalled
                // body times out, and the duration includes reading it. The rest is never read (disposing the response
                // closes the connection).
                var (buffer, read) = method == "HEAD" ? ([], 0) : await ReadBodyAsync(response, deadline.Token);
                var duration = Elapsed(); // Not the decoding and matching below.
                if (!HttpStatusRanges.Parse(check.ExpectedStatus).Matches(status.Value))
                {
                    return Finish(HttpCheckOutcome.Status, status, $"Expected status {check.ExpectedStatus}, got {status}.", duration);
                }

                if (check.ExpectedBody is { } expected)
                {
                    var text = EncodingOf(response.Content.Headers.ContentType).GetString(buffer, 0, read);
                    if (MatchBody(check, expected, text) is { } mismatch)
                    {
                        return Finish(HttpCheckOutcome.Body, status, mismatch, duration);
                    }
                }

                return Finish(HttpCheckOutcome.Ok, status, null, duration);
            }
        }
        catch (Exception ex) when ((ex is OperationCanceledException || (ex is IOException or HttpRequestException && deadline.IsCancellationRequested))
            && !cancellationToken.IsCancellationRequested)
        {
            return Finish(
                HttpCheckOutcome.Timeout,
                status,
                status is null ? $"No response within {check.TimeoutSeconds} s." : $"The response didn't finish within {check.TimeoutSeconds} s.");
        }
        catch (HttpRequestException ex) when (OutboundConnection.Blocked(ex) is { } blocked)
        {
            return Finish(HttpCheckOutcome.Blocked, null, blocked.Message);
        }
        catch (HttpRequestException ex)
        {
            var (outcome, error) = Classify(ex, tls);
            return Finish(outcome, status, error);
        }
        catch (Exception ex) when ((ex is IOException or InvalidOperationException) && !cancellationToken.IsCancellationRequested)
        {
            return Finish(HttpCheckOutcome.Error, status, ex.Message);
        }
    }

    /// <summary>The attributes <see cref="ToEvent"/> gives every run (besides the check's own properties).</summary>
    public static readonly IReadOnlyList<string> EventAttributes =
        ["CheckId", "CheckName", "Url", "Method", "Success", "Outcome", "DurationMs", "StatusCode", "Error", "CertificateExpiresInDays"];

    /// <summary>The run as an event (see the docs' HTTP checks page for its shape).</summary>
    public static LogEvent ToEvent(HttpCheck check, HttpCheckResult result)
    {
        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in check.Properties)
        {
            attributes[name] = JsonSerializer.SerializeToElement(value);
        }

        attributes["CheckId"] = JsonSerializer.SerializeToElement(check.Id);
        attributes["CheckName"] = JsonSerializer.SerializeToElement(check.Name);
        attributes["Url"] = JsonSerializer.SerializeToElement(check.Url);
        attributes["Method"] = JsonSerializer.SerializeToElement(check.Method);
        attributes["Success"] = JsonSerializer.SerializeToElement(result.Success);
        attributes["Outcome"] = JsonSerializer.SerializeToElement(result.Outcome);
        attributes["DurationMs"] = JsonSerializer.SerializeToElement(result.DurationMs);
        if (result.StatusCode is { } status)
        {
            attributes["StatusCode"] = JsonSerializer.SerializeToElement(status);
        }

        if (result.Error is { } error)
        {
            attributes["Error"] = JsonSerializer.SerializeToElement(error);
        }

        if (result.CertificateExpiresInDays is { } days)
        {
            attributes["CertificateExpiresInDays"] = JsonSerializer.SerializeToElement(days);
        }

        var template = result.Success ? SuccessTemplate : FailureTemplate;
        return new LogEvent
        {
            Id = Guid.CreateVersion7(result.At),
            Timestamp = result.At,
            IngestedAt = result.At,
            Level = result.Success ? LogLevels.Information : LogLevels.Error,
            MessageTemplate = template,
            Message = MessageTemplates.Render(template, attributes),
            TemplateHash = MessageTemplates.Hash(template),
            Service = Service,
            Attributes = attributes,
        };
    }

    private async Task StoreAsync(HttpCheck check, HttpCheckResult result, CancellationToken cancellationToken)
    {
        IReadOnlyList<LogEvent> events = [ToEvent(check, result) with { IngestedAt = time.GetUtcNow() }];
        events = await filters.ApplyAsync(events, null, cancellationToken);
        if (events.Count == 0)
        {
            return;
        }

        events = (await redaction.GetAsync(null, cancellationToken)).Apply(events);
        var retryAfter = ingestOptions.Value.RetryAfter > TimeSpan.FromMilliseconds(50) ? ingestOptions.Value.RetryAfter : TimeSpan.FromMilliseconds(50);
        for (var attempt = 1; ; attempt++)
        {
            switch (queue.TryEnqueue(events, out var committed))
            {
                case EnqueueResult.Accepted:
                    await committed.WaitAsync(cancellationToken);
                    return;
                case EnqueueResult.Full when attempt < 5:
                    await Task.Delay(retryAfter, time, cancellationToken);
                    break;
                case EnqueueResult.Throttled when attempt < 5:
                    // As long as the allowance takes to come back (up to a minute after a large batch), not the queue's poll.
                    await Task.Delay(queue.Records?.RetryAfter() ?? retryAfter, time, cancellationToken);
                    break;
                default:
                    LogNotStored(check.Name);
                    return;
            }
        }
    }

    /// <summary>
    /// Saves the latest result, unless the check was edited since it was read (a new version): a run of the old version
    /// mustn't overwrite the new version's result, or bring back the one an edit of the URL or method cleared. Nor after
    /// a restore since it was read: the restored check may have the same id and version.
    /// </summary>
    private async Task SaveAsync(HttpCheck check, long readIn, HttpCheckResult result, bool manual, CancellationToken cancellationToken)
    {
        var id = check.Id;
        // Throttled per version: after an edit on any node (a new version) the next result is saved, so a cleared latest
        // result doesn't read "never run" for long.
        if (!manual && _saved.TryGetValue(id, out var saved) && saved.Version == check.Version && saved.Outcome == result.Outcome
            && result.At - saved.At < SaveEvery)
        {
            return;
        }

        using var hold = await restores.TryEnterAsync(readIn, cancellationToken);
        if (hold is null)
        {
            return;
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var updated = await db.HttpChecks.Where(c => c.Id == id && c.Version == check.Version).ExecuteUpdateAsync(
            u => u.SetProperty(c => c.LastRunAt, result.At)
                .SetProperty(c => c.LastOutcome, result.Outcome)
                .SetProperty(c => c.LastStatusCode, result.StatusCode)
                .SetProperty(c => c.LastDurationMs, result.DurationMs)
                .SetProperty(c => c.LastError, result.Error),
            cancellationToken);
        if (updated > 0)
        {
            if (_saved.Count >= 4 * HttpCheckEndpoints.MaxChecks)
            {
                _saved.Clear();
            }

            _saved[id] = (check.Version, result.Outcome, result.At);
        }
    }

    /// <summary>Forgets a changed or deleted check's save throttle and expected-body pattern.</summary>
    public void Forget(int id)
    {
        _saved.TryRemove(id, out _);
        _patterns.TryRemove(id, out _);
    }

    /// <summary>Forgets the save throttle and pattern of every check but <paramref name="ids"/> (the ones the scheduler runs).</summary>
    public void Retain(IReadOnlySet<int> ids)
    {
        foreach (var id in _saved.Keys.Where(id => !ids.Contains(id)))
        {
            _saved.TryRemove(id, out _);
        }

        foreach (var id in _patterns.Keys.Where(id => !ids.Contains(id)))
        {
            _patterns.TryRemove(id, out _);
        }
    }

    private static HttpRequestMessage CreateRequest(HttpCheck check, Uri url, string method, string? body, bool sameOrigin)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url) { Version = HttpVersion.Version11 };
        request.Headers.ConnectionClose = true;
        request.Headers.UserAgent.ParseAdd("TellTail-HttpCheck/1.0");
        if (body is not null)
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            request.Content.Headers.TryAddWithoutValidation("Content-Type", check.ContentType ?? "application/json");
        }

        if (sameOrigin)
        {
            foreach (var header in check.Headers)
            {
                if (header.Name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.UserAgent.Clear();
                }

                // Content headers (Content-Language, ...) describe the body: saving refuses them without one, and they
                // go with it (not after a redirect that turned the request into a GET without a body). Request headers
                // take every other name: response-only ones (ETag, Server, ...) are sent as custom headers.
                if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value))
                {
                    request.Content?.Headers.TryAddWithoutValidation(header.Name, header.Value);
                }
            }
        }

        return request;
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme == b.Scheme && a.Port == b.Port && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>The body up to its end or <see cref="MaxResponseBytes"/>, whichever comes first.</summary>
    private static async Task<(byte[] Buffer, int Length)> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[MaxResponseBytes];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken)) > 0)
        {
            read += n;
        }

        return (buffer, read);
    }

    private static Encoding EncodingOf(MediaTypeHeaderValue? contentType)
    {
        try
        {
            return contentType?.CharSet is { Length: > 0 } charset ? Encoding.GetEncoding(charset.Trim('"')) : Encoding.UTF8;
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>Null if <paramref name="text"/> has the expected body, else why not (never the body itself).</summary>
    private string? MatchBody(HttpCheck check, string expected, string text)
    {
        if (!check.ExpectedBodyIsRegex)
        {
            return text.Contains(expected, StringComparison.Ordinal) ? null : "The body doesn't contain the expected text.";
        }

        try
        {
            return Pattern(check.Id, expected).IsMatch(text) ? null : "The body doesn't match the expected pattern.";
        }
        catch (RegexMatchTimeoutException)
        {
            return "Matching the expected pattern took too long.";
        }
        catch (ArgumentException)
        {
            return "The expected pattern isn't a valid regular expression.";
        }
    }

    /// <summary>
    /// The check's expected-body pattern, parsed once per check and pattern (the static <see cref="Regex"/> cache holds
    /// only 15). Bounded: at most a few times <see cref="HttpCheckEndpoints.MaxChecks"/> entries.
    /// </summary>
    private Regex Pattern(int checkId, string pattern)
    {
        if (_patterns.TryGetValue(checkId, out var regex) && regex.ToString() == pattern)
        {
            return regex;
        }

        regex = new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout);
        if (_patterns.Count >= 4 * HttpCheckEndpoints.MaxChecks)
        {
            _patterns.Clear();
        }

        _patterns[checkId] = regex;
        return regex;
    }

    private static (string Outcome, string Error) Classify(HttpRequestException ex, TlsSeen tls)
    {
        var socket = Inner<SocketException>(ex);
        if (ex.HttpRequestError == HttpRequestError.NameResolutionError
            || socket?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain)
        {
            return (HttpCheckOutcome.Dns, ex.Message);
        }

        if (ex.HttpRequestError == HttpRequestError.SecureConnectionError || Inner<AuthenticationException>(ex) is not null)
        {
            return (HttpCheckOutcome.Tls, tls.Errors is { } errors and not SslPolicyErrors.None
                ? $"The server's certificate isn't trusted ({errors})."
                : Inner<AuthenticationException>(ex)?.Message ?? ex.Message);
        }

        if (socket is not null || ex.HttpRequestError == HttpRequestError.ConnectionError)
        {
            return (HttpCheckOutcome.Connect, socket is null ? ex.Message : $"{ex.Message} ({socket.SocketErrorCode})");
        }

        return (HttpCheckOutcome.Error, ex.Message);
    }

    private static T? Inner<T>(Exception? exception)
        where T : Exception
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is T match)
            {
                return match;
            }
        }

        return null;
    }

    private static string Truncate(string text, int length)
    {
        text = text.ReplaceLineEndings(" ");
        return text.Length <= length ? text : text[..(length - 1)] + "…";
    }

    private static SocketsHttpHandler CreateHandler(OutboundAddressPolicy policy, TlsSeen tls) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        MaxResponseHeadersLength = 64,
        MaxResponseDrainSize = 0,
        ConnectCallback = (context, cancellationToken) => OutboundConnection.ConnectAsync(policy, context, cancellationToken),
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
            {
                tls.Errors = errors;
                if (certificate is X509Certificate2 x509)
                {
                    tls.NotAfter = new DateTimeOffset(x509.NotAfter.ToUniversalTime(), TimeSpan.Zero);
                }

                return errors == SslPolicyErrors.None;
            },
        },
    };

    /// <summary>The TLS handshake of the current hop (reset on every hop): its certificate's expiry and validation errors.</summary>
    private sealed class TlsSeen
    {
        public DateTimeOffset? NotAfter { get; set; }

        public SslPolicyErrors? Errors { get; set; }
    }

    [LoggerMessage(LogLevel.Warning, "HTTP check {Check}: its event was not stored (the ingest queue is full or closed, the ingest rate limit is used up, or the storage limit is reached)")]
    private partial void LogNotStored(string check);

    [LoggerMessage(LogLevel.Error, "HTTP check {Check}: its event could not be stored")]
    private partial void LogStoreFailed(Exception exception, string check);

    [LoggerMessage(LogLevel.Warning, "HTTP check {Check}: its latest result could not be saved")]
    private partial void LogSaveFailed(Exception exception, string check);
}

/// <summary>Expected status codes: codes and ranges, comma-separated (<c>200-299</c>, <c>200,204,301-302</c>).</summary>
public sealed class HttpStatusRanges
{
    private static readonly ConcurrentDictionary<string, HttpStatusRanges> Cache = new(StringComparer.Ordinal);

    private readonly (int From, int To)[] _ranges;

    private HttpStatusRanges((int From, int To)[] ranges) => _ranges = ranges;

    public bool Matches(int status) => _ranges.Any(r => status >= r.From && status <= r.To);

    /// <summary>The ranges in <paramref name="text"/>, or <paramref name="error"/>.</summary>
    public static HttpStatusRanges? TryParse(string text, out string? error)
    {
        error = null;
        var ranges = new List<(int, int)>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', StringSplitOptions.TrimEntries);
            if (bounds.Length is < 1 or > 2 || !TryCode(bounds[0], out var from) || !TryCode(bounds[^1], out var to) || to < from)
            {
                error = "List status codes (100–599) and ranges, comma-separated, such as 200-299 or 200,204,301-302.";
                return null;
            }

            ranges.Add((from, to));
        }

        return new HttpStatusRanges([.. ranges]);
    }

    /// <summary>Parses text saved after validation (cached).</summary>
    public static HttpStatusRanges Parse(string text) =>
        Cache.Count < 1000 ? Cache.GetOrAdd(text, t => TryParse(t, out _) ?? new HttpStatusRanges([])) : TryParse(text, out _) ?? new HttpStatusRanges([]);

    private static bool TryCode(string text, out int code) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out code) && code is >= 100 and <= 599;
}
