using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace TellTail.Cli;

/// <summary>
/// JSON requests to a TellTail server with the profile's credential (<c>Authorization: Bearer</c>). Failures become
/// <see cref="CliException"/>s with the server's problem details and an exit code by status.
/// </summary>
public sealed class ApiClient : IDisposable
{
    /// <summary>The CSRF header: needed with the sign-in cookie (<c>login</c>), harmless with a token.</summary>
    public const string CsrfHeader = "X-TellTail-Csrf";

    public static readonly string UserAgent = $"TellTail-Cli/{Version}";

    private readonly HttpClient _http;

    public ApiClient(CliHost host, Uri server, string? token)
    {
        Server = server;
        _http = new HttpClient(host.CreateHandler(), disposeHandler: true) { BaseAddress = server, Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _http.DefaultRequestHeaders.Add(CsrfHeader, "1");
        if (!string.IsNullOrEmpty(token))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    public static string Version =>
        typeof(ApiClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public Uri Server { get; }

    /// <summary>A sign-in cookie (<c>name=value</c>) sent with every request; <c>login</c> only.</summary>
    public string? Cookie { get; set; }

    public async Task<JsonElement> GetJsonAsync(string path, CancellationToken cancellationToken) =>
        (await SendJsonAsync(HttpMethod.Get, path, null, cancellationToken))!.Value;

    /// <summary>Sends <paramref name="body"/> (JSON text, or none) and returns the response's JSON, or null when it has none.</summary>
    public async Task<JsonElement?> SendJsonAsync(HttpMethod method, string path, string? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var response = await SendAsync(request, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (text.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new CliException(ExitCodes.Error, $"{method} {path}: the server didn't answer with JSON. Is {Server} a TellTail server?");
        }
    }

    /// <summary>Sends the request; any answer but 2xx is thrown as a <see cref="CliException"/>.</summary>
    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead) =>
        SendAsync(request, [], cancellationToken, completion);

    /// <summary>Sends the request; any answer but 2xx and <paramref name="accepted"/> is thrown as a <see cref="CliException"/>.</summary>
    public async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, IReadOnlyCollection<HttpStatusCode> accepted, CancellationToken cancellationToken, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        if (Cookie is not null)
        {
            request.Headers.Add("Cookie", Cookie);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, completion, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new CliException(ExitCodes.Error, $"Can't reach {Server}: {ex.Message}");
        }

        if (response.IsSuccessStatusCode || accepted.Contains(response.StatusCode))
        {
            return response;
        }

        using (response)
        {
            throw await ErrorAsync(request, response, cancellationToken);
        }
    }

    /// <summary>The exception for a failed response: its problem details (title, detail, field errors) and the exit code for its status.</summary>
    public static async Task<CliException> ErrorAsync(HttpRequestMessage request, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        var what = $"{request.Method} {request.RequestUri?.AbsolutePath}";
        if (status is >= 300 and < 400)
        {
            var location = response.Headers.Location is { } target ? $" to {target}" : "";
            return new CliException(ExitCodes.Error, $"{what}: the server redirected{location}; use the final address with --server.");
        }

        string? title = null;
        string? detail = null;
        var details = new List<string>();
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (text.Length > 0)
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    title = String(root, "title");
                    detail = String(root, "detail");
                    if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var field in errors.EnumerateObject())
                        {
                            var messages = field.Value.ValueKind == JsonValueKind.Array
                                ? string.Join(" ", field.Value.EnumerateArray().Select(m => m.ToString()))
                                : field.Value.ToString();

                            // A field error that is the detail itself (signals too large) is said once, in the message.
                            if (messages != detail)
                            {
                                details.Add($"{field.Name}: {messages}");
                            }
                        }
                    }

                    if (root.TryGetProperty("position", out var position) && position.ValueKind == JsonValueKind.Number)
                    {
                        details.Add($"at character {position.GetInt32() + 1}");
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        var code = status switch
        {
            401 or 403 => ExitCodes.Auth,
            404 => ExitCodes.NotFound,
            400 or 409 or 412 or 422 => ExitCodes.Invalid,
            _ => ExitCodes.Error,
        };
        var message = status switch
        {
            401 => $"{what}: not signed in, or the token is invalid, expired or revoked. Run `telltail login`.",
            403 when title is null => $"{what}: your role or key isn't allowed to do this.",
            404 when title is null => $"{what}: not found.",
            _ => $"{what}: {title ?? $"HTTP {status} {response.ReasonPhrase}"}{(detail is null ? "" : $" {detail}")}",
        };
        return new CliException(code, message, details);
    }

    /// <summary><paramref name="path"/> with the non-null <paramref name="parameters"/> as its query string.</summary>
    public static string WithQuery(string path, params (string Name, string? Value)[] parameters)
    {
        var query = string.Join("&", parameters.Where(p => p.Value is not null).Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}"));
        return query.Length == 0 ? path : $"{path}?{query}";
    }

    public static string Format(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public void Dispose() => _http.Dispose();
}
