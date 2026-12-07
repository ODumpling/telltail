using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Redaction;
using TellTail.Core.Traces;

namespace TellTail.Ingest.Redaction;

/// <summary>A compiled list of <see cref="RedactionRule"/>s; build once, share freely (thread-safe).</summary>
public sealed class RedactionRuleSet
{
    public static RedactionRuleSet Empty { get; } = new([]);

    private const RegexOptions Options =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture;

    // One alternation per action plus one over all rules, so a name that matches nothing costs a single scan.
    private readonly Regex? _any;
    private readonly Regex? _drop;
    private readonly Regex? _mask;

    public RedactionRuleSet(IReadOnlyCollection<RedactionRule> rules)
    {
        Rules = rules;
        _any = Compile(rules);
        _drop = Compile([.. rules.Where(r => r.Action == RedactionAction.Drop)]);
        _mask = Compile([.. rules.Where(r => r.Action == RedactionAction.Mask)]);
    }

    public IReadOnlyCollection<RedactionRule> Rules { get; }

    public bool IsEmpty => _any is null;

    /// <summary>The strictest action of the rules matching <paramref name="name"/> (drop, then mask, then keep), or null.</summary>
    public RedactionAction? Match(ReadOnlySpan<char> name) =>
        _any is null || !_any.IsMatch(name) ? null
        : _drop?.IsMatch(name) == true ? RedactionAction.Drop
        : _mask?.IsMatch(name) == true ? RedactionAction.Mask
        : RedactionAction.Keep;

    /// <summary>A glob as an anchored regex: <c>*</c> any run of characters, <c>?</c> one character, everything else literal.</summary>
    public static string ToRegex(string glob)
    {
        var regex = new StringBuilder(glob.Length + 8);
        foreach (var c in glob)
        {
            regex.Append(c switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(c.ToString()),
            });
        }

        return regex.ToString();
    }

    private static Regex? Compile(IReadOnlyCollection<RedactionRule> rules) => rules.Count == 0
        ? null
        : new Regex($"^(?:{string.Join('|', rules.Select(r => ToRegex(r.Pattern)))})$", Options);
}

/// <summary>
/// Applies redaction rules to normalized events and spans before they are stored: an API key's own rules first (they
/// override the defaults for the names they match), then the default rules.
/// </summary>
/// <remarks>
/// Names are matched at every depth: top-level properties and keys nested in object or array values, and resource
/// attribute keys. A masked or dropped string or number value is also replaced wherever it appears in the event's
/// message, template, exception, service, environment, other top-level string properties and resource values (values shorter than
/// <see cref="MinScrubLength"/> excepted, so short values such as <c>1</c> don't mangle unrelated text), and a message
/// rendered from properties is re-rendered from its template. Events no rule touches are returned as-is, without allocating.
/// </remarks>
public sealed class Redactor(RedactionRuleSet keyRules, RedactionRuleSet defaults)
{
    public const int MinScrubLength = 3;

    private const int StackNameLength = 256;

    private static readonly JsonElement MaskValue = JsonSerializer.SerializeToElement(RedactionRule.MaskText);

    public bool IsEmpty => keyRules.IsEmpty && defaults.IsEmpty;

    public IReadOnlyList<LogEvent> Apply(IReadOnlyList<LogEvent> events)
    {
        if (IsEmpty)
        {
            return events;
        }

        List<LogEvent>? result = null;
        for (var i = 0; i < events.Count; i++)
        {
            var redacted = Redact(events[i]);
            if (result is null && !ReferenceEquals(redacted, events[i]))
            {
                result = new List<LogEvent>(events.Count);
                for (var j = 0; j < i; j++)
                {
                    result.Add(events[j]);
                }
            }

            result?.Add(redacted);
        }

        return result ?? events;
    }

