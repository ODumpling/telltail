using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using TellTail.Core.Events;

namespace TellTail.Agent.Inputs;

internal enum LineFormat
{
    Auto,
    Json,
    Plain,
}

/// <summary>How a file input reads lines into events (from its <see cref="InputSettings"/>).</summary>
internal sealed record TailSettings(
    Encoding Encoding,
    LineFormat Format,
    int MaxLineBytes,
    bool Multiline,
    Regex? StartPattern,
    int MaxEventLines,
    int MaxEventBytes,
    TimeSpan MultilineTimeout)
{
    public static TailSettings From(InputSettings input) => new(
        input.Encoding,
        input.Options.Format.Trim().ToLowerInvariant() switch
        {
            "json" => LineFormat.Json,
            "plain" => LineFormat.Plain,
            _ => LineFormat.Auto,
        },
        input.Options.MaxLineBytes,
        input.Options.Multiline.Enabled,
        input.StartPattern,
        input.Options.Multiline.MaxLines,
        input.Options.Multiline.MaxBytes,
        input.Options.Multiline.Timeout);
}

/// <summary>
/// One open file being read: its bytes split into lines (a last line without its newline waits for it), lines into events.
/// </summary>
/// <remarks>
/// <see cref="EmittedOffset"/> is where the next event not yet emitted starts: everything before it is in emitted events,
/// so it is the file's checkpoint once those are buffered. A multi-line event in progress, and a partial last line, are
/// after it, and are read again after a restart. So is a line cut at <see cref="TailSettings.MaxLineBytes"/> until its
/// newline arrives: a restart before then reads (and cuts) it again rather than taking its rest for a line.
/// </remarks>
internal sealed partial class FileTail : IDisposable
{
    private const int ChunkBytes = 1024 * 1024;

    private readonly TailSettings _settings;
    private readonly byte[] _newline;
    private readonly byte[] _preamble;
    private readonly ArrayBufferWriter<byte> _partial = new();
    private long _partialStart;
    private bool _discarding;
    private PendingEvent? _event;

    private sealed class PendingEvent(string text, long end, bool truncated, DateTimeOffset at)
    {
        public StringBuilder Text { get; } = new(text);

        public long End { get; set; } = end;

        public int Lines { get; set; } = 1;

        public long Bytes { get; set; }

        public bool Truncated { get; set; } = truncated;

        /// <summary>When the first line was read: the time of a line without its own.</summary>
        public DateTimeOffset FirstLineAt { get; } = at;

        public DateTimeOffset LastLineAt { get; set; } = at;
    }

    public FileTail(string id, string path, SafeFileHandle handle, long offset, TailSettings settings)
    {
        Id = id;
        Path = path;
        Handle = handle;
        _settings = settings;
        _newline = settings.Encoding.GetBytes("\n");
        _preamble = settings.Encoding is UTF8Encoding ? [0xEF, 0xBB, 0xBF] : settings.Encoding.GetPreamble();
        ReadPosition = EmittedOffset = _partialStart = offset;
    }

    /// <summary>The file's identity (<see cref="FileIdentity"/>, or its path where there is none).</summary>
    public string Id { get; }

    /// <summary>Where the file was last found.</summary>
    public string Path { get; set; }

    public SafeFileHandle Handle { get; private set; }

    /// <summary>Bytes read from the file.</summary>
    public long ReadPosition { get; private set; }

    /// <summary>End of the last emitted event (see the remarks).</summary>
    public long EmittedOffset { get; private set; }

    /// <summary>No longer at a path the input reads (renamed away or deleted): read to its end, then closed.</summary>
    public DateTimeOffset? GoneSince { get; set; }

    /// <summary>When the file last grew (or was opened).</summary>
    public DateTimeOffset LastGrowth { get; set; }

    /// <summary>The file was found truncated and written again (it starts differently): read it again from its start.</summary>
    public bool Rewritten { get; set; }

    /// <summary>A multi-line event or a partial last line waits.</summary>
    public bool HasPending => _event is not null || _partial.WrittenCount > 0 || _discarding;

    /// <summary>The file's size now.</summary>
    public long Length => RandomAccess.GetLength(Handle);

