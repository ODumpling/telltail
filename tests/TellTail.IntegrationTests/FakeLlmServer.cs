using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TellTail.IntegrationTests;

/// <summary>
/// A language model endpoint on a free loopback port for the assistant tests: records every request and answers each
/// with the next queued reply (status and the model's text, or a whole JSON body), as a chat completions API or the
/// Anthropic Messages API depending on the path. Unqueued requests get <see cref="DefaultText"/>. A 503 or 529 is sent
/// with <c>retry-after: 0</c>. <see cref="Reset"/> clears the queue and the recorded requests between tests.
/// </summary>
public sealed class FakeLlmServer : IAsyncDisposable
{
    public const string DefaultAnswer = """{"query": "@Level = 'Error'", "explanation": "Error events."}""";

    private readonly WebApplication _app;
    private readonly ConcurrentQueue<(int Status, string Text, JsonNode? Body, TimeSpan Delay)> _replies = new();

    private FakeLlmServer(WebApplication app) => _app = app;

    public ConcurrentQueue<Request> Requests { get; } = new();

    public string DefaultText { get; set; } = DefaultAnswer;

    /// <summary>Base URL, e.g. <c>http://127.0.0.1:54321</c>.</summary>
    public string Url { get; private set; } = "";

    public static async Task<FakeLlmServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var server = new FakeLlmServer(app);
        app.Run(async http =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync();
            server.Requests.Enqueue(new Request(
                http.Request.Path, http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), body));
            var (status, text, json, delay) = server._replies.TryDequeue(out var reply) ? reply : (200, server.DefaultText, null, TimeSpan.Zero);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, CancellationToken.None);
            }

            http.Response.StatusCode = status;
            http.Response.ContentType = "application/json";
            if (status is 503 or 529)
            {
                http.Response.Headers.RetryAfter = "0";
            }

            JsonNode answer = json
                ?? (status >= 400
                    ? new JsonObject
                    {
                        ["error"] = new JsonObject { ["type"] = status == 400 ? "invalid_request_error" : "authentication_error", ["message"] = text },
                    }
                    : http.Request.Path.Value!.EndsWith("/v1/messages", StringComparison.Ordinal)
                        ? new JsonObject
                        {
                            ["type"] = "message",
                            ["role"] = "assistant",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                            ["stop_reason"] = "end_turn",
                        }
                        : new JsonObject
                        {
                            ["choices"] = new JsonArray(new JsonObject
                            {
                                ["index"] = 0,
                                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text },
                                ["finish_reason"] = "stop",
                            }),
                        });
            await http.Response.WriteAsync(answer.ToJsonString());
        });
        await app.StartAsync();
        server.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return server;
    }

    /// <summary>Queues replies: the model's text with 200, or an error status with that message.</summary>
    public void Reply(params (int Status, string Text)[] replies)
    {
        foreach (var (status, text) in replies)
        {
            _replies.Enqueue((status, text, null, TimeSpan.Zero));
        }
    }

    public void Reply(params string[] texts) => Reply([.. texts.Select(t => (200, t))]);

    /// <summary>Queues a reply with this whole body.</summary>
    public void ReplyJson(int status, JsonNode body) => _replies.Enqueue((status, "", body, TimeSpan.Zero));

    /// <summary>Queues the model's text with 200, sent after <paramref name="delay"/>.</summary>
    public void ReplyAfter(TimeSpan delay, string text) => _replies.Enqueue((200, text, null, delay));

    /// <summary>Clears queued replies and recorded requests, and restores <see cref="DefaultText"/>.</summary>
    public void Reset()
    {
        _replies.Clear();
        Requests.Clear();
        DefaultText = DefaultAnswer;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public sealed record Request(string Path, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;
    }
}
