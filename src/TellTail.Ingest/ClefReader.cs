using System.Text;
using System.Text.Json;
using TellTail.Core.Events;

namespace TellTail.Ingest;

/// <summary>A rejected line of a CLEF payload (1-based line number).</summary>
public sealed record ClefLineError(int Line, string Error);

/// <summary>Result of reading a CLEF payload: the valid events plus what was rejected.</summary>
public sealed record ClefBatch(IReadOnlyList<LogEvent> Events, int Rejected, IReadOnlyList<ClefLineError> Errors);

/// <summary>Reads newline-delimited CLEF; malformed lines are counted and skipped, valid lines still normalized.</summary>
public static class ClefReader
{
    /// <summary>At most this many line errors are reported; <see cref="ClefBatch.Rejected"/> counts them all.</summary>
    public const int MaxReportedErrors = 100;

    public static Task<ClefBatch> ReadAsync(Stream body, DateTimeOffset ingestedAt, CancellationToken cancellationToken = default) =>
        ReadAsync(body, ingestedAt, int.MaxValue, cancellationToken);

    /// <summary>
    /// Reads <paramref name="body"/> line by line: at most <paramref name="maxRows"/> events (the ingest queue's capacity),
    /// past which the whole payload is refused without reading the rest.
    /// </summary>
    /// <exception cref="TooManyRowsException">The payload has more than <paramref name="maxRows"/> valid events.</exception>
    public static async Task<ClefBatch> ReadAsync(Stream body, DateTimeOffset ingestedAt, int maxRows, CancellationToken cancellationToken = default)
    {
        var events = new List<LogEvent>();
        var errors = new List<ClefLineError>();
        var rejected = 0;
        var lineNumber = 0;

        // Invalid UTF-8 decodes to U+FFFD rather than failing the line.
        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string error;
            try
            {
                using var json = JsonDocument.Parse(line);
                var normalized = EventNormalizer.NormalizeClef(json.RootElement, ingestedAt);
                TooManyRowsException.ThrowIfFull(events.Count, maxRows, "events");
                events.Add(normalized);
                continue;
            }
            catch (JsonException ex)
            {
                error = $"Invalid JSON: {ex.Message}";
            }
            catch (InvalidEventException ex)
            {
                error = ex.Message;
            }

            rejected++;
            if (errors.Count < MaxReportedErrors)
            {
                errors.Add(new ClefLineError(lineNumber, error));
            }
        }

        return new ClefBatch(events, rejected, errors);
    }
}
