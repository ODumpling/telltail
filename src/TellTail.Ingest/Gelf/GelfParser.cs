using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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
/// its name kept as the <c>severity</c> property; <c>full_message</c>, <c>facility</c>, <c>line</c> and <c>file</c> →
/// properties of those names; each additional field <c>_name</c> → property <c>name</c>, typed as sent (<c>_id</c> is
/// skipped, as the spec asks). The service is the first non-empty text of the additional fields
/// <see cref="ServiceFields"/>. Other fields (not in the spec, without the <c>_</c>) are kept as properties too; an
/// additional field of the same name wins, and the spec's fields win over both.
/// </para>
/// <para>
/// Lenient where senders deviate: <c>version</c> may be missing (else <c>1.x</c>); <c>level</c> may be a numeric string or
/// a level name (<c>"error"</c>); <c>timestamp</c> may be a numeric or ISO 8601 string. A missing level is
/// <c>Information</c>; a missing, unreadable or out-of-range timestamp (1970 to 2149-06-06) is <c>receivedAt</c>; a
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

    /// <summary>Set (<c>true</c>) when fields past <see cref="MaxProperties"/>, or with names too long, were skipped.</summary>
    public const string TruncatedProperty = "gelf.truncated";

    /// <summary>The most additional (and other) fields kept per message.</summary>
    public const int MaxProperties = 256;

    /// <summary>The longest field name kept (without its <c>_</c>).</summary>
    public const int MaxFieldName = 128;

    /// <summary>The deepest nesting of a message (the message object is 1).</summary>
    public const int MaxDepth = 16;

    /// <summary>Properties the parser may add beyond the fields: full_message, facility, line, file, severity, gelf.truncated.</summary>
    public const int FixedProperties = 6;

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
        string? severity = null;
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
                    if (value.ValueKind != JsonValueKind.String || !value.GetString()!.StartsWith("1.", StringComparison.Ordinal))
                    {
                        error = "'version' must be 1.0 or 1.1.";
                        return false;
                    }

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
                    (level, severity) = Level(value);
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
            attributes[SeverityProperty] = JsonSerializer.SerializeToElement(severity);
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

    /// <summary>The level and the severity name, from a syslog severity (number or numeric string) or a level name.</summary>
    private static (string Level, string? Severity) Level(JsonElement value)
    {
        int? severity = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };
        if (severity is >= 0 and <= 7)
        {
            return (SyslogParser.Level(severity.Value), SyslogParser.Severities[severity.Value]);
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => (LogLevels.Normalize(Clean(value.GetString()!)), null),
            JsonValueKind.Number => (value.GetRawText(), null),
            _ => (LogLevels.Information, null),
        };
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
