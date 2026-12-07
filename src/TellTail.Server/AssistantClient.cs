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
/// Sends prompts to the configured language model endpoint: a chat completions API (<c>POST {base}/chat/completions</c>)
/// or the Anthropic Messages API (<c>POST {base}/v1/messages</c>). Guarded because the server makes the request: http(s)
/// only, no proxy, no redirects, connects only to addresses <see cref="OutboundAddressPolicy"/> allows (checked on the
/// resolved address), <c>Assistant:Timeout</c> per request (a retry included) and a cap on how much of a response is
/// read. The API key goes only in its header; it is never logged, and errors never echo the endpoint's response body.
/// <para>
/// At most one retry, within the timeout: after a 503 or 529 (overloaded), waiting as long as <c>retry-after</c> asks if
/// that leaves the retry at least as long again; and for chat completions, after a 400 that names <c>max_tokens</c> (some
/// hosted reasoning models take only <c>max_completion_tokens</c>), with that instead, remembered for the URL and model.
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

    // Chat completions URLs and models that refused max_tokens with a 400: they are sent max_completion_tokens.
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

        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
        {
            return "Enter the base URL without a query string, fragment or user name; the API key has its own field.";
        }

        return _policy.CheckHost(uri);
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

    /// <summary>Whether <paramref name="model"/> is known to take <c>output_config.effort</c>.</summary>
    public static bool TakesEffort(string model)
    {
        var at = model.IndexOf("claude-", StringComparison.Ordinal);
        return at >= 0 && EffortModels.Any(m => model.AsSpan(at).StartsWith(m, StringComparison.Ordinal));
    }

    /// <summary>Sends <paramref name="prompt"/> and returns the model's text answer.</summary>
    /// <exception cref="AssistantException">The endpoint failed, refused, timed out or answered with nothing usable.</exception>
    public async Task<string> CompleteAsync(AssistantSettings settings, AssistantPrompt prompt, CancellationToken cancellationToken)
    {
        var model = ModelOf(settings) ?? throw new AssistantException("No model is set; an Admin sets one in Settings › Assistant.", StatusCodes.Status409Conflict);
        var endpoint = EndpointOf(settings);
        var anthropic = settings.Provider == AssistantProvider.Anthropic;
        var tokensKey = $"{endpoint}\n{model}";
        var completionTokens = !anthropic && _completionTokens.ContainsKey(tokensKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        var started = Stopwatch.GetTimestamp();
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
                    return anthropic ? AnthropicText(body) : ChatText(body);
                }

                // Only the status and the error's type are logged: an error message can quote part of the key.
                LogRefused(settings.Provider, (int)response.StatusCode, ErrorType(body));
                if (attempt == 0)
                {
                    if (RetryDelay(response, _options.Timeout - Stopwatch.GetElapsedTime(started)) is { } delay)
                    {
                        await Task.Delay(delay, timeout.Token);
                        continue;
                    }

                    if (!anthropic && !completionTokens && response.StatusCode == HttpStatusCode.BadRequest && NamesMaxTokens(body))
                    {
                        completionTokens = _completionTokens[tokensKey] = true;
                        continue;
                    }
                }

                throw new AssistantException(Refused(response.StatusCode));
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AssistantException($"The assistant's endpoint didn't answer within {_options.Timeout.TotalSeconds:0} seconds.", StatusCodes.Status504GatewayTimeout);
        }
    }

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

    private static bool NamesMaxTokens(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
        && ((error.TryGetProperty("param", out var param) && param.ValueEquals("max_tokens"))
            || (error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                && message.GetString()!.Contains("max_tokens", StringComparison.Ordinal)));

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
