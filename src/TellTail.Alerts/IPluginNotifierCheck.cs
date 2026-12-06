namespace TellTail.Alerts;

/// <summary>
/// Checks the plugin instance of a plugin channel (<see cref="Data.Alerts.ChannelKind.Plugin"/>) when it is saved:
/// implemented by the server, which runs plugins.
/// </summary>
public interface IPluginNotifierCheck
{
    /// <summary>Null when <paramref name="instanceId"/> is an instance that can deliver notifications; else why not.</summary>
    Task<string?> CheckNotifierAsync(int? instanceId, CancellationToken cancellationToken);
}
