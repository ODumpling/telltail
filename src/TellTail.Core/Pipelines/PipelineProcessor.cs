using System.Text.Json;
using System.Text.Json.Serialization;

namespace TellTail.Core.Pipelines;

/// <summary>
/// One step of a parsing pipeline: changes each log event it applies to as it arrives (after the minimum level and applied
/// properties, before ingest filters and redaction). See <c>ParsingPipelines</c> in the server, and
/// <c>TellTail.Ingest.Pipelines.PipelineCompiler</c> for how each type runs.
/// </summary>
/// <remarks>
/// A processor names the fields it reads and writes as <see cref="PipelineFields"/>: a built-in (<c>@Message</c>,
/// <c>@Level</c>, ...) or a top-level attribute name, written as is (<c>http.method</c> is one attribute). A new type is a
/// record here with its <see cref="JsonDerivedTypeAttribute"/>, a compiled step in <c>PipelineCompiler</c>, and its fields
/// in the server's <c>PipelineEndpoints</c> DTO.
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(ExtractProcessor), ExtractProcessor.TypeName)]
[JsonDerivedType(typeof(SplitProcessor), SplitProcessor.TypeName)]
[JsonDerivedType(typeof(JsonParseProcessor), JsonParseProcessor.TypeName)]
[JsonDerivedType(typeof(KeyValueProcessor), KeyValueProcessor.TypeName)]
[JsonDerivedType(typeof(RenameProcessor), RenameProcessor.TypeName)]
[JsonDerivedType(typeof(RemoveProcessor), RemoveProcessor.TypeName)]
[JsonDerivedType(typeof(SetProcessor), SetProcessor.TypeName)]
[JsonDerivedType(typeof(TimestampProcessor), TimestampProcessor.TypeName)]
[JsonDerivedType(typeof(LevelProcessor), LevelProcessor.TypeName)]
[JsonDerivedType(typeof(GeoIpProcessor), GeoIpProcessor.TypeName)]
[JsonDerivedType(typeof(UserAgentProcessor), UserAgentProcessor.TypeName)]
[JsonDerivedType(typeof(LookupProcessor), LookupProcessor.TypeName)]
public abstract record PipelineProcessor
{
    /// <summary>The type's name, as stored and in the API (<c>extract</c>, <c>split</c>, ...).</summary>
    [JsonIgnore]
    public abstract string Type { get; }

    /// <summary>A TQL filter: the processor runs only on events that match it. Null runs it on every event.</summary>
    public string? Condition { get; init; }

    /// <summary>
    /// When true a failure (no match, not JSON, an unparseable time, ...) is only counted: the event isn't tagged with
    /// <see cref="Pipeline.ErrorAttribute"/>.
    /// </summary>
    public bool IgnoreFailure { get; init; }
}

/// <summary>
/// Extracts attributes from text with a regular expression: each named group <c>(?&lt;name&gt;...)</c> sets the attribute
/// of that name, and <c>%{pattern:field}</c> uses a named pattern from the built-in library. Fails when it doesn't match.
/// </summary>
public sealed record ExtractProcessor : PipelineProcessor
{
    public const string TypeName = "extract";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = PipelineFields.Message;

    public string Pattern { get; init; } = "";
}

/// <summary>
/// Splits text on a delimiter into the named <see cref="Columns"/> (an empty name skips that part; the last column takes
/// the rest of the text). Fails when there are fewer parts than columns.
/// </summary>
public sealed record SplitProcessor : PipelineProcessor
{
    public const string TypeName = "split";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = PipelineFields.Message;

    public string Delimiter { get; init; } = ",";

    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>Whether to trim white space around each part.</summary>
    public bool Trim { get; init; } = true;
}

/// <summary>
/// Parses a JSON object embedded in text (from its first <c>{</c>; text after the object is ignored): its keys become
/// attributes, or the object becomes the attribute <see cref="Target"/>. Fails when there is no valid object.
/// </summary>
public sealed record JsonParseProcessor : PipelineProcessor
{
    public const string TypeName = "json";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = PipelineFields.Message;