    /// <summary>
    /// Reads up to <paramref name="maxBytes"/> new bytes, adding finished events to <paramref name="output"/>; returns the
    /// bytes read, or -1 when the file is now shorter than what was read (truncated: see <see cref="Restart"/>).
    /// </summary>
    public int Read(List<LogEvent> output, DateTimeOffset now, int maxBytes = ChunkBytes)
    {
        var length = Length;
        if (length < ReadPosition)
        {
            return -1;
        }

        var available = (int)Math.Min(length - ReadPosition, Math.Max(maxBytes, _newline.Length));

        // Whole code units only, so a newline is never split between reads.
        available -= available % _newline.Length;
        if (available == 0)
        {
            return 0;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(available);
        try
        {
            var read = 0;
            while (read < available)
            {
                var n = RandomAccess.Read(Handle, buffer.AsSpan(read, available - read), ReadPosition + read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            read -= read % _newline.Length;
            var data = buffer.AsSpan(0, read);
            var pos = 0;
            if (ReadPosition == 0 && _preamble.Length > 0)
            {
                if (data.Length < _preamble.Length && _preamble.AsSpan().StartsWith(data))
                {
                    // Possibly the start of a byte order mark: wait for more.
                    return 0;
                }

                if (data.StartsWith(_preamble))
                {
                    pos = _preamble.Length;
                    _partialStart = EmittedOffset = _preamble.Length;
                }
            }

            while (pos < data.Length)
            {
                var rest = data[pos..];
                var newline = FindNewline(rest);
                if (newline < 0)
                {
                    if (!_discarding)
                    {
                        _partial.Write(rest);
                        if (_partial.WrittenCount > _settings.MaxLineBytes)
                        {
                            // Too long: keep its start as a line, skip the rest up to the newline. Until that arrives,
                            // the line ends at its start for checkpoints (see the remarks).
                            OnLine(_partial.WrittenSpan[.._settings.MaxLineBytes], _partialStart, _partialStart, truncated: true, output, now);
                            _partial.ResetWrittenCount();
                            _discarding = true;
                        }
                    }

                    break;
                }

                var lineEnd = ReadPosition + pos + newline + _newline.Length;
                if (_discarding)
                {
                    _discarding = false;
                    Extend(lineEnd);
                }
                else if (_partial.WrittenCount > 0)
                {
                    _partial.Write(rest[..newline]);
                    var line = _partial.WrittenCount > _settings.MaxLineBytes ? _partial.WrittenSpan[.._settings.MaxLineBytes] : _partial.WrittenSpan;
                    OnLine(line, _partialStart, lineEnd, _partial.WrittenCount > _settings.MaxLineBytes, output, now);
                    _partial.ResetWrittenCount();
                }
                else
                {
                    var line = rest[..newline];
                    OnLine(line.Length > _settings.MaxLineBytes ? line[.._settings.MaxLineBytes] : line, _partialStart, lineEnd, line.Length > _settings.MaxLineBytes, output, now);
                }

                _partialStart = lineEnd;
                pos += newline + _newline.Length;
            }

            ReadPosition += read;
            if (read > 0)
            {
                LastGrowth = now;
            }

            return read;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Emits a multi-line event that has waited <see cref="TailSettings.MultilineTimeout"/> for more lines.</summary>
    public void FlushIdle(List<LogEvent> output, DateTimeOffset now)
    {
        if (_event is { } pending && now - pending.LastLineAt >= _settings.MultilineTimeout)
        {
            Flush(output, now);
        }
    }

    /// <summary>Emits everything that waits, the last line without its newline too: the file is done.</summary>
    public void FlushAll(List<LogEvent> output, DateTimeOffset now)
    {
        if (_partial.WrittenCount > 0)
        {
            OnLine(_partial.WrittenSpan, _partialStart, ReadPosition, truncated: false, output, now);
            _partial.ResetWrittenCount();
        }
        else if (_discarding)
        {
            Extend(ReadPosition);
        }

        _discarding = false;
        _partialStart = ReadPosition;
        Flush(output, now);
    }

    /// <summary>The file was truncated (copy-truncate rotation): reads it again from its start, dropping what waits.</summary>
    public void Restart()
    {
        _partial.ResetWrittenCount();
        _event = null;
        _discarding = false;
        Rewritten = false;
        ReadPosition = EmittedOffset = _partialStart = 0;
    }

    /// <summary>Reads on from <paramref name="handle"/> (the file now at <see cref="Path"/>), closing the old handle.</summary>
    public void Reopen(SafeFileHandle handle)
    {
        Handle.Dispose();
        Handle = handle;
    }

    public void Dispose() => Handle.Dispose();

    private int FindNewline(ReadOnlySpan<byte> data)
    {
        if (_newline.Length == 1)
        {
            return data.IndexOf(_newline[0]);
        }

        // Reads start on code unit boundaries, so newlines are at multiples of the unit.
        for (var i = 0; i + _newline.Length <= data.Length; i += _newline.Length)
        {
            if (data.Slice(i, _newline.Length).SequenceEqual(_newline))
            {
                return i;
            }
        }

        return -1;
    }

    private void OnLine(ReadOnlySpan<byte> bytes, long start, long end, bool truncated, List<LogEvent> output, DateTimeOffset now)
    {
        var text = _settings.Encoding.GetString(bytes);
        if (text.EndsWith('\r'))
        {
            text = text[..^1];
        }

        if (truncated)
        {
            text = text.TrimEnd('�');
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            // Blank lines are no events.
            Extend(end);
            return;
        }

        if (_settings.Format != LineFormat.Plain && LineParser.TryJson(text, now) is { } json)
        {
            Flush(output, now);
            Emit(json, end, truncated, output);
            return;
        }

        if (_settings.Format == LineFormat.Json || !_settings.Multiline)
        {
            Flush(output, now);
            Emit(LineParser.Text(text, now), end, truncated, output);
            return;
        }

        // A cut line still being skipped ends at its start (see the remarks), but counts its kept bytes.
        var size = Math.Max(end - start, bytes.Length);
        if (_event is { } pending && Continues(text) && pending.Lines < _settings.MaxEventLines && pending.Bytes + size <= _settings.MaxEventBytes)
        {
            pending.Text.Append('\n').Append(text);
            pending.End = end;
            pending.Lines++;
            pending.Bytes += size;
            pending.Truncated |= truncated;
            pending.LastLineAt = now;
            return;
        }

        Flush(output, now);
        _event = new PendingEvent(text, end, truncated, now) { Bytes = size };
    }

    private bool Continues(string line) => _settings.StartPattern is { } start
        ? !start.IsMatch(line)
        : char.IsWhiteSpace(line[0])
            || line.StartsWith("at ", StringComparison.Ordinal)
            || line.StartsWith("Caused by:", StringComparison.Ordinal)
            || line.StartsWith("--- End of", StringComparison.Ordinal)
            || line.StartsWith("...", StringComparison.Ordinal)
            || line.StartsWith("Traceback (most recent call last):", StringComparison.Ordinal)
            || ExceptionLine().IsMatch(line);

    // An exception's type, as stack traces print it: "System.InvalidOperationException: boom", "ValueError: bad", "java.lang.Error".
    [GeneratedRegex(@"^(?:[A-Za-z_$][\w$]*\.)*[A-Za-z_$][\w$]*(?:Exception|Error|Throwable)(?::|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ExceptionLine();

    /// <summary>Bytes up to <paramref name="end"/> belong to the last line: to the event waiting, or else emitted.</summary>
    private void Extend(long end)
    {
        if (_event is { } pending)
        {
            pending.End = end;
        }
        else
        {
            EmittedOffset = end;
        }
    }

    private void Flush(List<LogEvent> output, DateTimeOffset now)
    {
        if (_event is { } pending)
        {
            _event = null;
            Emit(LineParser.Text(pending.Text.ToString(), pending.FirstLineAt), pending.End, pending.Truncated, output);
        }
    }

    private void Emit(LogEvent e, long end, bool truncated, List<LogEvent> output)
    {
        var attributes = new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal);
        attributes.TryAdd(LineParser.FilePathAttribute, JsonSerializer.SerializeToElement(Path));
        if (truncated)
        {
            attributes[LineParser.TruncatedAttribute] = JsonSerializer.SerializeToElement(true);
        }

        output.Add(e with { Attributes = attributes });
        EmittedOffset = end;
    }
}
