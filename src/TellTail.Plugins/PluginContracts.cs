using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TellTail.Plugins;

/// <summary>
/// An input: produces events. <see cref="RunAsync"/> starts once the plugin is initialized with the <c>input</c>
/// capability (the server enables it on one node only) and runs until <paramref name="cancellationToken"/> is cancelled
/// (shutdown); events go to the server through <see cref="PluginContext.SendEventsAsync"/>. Throwing (other than on
/// cancellation) ends the plugin process with a failure, and the server restarts it.
/// </summary>
public interface IInputPlugin
{
    Task RunAsync(PluginContext context, CancellationToken cancellationToken);
}

/// <summary>
/// An output: receives the events a forwarding output sends it, in batches of CLEF objects (<c>@t</c>, <c>@l</c>,
/// <c>@mt</c> or <c>@m</c>, <c>@x</c>, <c>@tr</c>, <c>@sp</c>, properties). Return once they are delivered; throw to
/// have the batch sent again later (a <see cref="PluginRpcException"/> with <c>retry: false</c> too: forwarding retries
/// every failure). Batches can arrive concurrently when several outputs use one instance.
/// </summary>
public interface IOutputPlugin
{
    Task SendAsync(IReadOnlyList<JsonElement> events, CancellationToken cancellationToken);
}

/// <summary>
/// A notifier: delivers alert notifications. Return once delivered; throw to fail the attempt: the server retries it
/// (as for webhooks) unless it is a <see cref="PluginRpcException"/> with <c>retry: false</c>.
/// </summary>
public interface INotifierPlugin
{
    Task NotifyAsync(PluginNotification notification, CancellationToken cancellationToken);
}

/// <summary>An alert notification (a <c>notify</c> request).</summary>
/// <param name="Kind"><c>firing</c>, <c>resolved</c> or <c>test</c>.</param>
/// <param name="Delivery">Unique per notification and channel; the same for every attempt of it.</param>
/// <param name="Timestamp">Unix seconds when the server made this attempt (the built-in webhook signs with it).</param>
/// <param name="Message">The notification: the JSON body the built-in webhook channel sends.</param>
public sealed record PluginNotification(string Kind, string Delivery, long Timestamp, int ChannelId, string ChannelName, JsonElement Message)
{
    /// <summary><see cref="Message"/> exactly as the server wrote it (UTF-8): the built-in webhook's body, byte for byte.</summary>
    public byte[] MessageUtf8 => Encoding.UTF8.GetBytes(Message.GetRawText());

    internal static PluginNotification Read(JsonElement p)
    {
        var message = p.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object
            ? m
            : throw new PluginRpcException(PluginErrorCodes.InvalidParams, "notify: message is missing.", retry: false);
        return new PluginNotification(
            p.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()! : "",
            p.TryGetProperty("delivery", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "",
            p.TryGetProperty("timestamp", out var t) && t.TryGetInt64(out var seconds) ? seconds : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            p.TryGetProperty("channel", out var c) && c.TryGetProperty("id", out var id) && id.TryGetInt32(out var n) ? n : 0,
            c.ValueKind == JsonValueKind.Object && c.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : "",
            message);
    }
}

/// <summary>An instance's settings as the server passed them (validated against the manifest; defaults filled in).</summary>
public sealed class PluginSettings(JsonElement values)
{
    public JsonElement Values { get; } = values.ValueKind == JsonValueKind.Object ? values : JsonDocument.Parse("{}").RootElement;

    public string? GetString(string name) =>
        Values.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public double? GetNumber(string name) =>
        Values.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    public bool? GetBoolean(string name) =>
        Values.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}

/// <summary>What the server stored of a batch an input sent.</summary>
/// <param name="Accepted">Events queued for storage (some may still be dropped by ingest filters).</param>
/// <param name="Rejected">Events that weren't valid CLEF.</param>
public sealed record PluginEventsResult(int Accepted, int Rejected);

/// <summary>Builds CLEF events for <see cref="PluginContext.SendEventsAsync"/>.</summary>
public static class PluginEvents
{
    /// <param name="messageTemplate">The message template (<c>@mt</c>); properties fill its <c>{Name}</c> holes.</param>
    /// <param name="level">A level name (<c>Information</c> when null).</param>
    /// <param name="properties">The event's properties.</param>
    public static JsonObject Create(
        string messageTemplate,
        string? level = null,
        DateTimeOffset? timestamp = null,
        IEnumerable<KeyValuePair<string, JsonNode?>>? properties = null,
        string? exception = null)
    {
        var e = new JsonObject
        {
            ["@t"] = (timestamp ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O"),
            ["@mt"] = messageTemplate,
        };
        if (level is not null)
        {
            e["@l"] = level;
        }

        if (exception is not null)
        {
            e["@x"] = exception;
        }

        foreach (var (name, value) in properties ?? [])
        {
            e[name] = value?.DeepClone();
        }

        return e;
    }
}
