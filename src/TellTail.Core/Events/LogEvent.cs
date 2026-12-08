using System.Text.Json;
using System.Text.Json.Serialization;

namespace TellTail.Core.Events;

/// <summary>
/// A normalized log event: the internal record every ingest format maps to and every store persists.
/// Mirrors the logical event schema shared by all storage backends.
/// </summary>
public sealed record LogEvent
{
    /// <summary>UUIDv7, time-ordered by <see cref="Timestamp"/>.</summary>
    public required Guid Id { get; init; }

    /// <summary>When the event happened (UTC).</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>When the server accepted the event (UTC).</summary>
    public required DateTimeOffset IngestedAt { get; init; }

    /// <summary>Canonical level name; see <see cref="LogLevels"/>.</summary>
    public required string Level { get; init; }

    public required string MessageTemplate { get; init; }

    /// <summary>The message with template placeholders rendered.</summary>
    public required string Message { get; init; }

    /// <summary>Hash of <see cref="MessageTemplate"/>; identifies the event type.</summary>
    public required uint TemplateHash { get; init; }

    public string? Exception { get; init; }

    public string? Service { get; init; }

    public string? Environment { get; init; }

    public string? TraceId { get; init; }

    public string? SpanId { get; init; }

    /// <summary>Structured event properties.</summary>
    public IReadOnlyDictionary<string, JsonElement> Attributes { get; init; } = EmptyAttributes;

    /// <summary>Attributes of the emitting process/host (e.g. host.name).</summary>
    public IReadOnlyDictionary<string, string> Resource { get; init; } = EmptyResource;

    /// <summary>API key the event was ingested with, if any.</summary>
    public uint? ApiKeyId { get; init; }

    /// <summary>
    /// The error group (fingerprint, 16 lowercase hex digits) of the event's exception, set at ingest; null without an exception,
    /// and for events stored before error grouping.
    /// </summary>
    public string? ErrorGroup { get; init; }

    /// <summary>
    /// The event's log pattern (16 lowercase hex digits), set at ingest: from its message template, or for an event without
    /// one from its message with what varies masked (<c>TellTail.Ingest.Text.EventPatterns</c>). Null for events stored
    /// before patterns.
    /// </summary>
    public string? Pattern { get; init; }

    /// <summary>
    /// Whether the source gave <see cref="MessageTemplate"/> apart from the message (CLEF <c>@mt</c> without <c>@m</c>,
    /// an OTLP template attribute, a pipeline setting <c>@MessageTemplate</c>): such a template is one even when it renders
    /// as itself (its properties all missing), where plain text with braces in it isn't. Not stored or serialized: ingest
    /// reads it to work out <see cref="Pattern"/>.
    /// </summary>
    [JsonIgnore]
    public bool ExplicitTemplate { get; init; }

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyAttributes = new Dictionary<string, JsonElement>();
    private static readonly IReadOnlyDictionary<string, string> EmptyResource = new Dictionary<string, string>();
}