    public IReadOnlyList<Span> Apply(IReadOnlyList<Span> spans)
    {
        if (IsEmpty)
        {
            return spans;
        }

        List<Span>? result = null;
        for (var i = 0; i < spans.Count; i++)
        {
            var redacted = Redact(spans[i]);
            if (result is null && !ReferenceEquals(redacted, spans[i]))
            {
                result = new List<Span>(spans.Count);
                for (var j = 0; j < i; j++)
                {
                    result.Add(spans[j]);
                }
            }

            result?.Add(redacted);
        }

        return result ?? spans;
    }

    public IReadOnlyList<MetricPoint> Apply(IReadOnlyList<MetricPoint> points)
    {
        if (IsEmpty)
        {
            return points;
        }

        List<MetricPoint>? result = null;
        for (var i = 0; i < points.Count; i++)
        {
            var redacted = Redact(points[i]);
            if (result is null && !ReferenceEquals(redacted, points[i]))
            {
                result = new List<MetricPoint>(points.Count);
                for (var j = 0; j < i; j++)
                {
                    result.Add(points[j]);
                }
            }

            result?.Add(redacted);
        }

        return result ?? points;
    }

    /// <summary>
    /// <see cref="Redact(TellTail.Core.Profiles.ProfileSample)"/> for each sample. A profile's rows share one resource
    /// dictionary: it is matched (and, with only its own secrets, scrubbed) once per dictionary, not once per row.
    /// </summary>
    public IReadOnlyList<TellTail.Core.Profiles.ProfileSample> Apply(IReadOnlyList<TellTail.Core.Profiles.ProfileSample> samples)
    {
        if (IsEmpty)
        {
            return samples;
        }

        var resources = new Dictionary<IReadOnlyDictionary<string, string>, RedactedResource>(ReferenceEqualityComparer.Instance);
        return [.. samples.Select(s => Redact(s, resources))];
    }

    /// <summary>
    /// A profile sample's labels and resource attributes, both matched like resource attributes (frames are code, never
    /// redacted). The service follows the key it was taken from: the resource's <c>service.name</c>, else the label's.
    /// </summary>
    public TellTail.Core.Profiles.ProfileSample Redact(TellTail.Core.Profiles.ProfileSample sample) => Redact(sample, null);

    private TellTail.Core.Profiles.ProfileSample Redact(
        TellTail.Core.Profiles.ProfileSample sample, Dictionary<IReadOnlyDictionary<string, string>, RedactedResource>? resources)
    {
        List<string>? secrets = null;
        var labels = RedactResource(sample.Labels, ref secrets);
        RedactedResource own;
        if (resources is null || !resources.TryGetValue(sample.Resource, out own!))
        {
            List<string>? found = null;
            var redacted = RedactResource(sample.Resource, ref found);
            own = new RedactedResource(
                redacted,
                found,
                found is null ? redacted : Scrub(redacted ?? new Dictionary<string, string>(sample.Resource, StringComparer.Ordinal), [.. found]));
            resources?.Add(sample.Resource, own);
        }

        var resource = own.Redacted;
        if (labels is null && resource is null)
        {
            return sample;
        }

        if (own.Secrets is not null)
        {
            (secrets ??= []).AddRange(own.Secrets);
        }

        if (secrets is not null)
        {
            labels = Scrub(labels ?? new Dictionary<string, string>(sample.Labels, StringComparer.Ordinal), secrets);

            // With no secrets of the labels', the resource scrubbed alone (shared by the profile's rows) is the same.
            resource = secrets.Count == (own.Secrets?.Count ?? 0)
                ? own.Scrubbed
                : Scrub(resource is null ? new Dictionary<string, string>(sample.Resource, StringComparer.Ordinal) : new Dictionary<string, string>(resource, StringComparer.Ordinal), secrets);
        }

        return sample with
        {
            Labels = labels ?? sample.Labels,
            Resource = resource ?? sample.Resource,
            Service = Scrub(
                sample.Resource.ContainsKey("service.name") ? Derived(sample.Service, sample.Resource, ServiceKeys) : Derived(sample.Service, sample.Labels, ServiceKeys),
                secrets),
            Environment = Scrub(Derived(sample.Environment, sample.Resource, EnvironmentKeys), secrets),
        };
    }

