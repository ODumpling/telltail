using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TellTail.Core.Net;
using TellTail.Data.Assistant;

namespace TellTail.Server;

/// <summary>One request to the model: a system prompt that stays the same across requests, and the user's turn.</summary>
/// <param name="JsonSchema">The JSON object the answer must be, where the API can enforce it (Anthropic); otherwise the prompt asks for it.</param>
/// <param name="Effort">
/// The Anthropic <c>output_config.effort</c> (<c>low</c>, <c>medium</c>, ...), sent only to models known to take it
/// (<see cref="AssistantClient.TakesEffort"/>). Claude Opus 5.5 always thinks and otherwise defaults to <c>medium</c>.
/// </param>
/// <param name="Cache">
/// Mark the system prompt for the Anthropic prompt cache. Only worth it at or above the API's minimum cacheable prefix
/// (512 tokens on current models): a shorter prompt is never cached, so the marker would do nothing.
/// </param>
public sealed record AssistantPrompt(string System, string User, JsonObject? JsonSchema = null, string? Effort = null, bool Cache = true);

/// <summary>The endpoint couldn't answer: <see cref="Exception.Message"/> says why, for the user; <see cref="Status"/> is the response to send.</summary>
public sealed class AssistantException(string message, int status = StatusCodes.Status502BadGateway) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// When a user's request to the assistant must be answered by: <c>Assistant:Timeout</c> after it started, shared by every
/// call to the endpoint it makes (asking again, retries). Start one with <see cref="AssistantClient.StartDeadline"/>.
/// </summary>
public readonly record struct AssistantDeadline(long Started, TimeSpan Timeout)
{
    /// <summary>The time left; zero or less once it has passed.</summary>
    public TimeSpan Remaining => Timeout - Stopwatch.GetElapsedTime(Started);
}

/// <summary>
/// Sends prompts to the configured language model endpoint: a chat completions API (<c>POST {base}/chat/completions</c>)
/// or the Anthropic Messages API (<c>POST {base}/v1/messages</c>). Guarded because the server makes the request: http(s)
/// only, no proxy, no redirects, connects only to addresses <see cref="OutboundAddressPolicy"/> allows (checked on the
/// resolved address), <c>Assistant:Timeout</c> per user request (an <see cref="AssistantDeadline"/> shared by every call,
/// retries included) and a cap on how much of a response is read. The API key goes only in its header; it is never
/// logged, and errors never echo the endpoint's response body.
/// <para>
/// At most one retry per call, within the deadline: after a 503 or 529 (overloaded), waiting as long as
/// <c>retry-after</c> asks if that leaves the retry at least as long again; and for chat completions, after a 400 saying
/// <c>max_tokens</c> isn't supported (some hosted reasoning models take only <c>max_completion_tokens</c>), with that
/// instead, remembered for the URL and model once that retry is answered. A 400 refusing the cap's value (too large for
/// the model) isn't retried: its error points at <c>Assistant:MaxOutputTokens</c>.
/// </para>
/// </summary>
public sealed partial class AssistantClient : IDisposable
{
    /// <summary>The Anthropic API version sent to the Claude API itself (<see cref="AnthropicHost"/>).</summary>
    public const string AnthropicVersion = "2026-10-21";

    /// <summary>
    /// The Anthropic API version sent to any other Messages API base URL: a gateway, or a platform in front of models that
    /// don't take <see cref="AnthropicVersion"/>. The requests use nothing the two versions treat differently.
    /// </summary>
    public const string GatewayAnthropicVersion = "2023-06-01";

    /// <summary>The Anthropic API's address when no base URL is set.</summary>
    public const string AnthropicBaseUrl = "https://api.anthropic.com";

    /// <summary>The Claude API's host. Only requests to it get the server-side fallback and <see cref="AnthropicVersion"/>.</summary>
    public const string AnthropicHost = "api.anthropic.com";

    /// <summary>The model used for Anthropic when none is set.</summary>
    public const string DefaultAnthropicModel = "claude-opus-5-5";

    /// <summary>The beta that lets a model the API's safety classifiers decline for retry the request on a fallback model.</summary>
    public const string FallbackBeta = "server-side-fallback-2026-07-01";

