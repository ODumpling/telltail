using System.Buffers;

namespace TellTail.Ingest.Gelf;

/// <summary>
/// Splits a GELF stream (TCP or TLS) into messages: each ends with a NUL byte. Line feeds and carriage returns around a
/// message are dropped (some senders add one), and empty frames are skipped. A message longer than the limit is
/// returned empty and <see cref="NetworkFrame.Truncated"/> (a cut message is no JSON), and the rest of it up to its NUL
/// skipped, so the stream stays in step. At the end of the stream, an unterminated last message is returned as it is.
/// </summary>
public sealed class GelfFrameReader : INetworkFrameReader
{
    private const int InitialBuffer = 16 * 1024;

    private readonly Stream _stream;
    private readonly int _maxMessageSize;
    private byte[] _buffer;
    private int _start;
    private int _end;
    private bool _eof;
    private bool _skipToDelimiter;

    public GelfFrameReader(Stream stream, int maxMessageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageSize, 1);
        _stream = stream;
        _maxMessageSize = maxMessageSize;
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Min(InitialBuffer, Capacity));
    }

    // Room for the largest message the reader keeps, with line ends around it and its NUL.
    private int Capacity => _maxMessageSize + 8;

    private int Available => _end - _start;

    /// <inheritdoc/>
    public async ValueTask<NetworkFrame?> ReadAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_skipToDelimiter)
            {
                var found = _buffer.AsSpan(_start, Available).IndexOf((byte)0);
                _start = found < 0 ? _end : _start + found + 1;
                _skipToDelimiter = found < 0;
                if (found < 0 && !await FillAsync(cancellationToken))
                {
                    return null;
                }

                continue;
            }

            while (Available > 0 && IsSeparator(_buffer[_start]))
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

            // Leading line ends are skipped, so a message is at most the limit plus its trailing line ends.
            var window = Math.Min(Available, Capacity);
            var delimiter = _buffer.AsSpan(_start, window).IndexOf((byte)0);
            if (delimiter >= 0)
            {
                var frame = Frame(_start, delimiter);
                _start += delimiter + 1;
                if (frame is not null)
                {
                    return frame;
                }

                continue;
            }

            if (Available >= Capacity)
            {
                _start += window;
                _skipToDelimiter = true;
                return new NetworkFrame(ReadOnlyMemory<byte>.Empty, true);
            }

            if (!await FillAsync(cancellationToken))
            {
                var rest = Frame(_start, Available);
                _start = _end;
                return rest;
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

    private static bool IsSeparator(byte b) => b is (byte)'\n' or (byte)'\r' or 0;

    /// <summary>The message in <c>[start, start + length)</c> without trailing line ends; null when empty.</summary>
    private NetworkFrame? Frame(int start, int length)
    {
        while (length > 0 && _buffer[start + length - 1] is (byte)'\n' or (byte)'\r')
        {
            length--;
        }

        if (length == 0)
        {
            return null;
        }

        return length > _maxMessageSize
            ? new NetworkFrame(ReadOnlyMemory<byte>.Empty, true)
            : new NetworkFrame(_buffer.AsMemory(start, length), false);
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