    /// <summary>A data point's attributes and resource attributes, as a span's (its series follows what is stored).</summary>
    public MetricPoint Redact(MetricPoint point)
    {
        List<string>? secrets = null;
        var attributes = RedactAttributes(point.Attributes, ref secrets);
        var resource = RedactResource(point.Resource, ref secrets);
        if (attributes is null && resource is null)
        {
            return point;
        }

        if (secrets is not null)
        {
            attributes = Scrub(attributes ?? new Dictionary<string, JsonElement>(point.Attributes, StringComparer.Ordinal), secrets);
            resource = Scrub(resource ?? new Dictionary<string, string>(point.Resource, StringComparer.Ordinal), secrets);
        }

        return point with
        {
            Attributes = attributes ?? point.Attributes,
            Resource = resource ?? point.Resource,
            Service = Scrub(Derived(point.Service, point.Resource, ServiceKeys), secrets),
            Environment = Scrub(Derived(point.Environment, point.Resource, EnvironmentKeys), secrets),
        };
    }

    public LogEvent Redact(LogEvent e)
    {
        List<string>? secrets = null;
        var attributes = RedactAttributes(e.Attributes, ref secrets);
        var resource = RedactResource(e.Resource, ref secrets);
        if (attributes is null && resource is null)
        {
            return e;
        }

        // A message rendered from the template is rendered again from the properties left (client renderings can't be
        // trusted any more); dropped values leave their placeholder as text.
        var rendered = attributes is not null && e.Message != e.MessageTemplate;
        var message = rendered ? MessageTemplates.Render(e.MessageTemplate, attributes!) : e.Message;
        if (secrets is not null)
        {
            attributes = Scrub(attributes ?? new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal), secrets);
            resource = Scrub(resource ?? new Dictionary<string, string>(e.Resource, StringComparer.Ordinal), secrets);
        }

