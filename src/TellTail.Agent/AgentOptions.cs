namespace TellTail.Agent;

/// <summary>The agent's settings, bound from the <c>Agent</c> configuration section (see the docs site's agent page).</summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Smallest <see cref="MaxBufferBytes"/>.</summary>
    public const long MinBufferBytes = 1024 * 1024;

    /// <summary>Where events are sent.</summary>
    public AgentServerOptions Server { get; set; } = new();

    /// <summary>
    /// Folder for the buffer (<c>buffer/</c>) and the inputs' checkpoints (<c>inputs/&lt;name&gt;/</c>); a relative path is
    /// resolved against the agent's own folder. One agent per folder (it takes <c>agent.lock</c>).
    /// </summary>
    public string DataPath { get; set; } = "data";

    /// <summary>
    /// Most disk space the buffer takes (bytes, at least <see cref="MinBufferBytes"/>); beyond it the oldest buffered events
    /// are dropped and counted. It can exceed this by about an eighth (one segment, at most 16 MiB) plus one write.
    /// </summary>
    public long MaxBufferBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary><c>host.name</c> resource attribute added to every event that has none; default the machine name, empty for none.</summary>
    public string? HostName { get; set; }

    /// <summary>What to read.</summary>
    public List<InputOptions> Inputs { get; set; } = [];
}

/// <summary>The receiver: a TellTail server (or anything taking CLEF or OTLP/HTTP logs).</summary>
public sealed class AgentServerOptions
{
    /// <summary>
    /// Where requests are POSTed (<c>http://</c> or <c>https://</c>). A URL with no path gets the kind's usual one
    /// (<c>/v1/logs</c> for OTLP, <c>/ingest/clef</c> for CLEF); otherwise it is used exactly as given.
    /// </summary>
    public string? Url { get; set; }

    /// <summary><c>otlp</c> (OTLP/HTTP logs, protobuf; default) or <c>clef</c> (newline-delimited CLEF).</summary>
    public string Kind { get; set; } = "otlp";

    /// <summary>API key; sent as <c>Authorization: Bearer &lt;key&gt;</c> unless <see cref="ApiKeyHeader"/> names another header.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Header the API key goes in, as given (no <c>Bearer</c>); default <c>Authorization</c>.</summary>
    public string? ApiKeyHeader { get; set; }

    /// <summary>Most events in one request.</summary>
    public int MaxBatchEvents { get; set; } = 1_000;

    /// <summary>Most event bytes (as buffered) in one request; a single larger event is still sent alone.</summary>
    public long MaxBatchBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>How long one request may take before it is abandoned and retried.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Wait before the first retry of a failed request; it doubles per failure (with jitter) up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest wait between retries, also for a longer <c>Retry-After</c>.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>One input: a set of files, the system journal or Windows event log channels.</summary>
public sealed class InputOptions
{
    /// <summary>Names the input's checkpoints (letters, digits, <c>. _ -</c>); default <c>&lt;type&gt;-&lt;position&gt;</c>. Renaming it starts over.</summary>
    public string? Name { get; set; }

    /// <summary><c>file</c>, <c>journal</c> (Linux) or <c>eventlog</c> (Windows).</summary>
    public string? Type { get; set; }

    /// <summary><c>@Service</c> of events that have none.</summary>
    public string? Service { get; set; }

    /// <summary><c>@Environment</c> of events that have none.</summary>
    public string? Environment { get; set; }

    /// <summary>Properties added to every event that lacks them.</summary>
    public Dictionary<string, string> Properties { get; set; } = [];

    /// <summary>Events below this level are dropped here; default none.</summary>
    public string? MinimumLevel { get; set; }

    /// <summary>
    /// <c>end</c> (default): on the very first run, start at the end of what is there (files present then, the journal, each
    /// channel). <c>beginning</c>: read it all. Files that appear later are always read from their start.
    /// </summary>
    public string StartAt { get; set; } = "end";

    /// <summary>How often files are checked (file) or channels read (eventlog).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    // file

    /// <summary>File paths or globs (<c>*</c>, <c>?</c>, <c>**</c> for any folders), such as <c>/var/log/app/*.log</c>.</summary>
    public List<string> Paths { get; set; } = [];

    /// <summary>Globs of files to skip: a pattern with a folder separator matches the whole path, others the file name.</summary>
    public List<string> Exclude { get; set; } = [];

    /// <summary>Text encoding of the files: <c>utf-8</c> (default), <c>utf-16</c>, <c>latin1</c> or any code page name.</summary>
    public string Encoding { get; set; } = "utf-8";

    /// <summary>
    /// <c>auto</c> (default): a line that is a JSON object is one event (CLEF when it has <c>@t</c>), other lines are text,
    /// joined into multi-line events. <c>json</c>: every line is one event (text when it isn't JSON). <c>plain</c>: text only.
    /// </summary>
    public string Format { get; set; } = "auto";

    /// <summary>Longest line kept (bytes); the rest of a longer line is dropped and the event marked <c>log.truncated</c>.</summary>
    public int MaxLineBytes { get; set; } = 256 * 1024;

    /// <summary>Joining text lines into one event, such as an exception's stack trace.</summary>
    public MultilineOptions Multiline { get; set; } = new();

    // journal

    /// <summary>systemd units to read (<c>journalctl --unit</c>); default all.</summary>
    public List<string> Units { get; set; } = [];

    /// <summary>Syslog identifiers to read (<c>journalctl --identifier</c>).</summary>
    public List<string> Identifiers { get; set; } = [];

    /// <summary>Raw journalctl matches, such as <c>_TRANSPORT=kernel</c> or <c>PRIORITY=3</c>.</summary>
    public List<string> Matches { get; set; } = [];

    /// <summary>Journal folder to read instead of the system's (<c>journalctl --directory</c>), such as a host's journal mounted in a container.</summary>
    public string? Directory { get; set; }

    /// <summary>The journalctl program.</summary>
    public string Journalctl { get; set; } = "journalctl";

    // eventlog

    /// <summary>Event log channels, such as <c>Application</c>, <c>System</c> or <c>Microsoft-Windows-PowerShell/Operational</c>.</summary>
    public List<string> Channels { get; set; } = [];

    /// <summary>XPath query selecting events, such as <c>*[System[(Level=1 or Level=2 or Level=3)]]</c>; default all.</summary>
    public string? Query { get; set; }
}

public sealed class MultilineOptions
{
    /// <summary>Whether text lines are joined at all (<c>auto</c> and <c>plain</c> formats).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Regex matching the first line of an event; other lines continue the event before. Default: a line continues the event
    /// before when it starts with whitespace, <c>at </c>, <c>Caused by:</c>, <c>--- End of</c>, <c>...</c> or
    /// <c>Traceback (most recent call last):</c>, or is an exception name (<c>System.IO.IOException: ...</c>).
    /// </summary>
    public string? StartPattern { get; set; }

    /// <summary>Most lines in one event; further lines start a new one.</summary>
    public int MaxLines { get; set; } = 500;

    /// <summary>Most bytes (as read) in one event; further lines start a new one.</summary>
    public int MaxBytes { get; set; } = 1024 * 1024;

    /// <summary>How long an event waits for more lines once its file stops growing.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(1.5);
}
