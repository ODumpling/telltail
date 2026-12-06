using System.Text.Json;

namespace TellTail.Plugins;

/// <summary>
/// Protocol version 1 between the server and a plugin process: one JSON-RPC 2.0 message per line (UTF-8, ending in
/// <c>\n</c>) on the plugin's standard input (server → plugin) and standard output (plugin → server). Standard error is
/// free text the server logs.
/// </summary>
/// <remarks>
/// Server → plugin requests: <see cref="Initialize"/> (first, once), <see cref="Events"/> (outputs),
/// <see cref="Notify"/> (notifiers), <see cref="Shutdown"/> (last). Plugin → server: <see cref="Events"/> (inputs; a
/// request, answered once the events are queued for storage, or a notification) and <see cref="Log"/> (a notification).
/// </remarks>
public static class PluginProtocol
{
    /// <summary>The protocol version this SDK speaks.</summary>
    public const int Version = 1;

    /// <summary>The manifest's file name, in the plugin's folder.</summary>
    public const string ManifestFileName = "telltail-plugin.json";

    public const string Initialize = "initialize";
    public const string Events = "events";
    public const string Notify = "notify";
    public const string Shutdown = "shutdown";
    public const string Log = "log";

    /// <summary>Produces events (sends <see cref="Events"/> to the server). Runs on one node only (the leader).</summary>
    public const string InputCapability = "input";

    /// <summary>Receives events forwarded to it (<see cref="Events"/> requests) as a forwarding output.</summary>
    public const string OutputCapability = "output";

    /// <summary>Delivers alert notifications (<see cref="Notify"/> requests) as an alert channel.</summary>
    public const string NotifierCapability = "notifier";

    public static readonly IReadOnlyList<string> Capabilities = [InputCapability, OutputCapability, NotifierCapability];

    /// <summary>Environment variable with the instance's id, set for the plugin process.</summary>
    public const string InstanceEnvironmentVariable = "TELLTAIL_PLUGIN_INSTANCE";

    /// <summary>Environment variable with <see cref="Version"/>, set for the plugin process.</summary>
    public const string ProtocolEnvironmentVariable = "TELLTAIL_PLUGIN_PROTOCOL";
}

/// <summary>JSON-RPC 2.0 error codes the protocol uses.</summary>
public static class PluginErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    /// <summary>The plugin (or server) couldn't do what was asked; <c>error.data.retry</c> says whether trying again may help.</summary>
    public const int Failed = -32000;
}

/// <summary>Levels of <see cref="PluginProtocol.Log"/> messages.</summary>
public enum PluginLogLevel
{
    Debug,
    Information,
    Warning,
    Error,
}

/// <summary>Reads of JSON from the other side (or a manifest) that never throw on a value of the wrong kind.</summary>
internal static class JsonValues
{
    /// <summary>The member of an object; false when <paramref name="element"/> isn't an object or has no such member.</summary>
    public static bool TryMember(this JsonElement element, string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
    }

    /// <summary>A number that fits an <see cref="int"/>; false for any other kind of value.</summary>
    public static bool TryInt32(this JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    /// <summary>A number that fits a <see cref="long"/>; false for any other kind of value.</summary>
    public static bool TryInt64(this JsonElement element, out long value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
    }
}
