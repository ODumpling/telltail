using System.Buffers.Binary;
using System.Net;

namespace TellTail.Ingest.Gelf;

/// <summary>What became of a chunk given to <see cref="GelfChunkAssembler.Add"/>.</summary>
public enum GelfChunkOutcome
{
    /// <summary>Kept; the message waits for more chunks.</summary>
    Pending,

    /// <summary>The message's last chunk: the message is complete.</summary>
    Complete,

    /// <summary>A chunk of this message already arrived (or the message is complete or dropped): ignored.</summary>
    Duplicate,

    /// <summary>A malformed chunk header (count 0 or above 128, sequence number past the count, or a count unlike the
    /// message's other chunks): ignored.</summary>
    Invalid,

    /// <summary>Too many messages or bytes are being reassembled: ignored.</summary>
    Full,

    /// <summary>This chunk took the message past the size limit: the message is dropped (its later chunks are <see cref="Duplicate"/>).</summary>
    TooLarge,
}

/// <summary>
/// Reassembles chunked GELF UDP messages: each chunk is <c>1e 0f</c>, an 8-byte message id, a sequence number and the
/// count of chunks (at most <see cref="MaxChunks"/>), then its part of the payload. A message is complete when every
/// chunk has arrived, in any order; one not complete within the timeout of its first chunk is dropped. Messages are
/// told apart by sender and id.
/// </summary>
/// <remarks>
/// Bounded: at most <c>maxPendingMessages</c> messages and <c>maxPendingBytes</c> of chunk data wait at once (past them
/// new chunks are ignored), and a message's chunks may add up to at most <c>maxMessageBytes</c>. A completed or dropped
/// message is remembered (without its data) until its timeout, so late duplicates don't start it again. Thread-safe.
/// </remarks>
public sealed class GelfChunkAssembler(int maxMessageBytes, int maxPendingMessages, long maxPendingBytes, TimeSpan timeout)
{
    /// <summary>The most chunks a message may have (GELF 1.1).</summary>
    public const int MaxChunks = 128;

    /// <summary>Magic (2 bytes), message id (8), sequence number (1) and count (1).</summary>
    public const int HeaderLength = 12;

    private readonly Lock _lock = new();
    private readonly Dictionary<(IPAddress? Sender, ulong Id), Message> _messages = [];
    private readonly Queue<((IPAddress? Sender, ulong Id) Key, Message Message)> _byAge = new();
    private long _bytes;

    /// <summary>Chunk data held now.</summary>
    public long PendingBytes
    {
        get
        {
            lock (_lock)
            {
                return _bytes;
            }
        }
    }

    /// <summary>Messages remembered now (waiting, or complete or dropped within their timeout).</summary>
    public int PendingMessages
    {
        get
        {
            lock (_lock)
            {
                return _messages.Count;
            }
        }
    }

    /// <summary>Whether a datagram is a chunk (starts with the chunk magic <c>1e 0f</c>).</summary>
    public static bool IsChunk(ReadOnlySpan<byte> datagram) => datagram.Length >= 2 && datagram[0] == 0x1e && datagram[1] == 0x0f;

    /// <summary>
    /// Adds a chunk (<see cref="IsChunk"/>) received at <paramref name="now"/> (a monotonic time); on
    /// <see cref="GelfChunkOutcome.Complete"/>, <paramref name="message"/> is the payload. Messages that timed out are
    /// dropped first (<paramref name="expired"/> of them).
    /// </summary>
    public GelfChunkOutcome Add(ReadOnlySpan<byte> chunk, IPAddress? sender, TimeSpan now, out byte[]? message, out int expired)
    {
        message = null;
        if (chunk.Length < HeaderLength)
        {
            expired = Expire(now);
            return GelfChunkOutcome.Invalid;
        }

        var id = BinaryPrimitives.ReadUInt64BigEndian(chunk[2..]);
        int sequence = chunk[10];
        int count = chunk[11];
        var data = chunk[HeaderLength..];
        lock (_lock)
        {
            expired = ExpireLocked(now);
            if (count is 0 or > MaxChunks || sequence >= count)
            {
                return GelfChunkOutcome.Invalid;
            }

            var key = (sender, id);
            if (!_messages.TryGetValue(key, out var pending))
            {
                if (_messages.Count >= maxPendingMessages || _bytes + data.Length > maxPendingBytes)
                {
                    return GelfChunkOutcome.Full;
                }

                pending = new Message(count, now + timeout);
                _messages[key] = pending;
                _byAge.Enqueue((key, pending));
            }

            if (pending.Chunks is null)
            {
                return GelfChunkOutcome.Duplicate;
            }

            if (pending.Chunks.Length != count)
            {
                return GelfChunkOutcome.Invalid;
            }

            if (pending.Chunks[sequence] is not null)
            {
                return GelfChunkOutcome.Duplicate;
            }

            if (pending.Bytes + data.Length > maxMessageBytes)
            {
                Release(pending);
                return GelfChunkOutcome.TooLarge;
            }

            if (_bytes + data.Length > maxPendingBytes)
            {
                return GelfChunkOutcome.Full;
            }

            pending.Chunks[sequence] = data.ToArray();
            pending.Bytes += data.Length;
            pending.Received++;
            _bytes += data.Length;
            if (pending.Received < count)
            {
                return GelfChunkOutcome.Pending;
            }

            message = new byte[pending.Bytes];
            var at = 0;
            foreach (var part in pending.Chunks)
            {
                part!.CopyTo(message, at);
                at += part!.Length;
            }

            Release(pending);
            return GelfChunkOutcome.Complete;
        }
    }

    /// <summary>Drops the messages not complete by <paramref name="now"/>: how many.</summary>
    public int Expire(TimeSpan now)
    {
        lock (_lock)
        {
            return ExpireLocked(now);
        }
    }

    private int ExpireLocked(TimeSpan now)
    {
        var expired = 0;
        while (_byAge.TryPeek(out var oldest) && oldest.Message.Deadline <= now)
        {
            _byAge.Dequeue();
            if (oldest.Message.Chunks is not null)
            {
                expired++;
                Release(oldest.Message);
            }

            // Not when the key was taken by a newer message meanwhile (only once this one was forgotten).
            if (_messages.TryGetValue(oldest.Key, out var current) && ReferenceEquals(current, oldest.Message))
            {
                _messages.Remove(oldest.Key);
            }
        }

        return expired;
    }

    /// <summary>Frees a message's chunk data; it is remembered (as done) until its deadline.</summary>
    private void Release(Message message)
    {
        _bytes -= message.Bytes;
        message.Bytes = 0;
        message.Chunks = null;
    }

    private sealed class Message(int count, TimeSpan deadline)
    {
        public byte[]?[]? Chunks = new byte[count][];
        public int Received;
        public long Bytes;

        public TimeSpan Deadline { get; } = deadline;
    }
}
