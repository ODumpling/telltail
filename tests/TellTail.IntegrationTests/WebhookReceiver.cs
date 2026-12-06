using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TellTail.IntegrationTests;

/// <summary>
/// A real HTTP server on a free loopback port that records webhook deliveries. Responds 200 unless statuses are
/// queued with <see cref="Respond"/> (one per request, in order) or <see cref="OnDelivery"/> picks one.
/// </summary>
public sealed class WebhookReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<int> _statuses = new();

    private WebhookReceiver(WebApplication app) => _app = app;

    public ConcurrentQueue<Delivery> Deliveries { get; } = new();

    /// <summary>
    /// Runs for each delivery (after it is recorded) before the response is sent; a status it returns is the response
    /// (else the queued one, or 200).
    /// </summary>
    public Func<Delivery, Task<HttpStatusCode?>>? OnDelivery { get; set; }

    /// <summary>Base URL, e.g. <c>http://127.0.0.1:54321</c>.</summary>
    public string Url { get; private set; } = "";

    public static async Task<WebhookReceiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var receiver = new WebhookReceiver(app);
        app.Run(async http =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync();
            var delivery = new Delivery(
                http.Request.Path,
                http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                body)
            {
                Method = http.Request.Method,
                Query = http.Request.QueryString.Value ?? "",
            };
            receiver.Deliveries.Enqueue(delivery);
            var picked = receiver.OnDelivery is { } onDelivery ? await onDelivery(delivery) : null;
            var status = picked is { } p ? (int)p : receiver._statuses.TryDequeue(out var s) ? s : 200;
            http.Response.StatusCode = status;
            if (status is >= 300 and < 400)
            {
                http.Response.Headers.Location = "/redirected";
            }

            await http.Response.WriteAsync(status >= 400 ? $"nope {status}" : "ok");
        });
        await app.StartAsync();
        receiver.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return receiver;
    }

    public void Respond(params HttpStatusCode[] statuses)
    {
        foreach (var status in statuses)
        {
            _statuses.Enqueue((int)status);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public sealed record Delivery(string Path, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        public string Method { get; init; } = "POST";

        /// <summary>The query string, with its <c>?</c>; empty for none.</summary>
        public string Query { get; init; } = "";

        public JsonElement Json => JsonDocument.Parse(Body).RootElement;
    }
}
