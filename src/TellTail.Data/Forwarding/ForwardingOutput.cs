namespace TellTail.Data.Forwarding;

/// <summary>The format and protocol an output sends events in.</summary>
public enum ForwardingKind
{
    /// <summary>OTLP/HTTP logs: binary protobuf <c>ExportLogsServiceRequest</c>s.</summary>
    Otlp,

    /// <summary>Newline-delimited CLEF, as CLEF ingest endpoints take it.</summary>
    Clef,

    /// <summary>A plugin instance with the <c>output</c> capability (<see cref="ForwardingOutput.PluginInstanceId"/>), sent CLEF objects over its connection.</summary>
    Plugin,
}

/// <summary>
/// A server that ingested events are forwarded to. Each node forwards the events it stored itself, after ingest filters
/// and redaction, through its own on-disk queue. <see cref="ApiKey"/> is a credential: the API never returns it and the
/// audit log never records it.
/// </summary>
public sealed class ForwardingOutput
{
    public const int MaxNameLength = 200;
    public const int MaxUrlLength = 2000;
    public const int MaxApiKeyLength = 1000;
    public const int MaxHeaderLength = 100;
    public const int MaxFilterLength = 2000;

    public int Id { get; set; }

    /// <summary>Unique; tags the output's metrics.</summary>
    public required string Name { get; set; }

    public ForwardingKind Kind { get; set; }

    /// <summary>The absolute http(s) URL events are POSTed to; empty for <see cref="ForwardingKind.Plugin"/>.</summary>
    public required string Url { get; set; }

    /// <summary>Sent with every request in <see cref="ApiKeyHeader"/>; none when null.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The header carrying <see cref="ApiKey"/>; null: <c>Authorization</c> (as <c>Bearer &lt;key&gt;</c>).</summary>
    public string? ApiKeyHeader { get; set; }

    /// <summary>A TQL filter: only matching events are forwarded; null forwards every event.</summary>
    public string? Filter { get; set; }

    /// <summary>Plugin only: the plugin instance events are sent to (an output); an instance in use can't be deleted.</summary>
    public int? PluginInstanceId { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
