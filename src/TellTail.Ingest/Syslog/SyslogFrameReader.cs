using System.Buffers;

namespace TellTail.Ingest.Syslog;

/// <summary>One syslog message read from a stream; <see cref="Data"/> is valid until the next read.</summary>
/// <param name="Truncated">The message was longer than the reader's limit and was cut to it.</param>
public readonly record struct SyslogFrame(ReadOnlyMemory<byte> Data, bool Truncated);

/// <summary>
/// Splits a syslog stream (TCP or TLS) into messages, per RFC 6587. A frame that starts with a digit and a length
/// (<c>LEN SP MSG</c>, at most 9 digits) is octet-counted; any other is non-transparent: up to a line feed (a trailing
/// carriage return is dropped) or a NUL. Empty frames are skipped. A message longer than the limit is cut to it and the
/// rest skipped, so the stream stays in step. At the end of the stream, an unterminated or short last frame is returned
/// as it is.
/// </summary>
public sealed class SyslogFrameReader : IDisposable
{
    private const int InitialBuffer = 16 * 1024;
    private const int MaxLengthDigits = 9;

    private readonly Stream _stream;
    private readonly int _maxMessageSize;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private bool _eof;
    private long _skip;
    private bool _skipToDelimiter;

    public SyslogFrameReader(Stream stream, int maxMessageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageSize, 1);
        _stream = stream;
        _maxMessageSize = maxMessageSize;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(InitialBuffer, Capacity));
    }

    // Room for the largest frame the reader keeps: the length prefix, its space and the message.
    private int Capacity => _maxMessageSize + MaxLengthDigits + 1;

    private int Available => _end - _start;

    /// <summary>The next message, or null at the end of the stream.</summary>
    public async ValueTask<SyslogFrame?> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_skip > 0)
            {
                var skipped = (int)Math.Min(_skip, Available);
                _start += skipped;
                _skip -= skipped;
                if (_skip > 0 && !await FillAsync(cancellationToken))
                {
                    return null;
                }

                continue;
            }

            if (_skipToDelimiter)
            {
                var found = Delimiter(_start, Available);
                _start = found < 0 ? _end : found + 1;
                _skipToDelimiter = found < 0;
                if (found < 0 && !await FillAsync(cancellationToken))
                {
                    return null;
                }

                continue;
            }

            while (Available > 0 && _buffer[_start] is (byte)'\n' or (byte)'\r' or 0)
            {
                _start++;
            }

            if (Available == 0)
            {
                if (!await FillAsync(cancellationToken))
                {
                    return null;
                }

                continue;
            }

            switch (OctetCount())
            {
                case null:
                    // Can't tell yet: a run of digits that may be a length.
                    if (!await FillAsync(cancellationToken))
                    {
                        return Rest();
                    }

                    continue;
                case (var header, var length) when length > 0:
                    var take = (int)Math.Min(length, _maxMessageSize);
                    if (Available < header + take)
                    {
                        if (!await FillAsync(cancellationToken))
                        {
                            _start += Math.Min(header, Available);
                            return Rest();
                        }

                        continue;
                    }

                    var frame = new SyslogFrame(_buffer.AsMemory(_start + header, take), length > take);
                    _start += header + take;
                    _skip = length - take;
                    return frame;
            }

            // A message of the limit's length may end in CR LF: look one byte further for its line feed.
            var crAtLimit = Available > _maxMessageSize && _buffer[_start + _maxMessageSize] == '\r';
            var limit = Math.Min(Available, _maxMessageSize + (crAtLimit ? 2 : 1));
            var delimiter = Delimiter(_start, limit);
            if (delimiter >= 0)
            {
                var length = delimiter - _start;
                if (length > 0 && _buffer[delimiter - 1] == '\r' && _buffer[delimiter] == '\n')
                {
                    length--;
                }

                var frame = new SyslogFrame(_buffer.AsMemory(_start, length), false);
                _start = delimiter + 1;
                return frame;
            }

            if (Available > _maxMessageSize && !(crAtLimit && Available == _maxMessageSize + 1 && !_eof))
            {
                var frame = new SyslogFrame(_buffer.AsMemory(_start, _maxMessageSize), true);
                _start += _maxMessageSize;
                _skipToDelimiter = true;
                return frame;
            }

            if (!await FillAsync(cancellationToken))
            {
                return Rest();
            }
        }
    }

    public void Dispose()
    {
        if (_buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }

    /// <summary>
    /// The octet-counting header (its length with the space, and the message length), (0, 0) when the frame is
    /// non-transparent, or null when more bytes are needed to tell.
    /// </summary>
    private (int Header, long Length)? OctetCount()
    {
        if (!char.IsAsciiDigit((char)_buffer[_start]) || _buffer[_start] == '0')
        {
            return (0, 0);
        }

        long length = 0;
        for (var i = 0; i < Available; i++)
        {
            var b = _buffer[_start + i];
            if (b == ' ' && i > 0)
            {
                return (i + 1, length);
            }

            if (!char.IsAsciiDigit((char)b) || i == MaxLengthDigits)
            {
                return (0, 0);
            }

            length = (length * 10) + (b - '0');
        }

        return _eof ? (0, 0) : null;
    }

    private int Delimiter(int from, int count)
    {
        var span = _buffer.AsSpan(from, count);
        var index = span.IndexOfAny((byte)'\n', (byte)0);
        return index < 0 ? -1 : from + index;
    }

    /// <summary>What is left at the end of the stream, as one last frame (cut to the limit), or null when nothing is.</summary>
    private SyslogFrame? Rest()
    {
        if (Available == 0)
        {
            return null;
        }

        var length = Math.Min(Available, _maxMessageSize);
        // Only a carriage return past the limit (an unterminated CR LF) cuts nothing.
        var cut = Available > length && !(Available == length + 1 && _buffer[_start + length] == '\r');
        var frame = new SyslogFrame(_buffer.AsMemory(_start, length), cut);
        _start = _end;
        return frame;
    }

    /// <summary>Reads more bytes after those buffered (compacting or growing the buffer); false at the end of the stream.</summary>
    private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        if (_eof)
        {
            return false;
        }

        if (_start > 0)
        {
            _buffer.AsSpan(_start, Available).CopyTo(_buffer);
            _end -= _start;
            _start = 0;
        }

        if (_end == _buffer.Length)
        {
            var grown = ArrayPool<byte>.Shared.Rent(Math.Min(_buffer.Length * 2, Math.Max(Capacity, _buffer.Length + 1)));
            _buffer.AsSpan(0, _end).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = grown;
        }

        var read = await _stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken);
        if (read == 0)
        {
            _eof = true;
            return false;
        }

        _end += read;
        return true;
    }
}