    /// <summary>The attribute to store the object in; null merges its keys into the attributes.</summary>
    public string? Target { get; init; }
}

/// <summary>
/// Parses <c>key=value</c> pairs from text: pairs are separated by <see cref="PairSeparator"/> (white space when empty),
/// a value may be double-quoted. Fails when there is no pair.
/// </summary>
public sealed record KeyValueProcessor : PipelineProcessor
{
    public const string TypeName = "kv";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = PipelineFields.Message;

    /// <summary>Separates pairs; empty means any run of white space.</summary>
    public string PairSeparator { get; init; } = "";

    public string ValueSeparator { get; init; } = "=";

    /// <summary>Put before each key to make its attribute name.</summary>
    public string Prefix { get; init; } = "";
}

/// <summary>Moves a field's value to another field (replacing it there). Does nothing when the field is missing.</summary>
public sealed record RenameProcessor : PipelineProcessor
{
    public const string TypeName = "rename";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = "";

    public string To { get; init; } = "";
}

/// <summary>Removes fields (attributes, or the built-ins that may be missing).</summary>
public sealed record RemoveProcessor : PipelineProcessor
{
    public const string TypeName = "remove";

    [JsonIgnore]
    public override string Type => TypeName;

    public IReadOnlyList<string> Fields { get; init; } = [];
}

/// <summary>Sets a field to <see cref="Value"/>, or to the value of the field <see cref="CopyFrom"/> (when it has one).</summary>
public sealed record SetProcessor : PipelineProcessor
{
    public const string TypeName = "set";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = "";

    /// <summary>A JSON string, number, boolean (or, for an attribute, any JSON value); built-ins take text.</summary>
    public JsonElement? Value { get; init; }

    public string? CopyFrom { get; init; }
}

/// <summary>
/// Parses a field as the event's <c>@Timestamp</c>, trying each of <see cref="Formats"/> in turn: <c>iso8601</c>,
/// <c>unix</c> (seconds), <c>unix_ms</c>, <c>unix_us</c>, <c>unix_ns</c>, or a .NET custom date and time format. Fails
/// when none parses it, or the time is before 1970 or after 2149-06-06.
/// </summary>
public sealed record TimestampProcessor : PipelineProcessor
{
    public const string TypeName = "timestamp";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = "";

    public IReadOnlyList<string> Formats { get; init; } = ["iso8601"];

    /// <summary>The time zone of times with no offset (an IANA or system id); null is UTC.</summary>
    public string? TimeZone { get; init; }
}

/// <summary>
/// Sets <c>@Level</c> from a field: its value is looked up in <see cref="Mapping"/> (ignoring case), else read as a common
/// level spelling (<c>warn</c>, <c>ERR</c>, ...). Fails when it is neither.
/// </summary>
public sealed record LevelProcessor : PipelineProcessor
{
    public const string TypeName = "level";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = PipelineFields.Level;

