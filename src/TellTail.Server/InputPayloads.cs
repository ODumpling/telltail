using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using OpenTelemetry.Proto.Collector.Logs.V1;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Otlp;

namespace TellTail.Server;

/// <summary>What the messages of a queue input (<see cref="KafkaInputs"/>) or the lines of an object storage input's files (<see cref="S3Inputs"/>) hold.</summary>
public enum InputFormat
{
    /// <summary>
    /// One JSON object per line: CLEF when it has <c>@t</c>, else generic JSON (as <c>POST /api/ingest/json</c> takes one
    /// event); an object either would reject is still kept, its fields as properties (as the agent reads JSON lines).
    /// </summary>
    Json,

    /// <summary>Newline-delimited CLEF, read as <c>POST /ingest/clef</c> reads it: an invalid line is skipped.</summary>
    Clef,

    /// <summary>
    /// Plain text: a queue message, or a line of a file, is one event. The level and time come from a leading level word
    /// and timestamp when there are some (as the agent reads text lines).
    /// </summary>
    Text,

    /// <summary>An OTLP <c>ExportLogsServiceRequest</c> in binary protobuf per message (queue inputs only).</summary>
    OtlpProtobuf,

    /// <summary>An OTLP <c>ExportLogsServiceRequest</c> in OTLP/JSON per message (queue inputs only).</summary>
    OtlpJson,
}

/// <summary>
/// Turns what a pull input reads (a queue message, a line of a file) into events, with the same normalizers as HTTP
/// ingest. What can't be read is counted (the caller's metrics) and skipped, never retried.
/// </summary>
internal static class InputPayloads
{
    /// <summary>
    /// Adds the events of one queue message to <paramref name="output"/>; returns how many records (lines, OTLP log
    /// records, or the message) could not be read. A blank message, or blank line, is nothing.
    /// </summary>
    public static int DecodeMessage(ReadOnlyMemory<byte> payload, InputFormat format, DateTimeOffset now, List<LogEvent> output)
    {
        switch (format)
        {
            case InputFormat.OtlpProtobuf or InputFormat.OtlpJson:
                ExportLogsServiceRequest request;
                try
                {
                    request = OtlpPayload.Parse<ExportLogsServiceRequest>(payload, format == InputFormat.OtlpJson ? OtlpEncoding.Json : OtlpEncoding.Protobuf);
                }
                catch (InvalidEventException)
                {
                    return 1;
                }

                var batch = OtlpLogNormalizer.Normalize(request, now);
                output.AddRange(batch.Events);
                return batch.Rejected;
            case InputFormat.Text:
                var text = Utf8(payload.Span).TrimStart('﻿').TrimEnd('\r', '\n');
                if (!string.IsNullOrWhiteSpace(text))
                {
                    output.Add(LineParser.Text(text, now));
                }

                return 0;
            default:
                var lines = Utf8(payload.Span).TrimStart('﻿');
                var malformed = 0;
                foreach (var range in lines.AsSpan().Split('\n'))
                {
                    var line = lines.AsSpan(range).TrimEnd('\r');
                    if (line.IsWhiteSpace())
                    {
                        continue;
                    }

                    if (DecodeLine(line.ToString(), format, now) is { } e)
                    {
                        output.Add(e);
                    }
                    else
                    {
                        malformed++;
                    }
                }

                return malformed;
        }
    }

    /// <summary>The event of one (non-blank) line in <paramref name="format"/>, or null when it can't be read.</summary>
    public static LogEvent? DecodeLine(string line, InputFormat format, DateTimeOffset now) => format switch
    {
        InputFormat.Json => LineParser.TryJson(line, now),
        InputFormat.Clef => TryClef(line, now),
        InputFormat.Text => LineParser.Text(line, now),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Not a line format."),
    };

    /// <summary>The events with <paramref name="properties"/> added (overriding properties of the same name).</summary>
    public static IReadOnlyList<LogEvent> WithProperties(IReadOnlyList<LogEvent> events, IReadOnlyList<(string Name, JsonElement Value)> properties)
    {
        if (properties.Count == 0)
        {
            return events;
        }

        var result = new List<LogEvent>(events.Count);
        foreach (var e in events)
        {
            var attributes = new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal);
            foreach (var (name, value) in properties)
            {
                attributes[name] = value;
            }

            result.Add(e with { Attributes = attributes });
        }

        return result;
    }

    /// <summary>Configured properties as JSON strings.</summary>
    public static List<(string Name, JsonElement Value)> Properties(Dictionary<string, string> properties) =>
        [.. properties.Select(p => (p.Key, JsonSerializer.SerializeToElement(p.Value)))];

    private static LogEvent? TryClef(string line, DateTimeOffset now)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            return EventNormalizer.NormalizeClef(json.RootElement, now);
        }
        catch (Exception ex) when (ex is JsonException or InvalidEventException)
        {
            return null;
        }
    }

    // Invalid UTF-8 decodes to U+FFFD rather than failing (as CLEF ingest reads it).
    private static string Utf8(ReadOnlySpan<byte> bytes) => Encoding.UTF8.GetString(bytes);
}

