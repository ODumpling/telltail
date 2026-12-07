using System.Globalization;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Core.Pipelines;

namespace TellTail.Ingest.Pipelines;

/// <summary>
/// An event as a pipeline changes it: <see cref="Event"/> is always current (conditions test it). The attributes are copied
/// on the first change, so the event the pipeline started with is never changed.
/// </summary>
public sealed class PipelineEvent(LogEvent e)
{
    private Dictionary<string, JsonElement>? _attributes;
    private string? _errors;

    public LogEvent Event { get; private set; } = e;

    /// <summary>Whether a processor changed the event.</summary>
    public bool Changed { get; private set; }

    /// <summary>A copy of the event as it is now, which later changes don't touch (for traces).</summary>
    public LogEvent Snapshot() => _attributes is null
        ? Event
        : Event with { Attributes = new Dictionary<string, JsonElement>(_attributes, StringComparer.Ordinal) };

    /// <summary>
    /// The field's value as text: strings as they are, numbers and booleans as written, objects and arrays as JSON. False
    /// when it is missing or null.
    /// </summary>
    public bool TryGetText(string field, out string text)
    {
        if (BuiltInText(field, out var builtIn))
        {
            text = builtIn!;
            return builtIn is not null;
        }

        if (Event.Attributes.TryGetValue(field, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
            return true;
        }

        text = "";
        return false;
    }

    /// <summary>The field's value (a built-in as a JSON string); false when it is missing.</summary>
    public bool TryGetValue(string field, out JsonElement value)
    {
        if (BuiltInText(field, out var builtIn))
        {
            value = builtIn is null ? default : PipelineValues.String(builtIn);
            return builtIn is not null;
        }

        return Event.Attributes.TryGetValue(field, out value);
    }

    /// <summary>
    /// Sets a field. Built-ins take text (numbers and booleans as written; null removes the ones that may be missing);
    /// <c>@Level</c> is normalized; when the message template is the message (plain text), setting <c>@Message</c> sets the
    /// template too. Returns why it can't, or null.
    /// </summary>
    public string? Set(string field, JsonElement value)
    {
        if (PipelineFields.BuiltIn(field) is not { } builtIn)
        {
            SetAttribute(field, value);
            return null;
        }

        if (BuiltInValue(builtIn, value, out var text) is { } error)
        {
            return error;
        }

        var e = Event;
        Event = builtIn switch
        {
            PipelineFields.Message when e.MessageTemplate == e.Message =>
                e with { Message = text!, MessageTemplate = text!, TemplateHash = MessageTemplates.Hash(text!), ExplicitTemplate = false },
            PipelineFields.Message => e with { Message = text! },
            PipelineFields.MessageTemplate =>
                e with { MessageTemplate = text!, TemplateHash = MessageTemplates.Hash(text!), ExplicitTemplate = true },
            PipelineFields.Level => e with { Level = LogLevels.Normalize(text) },
            PipelineFields.Exception => e with { Exception = text },
            PipelineFields.Service => e with { Service = text },
            PipelineFields.Environment => e with { Environment = text },
            PipelineFields.TraceId => e with { TraceId = text },
            PipelineFields.SpanId => e with { SpanId = text },
            _ => throw new ArgumentException($"{builtIn} can't be set.", nameof(field)),
        };
        Changed = true;
        return null;
    }

    /// <summary>Why <see cref="Set"/> would refuse the value for the field, or null (checks without changing anything).</summary>
    public static string? Check(string field, JsonElement value) =>
        PipelineFields.BuiltIn(field) is { } builtIn ? BuiltInValue(builtIn, value, out _) : null;

    /// <summary>A built-in's value as text (null: missing), or why it can't take the value.</summary>
    private static string? BuiltInValue(string builtIn, JsonElement value, out string? text)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                text = value.GetString()!;
                break;
            case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                text = value.GetRawText();
                break;
            case JsonValueKind.Null or JsonValueKind.Undefined:
                text = null;
                break;
            default:
                text = null;
                return $"{builtIn} can't be set to {(value.ValueKind == JsonValueKind.Object ? "an object" : "an array")}";
        }

        if (text is null && !PipelineFields.Optional.Contains(builtIn))
        {
            return $"{builtIn} can't be null";
        }

        return text is not null && text.Contains('\0') ? $"{builtIn} can't contain NUL characters" : null;
    }

    public void SetAttribute(string name, JsonElement value)
    {
        Own()[name] = value;
        Changed = true;
    }

    /// <summary>Removes an attribute, or clears a built-in that may be missing; false when it wasn't there.</summary>
    public bool Remove(string field)
    {
        if (PipelineFields.BuiltIn(field) is { } builtIn)
        {
            return BuiltInText(builtIn, out var text) && text is not null && Set(builtIn, default) is null;
        }

        if (!Event.Attributes.ContainsKey(field))
        {
            return false;
        }

        Own().Remove(field);
        Changed = true;
        return true;
    }

    /// <summary>Sets <c>@Timestamp</c>, and a new id for it (ids are ordered by time).</summary>
    public void SetTimestamp(DateTimeOffset at)
    {
        at = at.ToUniversalTime();
        if (at != Event.Timestamp)
        {
            Event = Event with { Timestamp = at, Id = Guid.CreateVersion7(at) };
            Changed = true;
        }
    }

    /// <summary>
    /// Adds a failure to <see cref="Pipeline.ErrorAttribute"/>, after the ones this run added before. A value the event
    /// arrived with (or a processor wrote there) is replaced, never added to: the attribute only holds this run's failures.
    /// </summary>
    public void AddError(string error)
    {
        _errors = _errors is null ? error : _errors + "; " + error;
        SetAttribute(Pipeline.ErrorAttribute, PipelineValues.String(_errors));
    }

    /// <summary>Whether the field is a built-in, with its text (null when missing).</summary>
    private bool BuiltInText(string field, out string? text)
    {
        var e = Event;
        switch (PipelineFields.BuiltIn(field))
        {
            case PipelineFields.Message:
                text = e.Message;
                return true;
            case PipelineFields.MessageTemplate:
                text = e.MessageTemplate;
                return true;
            case PipelineFields.Level:
                text = e.Level;
                return true;
            case PipelineFields.Exception:
                text = e.Exception;
                return true;
            case PipelineFields.Service:
                text = e.Service;
                return true;
            case PipelineFields.Environment:
                text = e.Environment;
                return true;
            case PipelineFields.TraceId:
                text = e.TraceId;
                return true;
            case PipelineFields.SpanId:
                text = e.SpanId;
                return true;
            default:
                text = null;
                return false;
        }
    }

    private Dictionary<string, JsonElement> Own()
    {
        if (_attributes is null)
        {
            _attributes = new Dictionary<string, JsonElement>(Event.Attributes, StringComparer.Ordinal);
            Event = Event with { Attributes = _attributes };
        }

        return _attributes;
    }
}

/// <summary>JSON values processors store.</summary>
internal static class PipelineValues
{
    public static JsonElement String(string value) => JsonSerializer.SerializeToElement(value);

    /// <summary>The text as a JSON number when it reads as one (stored as ingest stores numbers), else as a string.</summary>
    public static JsonElement NumberOrString(string text)
    {
        var trimmed = text.Trim();
        if (long.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
        {
            return JsonSerializer.SerializeToElement(whole);
        }

        if (trimmed.Length > 0
            && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number))
        {
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                EventNormalizer.WriteNumber(writer, number);
            }

            return JsonSerializer.Deserialize<JsonElement>(buffer.WrittenSpan);
        }

        return String(text);
    }
}
