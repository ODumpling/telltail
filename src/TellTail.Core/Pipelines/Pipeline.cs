using System.Buffers;
using System.Text;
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
    /// Most time the pipelines may spend on one event (the global and the key's pipeline together). Once it runs out, the
    /// processors left don't run on that event, which is tagged with <see cref="ErrorAttribute"/> and stored.
    /// </summary>
    public static readonly TimeSpan TimeBudget = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The attribute a failing processor adds to the event (unless it ignores failures): which processors failed and why,
    /// such as <c>global[2] extract: the pattern didn't match</c>; several are separated by <c>; </c>.
    /// </summary>
    public const string ErrorAttribute = "PipelineError";

    /// <summary>
    /// How pipelines are stored (one JSON text column) and compared. A stored processor with a setting its type doesn't
    /// have here (one a newer version added) doesn't read: it becomes an <see cref="UnknownProcessor"/>, so saving the
    /// pipeline on this server never drops that setting.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowOutOfOrderMetadataProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>The stored form: a JSON array, <see cref="UnknownProcessor"/>s written back exactly as they were read.</summary>
    public static string Serialize(IReadOnlyList<PipelineProcessor> processors)
    {
        if (!processors.Any(p => p is UnknownProcessor))
        {
            return JsonSerializer.Serialize(processors, Json);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var processor in processors)
            {
                if (processor is UnknownProcessor unknown)
                {
                    writer.WriteRawValue(unknown.RawJson);
                }
                else
                {
                    JsonSerializer.Serialize(writer, processor, Json);
                }
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Reads a stored pipeline element by element: one this server can't read (a type or a setting added by a newer version,
    /// or settings of the wrong shape) becomes an <see cref="UnknownProcessor"/> holding its JSON, so the rest still load and run and
    /// saving writes it back unchanged. Never throws.
    /// </summary>
    public static StoredPipeline Deserialize(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            // Not JSON at all: kept rather than lost, as one processor holding the text as a JSON string. Saving writes back
            // that string (a valid pipeline, the text quoted), not the invalid text as it was.
            return new StoredPipeline(json) { new UnknownProcessor(JsonSerializer.Serialize(json)) };
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Null)
            {
                return new StoredPipeline(json);
            }

            if (root.ValueKind != JsonValueKind.Array)
            {
                return new StoredPipeline(json) { new UnknownProcessor(root.GetRawText()) };
            }

            var processors = new StoredPipeline(json);
            foreach (var element in root.EnumerateArray())
            {
                processors.Add(Read(element));
            }

            return processors;
        }
    }

    /// <summary>One stored processor, or an <see cref="UnknownProcessor"/> when this server can't read it.</summary>
    public static PipelineProcessor Read(JsonElement element)
    {
        try
        {
            return element.Deserialize<PipelineProcessor>(Json) ?? new UnknownProcessor(element.GetRawText());
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return new UnknownProcessor(element.GetRawText());
        }
    }

    /// <summary>Whether two pipelines are the same (records with lists compare lists by reference, so this compares their JSON).</summary>
    public static bool SameAs(IReadOnlyList<PipelineProcessor> a, IReadOnlyList<PipelineProcessor> b) =>
        ReferenceEquals(a, b) || (a.Count == b.Count && (a.Count == 0 || Serialize(a) == Serialize(b)));
}

/// <summary>
/// A pipeline as read from the store, remembering the JSON it was read from (<see cref="Json"/>): a cheap way to tell whether
/// a pipeline read again is the same, without serializing it. Changing the list doesn't change <see cref="Json"/>.
/// </summary>
public sealed class StoredPipeline(string json) : List<PipelineProcessor>
{
    public string Json { get; } = json;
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
