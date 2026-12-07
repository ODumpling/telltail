using System.Text.Json;

namespace TellTail.Core.Traces;

/// <summary>
/// A normalized span: the internal record every trace ingest format maps to and every store persists.
/// Mirrors the logical spans schema shared by all storage backends.
/// </summary>
public sealed record Span
{
    /// <summary>32 lowercase hex characters.</summary>
    public required string TraceId { get; init; }

    /// <summary>16 lowercase hex characters; unique within the trace.</summary>
    public required string SpanId { get; init; }

    /// <summary>Null for a root span.</summary>
    public string? ParentSpanId { get; init; }

    public required string Name { get; init; }

    /// <summary>See <see cref="SpanKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>When the span started (UTC).</summary>
    public required DateTimeOffset Start { get; init; }

    public required long DurationNs { get; init; }

    /// <summary>See <see cref="SpanStatuses"/>.</summary>
    public required string Status { get; init; }

    public string? StatusMessage { get; init; }

    /// <summary>When the server accepted the span (UTC).</summary>
    public required DateTimeOffset IngestedAt { get; init; }

    public string? Service { get; init; }

    public string? Environment { get; init; }

    public IReadOnlyDictionary<string, JsonElement> Attributes { get; init; } = EmptyAttributes;

    /// <summary>Timestamped annotations recorded during the span (e.g. an exception).</summary>
    public IReadOnlyList<SpanEvent> Events { get; init; } = [];

    /// <summary>Spans in this or other traces that this one relates to.</summary>
    public IReadOnlyList<SpanLink> Links { get; init; } = [];

    /// <summary>Attributes of the emitting process/host (e.g. host.name).</summary>
    public IReadOnlyDictionary<string, string> Resource { get; init; } = EmptyResource;

    /// <summary>API key the span was ingested with, if any.</summary>
    public uint? ApiKeyId { get; init; }

    /// <summary>
    /// The error group (fingerprint, 16 lowercase hex digits) of a span with status Error, set at ingest; null otherwise, and
    /// for spans stored before error grouping.
    /// </summary>
    public string? ErrorGroup { get; init; }

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyAttributes = new Dictionary<string, JsonElement>();
    private static readonly IReadOnlyDictionary<string, string> EmptyResource = new Dictionary<string, string>();
}

public sealed record SpanEvent(string Name, DateTimeOffset Timestamp, IReadOnlyDictionary<string, JsonElement> Attributes);

public sealed record SpanLink(string TraceId, string SpanId, IReadOnlyDictionary<string, JsonElement> Attributes);

/// <summary>Canonical span kind names.</summary>
public static class SpanKinds
{
    public const string Unspecified = "Unspecified";
    public const string Internal = "Internal";
    public const string Server = "Server";
    public const string Client = "Client";
    public const string Producer = "Producer";
    public const string Consumer = "Consumer";
}

/// <summary>Canonical span status codes.</summary>
public static class SpanStatuses
{
    public const string Unset = "Unset";
    public const string Ok = "Ok";
    public const string Error = "Error";
}
