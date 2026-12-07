using System.Text.Json;
using System.Text.Json.Serialization;

namespace TellTail.Core.Pipelines;

/// <summary>Limits, the failure tag and the stored form of parsing pipelines (lists of <see cref="PipelineProcessor"/>).</summary>
public static class Pipeline
{
    /// <summary>Most processors in the global pipeline.</summary>
    public const int MaxGlobalProcessors = 50;

    /// <summary>Most processors in one API key's pipeline.</summary>
    public const int MaxKeyProcessors = 20;

    /// <summary>Longest condition (TQL).</summary>
    public const int MaxConditionLength = 2000;

    /// <summary>Longest extraction pattern, as written.</summary>
    public const int MaxPatternLength = 2000;

    /// <summary>Longest extraction pattern once its named patterns are expanded.</summary>
    public const int MaxExpandedPatternLength = 20_000;

    /// <summary>Longest field name, delimiter, separator, prefix, time zone or mapping key or value.</summary>
    public const int MaxNameLength = 200;

    /// <summary>Most columns, fields to remove, formats, or mapping entries in one processor.</summary>
    public const int MaxListLength = 64;

    /// <summary>Most attributes one processor run adds (key/value pairs, JSON keys).</summary>
    public const int MaxAttributesPerRun = 256;

    /// <summary>Largest value of <see cref="SetProcessor.Value"/>, as JSON.</summary>
    public const int MaxValueLength = 4000;

    /// <summary>
    /// The attribute a failing processor adds to the event (unless it ignores failures): which processors failed and why,
    /// such as <c>global[2] extract: the pattern didn't match</c>; several are separated by <c>; </c>.
    /// </summary>
    public const string ErrorAttribute = "PipelineError";

    /// <summary>How pipelines are stored (one JSON text column) and compared.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(IReadOnlyList<PipelineProcessor> processors) =>
        JsonSerializer.Serialize(processors, Json);

    public static List<PipelineProcessor> Deserialize(string json) =>
        JsonSerializer.Deserialize<List<PipelineProcessor>>(json, Json) ?? [];

    /// <summary>Whether two pipelines are the same (records with lists compare lists by reference, so this compares their JSON).</summary>
    public static bool SameAs(IReadOnlyList<PipelineProcessor> a, IReadOnlyList<PipelineProcessor> b) =>
        ReferenceEquals(a, b) || (a.Count == b.Count && (a.Count == 0 || Serialize(a) == Serialize(b)));
}

/// <summary>
/// Field names in processors: the built-ins below, or any other text as one top-level attribute name (dots included).
/// </summary>
public static class PipelineFields
{
    public const string Message = "@Message";
    public const string MessageTemplate = "@MessageTemplate";
    public const string Level = "@Level";
    public const string Timestamp = "@Timestamp";
    public const string Exception = "@Exception";
    public const string Service = "@Service";
    public const string Environment = "@Environment";
    public const string TraceId = "@TraceId";
    public const string SpanId = "@SpanId";

    /// <summary>Built-ins a processor can read and write (<c>@Timestamp</c> is set only by a timestamp processor).</summary>
    public static IReadOnlyList<string> BuiltIns { get; } =
        [Message, MessageTemplate, Level, Exception, Service, Environment, TraceId, SpanId];

    /// <summary>Built-ins that may be missing, so can be removed (renamed away).</summary>
    public static IReadOnlyList<string> Optional { get; } = [Exception, Service, Environment, TraceId, SpanId];

    /// <summary>The canonical spelling of a built-in (matched ignoring case), or null for an attribute name.</summary>
    public static string? BuiltIn(string name) =>
        name.StartsWith('@') ? BuiltIns.FirstOrDefault(b => string.Equals(b, name, StringComparison.OrdinalIgnoreCase)) : null;
}
