using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;

namespace TellTail.Ingest.Syslog;

/// <summary>
/// Which syslog header a listener expects. The numeric values let configuration say <c>5424</c> or <c>3164</c>.
/// </summary>
public enum SyslogFormat
{
    /// <summary>RFC 5424 when the header starts <c>&lt;PRI&gt;1 </c> and a timestamp (or <c>-</c>), else RFC 3164.</summary>
    Auto = 0,

    /// <summary>RFC 3164 (BSD): <c>&lt;PRI&gt;Mmm dd hh:mm:ss HOST TAG[pid]: MSG</c>.</summary>
    Rfc3164 = 3164,

    /// <summary>RFC 5424: <c>&lt;PRI&gt;VERSION TIMESTAMP HOSTNAME APP-NAME PROCID MSGID [SD] MSG</c>.</summary>
    Rfc5424 = 5424,
}

/// <summary>Turns one syslog message (RFC 5424 or RFC 3164) into a <see cref="LogEvent"/>.</summary>
/// <remarks>
/// <para>
/// Mapping: severity → level (0–2 <c>Fatal</c>, 3 <c>Error</c>, 4 <c>Warning</c>, 5–6 <c>Information</c>, 7 <c>Debug</c>),
/// with the facility and severity names kept as the <c>facility</c> and <c>severity</c> properties; APP-NAME or TAG →
/// service; HOSTNAME → resource <c>host.name</c>; PROCID (or the TAG's <c>[pid]</c>) → resource <c>process.pid</c>;
/// MSGID → property <c>msgid</c>; each SD-PARAM → property <c>SD-ID.PARAM-NAME</c> (a parameter repeated within a message
/// becomes an array of its values, in order; an SD-ELEMENT without parameters → <c>SD-ID</c> = <c>true</c>); MSG → message
/// (and template), without a leading UTF-8 BOM. At most <see cref="MaxStructuredData"/> SD-PARAM values (and SD-ELEMENTs
/// without parameters) are kept per message; when more are skipped, <c>sd.truncated</c> = <c>true</c>. An SD-ID or
/// PARAM-NAME longer than <see cref="MaxStructuredDataName"/> characters makes the structured data malformed.
/// </para>
/// <para>
/// Parsing is lenient, as real devices deviate: the PRI may be missing (no level, facility or severity then), RFC 3164
/// may lack the hostname or the tag, or carry an ISO 8601 timestamp or a year. Its timestamp has no zone: it is read in
/// the given time zone (UTC by default), as is an ISO 8601 timestamp without an offset. Without a year, it takes the
/// latest of next year, this year and last year that is at most 2 days after <c>receivedAt</c>. A missing or unreadable
/// timestamp, or one outside 1970 to 2149-06-06, is <c>receivedAt</c>. Whatever can't be parsed is the message. NUL
/// characters (which stored text can't hold) become U+FFFD; trailing line ends and NULs are dropped.
/// </para>
/// </remarks>
public static partial class SyslogParser
{
    public const string FacilityProperty = "facility";
    public const string SeverityProperty = "severity";
    public const string MessageIdProperty = "msgid";
    public const string HostResource = "host.name";
    public const string ProcessIdResource = "process.pid";

    /// <summary>Set (<c>true</c>) when structured data past <see cref="MaxStructuredData"/> was skipped.</summary>
    public const string StructuredDataTruncatedProperty = "sd.truncated";

    /// <summary>
    /// The most SD-PARAM values (and SD-ELEMENTs without parameters) kept per message: each becomes a property, which
    /// takes far more memory than its bytes on the wire.
    /// </summary>
    public const int MaxStructuredData = 256;

    /// <summary>
    /// The longest SD-ID or PARAM-NAME (RFC 5424 allows 32); a longer one makes the structured data malformed. It
    /// bounds the property names, which repeat the SD-ID.
    /// </summary>
    public const int MaxStructuredDataName = 64;

    /// <summary>Facility names by code (0–23), as common syslog daemons name them.</summary>
    public static readonly IReadOnlyList<string> Facilities =
    [
        "kern", "user", "mail", "daemon", "auth", "syslog", "lpr", "news", "uucp", "cron", "authpriv", "ftp",
        "ntp", "audit", "alert", "clock", "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7",
    ];

