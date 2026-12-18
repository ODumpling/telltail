using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using TellTail.Core.Events;
using TellTail.Ingest.Text;

namespace TellTail.Shipping;

/// <summary>A download format of <c>GET /api/events/export</c>.</summary>
public enum ExportFormat
{
    Csv,
    Json,
    Clef,
}

/// <summary>
/// Writes events in an <see cref="ExportFormat"/>, one at a time, to a buffer the caller flushes between pages:
/// <list type="bullet">
/// <item><b>csv</b>: RFC 4180 with a header row; <c>properties</c> and <c>resource</c> are JSON objects. A cell that
/// starts with <c>= + - @</c> (or their full-width forms), a tab, carriage return or line feed gets a leading <c>'</c>,
/// as does such a start after a <c>;</c> or line break inside a value, so spreadsheets don't run it as a formula.</item>
/// <item><b>json</b>: one array of events, each as <c>GET /api/events</c> returns it.</item>
/// <item><b>clef</b>: newline-delimited CLEF (<c>@t @mt @m @l @x @i @tr @sp</c> plus the properties, a leading <c>@</c>
/// escaped as <c>@@</c>); <c>Service</c>, <c>Environment</c> and <c>Resource</c> are added as properties unless one
/// has that name. Re-ingestible through <c>/ingest/clef</c>.</item>
/// </list>
/// </summary>
public sealed partial class EventExportWriter : IDisposable
{
    public static readonly string[] CsvColumns =
        ["timestamp", "level", "message", "exception", "service", "environment", "traceId", "spanId", "id", "messageTemplate", "properties", "resource"];

    // Readable UTF-8 rather than \u escapes; the file is a download, never HTML.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>First characters spreadsheets may read as a formula (full-width forms included).</summary>
    public const string FormulaStart = "=+-@\t\r\n\uFF1D\uFF0B\uFF0D\uFF20";

    private readonly ExportFormat _format;
    private readonly IBufferWriter<byte> _output;
    private readonly Utf8JsonWriter _json;
    private readonly StringBuilder _line = new();

