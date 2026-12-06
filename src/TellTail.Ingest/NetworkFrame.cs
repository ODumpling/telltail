using System.Buffers;

namespace TellTail.Ingest;

/// <summary>One message read from a stream (TCP or TLS); <see cref="Data"/> is valid until the next read.</summary>
/// <param name="Truncated">The message was longer than the reader's limit: <see cref="Data"/> is cut to it, or empty.</param>
public readonly record struct NetworkFrame(ReadOnlyMemory<byte> Data, bool Truncated);

/// <summary>Splits a stream into messages (<see cref="Syslog.SyslogFrameReader"/>, <see cref="Gelf.GelfFrameReader"/>).</summary>
public interface INetworkFrameReader : IDisposable
{
    /// <summary>The next message, or null at the end of the stream.</summary>
    ValueTask<NetworkFrame?> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>The read buffer of a frame reader (rented from the shared array pool).</summary>
internal static class FrameBuffer
{
    /// <summary>The size a buffer starts at.</summary>
    public const int Initial = 16 * 1024;

    /// <summary>A buffer grown past this (for a large message) is swapped for one of <see cref="Initial"/> once the message is read.</summary>
    public const int ShrinkAbove = 64 * 1024;

    public static byte[] Rent(int capacity) => ArrayPool<byte>.Shared.Rent(Math.Min(Initial, capacity));

    /// <summary>
    /// Makes room to read after the unread bytes <c>[start, end)</c>: moves them to the start, and grows a full buffer
    /// (up to <paramref name="capacity"/>, the most a reader keeps), or swaps one grown past <see cref="ShrinkAbove"/>
    /// for a small one when the unread bytes fit in it, so an idle connection doesn't keep a large buffer.
    /// </summary>
    public static void MakeRoom(ref byte[] buffer, ref int start, ref int end, int capacity)
    {
        var available = end - start;
        if (buffer.Length > ShrinkAbove && available < Initial)
        {
            var small = Rent(capacity);
            buffer.AsSpan(start, available).CopyTo(small);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = small;
            start = 0;
            end = available;
            return;
        }

        if (start > 0)
        {
            buffer.AsSpan(start, available).CopyTo(buffer);
            end = available;
            start = 0;
        }

        if (end == buffer.Length)
        {
            var grown = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, Math.Max(capacity, buffer.Length + 1)));
            buffer.AsSpan(0, end).CopyTo(grown);
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = grown;
        }
    }

    public static void Return(ref byte[] buffer)
    {
        if (buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            buffer = [];
        }
    }
}