    /// <summary>Severity names by code (0–7).</summary>
    public static readonly IReadOnlyList<string> Severities = ["emerg", "alert", "crit", "err", "warning", "notice", "info", "debug"];

    private const char Bom = '﻿';

    /// <summary>The level for a syslog severity (0–7).</summary>
    public static string Level(int severity) => severity switch
    {
        <= 2 => LogLevels.Fatal,
        3 => LogLevels.Error,
        4 => LogLevels.Warning,
        5 or 6 => LogLevels.Information,
        _ => LogLevels.Debug,
    };

    /// <summary>Parses one message (UTF-8; invalid bytes become U+FFFD).</summary>
    /// <param name="defaultHost">Resource <c>host.name</c> when the message names no host (e.g. the sender's address).</param>
    /// <param name="timeZone">The zone of timestamps without an offset (RFC 3164's); null is UTC.</param>
    public static LogEvent Parse(
        ReadOnlySpan<byte> message, DateTimeOffset receivedAt, SyslogFormat format = SyslogFormat.Auto, string? defaultHost = null, TimeZoneInfo? timeZone = null) =>
        Parse(Encoding.UTF8.GetString(message), receivedAt, format, defaultHost, timeZone);

    /// <inheritdoc cref="Parse(ReadOnlySpan{byte}, DateTimeOffset, SyslogFormat, string?, TimeZoneInfo?)"/>
    public static LogEvent Parse(
        string message, DateTimeOffset receivedAt, SyslogFormat format = SyslogFormat.Auto, string? defaultHost = null, TimeZoneInfo? timeZone = null)
    {
        var text = Clean(message);
        var parsed = new Parsed();
        var pos = 0;
        var zone = timeZone ?? TimeZoneInfo.Utc;
        parsed.Pri = ReadPri(text, ref pos);

        var versionEnd = pos;
        var hasVersion = parsed.Pri is not null && ReadVersion(text, ref versionEnd)
            && (format == SyslogFormat.Rfc5424 || Looks5424(text, pos, versionEnd));
        if (format != SyslogFormat.Rfc3164 && hasVersion)
        {
            Parse5424(text, versionEnd, zone, parsed);
        }
        else if (format == SyslogFormat.Rfc5424)
        {
            parsed.Message = text[pos..];
        }
        else
        {
            Parse3164(text, pos, receivedAt, zone, parsed);
        }

        return ToEvent(parsed, receivedAt, defaultHost);
    }

    private sealed class Parsed
    {
        public int? Pri;
        public DateTimeOffset? Timestamp;
        public string? Host;
        public string? App;
        public string? ProcessId;
        public string? MessageId;
        public Dictionary<string, List<string>?>? Structured;
        public bool StructuredTruncated;
        public string Message = "";
    }

