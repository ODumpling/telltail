using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest.Syslog;

namespace TellTail.Ingest.Gelf;

/// <summary>Turns one GELF message (GELF 1.1 JSON, uncompressed) into a <see cref="LogEvent"/>.</summary>
/// <remarks>
/// <para>
/// Mapping: <c>short_message</c> → message (and template; required); <c>host</c> → resource <c>host.name</c>;
/// <c>timestamp</c> (seconds since the epoch, with a fraction) → timestamp; <c>level</c> (syslog severity 0–7) → level
/// as for syslog (0–2 <c>Fatal</c>, 3 <c>Error</c>, 4 <c>Warning</c>, 5–6 <c>Information</c>, 7 <c>Debug</c>), with
/// its name kept as the <c>severity</c> property (a whole number above 7 is <c>Debug</c>, a negative one <c>Fatal</c>);
/// <c>full_message</c>, <c>facility</c>, <c>line</c> and <c>file</c> →
/// properties of those names; each additional field <c>_name</c> → property <c>name</c>, typed as sent (<c>_id</c> is
/// skipped, as the spec asks). The service is the first non-empty text of the additional fields
/// <see cref="ServiceFields"/>. Other fields (not in the spec, without the <c>_</c>) are kept as properties too; an
/// additional field of the same name wins, and the spec's fields win over both.
/// </para>
/// <para>
/// Lenient where senders deviate: <c>version</c> isn't checked; <c>level</c> may be a numeric string or a level name
/// (<c>"error"</c>); <c>timestamp</c> may be a numeric or ISO 8601 string. The level is always a known one: a missing
/// level is <c>Information</c>, and so is one that maps to none (a fraction, a number of more than
/// <see cref="MaxLevelDigits"/> characters, an unknown name), kept as sent (cut to <see cref="MaxRawLevel"/> characters)
/// in <see cref="LevelProperty"/>; a missing, unreadable or out-of-range timestamp (1970 to 2149-06-06) is <c>receivedAt</c>; a
/// missing host is <c>defaultHost</c>. NUL characters in the message, host or service become U+FFFD.
/// </para>
/// <para>
/// Limits, so a message's size in memory stays bounded by its size on the wire: at most <see cref="MaxProperties"/>
/// additional (and other) fields are kept, and names longer than <see cref="MaxFieldName"/> characters are skipped; either
/// sets <see cref="TruncatedProperty"/>. Nesting deeper than <see cref="MaxDepth"/> is invalid.
/// </para>
/// </remarks>
public static class GelfParser
{
    public const string HostResource = SyslogParser.HostResource;
    public const string FullMessageProperty = "full_message";
    public const string FacilityProperty = "facility";
    public const string LineProperty = "line";
    public const string FileProperty = "file";
    public const string SeverityProperty = SyslogParser.SeverityProperty;

    /// <summary>A <c>level</c> that maps to no level, as sent (text, at most <see cref="MaxRawLevel"/> characters).</summary>
    public const string LevelProperty = "gelf.level";

    /// <summary>The most characters a numeric <c>level</c> (or numeric text) may have to be read as a number.</summary>
    public const int MaxLevelDigits = 20;

    /// <summary>The most characters of a <c>level</c> kept in <see cref="LevelProperty"/>.</summary>
    public const int MaxRawLevel = 64;

    /// <summary>Set (<c>true</c>) when fields past <see cref="MaxProperties"/>, or with names too long, were skipped.</summary>
    public const string TruncatedProperty = "gelf.truncated";

    /// <summary>The most additional (and other) fields kept per message.</summary>
    public const int MaxProperties = 256;

    /// <summary>The longest field name kept (without its <c>_</c>).</summary>
    public const int MaxFieldName = 128;

    /// <summary>The deepest nesting of a message (the message object is 1).</summary>
    public const int MaxDepth = 16;

    /// <summary>
    /// Properties the parser may add beyond the fields: full_message, facility, line, file, severity, gelf.level,
    /// gelf.truncated.
    /// </summary>
    public const int FixedProperties = 7;

    /// <summary>The longest level name read (<see cref="LogLevels.Normalize"/>); longer text is kept as sent.</summary>
    private const int MaxLevelName = 32;

    /// <summary>Additional fields that name the service, first match wins (without their <c>_</c>).</summary>
    public static readonly IReadOnlyList<string> ServiceFields = ["service", "application_name", "app", "container_name"];

    private static readonly JsonDocumentOptions Options = new() { MaxDepth = MaxDepth };

