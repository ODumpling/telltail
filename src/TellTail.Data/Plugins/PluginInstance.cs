namespace TellTail.Data.Plugins;

/// <summary>
/// A configured instance of an installed plugin (a folder under <c>Plugins:Path</c>, found by its manifest id): its own
/// settings and its own process on each node that runs it. <see cref="Settings"/> is a JSON object validated against the
/// plugin's manifest when saved; values of <c>secret</c> settings are credentials: the API never returns them and the
/// audit log never records them.
/// </summary>
public sealed class PluginInstance
{
    public const int MaxNameLength = 200;
    public const int MaxPluginIdLength = 64;
    public const int MaxSettingsLength = 64 * 1024;

    public int Id { get; set; }

    /// <summary>Unique; shown in the server log and on events the instance ingests.</summary>
    public required string Name { get; set; }

    /// <summary>The manifest <c>id</c> of the plugin it runs; the instance is kept (and fails to start) while no such plugin is installed.</summary>
    public required string PluginId { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>The settings, a JSON object of name → value.</summary>
    public string Settings { get; set; } = "{}";

    /// <summary>Goes up with every change (and restart): each node restarts its process when it sees a new one.</summary>
    public int Version { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