    private static LogEvent ToEvent(Parsed parsed, DateTimeOffset receivedAt, string? defaultHost)
    {
        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (parsed.Structured is not null)
        {
            foreach (var (name, values) in parsed.Structured)
            {
                attributes[name] = values switch
                {
                    null => JsonSerializer.SerializeToElement(true),
                    [var single] => JsonSerializer.SerializeToElement(single),
                    _ => JsonSerializer.SerializeToElement(values),
                };
            }

            if (parsed.StructuredTruncated)
            {
                attributes[StructuredDataTruncatedProperty] = JsonSerializer.SerializeToElement(true);
            }
        }

        var level = LogLevels.Information;
        if (parsed.Pri is { } pri)
        {
            attributes[FacilityProperty] = JsonSerializer.SerializeToElement(Facilities[pri / 8]);
            attributes[SeverityProperty] = JsonSerializer.SerializeToElement(Severities[pri % 8]);
            level = Level(pri % 8);
        }

        if (parsed.MessageId is { } messageId)
        {
            attributes[MessageIdProperty] = JsonSerializer.SerializeToElement(messageId);
        }

        var resource = new Dictionary<string, string>(StringComparer.Ordinal);
        if ((parsed.Host ?? defaultHost) is { Length: > 0 } host)
        {
            resource[HostResource] = host;
        }

        if (parsed.ProcessId is { } processId)
        {
            resource[ProcessIdResource] = processId;
        }

        var at = parsed.Timestamp is { } t && t >= DateTimeOffset.UnixEpoch && t <= EventNormalizer.MaxTimestamp ? t : receivedAt;
        at = at.ToUniversalTime();
        var text = parsed.Message.Length > 0 && parsed.Message[0] == Bom ? parsed.Message[1..] : parsed.Message;
        return new LogEvent
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = receivedAt.ToUniversalTime(),
            Level = level,
            MessageTemplate = text,
            Message = text,
            TemplateHash = MessageTemplates.Hash(text),
            Service = parsed.App,
            Attributes = attributes,
            Resource = resource,
        };
    }

    private static string Clean(string message)
    {
        var text = message.TrimEnd('\n', '\r', '\0');
        return text.Contains('\0') ? text.Replace('\0', '�') : text;
    }

    /// <summary><c>&lt;0..191&gt;</c> (at most three digits, no leading zero but <c>&lt;0&gt;</c>).</summary>
    private static int? ReadPri(string text, ref int pos)
    {
        if (text.Length < 3 || text[0] != '<')
        {
            return null;
        }

        var close = text.IndexOf('>', 1, Math.Min(4, text.Length - 1));
        var digits = close < 0 ? default : text.AsSpan(1, close - 1);
        if (digits.Length is 0 or > 3 || (digits.Length > 1 && digits[0] == '0')
            || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var pri) || pri > 191)
        {
            return null;
        }

        pos = close + 1;
        return pri;
    }

    /// <summary>RFC 5424 VERSION: 1–3 digits, not starting with 0, then a space.</summary>
    private static bool ReadVersion(string text, ref int pos)
    {
        var end = pos;
        while (end < text.Length && end - pos < 3 && char.IsAsciiDigit(text[end]))
        {
            end++;
        }

        if (end == pos || text[pos] == '0' || end >= text.Length || text[end] != ' ')
        {
            return false;
        }

        pos = end + 1;
        return true;
    }

    /// <summary>
    /// Auto: whether a header with a VERSION is RFC 5424 rather than RFC 3164 text that starts with a number
    /// (<c>&lt;13&gt;2 errors found</c>): VERSION <c>1</c>, then <c>-</c> or a timestamp.
    /// </summary>
    private static bool Looks5424(string text, int versionStart, int afterVersion)
    {
        if (afterVersion - versionStart != 2 || text[versionStart] != '1' || afterVersion >= text.Length)
        {
            return false;
        }

        var end = text.IndexOf(' ', afterVersion);
        var token = text.AsSpan(afterVersion, (end < 0 ? text.Length : end) - afterVersion);
        return token is "-" || (IsDateTime(token) && TryIsoTime(token.ToString(), TimeZoneInfo.Utc, out _));
    }

    /// <summary>An ISO 8601 date with a time (<c>yyyy-mm-ddThh:mm</c>...).</summary>
    private static bool IsDateTime(ReadOnlySpan<char> token) => token.Length >= 16 && token[10] is 'T' or 't';

    /// <summary>An ISO 8601 date/time; without an offset, read in <paramref name="zone"/>.</summary>
    private static bool TryIsoTime(string token, TimeZoneInfo zone, out DateTimeOffset at)
    {
        if (!EventNormalizer.TryParseIsoDateTime(token, out at))
        {
            return false;
        }

        // Parsed as UTC when it has no offset: Z, or a sign after the date.
        var hasOffset = token[^1] is 'Z' or 'z' || (token.Length > 10 && token.AsSpan(10).IndexOfAny('+', '-') >= 0);
        if (!hasOffset && zone != TimeZoneInfo.Utc)
        {
            at = InZone(at.DateTime, zone) ?? at;
        }

        return true;
    }

    /// <summary>
    /// A wall-clock time in <paramref name="zone"/>, or null when that is out of range. A time made ambiguous or skipped
    /// by a clock change is read at the zone's standard offset.
    /// </summary>
    private static DateTimeOffset? InZone(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(local) ? zone.BaseUtcOffset : zone.GetUtcOffset(local);
        var utc = local.Ticks - offset.Ticks;
        return utc < DateTime.MinValue.Ticks || utc > DateTime.MaxValue.Ticks ? null : new DateTimeOffset(local, offset);
    }

    private static void Parse5424(string text, int pos, TimeZoneInfo zone, Parsed parsed)
    {
        var timestamp = Token(text, ref pos);
        if (timestamp is not null && TryIsoTime(timestamp, zone, out var at))
        {
            parsed.Timestamp = at;
        }

        parsed.Host = Token(text, ref pos);
        parsed.App = Token(text, ref pos);
        parsed.ProcessId = Token(text, ref pos);
        parsed.MessageId = Token(text, ref pos);
        if (pos >= text.Length)
        {
            return;
        }

        if (text[pos] == '-')
        {
            pos++;
        }
        else if (text[pos] == '[')
        {
            var end = pos;
            if (ReadStructuredData(text, ref end, out var truncated) is { } structured)
            {
                parsed.Structured = structured;
                parsed.StructuredTruncated = truncated;
                pos = end;
            }
            else
            {
                // Malformed structured data: keep it in the message rather than lose it.
                parsed.Message = text[pos..];
                return;
            }
        }

        if (pos < text.Length && text[pos] == ' ')
        {
            pos++;
        }

        parsed.Message = text[pos..];
    }

    /// <summary>The next space-separated header field (<c>-</c> is null), skipping the space after it.</summary>
    private static string? Token(string text, ref int pos)
    {
        if (pos >= text.Length)
        {
            return null;
        }

        var end = text.IndexOf(' ', pos);
        if (end < 0)
        {
            end = text.Length;
        }

        var token = text[pos..end];
        pos = Math.Min(end + 1, text.Length);
        return token is "-" or "" ? null : token;
    }

    /// <summary>
    /// One or more <c>[SD-ID PARAM="value" ...]</c>; null when malformed. Past <see cref="MaxStructuredData"/> values
    /// (<paramref name="truncated"/>), the rest is read but not kept.
    /// </summary>
    private static Dictionary<string, List<string>?>? ReadStructuredData(string text, ref int pos, out bool truncated)
    {
        truncated = false;
        var kept = 0;
        var result = new Dictionary<string, List<string>?>(StringComparer.Ordinal);
        var value = new StringBuilder();
        while (pos < text.Length && text[pos] == '[')
        {
            pos++;
            var id = Name(text, ref pos);
            if (id is null)
            {
                return null;
            }

            var any = false;
            while (true)
            {
                if (pos >= text.Length)
                {
                    return null;
                }

                if (text[pos] == ']')
                {
                    pos++;
                    break;
                }

                if (text[pos] != ' ')
                {
                    return null;
                }

                pos++;
                var name = Name(text, ref pos);
                if (name is null || pos + 1 >= text.Length || text[pos] != '=' || text[pos + 1] != '"')
                {
                    return null;
                }

                pos += 2;
                value.Clear();
                while (true)
                {
                    if (pos >= text.Length)
                    {
                        return null;
                    }

                    var c = text[pos++];
                    if (c == '"')
                    {
                        break;
                    }

                    // Only \" \\ and \] are escapes; any other backslash is literal.
                    if (c == '\\' && pos < text.Length && text[pos] is '"' or '\\' or ']')
                    {
                        c = text[pos++];
                    }

                    value.Append(c);
                }

                any = true;
                if (kept == MaxStructuredData)
                {
                    truncated = true;
                    continue;
                }

                kept++;
                var key = $"{id}.{name}";
                if (!result.TryGetValue(key, out var values) || values is null)
                {
                    result[key] = values = [];
                }

                values.Add(value.ToString());
            }

            if (!any && !result.ContainsKey(id))
            {
                if (kept == MaxStructuredData)
                {
                    truncated = true;
                }
                else
                {
                    kept++;
                    result[id] = null;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// An SD-ID or PARAM-NAME: printable, without space, <c>=</c>, <c>]</c> or <c>"</c>, at most
    /// <see cref="MaxStructuredDataName"/> characters.
    /// </summary>
    private static string? Name(string text, ref int pos)
    {
        var start = pos;
        while (pos < text.Length && text[pos] > ' ' && text[pos] is not ('=' or ']' or '"'))
        {
            pos++;
        }

        return pos > start && pos - start <= MaxStructuredDataName ? text[start..pos] : null;
    }

    private static void Parse3164(string text, int pos, DateTimeOffset receivedAt, TimeZoneInfo zone, Parsed parsed)
    {
        var hasTimestamp = false;
        if (BsdTimestamp().Match(text, pos) is { Success: true } bsd && TryBsdTime(bsd, receivedAt, zone, out var at))
        {
            parsed.Timestamp = at;
            pos += bsd.Length;
            hasTimestamp = true;
        }
        else
        {
            var end = pos;
            if (Token(text, ref end) is { } token && token.Length >= 10 && char.IsAsciiDigit(token[0])
                && TryIsoTime(token, zone, out var iso))
            {
                parsed.Timestamp = iso;
                pos = end;
                hasTimestamp = true;
            }
        }

        pos = SkipSpaces(text, pos);

        // A network device without a hostname (`%ASA-6-302013: ...`, or `<time>: %LINK-3-UPDOWN: ...`): the mnemonic
        // starts the message, never the tag (each message id would become a service).
        var mnemonicAt = IsColon(text, pos) ? SkipSpaces(text, pos + 1) : pos;
        if (DeviceMnemonic().IsMatch(text, mnemonicAt))
        {
            parsed.Message = text[mnemonicAt..];
            return;
        }

        // Network devices send `HOST: %FACILITY-SEVERITY-MNEMONIC: text`: a `word:` followed by such a mnemonic is the
        // host, not the tag, and the rest (from the `%`) is the message. `sudo: %admin ...` stays tag and message.
        if (hasTimestamp && Tag().Match(text, pos) is { Success: true } device && !device.Groups["pid"].Success
            && device.Groups["name"].ValueSpan.ContainsAnyExcept(Digits)
            && SkipSpaces(text, pos + device.Length) is var next && DeviceMnemonic().IsMatch(text, next))
        {
            parsed.Host = device.Groups["name"].Value;
            parsed.Message = text[next..];
            return;
        }

        // HOSTNAME follows the timestamp, unless the next word is already the tag.
        if (hasTimestamp && !Tag().Match(text, pos).Success && !IsColon(text, pos))
        {
            var end = text.IndexOf(' ', pos);
            if (end > pos)
            {
                parsed.Host = text[pos..end];
                pos = SkipSpaces(text, end);
            }
        }

        // A bare ": " after the host (some network devices) stands for the tag: the rest is the message.
        if (parsed.Host is not null && IsColon(text, pos))
        {
            parsed.Message = text[SkipSpaces(text, pos + 1)..];
            return;
        }

        // An all-digit tag is a sequence number some devices send, not a program.
        if (Tag().Match(text, pos) is { Success: true } tag && tag.Groups["name"].ValueSpan.ContainsAnyExcept(Digits))
        {
            parsed.App = tag.Groups["name"].Value;
            if (tag.Groups["pid"] is { Success: true, Length: > 0 } pid)
            {
                parsed.ProcessId = pid.Value;
            }

            pos = SkipSpaces(text, pos + tag.Length);
        }

        parsed.Message = text[pos..];
    }

    private static readonly System.Buffers.SearchValues<char> Digits = System.Buffers.SearchValues.Create("0123456789");

    private static bool IsColon(string text, int pos) => pos < text.Length && text[pos] == ':';

    private static int SkipSpaces(string text, int pos)
    {
        while (pos < text.Length && text[pos] == ' ')
        {
            pos++;
        }

        return pos;
    }

    private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    /// <summary>How far after its receipt a timestamp without a year may be (a sender's clock or zone ahead).</summary>
    /// <remarks>
    /// Small: with the listener's time zone set, only clock skew puts a timestamp ahead. A larger window would put the
    /// messages of a device without a clock (stuck in early January) weeks in the future when read in December.
    /// </remarks>
    private static readonly TimeSpan MaxAhead = TimeSpan.FromDays(2);

    /// <summary>How far ahead of its arrival a yearless timestamp is still a wrong clock, not last year's message.</summary>
    private static readonly TimeSpan MaxSkew = TimeSpan.FromDays(31);

    private static bool TryBsdTime(Match match, DateTimeOffset receivedAt, TimeZoneInfo zone, out DateTimeOffset at)
    {
        at = default;
        var month = Array.IndexOf(Months, match.Groups["month"].Value.ToLowerInvariant()) + 1;
        var day = int.Parse(match.Groups["day"].ValueSpan, CultureInfo.InvariantCulture);
        var hour = int.Parse(match.Groups["hour"].ValueSpan, CultureInfo.InvariantCulture);
        var minute = int.Parse(match.Groups["minute"].ValueSpan, CultureInfo.InvariantCulture);
        var second = int.Parse(match.Groups["second"].ValueSpan, CultureInfo.InvariantCulture);
        var fraction = match.Groups["fraction"] is { Success: true } f
            ? (long)(double.Parse($"0.{f.Value}", CultureInfo.InvariantCulture) * TimeSpan.TicksPerSecond)
            : 0;
        if (hour > 23 || minute > 59 || second > 59)
        {
            return false;
        }

        DateTimeOffset? date;
        if (match.Groups["year"] is { Success: true } explicitYear)
        {
            date = Date(int.Parse(explicitYear.ValueSpan, CultureInfo.InvariantCulture));
        }
        else
        {
            // No year: the latest of next year, this year and last year that is at most MaxAhead after it was
            // received. A December message read on 1 January is last year's; a 1 January one read late on 31 December
            // (a clock ahead) is next year's; one up to two days ahead stays in this year. One up to MaxSkew ahead (a
            // clock well ahead, or a device without a clock booted on 1 January, read in December) takes the time it
            // arrived: neither weeks ahead nor a year back. A 29 February with no such year near is not read as a date.
            var year = TimeZoneInfo.ConvertTime(receivedAt, zone).Year;
            date = null;
            foreach (var candidate in (ReadOnlySpan<int>)[year + 1, year, year - 1])
            {
                if (Date(candidate) is { } d && d - receivedAt <= MaxSkew)
                {
                    date = d - receivedAt <= MaxAhead ? d : receivedAt;
                    break;
                }
            }
        }

        at = date.GetValueOrDefault();
        return date is not null;

        DateTimeOffset? Date(int year) => year is < 1 or > 9999 || day < 1 || day > DateTime.DaysInMonth(year, month)
            ? null
            : InZone(new DateTime(year, month, day, hour, minute, second).AddTicks(fraction), zone);
    }

    /// <summary><c>Mmm dd hh:mm:ss</c> (day space- or zero-padded), optionally with a year before the time and a fraction.</summary>
    [GeneratedRegex(
        @"\G(?<month>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec) {1,2}(?<day>[0-9]{1,2}) (?:(?<year>[0-9]{4}) )?(?<hour>[0-9]{2}):(?<minute>[0-9]{2}):(?<second>[0-9]{2})(?:\.(?<fraction>[0-9]{1,7}))?(?= |:|\z):?",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture)]
    private static partial Regex BsdTimestamp();

    /// <summary>A network device mnemonic: <c>%FACILITY[-SUBFACILITY]-SEVERITY-MNEMONIC:</c> (<c>%LINK-3-UPDOWN:</c>).</summary>
    [GeneratedRegex(@"\G%[A-Z0-9_]+(?:-[A-Z0-9_]+)*-[0-7]-[A-Z0-9_]+:", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex DeviceMnemonic();

    /// <summary>A TAG: <c>name:</c>, <c>name[pid]:</c> or <c>name[pid]</c>, followed by a space or the end.</summary>
    [GeneratedRegex(
        @"\G(?<name>[^\s\[\]:]{1,128})(?:(?:\[(?<pid>[^\]\s]{0,64})\]:?)|:)(?= |\z)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Tag();
}