    /// <summary>Parses one message (UTF-8 JSON).</summary>
    /// <param name="defaultHost">Resource <c>host.name</c> when the message has no <c>host</c> (e.g. the sender's address).</param>
    /// <param name="error">Why the message is invalid; never quotes its content.</param>
    public static bool TryParse(
        ReadOnlyMemory<byte> json, DateTimeOffset receivedAt, [NotNullWhen(true)] out LogEvent? logEvent, [NotNullWhen(false)] out string? error,
        string? defaultHost = null)
    {
        logEvent = null;
        if (json.Span.StartsWith("﻿"u8))
        {
            json = json[3..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, Options);
        }
        catch (JsonException)
        {
            error = $"The message is not valid JSON (or nests deeper than {MaxDepth}).";
            return false;
        }

        using (document)
        {
            try
            {
                return TryParse(document.RootElement, receivedAt, defaultHost, out logEvent, out error);
            }
            catch (InvalidEventException ex)
            {
                // Lone surrogates.
                error = ex.Message;
                return false;
            }
        }
    }

    private static bool TryParse(JsonElement root, DateTimeOffset receivedAt, string? defaultHost, out LogEvent? logEvent, [NotNullWhen(false)] out string? error)
    {
        logEvent = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "The message must be a JSON object.";
            return false;
        }

        EventNormalizer.EnsureValidUnicode(root);

        string? message = null, host = null;
        DateTimeOffset? timestamp = null;
        var level = LogLevels.Information;
        string? severity = null, rawLevel = null;
        var fixedProperties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var additional = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var other = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var truncated = false;

        foreach (var field in root.EnumerateObject())
        {
            var value = field.Value;
            switch (field.Name)
            {
                case "version":
                    // Not checked: senders write it as they like (1.1, "1", "1.1"), and nothing reads it.
                    break;
                case "short_message":
                    message = value.ValueKind switch
                    {
                        JsonValueKind.String => value.GetString(),
                        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                        _ => null,
                    };
                    break;
                case "host":
                    host = value.ValueKind switch
                    {
                        JsonValueKind.String => value.GetString(),
                        JsonValueKind.Number => value.GetRawText(),
                        _ => null,
                    };
                    break;
                case "timestamp":
                    timestamp = Timestamp(value);
                    break;
                case "level":
                    (level, severity, rawLevel) = Level(value);
                    break;
                case FullMessageProperty or FacilityProperty or LineProperty or FileProperty:
                    if (value.ValueKind != JsonValueKind.Null)
                    {
                        fixedProperties[field.Name] = value;
                    }

                    break;
                case "_id":
                    break;
                default:
                    var isAdditional = field.Name.Length > 1 && field.Name[0] == '_';
                    var name = isAdditional ? field.Name[1..] : field.Name;
                    var target = isAdditional ? additional : other;
                    if (name.Length == 0 || name.Length > MaxFieldName
                        || (!target.ContainsKey(name) && additional.Count + other.Count >= MaxProperties))
                    {
                        truncated = true;
                    }
                    else
                    {
                        target[name] = value;
                    }

                    break;
            }
        }

        if (message is null)
        {
            error = "'short_message' is required (a string).";
            return false;
        }

        var attributes = new Dictionary<string, JsonElement>(additional.Count + other.Count + fixedProperties.Count + 2, StringComparer.Ordinal);
        foreach (var (name, value) in other)
        {
            attributes[name] = Keep(value);
        }

        foreach (var (name, value) in additional)
        {
            attributes[name] = Keep(value);
        }

        foreach (var (name, value) in fixedProperties)
        {
            attributes[name] = Keep(value);
        }

        if (severity is not null)
        {
            attributes[SeverityProperty] = Text(severity);
        }

        if (rawLevel is not null)
        {
            attributes[LevelProperty] = Text(rawLevel);
        }

        if (truncated)
        {
            attributes[TruncatedProperty] = JsonSerializer.SerializeToElement(true);
        }

