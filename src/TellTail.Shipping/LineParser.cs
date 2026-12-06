using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TellTail.Core.Events;
using TellTail.Ingest;

namespace TellTail.Shipping;

/// <summary>
/// Turns a line of a log file into an event (the agent and the command-line client): a JSON object through the same
/// normalizer as HTTP ingest (CLEF when it has <c>@t</c>, else generic JSON), anything else as text.
/// </summary>
public static partial class LineParser
{
    /// <summary>Attribute naming the file an event was read from.</summary>
    public const string FilePathAttribute = "log.file.path";

    /// <summary>Attribute set (true) on an event whose line was cut at <c>MaxLineBytes</c>.</summary>
    public const string TruncatedAttribute = "log.truncated";

    /// <summary>
    /// The line as a JSON object event, or null when it isn't one. A CLEF line that CLEF ingest would reject, and a JSON
    /// object without <c>message</c> or <c>messageTemplate</c>, still become events: the object's fields as properties, with
    /// <c>msg</c> or the line itself as the message.
    /// </summary>
    public static LogEvent? TryJson(string line, DateTimeOffset now)
    {
        var trimmed = line.AsSpan().Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}')
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            try
            {
                return root.TryGetProperty("@t", out _)
                    ? EventNormalizer.NormalizeClef(root, now)
                    : EventNormalizer.NormalizeJson(root, now);
            }
            catch (InvalidEventException)
            {
            }

            // Kept whole: every field a property, the message from "msg" (a common field name) or the line.
            var message = root.TryGetProperty("msg", out var msg) && msg.ValueKind == JsonValueKind.String ? msg.GetString()! : line.Trim();
            var wrapper = new JsonObject
            {
                ["message"] = message,
                ["properties"] = JsonNode.Parse(root.GetRawText(), documentOptions: new JsonDocumentOptions { MaxDepth = 256 }),
            };
            try
            {
                return EventNormalizer.NormalizeJson(JsonSerializer.SerializeToElement(wrapper), now);
            }
            catch (InvalidEventException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// A text event: the message is the text (lines joined with <c>\n</c>); the level is the first level word on the first
    /// line (<c>ERROR</c>, <c>[warn]</c>, <c>INF</c>, ...), else Information; the timestamp a leading ISO 8601 or
    /// <c>yyyy/MM/dd HH:mm:ss</c> time (the agent's local time zone when it has no offset), else <paramref name="now"/>.
    /// </summary>
    public static LogEvent Text(string text, DateTimeOffset now)
    {
        var firstLine = text.AsSpan(0, Math.Min(text.Length, 256));
        var newline = firstLine.IndexOf('\n');
        var head = (newline >= 0 ? firstLine[..newline] : firstLine).ToString();

        var level = LogLevels.Information;
        if (LevelWord().Match(head) is { Success: true } match)
        {
            level = LevelOf(match.Groups["level"].Value);
        }

        var timestamp = now;
        if (LeadingTime().Match(head) is { Success: true } time && ParseTime(time) is { } parsed)
        {
            timestamp = parsed;
        }

        var at = timestamp.ToUniversalTime();
        return new LogEvent
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = now.ToUniversalTime(),
            Level = level,
            MessageTemplate = text,
            Message = text,
            TemplateHash = MessageTemplates.Hash(text),
        };
    }

    /// <summary>
    /// Whether a (non-blank) text line continues the multi-line event before it rather than starting one: with
    /// <paramref name="startPattern"/>, when the line doesn't match it; otherwise when it starts with whitespace, <c>at </c>,
    /// <c>Caused by:</c>, <c>--- End of</c>, <c>...</c> or <c>Traceback (most recent call last):</c>, or is an exception
    /// name (<c>System.IO.IOException: ...</c>), as stack traces print them.
    /// </summary>
    public static bool Continues(string line, Regex? startPattern = null) => startPattern is not null
        ? !startPattern.IsMatch(line)
        : line.Length > 0 && (char.IsWhiteSpace(line[0])
            || line.StartsWith("at ", StringComparison.Ordinal)
            || line.StartsWith("Caused by:", StringComparison.Ordinal)
            || line.StartsWith("--- End of", StringComparison.Ordinal)
            || line.StartsWith("...", StringComparison.Ordinal)
            || line.StartsWith("Traceback (most recent call last):", StringComparison.Ordinal)
            || ExceptionLine().IsMatch(line));

    // An exception's type, as stack traces print it: "System.InvalidOperationException: boom", "ValueError: bad", "java.lang.Error".
    [GeneratedRegex(@"^(?:[A-Za-z_$][\w$]*\.)*[A-Za-z_$][\w$]*(?:Exception|Error|Throwable)(?::|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ExceptionLine();

    private static DateTimeOffset? ParseTime(Match time)
    {
        var text = $"{time.Groups["date"].Value.Replace('/', '-')}T{time.Groups["clock"].Value}";
        if (time.Groups["fraction"].Success)
        {
            // At most 7 digits (100 ns) parse.
            var digits = time.Groups["fraction"].Value;
            text += "." + digits[..Math.Min(digits.Length, 7)];
        }

        var offset = time.Groups["offset"].Value;
        text += offset.Length == 5 ? $"{offset[..3]}:{offset[3..]}" : offset;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            && parsed >= DateTimeOffset.UnixEpoch && parsed <= EventNormalizer.MaxTimestamp
            ? parsed
            : null;
    }

    private static string LevelOf(string word) => word.ToLowerInvariant() switch
    {
        "trace" or "trc" or "verbose" or "vrb" => LogLevels.Verbose,
        "debug" or "dbg" => LogLevels.Debug,
        "warn" or "warning" or "wrn" => LogLevels.Warning,
        "error" or "err" or "eror" => LogLevels.Error,
        "fatal" or "ftl" or "crit" or "critical" or "alert" or "emerg" or "panic" => LogLevels.Fatal,
        _ => LogLevels.Information,
    };

    // An upper-case level word, or a lower-case one in brackets, delimited: "ERROR", "[warn]", "level=INFO", "<ERR>".
    [GeneratedRegex(
        @"(?:^|[\s\[\(<|:=])(?<level>TRACE|TRC|VERBOSE|VRB|DEBUG|DBG|INFO|INF|INFORMATION|NOTICE|WARN|WARNING|WRN|ERROR|ERR|EROR|FATAL|FTL|CRIT|CRITICAL|ALERT|EMERG|PANIC)(?=$|[\s\]\)>|:,])|\[(?<level>trace|debug|info|notice|warn|warning|error|crit|alert|emerg|fatal)\]",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex LevelWord();

    [GeneratedRegex(
        @"^\[?(?<date>[0-9]{4}[-/][0-9]{2}[-/][0-9]{2})[T ](?<clock>[0-9]{2}:[0-9]{2}:[0-9]{2})(?:[.,](?<fraction>[0-9]{1,9}))?(?<offset>Z|[+-][0-9]{2}:?[0-9]{2})?(?![0-9])",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex LeadingTime();
}