    /// <summary>Most response bytes read.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>How long to wait before retrying a 503 or 529 that sent no <c>retry-after</c>.</summary>
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>Models that take the server-side fallback (<see cref="FallbackBeta"/>) on the Claude API, by exact id.</summary>
    private static readonly string[] FallbackModels = ["claude-fable-5-2", "claude-fable-5-1", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5"];

    /// <summary>
    /// Models that take <c>output_config.effort</c> (Claude 4.6 and later), by id prefix from <c>claude-</c> on, so a
    /// gateway's id such as <c>anthropic.claude-opus-5-5</c> matches too. Older models (Claude Haiku 4.5, Sonnet 4.5) refuse it.
    /// </summary>
    private static readonly string[] EffortModels =
        ["claude-fable-5", "claude-mythos-5", "claude-opus-5", "claude-sonnet-5", "claude-haiku-5", "claude-opus-4-8", "claude-opus-4-7", "claude-opus-4-6", "claude-sonnet-4-6"];

    private readonly HttpClient _http;
    private readonly AssistantOptions _options;
    private readonly OutboundAddressPolicy _policy;
    private readonly ILogger<AssistantClient> _logger;

    // Chat completions URLs and models that refused max_tokens as unsupported, then answered with max_completion_tokens.
    private readonly ConcurrentDictionary<string, bool> _completionTokens = new(StringComparer.Ordinal);

    public AssistantClient(IOptions<AssistantOptions> options, ILogger<AssistantClient> logger)
    {
        _options = options.Value;
        _policy = Policy(_options);
        _logger = logger;
        _http = new HttpClient(CreateHandler(_policy, _options.Timeout), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TellTail-Assistant/1.0");
    }

    /// <summary>The address policy for <c>Assistant:*</c>.</summary>
    public static OutboundAddressPolicy Policy(AssistantOptions options) => new(options, AssistantOptions.SectionName, "the assistant");

    /// <summary>
    /// Null if <paramref name="url"/> can be saved as a base URL: absolute http(s), no query or fragment, no user info, and
    /// if the host is an IP address, one the policy allows. Host names are checked when sending.
    /// </summary>
    public string? Validate(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "Enter an absolute http:// or https:// URL.";
        }

        if (url.Length > AssistantSettings.MaxUrlLength)
        {
            return $"Use at most {AssistantSettings.MaxUrlLength} characters.";
        }

        // An empty user name (https://@host) leaves UserInfo empty: the authority as written is checked too.
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0 || Authority(url).Contains('@'))
        {
            return "Enter the base URL without a query string, fragment or user name; the API key has its own field.";
        }

        return _policy.CheckHost(uri);
    }

    /// <summary>The authority of an absolute URL as written: from after <c>://</c> to the first <c>/</c>, <c>\</c>, <c>?</c> or <c>#</c>.</summary>
    private static ReadOnlySpan<char> Authority(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal);
        var rest = start < 0 ? url.AsSpan() : url.AsSpan(start + 3);
        var end = rest.IndexOfAny(['/', '\\', '?', '#']);
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>The model the endpoint is sent: the saved one, else (Anthropic) <see cref="DefaultAnthropicModel"/>.</summary>
    public static string? ModelOf(AssistantSettings settings) =>
        settings.Model ?? (settings.Provider == AssistantProvider.Anthropic ? DefaultAnthropicModel : null);

    /// <summary>The base URL requests go to: <paramref name="baseUrl"/>, else (Anthropic) <see cref="AnthropicBaseUrl"/>; null if none.</summary>
    public static string? BaseUrlOf(AssistantProvider provider, string? baseUrl) =>
        baseUrl ?? (provider == AssistantProvider.Anthropic ? AnthropicBaseUrl : null);

    /// <summary>The request URL for <paramref name="settings"/>.</summary>
    public static Uri EndpointOf(AssistantSettings settings) => settings.Provider switch
    {
        AssistantProvider.Anthropic => new Uri($"{BaseUrlOf(settings.Provider, settings.BaseUrl)!.TrimEnd('/')}/v1/messages"),
        _ => new Uri($"{settings.BaseUrl!.TrimEnd('/')}/chat/completions"),
    };