    /// <summary>Values (text, or numbers as written) to canonical level names.</summary>
    public IReadOnlyDictionary<string, string> Mapping { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Looks up an IP address (text, optionally with a port: <c>203.0.113.9:443</c>, <c>[2001:db8::1]:443</c>) in the
/// server's GeoIP databases (MaxMind DB files, see the <c>Enrichment:GeoIp</c> settings) and stores what they know as an
/// object in <see cref="Target"/>: country, region, city, location, and the network's ASN. Private, loopback and
/// reserved addresses, and ones the databases don't know, store nothing. Fails when the text isn't an IP address.
/// </summary>
public sealed record GeoIpProcessor : PipelineProcessor
{
    public const string TypeName = "geoip";

    /// <summary>Put after the source field's name (its <c>@</c> left out) when <see cref="Target"/> isn't set.</summary>
    public const string TargetSuffix = "_geo";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = "";

    /// <summary>The attribute the object is stored in; null: the field's name with <see cref="TargetSuffix"/>.</summary>
    public string? Target { get; init; }
}

/// <summary>
/// Parses a user agent string into the browser, operating system and device it names, stored as an object in
/// <see cref="Target"/>. Parts it can't tell are left out; a string it can tell nothing about stores nothing.
/// </summary>
public sealed record UserAgentProcessor : PipelineProcessor
{
    public const string TypeName = "useragent";

    /// <summary>Put after the source field's name (its <c>@</c> left out) when <see cref="Target"/> isn't set.</summary>
    public const string TargetSuffix = "_ua";

    [JsonIgnore]
    public override string Type => TypeName;

    public string Field { get; init; } = "";

    /// <summary>The attribute the object is stored in; null: the field's name with <see cref="TargetSuffix"/>.</summary>
    public string? Target { get; init; }
}

/// <summary>
/// Looks the field's value up in an uploaded lookup table (CSV): the first row whose <see cref="KeyColumn"/> equals it
/// sets an attribute for each of <see cref="Columns"/> (all the other columns when empty), named
/// <see cref="Prefix"/> + the column's name. Values are text; empty cells set nothing. A value with no row does nothing.
/// </summary>
public sealed record LookupProcessor : PipelineProcessor
{
    public const string TypeName = "lookup";

    [JsonIgnore]
    public override string Type => TypeName;

    /// <summary>The field whose value is the key.</summary>
    public string Field { get; init; } = "";

    /// <summary>The lookup table's name.</summary>
    public string Table { get; init; } = "";

    /// <summary>The table's column the key is matched against.</summary>
    public string KeyColumn { get; init; } = "";

    /// <summary>The columns to copy; empty copies every column but the key column.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>Put before each column's name to make its attribute name.</summary>
    public string Prefix { get; init; } = "";

    /// <summary>Whether keys match ignoring case.</summary>
    public bool IgnoreCase { get; init; }
}


/// <summary>
/// A stored processor this server can't read: a type it doesn't know (added by a newer version, read during a rolling
/// upgrade or after a rollback), a setting its type doesn't have here (also a newer version's), or settings of the wrong
/// shape. It is never run (the pipeline skips it and logs a warning
/// once), and is written back exactly as stored (<see cref="RawJson"/>), so saving the pipeline here doesn't lose it.
/// Not a JSON derived type: only <see cref="Pipeline.Serialize"/> and <see cref="Pipeline.Deserialize"/> handle it.
/// </summary>
public sealed record UnknownProcessor : PipelineProcessor
{
    /// <summary>The <see cref="Type"/> of an element without a readable type name.</summary>
    public const string UnknownTypeName = "unknown";

    private const int MaxTypeNameLength = 64;

    public UnknownProcessor(string rawJson)
    {
        RawJson = rawJson;
        Type = TypeNameOf(rawJson);
    }

    /// <summary>Its stored <c>type</c> when that is a short name (letters, digits, <c>_ - .</c>), else <see cref="UnknownTypeName"/>.</summary>
    [JsonIgnore]
    public override string Type { get; }

    /// <summary>The processor as stored: one JSON value.</summary>
    [JsonIgnore]
    public string RawJson { get; }

    /// <summary>
    /// Why this server can't read it, to follow "This server": it doesn't know the type, or (a type it knows) can't read
    /// the settings.
    /// </summary>
    [JsonIgnore]
    public string Reason => KnownTypes.Contains(Type)
        ? $"can't read the settings of this {Type} processor (a newer version may have added a setting, or one has the wrong shape)"
        : $"doesn't know the processor type {Type} (a newer version may have added it)";

    private static readonly HashSet<string> KnownTypes =
    [
        .. typeof(PipelineProcessor).GetCustomAttributes(typeof(JsonDerivedTypeAttribute), false)
            .Cast<JsonDerivedTypeAttribute>()
            .Select(a => (string)a.TypeDiscriminator!),
    ];

    private static string TypeNameOf(string rawJson)
    {
        try
        {
            using var document = JsonDocument.Parse(rawJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() is { Length: > 0 and <= MaxTypeNameLength } name
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
                ? name
                : UnknownTypeName;
        }
        catch (JsonException)
        {
            return UnknownTypeName;
        }
    }
}