        message = Scrub(message, secrets)!;
        var template = Scrub(e.MessageTemplate, secrets)!; // a message without a template is its own template
        return e with
        {
            Attributes = attributes ?? e.Attributes,
            Resource = resource ?? e.Resource,
            Message = message,
            MessageTemplate = template,

            // Rendered with every property dropped, the message is its template, which it still is (its pattern).
            ExplicitTemplate = e.ExplicitTemplate || (rendered && message == template),
            Exception = Scrub(e.Exception, secrets),
            Service = Scrub(Derived(e.Service, e.Resource, ServiceKeys), secrets), // taken from resource attributes
            Environment = Scrub(Derived(e.Environment, e.Resource, EnvironmentKeys), secrets),
        };
    }

    public Span Redact(Span span)
    {
        List<string>? secrets = null;
        var attributes = RedactAttributes(span.Attributes, ref secrets);

        SpanEvent[]? events = null;
        for (var i = 0; i < span.Events.Count; i++)
        {
            if (RedactAttributes(span.Events[i].Attributes, ref secrets) is { } eventAttributes)
            {
                events ??= [.. span.Events];
                events[i] = events[i] with { Attributes = eventAttributes };
            }
        }

        SpanLink[]? links = null;
        for (var i = 0; i < span.Links.Count; i++)
        {
            if (RedactAttributes(span.Links[i].Attributes, ref secrets) is { } linkAttributes)
            {
                links ??= [.. span.Links];
                links[i] = links[i] with { Attributes = linkAttributes };
            }
        }

        var resource = RedactResource(span.Resource, ref secrets);
        if (attributes is null && events is null && links is null && resource is null)
        {
            return span;
        }

        if (secrets is not null)
        {
            attributes = Scrub(attributes ?? new Dictionary<string, JsonElement>(span.Attributes, StringComparer.Ordinal), secrets);
            resource = Scrub(resource ?? new Dictionary<string, string>(span.Resource, StringComparer.Ordinal), secrets);
            events ??= [.. span.Events];
            for (var i = 0; i < events.Length; i++)
            {
                events[i] = events[i] with
                {
                    Attributes = Scrub(new Dictionary<string, JsonElement>(events[i].Attributes, StringComparer.Ordinal), secrets),
                };
            }
        }

        return span with
        {
            Attributes = attributes ?? span.Attributes,
            Events = events ?? span.Events,
            Links = links ?? span.Links,
            Resource = resource ?? span.Resource,
            Service = Scrub(Derived(span.Service, span.Resource, ServiceKeys), secrets),
            Environment = Scrub(Derived(span.Environment, span.Resource, EnvironmentKeys), secrets),
            StatusMessage = Scrub(span.StatusMessage, secrets),
        };
    }

    /// <summary>What redaction does to a property of this name: <see cref="RedactionAction.Mask"/>, <see cref="RedactionAction.Drop"/>, or null (kept).</summary>
    public RedactionAction? ActionFor(string name) => Match(name);

    // Keep (or no match) → null.
    private RedactionAction? Match(ReadOnlySpan<char> name) =>
        (keyRules.Match(name) ?? defaults.Match(name)) is { } action && action != RedactionAction.Keep ? action : null;

    /// <summary>The redacted copy, or null when no rule matched anything (no allocation on that path).</summary>
    private Dictionary<string, JsonElement>? RedactAttributes(IReadOnlyDictionary<string, JsonElement> attributes, ref List<string>? secrets)
    {
        Dictionary<string, JsonElement>? result = null;
        if (attributes is Dictionary<string, JsonElement> dictionary)
        {
            foreach (var (name, value) in dictionary)
            {
                Visit(attributes, name, value, ref result, ref secrets);
            }
        }
        else
        {
            foreach (var (name, value) in attributes)
            {
                Visit(attributes, name, value, ref result, ref secrets);
            }
        }

        return result;
    }

    private static readonly string[] ServiceKeys = ["service.name"];
    private static readonly string[] EnvironmentKeys = ["deployment.environment.name", "deployment.environment"];

    // Service and environment are copied from the first of their resource keys present; when that key is redacted the
    // copy is too, however short the value (scrubbing skips values under 3 characters).
    private string? Derived(string? value, IReadOnlyDictionary<string, string> resource, string[] keys)
    {
        foreach (var key in keys)
        {
            if (resource.TryGetValue(key, out var source))
            {
                return source == value && Match(key) is { } action ? action == RedactionAction.Drop ? null : RedactionRule.MaskText : value;
            }
        }

        return value;
    }

    /// <summary>The redacted copy of resource attributes (flat text), or null when no rule matched a key.</summary>
    private Dictionary<string, string>? RedactResource(IReadOnlyDictionary<string, string> resource, ref List<string>? secrets)
    {
        Dictionary<string, string>? result = null;
        foreach (var (name, value) in resource)
        {
            if (Match(name) is not { } action)
            {
                continue;
            }

            result ??= new Dictionary<string, string>(resource, StringComparer.Ordinal);
            AddSecret(value, ref secrets);
            if (action == RedactionAction.Drop)
            {
                result.Remove(name);
            }
            else
            {
                result[name] = RedactionRule.MaskText;
            }
        }

        return result;
    }

    private void Visit(
        IReadOnlyDictionary<string, JsonElement> attributes,
        string name,
        JsonElement value,
        ref Dictionary<string, JsonElement>? result,
        ref List<string>? secrets)
    {
        if (Match(name) is { } action)
        {
            result ??= new Dictionary<string, JsonElement>(attributes, StringComparer.Ordinal);
            CollectStrings(value, ref secrets);
            if (action == RedactionAction.Drop)
            {
                result.Remove(name);
            }
            else
            {
                result[name] = MaskValue;
            }
        }
        else if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array && HasMatch(value))
        {
            result ??= new Dictionary<string, JsonElement>(attributes, StringComparer.Ordinal);
            result[name] = RedactNested(value, ref secrets);
        }
    }

    private bool HasMatch(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (MatchName(property) is not null || HasMatch(property.Value))
                    {
                        return true;
                    }
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (HasMatch(item))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    // Matches the raw UTF-8 name without allocating a string (escaped names, rare, are unescaped the slow way).
    private RedactionAction? MatchName(JsonProperty property)
    {
        var raw = JsonMarshal.GetRawUtf8PropertyName(property);
        if (raw.Contains((byte)'\\') || raw.Length > StackNameLength)
        {
            return Match(property.Name);
        }

        Span<char> name = stackalloc char[StackNameLength];
        var length = Encoding.UTF8.GetChars(raw, name);
        return Match(name[..length]);
    }

    private JsonElement RedactNested(JsonElement value, ref List<string>? secrets)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, value, ref secrets);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private void Write(Utf8JsonWriter writer, JsonElement value, ref List<string>? secrets)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    switch (MatchName(property))
                    {
                        case RedactionAction.Drop:
                            CollectStrings(property.Value, ref secrets);
                            break;
                        case RedactionAction.Mask:
                            CollectStrings(property.Value, ref secrets);
                            writer.WriteString(property.Name, RedactionRule.MaskText);
                            break;
                        default:
                            writer.WritePropertyName(property.Name);
                            Write(writer, property.Value, ref secrets);
                            break;
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                {
                    Write(writer, item, ref secrets);
                }

                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static void CollectStrings(JsonElement value, ref List<string>? secrets)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String or JsonValueKind.Number:
                AddSecret(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText(), ref secrets);
                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    CollectStrings(property.Value, ref secrets);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    CollectStrings(item, ref secrets);
                }

                break;
        }
    }

    private static void AddSecret(string text, ref List<string>? secrets)
    {
        if (text.Length >= MinScrubLength && text != RedactionRule.MaskText)
        {
            (secrets ??= []).Add(text);
        }
    }

    private static Dictionary<string, string> Scrub(Dictionary<string, string> resource, List<string> secrets)
    {
        foreach (var (name, text) in resource.ToArray())
        {
            if (Scrub(text, secrets) is var scrubbed && !ReferenceEquals(scrubbed, text))
            {
                resource[name] = scrubbed!;
            }
        }

        return resource;
    }

    private static Dictionary<string, JsonElement> Scrub(Dictionary<string, JsonElement> attributes, List<string> secrets)
    {
        foreach (var name in attributes.Keys.ToArray())
        {
            if (attributes[name] is { ValueKind: JsonValueKind.String } value && value.GetString() is { } text
                && Scrub(text, secrets) is var scrubbed && !ReferenceEquals(scrubbed, text))
            {
                attributes[name] = JsonSerializer.SerializeToElement(scrubbed);
            }
        }

        return attributes;
    }

    private static string? Scrub(string? text, List<string>? secrets)
    {
        if (text is null || secrets is null)
        {
            return text;
        }

        // Longest first, so a secret containing another is replaced whole.
        secrets.Sort((a, b) => b.Length.CompareTo(a.Length));
        var result = text;
        foreach (var secret in secrets)
        {
            if (result.Contains(secret, StringComparison.Ordinal))
            {
                result = result.Replace(secret, RedactionRule.MaskText, StringComparison.Ordinal);
            }
        }

        return result;
    }

    // A resource redacted on its own: the copy with matched keys masked or dropped (null when none matched), the
    // secrets it gave (null when none) and the copy scrubbed of them alone.
    private sealed record RedactedResource(
        Dictionary<string, string>? Redacted, List<string>? Secrets, Dictionary<string, string>? Scrubbed);
}