    /// <summary>Whether <paramref name="endpoint"/> is the Claude API itself, not a gateway or another platform.</summary>
    public static bool IsClaudeApi(Uri endpoint) => endpoint.Host.Equals(AnthropicHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="model"/> is known to take <c>output_config.effort</c>. Dots count as dashes, so a
    /// gateway's <c>claude-opus-5.5</c> matches <c>claude-opus-5-5</c>; ids not known yet get no effort.
    /// </summary>
    public static bool TakesEffort(string model)
    {
        var id = model.Replace('.', '-');
        var at = id.IndexOf("claude-", StringComparison.Ordinal);
        return at >= 0 && EffortModels.Any(m => id.AsSpan(at).StartsWith(m, StringComparison.Ordinal));
    }

    /// <summary>A deadline <c>Assistant:Timeout</c> from now, for every call one user request makes.</summary>
    public AssistantDeadline StartDeadline() => new(Stopwatch.GetTimestamp(), _options.Timeout);

    /// <summary>Sends <paramref name="prompt"/> and returns the model's text answer, within <c>Assistant:Timeout</c> from now.</summary>
    /// <exception cref="AssistantException">The endpoint failed, refused, timed out or answered with nothing usable.</exception>
    public Task<string> CompleteAsync(AssistantSettings settings, AssistantPrompt prompt, CancellationToken cancellationToken) =>
        CompleteAsync(settings, prompt, StartDeadline(), cancellationToken);

    /// <summary>Sends <paramref name="prompt"/> and returns the model's text answer, by <paramref name="deadline"/>.</summary>
    /// <exception cref="AssistantException">The endpoint failed, refused, timed out or answered with nothing usable.</exception>
    public async Task<string> CompleteAsync(AssistantSettings settings, AssistantPrompt prompt, AssistantDeadline deadline, CancellationToken cancellationToken)
    {
        var model = ModelOf(settings) ?? throw new AssistantException("No model is set; an Admin sets one in Settings › Assistant.", StatusCodes.Status409Conflict);
        var endpoint = EndpointOf(settings);
        var anthropic = settings.Provider == AssistantProvider.Anthropic;
        var tokensKey = $"{endpoint}\n{model}";
        var completionTokens = !anthropic && _completionTokens.ContainsKey(tokensKey);
        var switched = false;
        if (deadline.Remaining <= TimeSpan.Zero)
        {
            throw TimedOut(deadline);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(deadline.Remaining);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = anthropic
                    ? AnthropicRequest(endpoint, settings.ApiKey, model, prompt)
                    : ChatRequest(endpoint, settings.ApiKey, model, prompt, completionTokens);
                using var response = await SendAsync(settings.Provider, request, timeout.Token);
                var body = await ReadJsonAsync(response, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    var text = anthropic ? AnthropicText(body) : ChatText(body);

                    // Remembered only once the endpoint took max_completion_tokens: one that ignores it would lose the cap.
                    if (switched)
                    {
                        _completionTokens[tokensKey] = true;
                    }

                    return text;
                }

                // Only the status and the error's type are logged: an error message can quote part of the key.
                LogRefused(settings.Provider, (int)response.StatusCode, ErrorType(body));
                var tokensError = response.StatusCode == HttpStatusCode.BadRequest ? MaxTokensErrorOf(body, completionTokens) : MaxTokensError.None;
                if (attempt == 0)
                {
                    if (RetryDelay(response, deadline.Remaining) is { } delay)
                    {
                        await Task.Delay(delay, timeout.Token);
                        continue;
                    }

                    if (!anthropic && !completionTokens && tokensError == MaxTokensError.Unsupported)
                    {
                        completionTokens = switched = true;
                        continue;
                    }
                }

                throw new AssistantException(tokensError == MaxTokensError.Cap
                    ? $"The assistant's endpoint refused the output limit of {_options.MaxOutputTokens} tokens as too large for the model (400). An Admin can lower Assistant:MaxOutputTokens."
                    : Refused(response.StatusCode));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw TimedOut(deadline);
        }
    }

    private static AssistantException TimedOut(AssistantDeadline deadline) =>
        new($"The assistant's endpoint didn't answer within {deadline.Timeout.TotalSeconds:0} seconds.", StatusCodes.Status504GatewayTimeout);

    /// <summary>How long to wait before retrying an overloaded answer (503, 529); null not to retry it.</summary>
    /// <param name="remaining">The time left of <c>Assistant:Timeout</c>: the retry must get at least as long as the wait.</param>
    internal static TimeSpan? RetryDelay(HttpResponseMessage response, TimeSpan remaining)
    {
        if (response.StatusCode is not (HttpStatusCode.ServiceUnavailable or (HttpStatusCode)529))
        {
            return null;
        }

        var after = response.Headers.RetryAfter;
        var delay = after?.Delta ?? (after?.Date is { } date ? date - DateTimeOffset.UtcNow : DefaultRetryDelay);
        delay = delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
        return delay * 2 < remaining ? delay : null;
    }

    /// <summary>
    /// The Messages API body: the system prompt marked for caching when <see cref="AssistantPrompt.Cache"/>, the answer's
    /// JSON schema enforced when there is one, the effort where the model takes it, and <c>fallbacks</c> when
    /// <paramref name="fallback"/> (the Claude API only). No thinking or sampling settings.
    /// </summary>
    internal static JsonObject AnthropicBody(string model, AssistantPrompt prompt, int maxTokens, bool fallback)
    {
        var system = new JsonObject { ["type"] = "text", ["text"] = prompt.System };
        if (prompt.Cache)
        {
            system["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
            ["system"] = new JsonArray(system),
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt.User }),
        };
        var output = new JsonObject();
        if (prompt.JsonSchema is { } schema)
        {
            output["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = schema.DeepClone() };
        }

        if (prompt.Effort is { } effort && TakesEffort(model))
        {
            output["effort"] = effort;
        }

        if (output.Count > 0)
        {
            body["output_config"] = output;
        }

        if (fallback)
        {
            body["fallbacks"] = "default";
        }

        return body;
    }

    /// <summary>
    /// The chat completions body (no sampling settings: some models refuse them). The output cap is <c>max_tokens</c>, or
    /// <c>max_completion_tokens</c> (<paramref name="completionTokens"/>) for endpoints that refused <c>max_tokens</c>.
    /// </summary>
    internal static JsonObject ChatBody(string model, AssistantPrompt prompt, int maxTokens, bool completionTokens = false) => new()
    {
        ["model"] = model,
        [completionTokens ? "max_completion_tokens" : "max_tokens"] = maxTokens,
        ["stream"] = false,
        ["messages"] = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = prompt.System },
            new JsonObject { ["role"] = "user", ["content"] = prompt.User }),
    };

    internal HttpRequestMessage AnthropicRequest(Uri endpoint, string? apiKey, string model, AssistantPrompt prompt)
    {
        // The server-side fallback exists only on the Claude API: a gateway or another platform would refuse the request.
        var claudeApi = IsClaudeApi(endpoint);
        var fallback = claudeApi && FallbackModels.Contains(model, StringComparer.Ordinal);
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent(AnthropicBody(model, prompt, _options.MaxOutputTokens, fallback)) };
        request.Headers.Add("anthropic-version", claudeApi ? AnthropicVersion : GatewayAnthropicVersion);
        if (fallback)
        {
            request.Headers.Add("anthropic-beta", FallbackBeta);
        }

        if (apiKey is not null)
        {
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private HttpRequestMessage ChatRequest(Uri endpoint, string? apiKey, string model, AssistantPrompt prompt, bool completionTokens)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent(ChatBody(model, prompt, _options.MaxOutputTokens, completionTokens)) };
        if (apiKey is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(AssistantProvider provider, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex) when (OutboundConnection.Blocked(ex) is { } blocked)
        {
            // The reason names addresses and configuration keys: it goes to the log for an Admin, not to every Viewer.
            LogBlocked(provider, blocked.Message);
            throw new AssistantException("The assistant's endpoint can't be reached from here: the server doesn't allow its address. An Admin can find why in the server log.");
        }
        catch (HttpRequestException ex)
        {
            LogFailed(provider, ex.HttpRequestError.ToString());
            throw new AssistantException("Couldn't connect to the assistant's endpoint. Check its URL in Settings › Assistant.");
        }
    }

    /// <summary>What a chat completions 400 says about the output cap.</summary>
    internal enum MaxTokensError
    {
        /// <summary>Nothing (or the error isn't about the cap).</summary>
        None,

        /// <summary><c>max_tokens</c> isn't supported: send <c>max_completion_tokens</c> instead.</summary>
        Unsupported,

        /// <summary>The cap that was sent was refused for its value (too large for the model, say).</summary>
        Cap,
    }

    /// <summary>
    /// Reads a 400's <c>error</c>: <see cref="MaxTokensError.Unsupported"/> when it is about <c>max_tokens</c> and says it is
    /// unsupported (<c>code: unsupported_parameter</c>, or "unsupported"/"not supported" in the message), or its message
    /// names <c>max_completion_tokens</c>; <see cref="MaxTokensError.Cap"/> when it is otherwise about the cap that was sent.
    /// </summary>
    /// <param name="completionTokens">The request sent <c>max_completion_tokens</c>, not <c>max_tokens</c>.</param>
    internal static MaxTokensError MaxTokensErrorOf(JsonElement body, bool completionTokens)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
        {
            return MaxTokensError.None;
        }

        var param = error.TryGetProperty("param", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "";
        var sent = completionTokens ? "max_completion_tokens" : "max_tokens";
        if (param != sent && !message.Contains(sent, StringComparison.Ordinal))
        {
            return !completionTokens && message.Contains("max_completion_tokens", StringComparison.Ordinal) ? MaxTokensError.Unsupported : MaxTokensError.None;
        }

        var unsupported = code == "unsupported_parameter"
            || message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || (!completionTokens && message.Contains("max_completion_tokens", StringComparison.Ordinal));
        return unsupported ? MaxTokensError.Unsupported : MaxTokensError.Cap;
    }

    private static string AnthropicText(JsonElement body)
    {
        var stop = body.TryGetProperty("stop_reason", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        if (stop == "refusal")
        {
            throw new AssistantException("The model declined to answer this.", StatusCodes.Status422UnprocessableEntity);
        }

        if (stop == "max_tokens")
        {
            throw new AssistantException("The model's answer was cut off; an Admin can raise Assistant:MaxOutputTokens.");
        }

        var text = new StringBuilder();
        if (body.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object && block.TryGetProperty("type", out var type) && type.ValueEquals("text")
                    && block.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    text.Append(t.GetString());
                }
            }
        }

        return NonEmpty(text.ToString());
    }

    private static string ChatText(JsonElement body)
    {
        if (!body.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
            || choices[0].ValueKind != JsonValueKind.Object)
        {
            throw new AssistantException("The assistant's endpoint answered without a message. Check that it is a chat completions API.");
        }

        var choice = choices[0];
        if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueEquals("length"))
        {
            throw new AssistantException("The model's answer was cut off; an Admin can raise Assistant:MaxOutputTokens.");
        }

        var content = choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var c) ? c : default;
        return NonEmpty(content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(),

            // Some servers send content parts: [{"type": "text", "text": "..."}].
            JsonValueKind.Array => string.Concat(content.EnumerateArray().Select(PartText)),
            _ => null,
        });
    }

    private static string? PartText(JsonElement part) => part.ValueKind switch
    {
        JsonValueKind.String => part.GetString(),
        JsonValueKind.Object when part.TryGetProperty("type", out var type) && type.ValueEquals("text")
            && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String => text.GetString(),
        _ => null,
    };

    private static string NonEmpty(string? text)
    {
        // Some self-hosted reasoning models write their reasoning inline.
        var answer = ThinkBlock().Replace(text ?? "", "").Trim();
        return answer.Length > 0 ? answer : throw new AssistantException("The model gave an empty answer. Try again, or rephrase.");
    }

    private static string Refused(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            $"The assistant's endpoint refused the request ({(int)status}). Check the API key in Settings › Assistant.",
        HttpStatusCode.NotFound => "The assistant's endpoint answered 404. Check its URL and model in Settings › Assistant.",
        HttpStatusCode.TooManyRequests => "The assistant's endpoint is busy or over its quota (429). Try again later.",
        HttpStatusCode.ServiceUnavailable or (HttpStatusCode)529 => $"The assistant's endpoint is overloaded ({(int)status}). Try again later.",
        >= HttpStatusCode.InternalServerError => $"The assistant's endpoint failed ({(int)status}). Try again later.",
        _ => $"The assistant's endpoint refused the request ({(int)status}). Check its model in Settings › Assistant.",
    };

    private static string? ErrorType(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
        && error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString() is { Length: <= 100 } t ? t : null
            : null;

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new AssistantException("The assistant's endpoint sent too large an answer.");
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(buffer.ToArray());
        }
        catch (JsonException)
        {
            if (!response.IsSuccessStatusCode)
            {
                return default;
            }

            throw new AssistantException("The assistant's endpoint didn't answer with JSON. Check its URL in Settings › Assistant.");
        }
    }

    private static StringContent JsonContent(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static SocketsHttpHandler CreateHandler(OutboundAddressPolicy policy, TimeSpan timeout) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        ConnectTimeout = timeout,
        MaxResponseHeadersLength = 64,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = (context, cancellationToken) => OutboundConnection.ConnectAsync(policy, context, cancellationToken),
    };

    public void Dispose() => _http.Dispose();

    [GeneratedRegex(@"<think>.*?</think>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ThinkBlock();

    [LoggerMessage(LogLevel.Warning, "Assistant request ({Provider}) failed: {Error}")]
    private partial void LogFailed(AssistantProvider provider, string error);

    [LoggerMessage(LogLevel.Warning, "Assistant request ({Provider}) blocked: {Reason}")]
    private partial void LogBlocked(AssistantProvider provider, string reason);

    [LoggerMessage(LogLevel.Warning, "Assistant endpoint ({Provider}) answered {Status} ({ErrorType})")]
    private partial void LogRefused(AssistantProvider provider, int status, string? errorType);
}
