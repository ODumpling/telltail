using System.Globalization;
using System.Text;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Syslog;
using TellTail.Shipping;

namespace TellTail.Agent.Inputs;

/// <summary>Maps a journal entry, as <c>journalctl -o json</c> writes it, to an event.</summary>
/// <remarks>
/// <c>MESSAGE</c> → message; <c>PRIORITY</c> (syslog severity) → level as for syslog ingest; <c>_SOURCE_REALTIME_TIMESTAMP</c>
/// (else <c>__REALTIME_TIMESTAMP</c>) → timestamp; the unit (<c>_SYSTEMD_UNIT</c> without <c>.service</c>), else
/// <c>SYSLOG_IDENTIFIER</c>, else <c>_COMM</c> → <c>@Service</c>; <c>_HOSTNAME</c> → <c>host.name</c> and <c>_PID</c> →
/// <c>process.pid</c> (resource). Other fields become properties under their journal names (at most
/// <see cref="MaxFields"/>, each value at most <see cref="MaxValueChars"/> characters), except the journal's own
/// <c>__</c> fields. Binary values are decoded as UTF-8. A <c>MESSAGE</c> journalctl left out (<c>null</c>: over 4 KiB
/// without <c>--all</c>) gives an empty message and <c>log.truncated</c>.
/// </remarks>
internal static class JournalParser
{
    public const int MaxFields = 64;
    public const int MaxValueChars = 8 * 1024;
    public const int MaxMessageChars = 1024 * 1024;

    public const string CursorField = "__CURSOR";

    /// <summary>The entry's event and cursor; null event (with the cursor, if any) when the line isn't an entry.</summary>
    public static (LogEvent? Event, string? Cursor) Parse(string line, DateTimeOffset now)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return (null, null);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? cursor = null, message = null, unit = null, identifier = null, command = null, host = null, pid = null;
            string? priority = null, sourceTime = null, realtime = null;
            var omitted = false;
            var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in root.EnumerateObject())
            {
                switch (field.Name)
                {
                    case CursorField:
                        cursor = Text(field.Value);
                        continue;
                    case "MESSAGE":
                        message = Text(field.Value, MaxMessageChars);
                        omitted = field.Value.ValueKind == JsonValueKind.Null;
                        continue;
                    case "__REALTIME_TIMESTAMP":
                        realtime = Text(field.Value);
                        continue;
                    case "_SOURCE_REALTIME_TIMESTAMP":
                        sourceTime = Text(field.Value);
                        continue;
                    case "_HOSTNAME":
                        host = Text(field.Value);
                        continue;
                    case "_PID":
                        pid = Text(field.Value);
                        continue;
                    case "PRIORITY":
                        priority = Text(field.Value);
                        break;
                    case "_SYSTEMD_UNIT":
                        unit = Text(field.Value);
                        break;
                    case "SYSLOG_IDENTIFIER":
                        identifier = Text(field.Value);
                        break;
                    case "_COMM":
                        command = Text(field.Value);
                        break;
                }

                if (field.Name.StartsWith("__", StringComparison.Ordinal) || attributes.Count >= MaxFields)
                {
                    continue;
                }

                if (Value(field.Value) is { } value)
                {
                    attributes[field.Name] = value;
                }
            }

            var level = int.TryParse(priority, NumberStyles.None, CultureInfo.InvariantCulture, out var severity) && severity is >= 0 and <= 7
                ? SyslogParser.Level(severity)
                : LogLevels.Information;
            var timestamp = Microseconds(sourceTime) ?? Microseconds(realtime) ?? now;
            var service = unit is not null && unit.EndsWith(".service", StringComparison.Ordinal) && unit.Length > ".service".Length
                ? unit[..^".service".Length]
                : identifier ?? command ?? unit;
            var resource = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(host))
            {
                resource[SyslogParser.HostResource] = host;
            }

            if (!string.IsNullOrEmpty(pid))
            {
                resource[SyslogParser.ProcessIdResource] = pid;
            }

            message ??= "";
            if (omitted)
            {
                attributes[LineParser.TruncatedAttribute] = JsonSerializer.SerializeToElement(true);
            }

            var at = timestamp.ToUniversalTime();
            return (new LogEvent
            {
                Id = Guid.CreateVersion7(at),
                Timestamp = at,
                IngestedAt = now.ToUniversalTime(),
                Level = level,
                MessageTemplate = message,
                Message = message,
                TemplateHash = MessageTemplates.Hash(message),
                Service = string.IsNullOrEmpty(service) ? null : service,
                Attributes = attributes,
                Resource = resource,
            }, cursor);
        }
    }

    /// <summary>Whether journalctl left out the event's message (see the remarks).</summary>
    public static bool MessageOmitted(LogEvent e) =>
        e.Message.Length == 0 && e.Attributes.TryGetValue(LineParser.TruncatedAttribute, out var truncated) && truncated.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? Microseconds(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var micros)
        && micros / 1_000_000 < EventNormalizer.MaxTimestamp.ToUnixTimeSeconds()
            ? DateTimeOffset.UnixEpoch.AddTicks(micros * 10)
            : null;

    /// <summary>A field as text: a string, a binary value (an array of bytes) decoded, or the first of several values.</summary>
    private static string? Text(JsonElement value, int max = MaxValueChars) => value.ValueKind switch
    {
        JsonValueKind.String => Bound(value.GetString()!, max),
        JsonValueKind.Array when IsBytes(value) => Bound(Decode(value), max),
        JsonValueKind.Array => value.EnumerateArray().Select(v => Text(v, max)).FirstOrDefault(t => t is not null),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    /// <summary>A property value: text, or an array of texts for a field the entry has more than once.</summary>
    private static JsonElement? Value(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array && !IsBytes(value))
        {
            var values = value.EnumerateArray().Select(v => Text(v)).Where(t => t is not null).Take(MaxFields).ToList();
            return JsonSerializer.SerializeToElement(values);
        }

        return Text(value) is { } text ? JsonSerializer.SerializeToElement(text) : null;
    }

    private static bool IsBytes(JsonElement array) =>
        array.GetArrayLength() > 0 && array.EnumerateArray().All(v => v.ValueKind == JsonValueKind.Number);

    private static string Decode(JsonElement bytes)
    {
        var buffer = new byte[bytes.GetArrayLength()];
        var i = 0;
        foreach (var b in bytes.EnumerateArray())
        {
            buffer[i++] = b.TryGetByte(out var value) ? value : (byte)'?';
        }

        return Encoding.UTF8.GetString(buffer);
    }

    private static string Bound(string text, int max) => text.Length > max ? text[..max] : text;
}