    public EventExportWriter(ExportFormat format, IBufferWriter<byte> output)
    {
        _format = format;
        _output = output;
        _json = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = Json.Encoder });
    }

    /// <summary>Parses a <c>format</c> parameter (<c>csv</c>, <c>json</c>, <c>clef</c>; case-insensitive).</summary>
    public static bool TryParseFormat(string? value, out ExportFormat format)
    {
        ExportFormat? parsed = value?.ToLowerInvariant() switch
        {
            "csv" => ExportFormat.Csv,
            "json" => ExportFormat.Json,
            "clef" => ExportFormat.Clef,
            _ => null,
        };
        format = parsed.GetValueOrDefault();
        return parsed is not null;
    }

    public static string ContentType(ExportFormat format) => format switch
    {
        ExportFormat.Csv => "text/csv; charset=utf-8",
        ExportFormat.Json => "application/json; charset=utf-8",
        _ => "application/x-ndjson; charset=utf-8",
    };

    public static string Extension(ExportFormat format) => format.ToString().ToLowerInvariant();

    /// <summary>Whatever comes before the first event (CSV header, JSON <c>[</c>).</summary>
    public void Start()
    {
        switch (_format)
        {
            case ExportFormat.Csv:
                foreach (var column in CsvColumns)
                {
                    AppendCell(column);
                }

                EndCsvLine();
                break;
            case ExportFormat.Json:
                _json.WriteStartArray();
                _json.Flush();
                break;
        }
    }

    public void Write(LogEvent e)
    {
        switch (_format)
        {
            case ExportFormat.Csv:
                WriteCsv(e);
                break;
            case ExportFormat.Json:
                JsonSerializer.Serialize(_json, e, Json);
                _json.Flush();
                break;
            default:
                WriteClef(e);
                break;
        }
    }

    /// <summary>Whatever comes after the last event (JSON <c>]</c>).</summary>
    public void End()
    {
        if (_format == ExportFormat.Json)
        {
            _json.WriteEndArray();
            _json.Flush();
            Raw("\n");
        }
    }

    public void Dispose() => _json.Dispose();

    // A ';', CR or LF, any quotes, then a formula start (CR/LF themselves left out so a CRLF pair isn't split).
    [GeneratedRegex("([;\r\n]\"*)(?=[=+\\-@\t\uFF1D\uFF0B\uFF0D\uFF20])")]
    private static partial Regex FormulaAfterBreak();

    private void WriteCsv(LogEvent e)
    {
        AppendCell(e.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        AppendCell(e.Level);
        AppendCell(e.Message);
        AppendCell(e.Exception);
        AppendCell(e.Service);
        AppendCell(e.Environment);
        AppendCell(e.TraceId);
        AppendCell(e.SpanId);
        AppendCell(e.Id.ToString());
        AppendCell(e.MessageTemplate);
        AppendCell(JsonSerializer.Serialize(e.Attributes, Json));
        AppendCell(JsonSerializer.Serialize(e.Resource, Json));
        EndCsvLine();
    }

    // Every line starts with a value that is never empty (a column name, the timestamp).
    private void AppendCell(string? value) => AppendCsvCell(_line, value, first: _line.Length == 0);

    /// <summary>
    /// Appends one RFC 4180 cell to a CSV line, after a <c>,</c> unless it is the line's <paramref name="first"/>, defused as
    /// the export's cells are: a formula start gets a leading <c>'</c> (also after a <c>;</c> or line break inside the
    /// value). Not for a <paramref name="number"/>, written as it is: a negative one would become text, left out of sums.
    /// </summary>
    public static void AppendCsvCell(StringBuilder line, string? value, bool first, bool number = false)
    {
        if (!first)
        {
            line.Append(',');
        }

        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        var guarded = !number && FormulaStart.Contains(value[0]);
        if (value.AsSpan().IndexOfAny(";\r\n") >= 0)
        {
            // Excel in locales whose list separator is ';' splits lines there and, as quotes only count at a field's
            // start, at line breaks inside values too: a formula start after one would start a cell.
            value = FormulaAfterBreak().Replace(value, "$1'");
        }

        if (guarded || value.AsSpan().IndexOfAny(",\"\r\n") >= 0)
        {
            line.Append('"');
            if (guarded)
            {
                line.Append('\'');
            }

            line.Append(value.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
        else
        {
            line.Append(value);
        }
    }

    private void EndCsvLine()
    {
        _line.Append("\r\n");
        Raw(_line.ToString());
        _line.Clear();
    }

    private void WriteClef(LogEvent e)
    {
        _json.Reset(_output);
        _json.WriteStartObject();
        _json.WriteString("@t", e.Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        _json.WriteString("@mt", e.MessageTemplate);
        if (!EventPatterns.IsTemplateAlone(e))
        {
            // A template alone (all its properties missing) goes without the message, as it came, so CLEF ingest reads it
            // as a template: the same pattern.
            _json.WriteString("@m", e.Message);
        }

        _json.WriteString("@l", e.Level);
        if (e.Exception is not null)
        {
            _json.WriteString("@x", e.Exception);
        }

        _json.WriteString("@i", e.TemplateHash.ToString("x8", CultureInfo.InvariantCulture));
        if (e.TraceId is not null)
        {
            _json.WriteString("@tr", e.TraceId);
        }

        if (e.SpanId is not null)
        {
            _json.WriteString("@sp", e.SpanId);
        }

        foreach (var (name, value) in e.Attributes)
        {
            _json.WritePropertyName(name.StartsWith('@') ? "@" + name : name);
            value.WriteTo(_json);
        }

        if (e.Service is not null && !e.Attributes.ContainsKey("Service"))
        {
            _json.WriteString("Service", e.Service);
        }

        if (e.Environment is not null && !e.Attributes.ContainsKey("Environment"))
        {
            _json.WriteString("Environment", e.Environment);
        }

        if (e.Resource.Count > 0 && !e.Attributes.ContainsKey("Resource"))
        {
            _json.WritePropertyName("Resource");
            JsonSerializer.Serialize(_json, e.Resource, Json);
        }

        _json.WriteEndObject();
        _json.Flush();
        Raw("\n");
    }

    private void Raw(string text)
    {
        Encoding.UTF8.GetBytes(text, _output);
    }
}