/// <summary>
/// Reads the lines of a stream (an object storage input's file) without holding more than one line, cut at
/// <c>maxLineBytes</c>: the rest of a longer line is skipped. Lines end at <c>\n</c> (a <c>\r</c> before it is dropped); a
/// last line without one is still a line. A UTF-8 byte order mark at the start is dropped.
/// </summary>
/// <remarks>
/// At most <c>maxBytes</c> are read from the stream, however its lines run (a newline-free one included): past them,
/// reading ends (<see cref="ReadLineAsync"/> returns null) and <see cref="TooLarge"/> is set; a line the limit cuts is
/// dropped, not returned.
/// </remarks>
internal sealed class BoundedLineReader : IAsyncDisposable
{
    private readonly int _maxLineBytes;
    private readonly LimitedReadStream _stream;
    private readonly PipeReader _reader;
    private bool _first = true;

    public BoundedLineReader(Stream stream, int maxLineBytes, long maxBytes = long.MaxValue)
    {
        _maxLineBytes = maxLineBytes;
        _stream = new LimitedReadStream(stream, maxBytes);
        _reader = PipeReader.Create(_stream, new StreamPipeReaderOptions(bufferSize: 64 * 1024, leaveOpen: true));
    }

    /// <summary>Bytes read from the stream so far, up to the end of the last line returned.</summary>
    public long Position { get; private set; }

    /// <summary>The stream holds more than <c>maxBytes</c>: reading stopped there.</summary>
    public bool TooLarge => _stream.Exceeded;

    /// <summary>The next line and whether it was cut, or null at the end (or at <c>maxBytes</c>: see <see cref="TooLarge"/>).</summary>
    public async ValueTask<(string Text, bool Truncated)?> ReadLineAsync(CancellationToken cancellationToken)
    {
        string? kept = null;
        while (true)
        {
            var result = await _reader.ReadAsync(cancellationToken);
            var buffer = result.Buffer;
            if (buffer.PositionOf((byte)'\n') is { } newline)
            {
                var line = buffer.Slice(0, newline);
                var text = kept ?? Decode(line.Length > _maxLineBytes ? line.Slice(0, _maxLineBytes) : line);
                var truncated = kept is not null || line.Length > _maxLineBytes;
                var next = buffer.GetPosition(1, newline);
                Position += buffer.Slice(0, next).Length;
                _reader.AdvanceTo(next);
                return (Clean(text), truncated);
            }

            if (result.IsCompleted)
            {
                if ((buffer.Length == 0 && kept is null) || _stream.Exceeded)
                {
                    // The end; or the limit, which cut what is left: it isn't a line.
                    _reader.AdvanceTo(buffer.End);
                    return null;
                }

                var text = kept ?? Decode(buffer.Length > _maxLineBytes ? buffer.Slice(0, _maxLineBytes) : buffer);
                var truncated = kept is not null || buffer.Length > _maxLineBytes;
                Position += buffer.Length;
                _reader.AdvanceTo(buffer.End);
                return (Clean(text), truncated);
            }

            if (kept is not null || buffer.Length > _maxLineBytes)
            {
                // Too long: keep its start, skip the rest up to its newline (or the limit).
                kept ??= Decode(buffer.Slice(0, _maxLineBytes));
                Position += buffer.Length;
                _reader.AdvanceTo(buffer.End);
                continue;
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    public ValueTask DisposeAsync() => _reader.CompleteAsync();

    private string Clean(string text)
    {
        if (_first)
        {
            _first = false;
            text = text.TrimStart('﻿');
        }

        return text.EndsWith('\r') ? text[..^1] : text;
    }

    private static string Decode(ReadOnlySequence<byte> bytes) => Encoding.UTF8.GetString(bytes);

    /// <summary>Ends (reads 0) after <c>limit</c> bytes, noting whether the inner stream had more.</summary>
    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;

        public bool Exceeded { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Remaining(buffer.Length) is not { } count)
            {
                Span<byte> probe = stackalloc byte[1];
                return Probe(inner.Read(probe));
            }

            return Count(inner.Read(buffer[..count]));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Remaining(buffer.Length) is not { } count)
            {
                return Probe(await inner.ReadAsync(new byte[1], cancellationToken));
            }

            return Count(await inner.ReadAsync(buffer[..count], cancellationToken));
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <summary>How much of <paramref name="wanted"/> may be read; null once the limit is reached.</summary>
        private int? Remaining(int wanted) =>
            _read >= limit ? null : wanted == 0 ? 0 : (int)Math.Min(wanted, limit - _read);

        private int Count(int read)
        {
            _read += read;
            return read;
        }

        private int Probe(int read)
        {
            Exceeded |= read > 0;
            return 0;
        }
    }
}
