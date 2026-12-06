namespace TellTail.Server;

/// <summary>Plugin settings (<see cref="PluginSupervisor"/>), bound from the <c>Plugins</c> configuration section.</summary>
public sealed class PluginOptions
{
    public const string SectionName = "Plugins";

    /// <summary>Whether this node runs plugin instances; off, instances are kept but no process starts (their outputs and channels fail and retry).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The folder plugins are installed in, one sub-folder each; relative to the content root. Empty: <c>plugins</c> in the data folder.</summary>
    public string? Path { get; set; }

    /// <summary>How often plugins are discovered again and instances read again (changes made on another node).</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a starting plugin may take to answer <c>initialize</c>.</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a plugin may take to take (read) and answer an <c>events</c> or <c>notify</c> request, from when the server
    /// starts writing it (waiting for earlier writes is limited separately, by the same time); one it hasn't read by then
    /// gets it killed and restarted.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a stopping plugin may take to exit after <c>shutdown</c> before it and the processes it started are killed.</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Wait before restarting a plugin that exited; it doubles with each crash in a row, up to <see cref="MaxRestartDelay"/>.</summary>
    public TimeSpan RestartDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest wait before a restart.</summary>
    public TimeSpan MaxRestartDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Crashes within <see cref="CrashWindow"/> after which an instance is marked failed and not restarted (until changed or restarted).</summary>
    public int MaxCrashes { get; set; } = 5;

    public TimeSpan CrashWindow { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Longest line read from a plugin (bytes); longer lines are skipped and logged.</summary>
    public int MaxLineBytes { get; set; } = 1024 * 1024;

    /// <summary>Most events an input sends in one <c>events</c> message.</summary>
    public int MaxBatchEvents { get; set; } = 1_000;

    /// <summary>Most lines (standard error and <c>log</c> messages) logged per instance per minute; the rest are counted.</summary>
    public int MaxLogLinesPerMinute { get; set; } = 600;
}