        string? service = null;
        foreach (var name in ServiceFields)
        {
            if (additional.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } serviceName)
            {
                service = Clean(serviceName);
                break;
            }
        }

        var resource = new Dictionary<string, string>(StringComparer.Ordinal);
        if ((string.IsNullOrEmpty(host) ? defaultHost : host) is { Length: > 0 } h)
        {
            resource[HostResource] = Clean(h);
        }

        var at = (timestamp ?? receivedAt).ToUniversalTime();
        var text = Clean(message);
        logEvent = new LogEvent
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = receivedAt.ToUniversalTime(),
            Level = level,
            MessageTemplate = text,
            Message = text,
            TemplateHash = MessageTemplates.Hash(text),
            Service = service,
            Attributes = attributes,
            Resource = resource,
        };
        error = null;
        return true;
    }

    /// <summary>The value, detached from the parsed message, with numbers every storage backend reads alike.</summary>
    private static JsonElement Keep(JsonElement value) =>
        EventNormalizer.HasNumberToRewrite(value) ? EventNormalizer.RewriteNumbers(value) : value.Clone();

    /// <summary>
    /// The level (always one of <see cref="LogLevels.All"/>), the severity name (for 0–7), and the value as sent when it
    /// maps to no level (cut to <see cref="MaxRawLevel"/> characters), from a syslog severity (a number or numeric
    /// string) or a level name.
    /// </summary>
    private static (string Level, string? Severity, string? Raw) Level(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                var raw = JsonMarshal.GetRawUtf8Value(value);
                return raw.Length <= MaxLevelDigits && value.TryGetDouble(out var number)
                    ? Level(number, Encoding.UTF8.GetString(raw))
                    : (LogLevels.Information, null, Cut(Encoding.UTF8.GetString(raw[..Math.Min(raw.Length, MaxRawLevel)])));
            case JsonValueKind.String:
                var text = value.GetString()!;
                var trimmed = text.AsSpan().Trim();
                if (trimmed.Length is > 0 and <= MaxLevelDigits
                    && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return Level(parsed, text);
                }

                // Level names are short: a long text is no name (and isn't copied to tell).
                return trimmed.Length <= MaxLevelName && LogLevels.Normalize(text) is var name && LogLevels.Rank(name) is not null
                    ? (name, null, null)
                    : (LogLevels.Information, null, Cut(text));
            case JsonValueKind.Null:
                return (LogLevels.Information, null, null);
            default:
                // true, an object or an array: kept as sent, cut like any other level that maps to none.
                var other = JsonMarshal.GetRawUtf8Value(value);
                return (LogLevels.Information, null, Cut(Encoding.UTF8.GetString(other[..Math.Min(other.Length, MaxRawLevel)])));
        }

        static (string, string?, string?) Level(double number, string raw)
        {
            if (!double.IsFinite(number) || number != Math.Floor(number))
            {
                return (LogLevels.Information, null, Cut(raw));
            }

            return number switch
            {
                < 0 => (LogLevels.Fatal, null, null),
                > 7 => (LogLevels.Debug, null, null),
                _ => (SyslogParser.Level((int)number), SyslogParser.Severities[(int)number], null),
            };
        }
    }

    /// <summary>The first <see cref="MaxRawLevel"/> characters (not splitting a surrogate pair), NULs replaced.</summary>
    private static string Cut(string text)
    {
        if (text.Length > MaxRawLevel)
        {
            text = text[..(char.IsHighSurrogate(text[MaxRawLevel - 1]) ? MaxRawLevel - 1 : MaxRawLevel)];
        }

        return Clean(text);
    }

    /// <summary>A text as a JSON value that holds no more memory than its JSON and metadata (see <c>ListenerByteBudget</c>).</summary>
    private static JsonElement Text(string text)
    {
        using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(text));
        return document.RootElement.Clone();
    }

    /// <summary>Seconds since the epoch (a number, or a numeric or ISO 8601 string); null when unreadable or out of range.</summary>
    private static DateTimeOffset? Timestamp(JsonElement value)
    {
        decimal? seconds = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
            JsonValueKind.Number when value.TryGetDouble(out var number) && Math.Abs(number) < 1e15 => (decimal)number,
            JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };

        DateTimeOffset at;
        if (seconds is { } s)
        {
            var maxSeconds = (decimal)(EventNormalizer.MaxTimestamp - DateTimeOffset.UnixEpoch).TotalSeconds;
            if (s < 0 || s > maxSeconds)
            {
                return null;
            }

            at = DateTimeOffset.UnixEpoch.AddTicks((long)decimal.Round(s * TimeSpan.TicksPerSecond));
        }
        else if (value.ValueKind != JsonValueKind.String || !EventNormalizer.TryParseIsoDateTime(value.GetString()!, out at))
        {
            return null;
        }

        return at >= DateTimeOffset.UnixEpoch && at <= EventNormalizer.MaxTimestamp ? at : null;
    }

    // Stored text can't hold a NUL.
    private static string Clean(string text) => text.Contains('\0') ? text.Replace('\0', '�') : text;
}
