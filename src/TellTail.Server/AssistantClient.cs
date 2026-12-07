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

/// <summary>One request to the model: a system prompt that stays the same across requests (cached where the API caches), and the user's turn.</summary>
/// <param name="JsonSchema">The JSON object the answer must be, where the API can enforce it (Anthropic); otherwise the prompt asks for it.</param>
public sealed record AssistantPrompt(string System, string User, JsonObject? JsonSchema = null);

/// <summary>The endpoint couldn't answer: <see cref="Exception.Message"/> says why, for the user; <see cref="Status"/> is the response to send.</summary>
public sealed class AssistantException(string message, int status = StatusCodes.Status502BadGateway) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Sends prompts to the configured language model endpoint: a chat completions API (<c>POST {base}/chat/completions</c>)
/// or the Anthropic Messages API (<c>POST {base}/v1/messages</c>). Guarded because the server makes the request: http(s)
/// only, no proxy, no redirects, connects only to addresses <see cref="OutboundAddressPolicy"/> allows (checked on the
/// resolved address), <c>Assistant:Timeout</c> per request and a cap on how much of a response is read. The API key goes
/// only in its header; it is never logged, and errors never echo the endpoint's response body.
/// </summary>
public sealed partial class AssistantClient : IDisposable
{
    /// <summary>The Anthropic API version sent in <c>anthropic-version</c>.</summary>
    public const string AnthropicVersion = "2026-10-21";

    /// <summary>The Anthropic API's address when no base URL is set.</summary>
    public const string AnthropicBaseUrl = "https://api.anthropic.com";

    /// <summary>The model used for Anthropic when none is set.</summary>
    public const string DefaultAnthropicModel = "claude-opus-5-5";

    /// <summary>The beta that lets a model the API's safety classifiers decline for retry the request on a fallback model.</summary>
    public const string FallbackBeta = "server-side-fallback-2026-07-01";

    /// <summary>Most response bytes read.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>Models that take the server-side fallback (<see cref="FallbackBeta"/>), by id prefix.</summary>
    private static readonly string[] FallbackModels = ["claude-fable-5-2", "claude-fable-5-1", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5"];

    private readonly HttpClient _http;
    private readonly AssistantOptions _options;
    private readonly OutboundAddressPolicy _policy;
    private readonly ILogger<AssistantClient> _logger;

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

    /// <summary>The request URL for <paramref name="settings"/>.</summary>
    public static Uri EndpointOf(AssistantSettings settings) => settings.Provider switch
    {
        AssistantProvider.Anthropic => new Uri($"{(settings.BaseUrl ?? AnthropicBaseUrl).TrimEnd('/')}/v1/messages"),
        _ => new Uri($"{settings.BaseUrl!.TrimEnd('/')}/chat/completions"),
    };

    /// <summary>Sends <paramref name="prompt"/> and returns the model's text answer.</summary>
    /// <exception cref="AssistantException">The endpoint failed, refused, timed out or answered with nothing usable.</exception>
    public async Task<string> CompleteAsync(AssistantSettings settings, AssistantPrompt prompt, CancellationToken cancellationToken)
    {
        var model = ModelOf(settings) ?? throw new AssistantException("No model is set; an Admin sets one in Settings › Assistant.", StatusCodes.Status409Conflict);
        using var request = new HttpRequestMessage(HttpMethod.Post, EndpointOf(settings));
        if (settings.Provider == AssistantProvider.Anthropic)
        {
            var fallback = FallbackModels.Any(m => model.Equals(m, StringComparison.Ordinal));
            request.Content = JsonContent(AnthropicBody(model, prompt, _options.MaxOutputTokens, fallback));
            request.Headers.Add("anthropic-version", AnthropicVersion);
            if (fallback)
            {
                request.Headers.Add("anthropic-beta", FallbackBeta);
            }

            if (settings.ApiKey is { } key)
            {
                request.Headers.TryAddWithoutValidation("x-api-key", key);
            }
        }
        else
        {
            request.Content = JsonContent(ChatBody(model, prompt, _options.MaxOutputTokens));
            if (settings.ApiKey is { } key)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (HttpRequestException ex) when (OutboundConnection.Blocked(ex) is { } blocked)
        {
            throw new AssistantException($"The assistant's endpoint can't be reached from here. {blocked.Message}");
        }
        catch (HttpRequestException ex)
        {
            LogFailed(settings.Provider, ex.HttpRequestError.ToString());
            throw new AssistantException("Couldn't connect to the assistant's endpoint. Check its URL in Settings › Assistant.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AssistantException($"The assistant's endpoint didn't answer within {_options.Timeout.TotalSeconds:0} seconds.", StatusCodes.Status504GatewayTimeout);
        }

        using (response)
        {
            JsonElement body;
            try
            {
                body = await ReadJsonAsync(response, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AssistantException($"The assistant's endpoint didn't answer within {_options.Timeout.TotalSeconds:0} seconds.", StatusCodes.Status504GatewayTimeout);
            }

            if (!response.IsSuccessStatusCode)
            {
                // Only the status and the error's type are logged: an error message can quote part of the key.
                LogRefused(settings.Provider, (int)response.StatusCode, ErrorType(body));
                throw new AssistantException(Refused(response.StatusCode));
            }

            return settings.Provider == AssistantProvider.Anthropic ? AnthropicText(body) : ChatText(body);
        }
    }

    /// <summary>The Messages API body: the system prompt cached, the answer's JSON schema enforced when there is one.</summary>
    internal static JsonObject AnthropicBody(string model, AssistantPrompt prompt, int maxTokens, bool fallback)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = maxTokens,
            ["system"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = prompt.System,
                ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
            }),
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt.User }),
        };
        if (prompt.JsonSchema is { } schema)
        {
            body["output_config"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = schema.DeepClone() } };
        }

        if (fallback)
        {
            body["fallbacks"] = "default";
        }

        return body;
    }

    /// <summary>The chat completions body (no sampling settings: some models refuse them).</summary>
    internal static JsonObject ChatBody(string model, AssistantPrompt prompt, int maxTokens) => new()
    {
        ["model"] = model,
        ["max_tokens"] = maxTokens,
        ["stream"] = false,
        ["messages"] = new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = prompt.System },
            new JsonObject { ["role"] = "user", ["content"] = prompt.User }),
    };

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

        var text = choice.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        return NonEmpty(text);
    }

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

    [LoggerMessage(LogLevel.Warning, "Assistant endpoint ({Provider}) answered {Status} ({ErrorType})")]
    private partial void LogRefused(AssistantProvider provider, int status, string? errorType);
}
