using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Shipping;

namespace TellTail.Cli;

/// <summary>
/// Writes events as the API returns them (JSON objects) in an output format: <c>text</c> (a line per event, the exception
/// below it, lines after the first indented; control characters escaped by <see cref="TerminalText"/>), <c>json</c> (one
/// JSON object per line), <c>csv</c> (<c>timestamp,level,message</c> and the chosen columns) or <c>clef</c> (re-ingestible
/// with <c>telltail ingest</c>).
/// </summary>
public sealed class EventOutput
{
    /// <summary>How the lines after an event's first are indented in <c>text</c> output.</summary>
    private const string Continuation = "  ";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly TextWriter _out;
    private readonly string _format;
    private readonly IReadOnlyList<string> _columns;
    private bool _started;

    public EventOutput(TextWriter output, string format, IReadOnlyList<string> columns)
    {
        _out = output;
        _format = format;
        _columns = columns;
    }

    public void Write(JsonElement e)
    {
        if (!_started)
        {
            _started = true;
            if (_format == "csv")
            {
                Csv.WriteRow(_out, ["timestamp", "level", "message", .. _columns]);
            }
        }

        switch (_format)
        {
            case "json":
                _out.WriteLine(e.GetRawText());
                break;
            case "csv":
                Csv.WriteRow(_out, [String(e, "timestamp"), String(e, "level"), String(e, "message"), .. _columns.Select(c => Column(e, c))]);
                break;
            case "clef":
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new EventExportWriter(ExportFormat.Clef, buffer))
                {
                    writer.Write(e.Deserialize<LogEvent>(Web)!);
                }

                _out.Write(Encoding.UTF8.GetString(buffer.WrittenSpan));
                break;
            default:
                // For a terminal: control characters (escape sequences) in the event are shown, not run (TerminalText).
                // Lines after an event's first are indented, so a message can't print a line that looks like another event.
                _out.Write(TerminalText.Escape(Timestamp(e)));
                _out.Write(" [");
                _out.Write(TerminalText.Escape(Abbreviation(String(e, "level"))));
                _out.Write("] ");
                _out.WriteLine(Indent(TerminalText.Escape(String(e, "message"), multiline: true)));
                if (String(e, "exception") is { Length: > 0 } exception)
                {
                    _out.Write(Continuation);
                    _out.WriteLine(Indent(TerminalText.Escape(exception.TrimEnd(), multiline: true)));
                }

                break;
        }
    }

    private static string Indent(string text) => text.Replace("\n", "\n" + Continuation, StringComparison.Ordinal);

    /// <summary>
    /// A column's value: an event property by name (<c>@Service</c>, <c>@Environment</c>, <c>@Exception</c>, <c>@TraceId</c>,
    /// <c>@SpanId</c>, <c>@Id</c>, <c>@MessageTemplate</c>, <c>@Resource.name</c>), else the attribute of that name; text as
    /// is, anything else as JSON, missing as empty.
    /// </summary>
    public static string Column(JsonElement e, string name)
    {
        var field = name switch
        {
            "@Timestamp" => "timestamp",
            "@Level" => "level",
            "@Message" => "message",
            "@MessageTemplate" => "messageTemplate",
            "@Exception" => "exception",
            "@Service" => "service",
            "@Environment" => "environment",
            "@TraceId" => "traceId",
            "@SpanId" => "spanId",
            "@Id" => "id",
            _ => null,
        };
        if (field is not null)
        {
            return String(e, field);
        }

        if (name.StartsWith("@Resource.", StringComparison.Ordinal))
        {
            return e.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.Object
                && resource.TryGetProperty(name["@Resource.".Length..], out var value) ? Text(value) : "";
        }

        return e.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object
            && attributes.TryGetProperty(name, out var attribute) ? Text(attribute) : "";
    }

    private static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.GetRawText(),
    };

    private static string String(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) ? Text(value) : "";

    private static string Timestamp(JsonElement e) =>
        e.TryGetProperty("timestamp", out var value) && value.TryGetDateTimeOffset(out var time)
            ? time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
            : String(e, "timestamp");

    private static string Abbreviation(string level) => level switch
    {
        LogLevels.Verbose => "VRB",
        LogLevels.Debug => "DBG",
        LogLevels.Information => "INF",
        LogLevels.Warning => "WRN",
        LogLevels.Error => "ERR",
        LogLevels.Fatal => "FTL",
        _ => level,
    };
}

/// <summary>RFC 4180 rows; a cell a spreadsheet would run as a formula gets a leading <c>'</c>, as the server's CSV export does.</summary>
public static class Csv
{
    public static void WriteRow(TextWriter output, IEnumerable<string> cells)
    {
        var first = true;
        foreach (var cell in cells)
        {
            if (!first)
            {
                output.Write(',');
            }

            first = false;
            var value = cell.Length > 0 && EventExportWriter.FormulaStart.Contains(cell[0]) ? "'" + cell : cell;
            if (value.AsSpan().IndexOfAny(",\"\r\n") >= 0)
            {
                output.Write('"');
                output.Write(value.Replace("\"", "\"\"", StringComparison.Ordinal));
                output.Write('"');
            }
            else
            {
                output.Write(value);
            }
        }

        output.Write("\r\n");
    }
}
