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

    /// <summary>The chunk can't fit even with every other message dropped: ignored.</summary>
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
/// <para>
/// Bounded: at most <c>maxPendingMessages</c> incomplete messages and <c>maxPendingBytes</c> of chunk data wait at once,
/// a sender at most a quarter of each (<see cref="SenderMessages"/>, <see cref="SenderBytes"/>), and a message's chunks
/// may add up to at most <c>maxMessageBytes</c>. A chunk that doesn't fit drops the oldest incomplete message (the
/// sender's own while the sender is past its share): a sender can't keep others out, and a message that stalls is the
/// first to go. Dropped messages are counted with those that time out.
/// </para>
/// <para>
/// A completed or dropped message is remembered (without its data) for the timeout after it was done, so late
/// duplicates don't start it again; at most <see cref="MaxDone"/> are, the oldest forgotten first, apart from the
/// incomplete ones. Thread-safe.
/// </para>
/// </remarks>
public sealed class GelfChunkAssembler
{
    /// <summary>The most chunks a message may have (GELF 1.1).</summary>
    public const int MaxChunks = 128;

    /// <summary>Magic (2 bytes), message id (8), sequence number (1) and count (1).</summary>
    public const int HeaderLength = 12;

    /// <summary>The most completed or dropped messages remembered.</summary>
    public const int MaxDone = 4096;

    private readonly int _maxMessageBytes;
    private readonly int _maxPendingMessages;
    private readonly long _maxPendingBytes;
    private readonly TimeSpan _timeout;
    private readonly Lock _lock = new();
    private readonly Dictionary<(IPAddress? Sender, ulong Id), Message> _pending = [];
    private readonly LinkedList<Message> _byAge = new();
    private readonly Dictionary<Sender, Share> _senders = [];
    private readonly Dictionary<(IPAddress? Sender, ulong Id), TimeSpan> _done = [];
    private readonly Queue<((IPAddress? Sender, ulong Id) Key, TimeSpan Until)> _doneByAge = new();
    private long _bytes;

    public GelfChunkAssembler(int maxMessageBytes, int maxPendingMessages, long maxPendingBytes, TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPendingMessages, 1);
        _maxMessageBytes = maxMessageBytes;
        _maxPendingMessages = maxPendingMessages;
        _maxPendingBytes = maxPendingBytes;
        _timeout = timeout;
        SenderMessages = Math.Max(1, maxPendingMessages / 4);
        SenderBytes = maxPendingBytes / 4;
    }

    /// <summary>The most incomplete messages one sender may have waiting.</summary>
    public int SenderMessages { get; }

    /// <summary>The most chunk data one sender may have waiting.</summary>
    public long SenderBytes { get; }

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

    /// <summary>Incomplete messages waiting now.</summary>
    public int PendingMessages
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>Completed or dropped messages remembered now.</summary>
    public int DoneMessages
    {
        get
        {
            lock (_lock)
            {
                return _done.Count;
            }
        }
    }

    /// <summary>Whether a datagram is a chunk (starts with the chunk magic <c>1e 0f</c>).</summary>
    public static bool IsChunk(ReadOnlySpan<byte> datagram) => datagram.Length >= 2 && datagram[0] == 0x1e && datagram[1] == 0x0f;

    /// <summary>
    /// Adds a chunk (<see cref="IsChunk"/>) received at <paramref name="now"/> (a monotonic time); on
    /// <see cref="GelfChunkOutcome.Complete"/>, <paramref name="message"/> is the payload. <paramref name="dropped"/> is
    /// how many incomplete messages were dropped meanwhile: timed out, or the oldest to make room for this chunk.
    /// </summary>
    public GelfChunkOutcome Add(ReadOnlySpan<byte> chunk, IPAddress? sender, TimeSpan now, out byte[]? message, out int dropped)
    {
        message = null;
        if (chunk.Length < HeaderLength)
        {
            dropped = Expire(now);
            return GelfChunkOutcome.Invalid;
        }

        var id = BinaryPrimitives.ReadUInt64BigEndian(chunk[2..]);
        int sequence = chunk[10];
        int count = chunk[11];
        var data = chunk[HeaderLength..];
        lock (_lock)
        {
            dropped = ExpireLocked(now);
            if (count is 0 or > MaxChunks || sequence >= count)
            {
                return GelfChunkOutcome.Invalid;
            }

            var key = (sender, id);
            if (_pending.TryGetValue(key, out var pending))
            {
                if (pending.Chunks.Length != count)
                {
                    return GelfChunkOutcome.Invalid;
                }

                if (pending.Chunks[sequence] is not null)
                {
                    return GelfChunkOutcome.Duplicate;
                }

                if (pending.Bytes + data.Length > _maxMessageBytes)
                {
                    Forget(pending, now);
                    return GelfChunkOutcome.TooLarge;
                }
            }
            else if (_done.TryGetValue(key, out var until) && until > now)
            {
                return GelfChunkOutcome.Duplicate;
            }
            else if (data.Length > _maxMessageBytes)
            {
                Remember(key, now);
                return GelfChunkOutcome.TooLarge;
            }

            // A message that can't fit even alone isn't let in at another's cost.
            var isNew = pending is null;
            var need = (pending?.Bytes ?? 0) + data.Length;
            if (need > SenderBytes || need > _maxPendingBytes)
            {
                return GelfChunkOutcome.Full;
            }

            // Room for the chunk (and a new message): the sender's own oldest first while it is past its share.
            var senderKey = new Sender(sender);
            while (_senders.TryGetValue(senderKey, out var share)
                && (share.Messages.Count + (isNew ? 1 : 0) > SenderMessages || share.Bytes + data.Length > SenderBytes))
            {
                if (Oldest(share.Messages, pending) is not { } oldest)
                {
                    return GelfChunkOutcome.Full;
                }

                Forget(oldest, now);
                dropped++;
            }

            while (_pending.Count + (isNew ? 1 : 0) > _maxPendingMessages || _bytes + data.Length > _maxPendingBytes)
            {
                if (Oldest(_byAge, pending) is not { } oldest)
                {
                    return GelfChunkOutcome.Full;
                }

                Forget(oldest, now);
                dropped++;
            }

            if (pending is null)
            {
                if (!_senders.TryGetValue(senderKey, out var share))
                {
                    share = new Share();
                    _senders[senderKey] = share;
                }

                pending = new Message(key, senderKey, share, count, now + _timeout);
                _pending[key] = pending;
                pending.ByAge = _byAge.AddLast(pending);
                pending.BySender = share.Messages.AddLast(pending);
            }

            pending.Chunks[sequence] = data.ToArray();
            pending.Bytes += data.Length;
            pending.Share.Bytes += data.Length;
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

            Forget(pending, now);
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
        while (_byAge.First is { } oldest && oldest.Value.Deadline <= now)
        {
            Forget(oldest.Value, now);
            expired++;
        }

        // Oldest first, as they were done at a monotonic time.
        while (_doneByAge.TryPeek(out var done) && done.Until <= now)
        {
            ForgetDone();
        }

        return expired;
    }

    /// <summary>The oldest message of <paramref name="messages"/> other than <paramref name="keep"/>, if any.</summary>
    private static Message? Oldest(LinkedList<Message> messages, Message? keep)
    {
        var node = messages.First;
        if (node is not null && ReferenceEquals(node.Value, keep))
        {
            node = node.Next;
        }

        return node?.Value;
    }

    /// <summary>Frees an incomplete message's chunk data and remembers it as done.</summary>
    private void Forget(Message message, TimeSpan now)
    {
        _pending.Remove(message.Key);
        _byAge.Remove(message.ByAge!);
        message.Share.Messages.Remove(message.BySender!);
        message.Share.Bytes -= message.Bytes;
        if (message.Share.Messages.Count == 0)
        {
            _senders.Remove(message.Sender);
        }

        _bytes -= message.Bytes;
        message.Bytes = 0;
        Remember(message.Key, now);
    }

    private void Remember((IPAddress? Sender, ulong Id) key, TimeSpan now)
    {
        while (_doneByAge.Count >= MaxDone)
        {
            ForgetDone();
        }

        var until = now + _timeout;
        _done[key] = until;
        _doneByAge.Enqueue((key, until));
    }

    private void ForgetDone()
    {
        var (key, until) = _doneByAge.Dequeue();
        // Not when the key was done again later (its newer entry is further on).
        if (_done.TryGetValue(key, out var current) && current == until)
        {
            _done.Remove(key);
        }
    }

    /// <summary>A sender's address (null when unknown), as a dictionary key.</summary>
    private readonly record struct Sender(IPAddress? Address);

    /// <summary>What a sender has waiting.</summary>
    private sealed class Share
    {
        public readonly LinkedList<Message> Messages = new();
        public long Bytes;
    }

    private sealed class Message((IPAddress? Sender, ulong Id) key, Sender sender, Share share, int count, TimeSpan deadline)
    {
        public readonly byte[]?[] Chunks = new byte[count][];
        public int Received;
        public long Bytes;
        public LinkedListNode<Message>? ByAge;
        public LinkedListNode<Message>? BySender;

        public (IPAddress? Sender, ulong Id) Key { get; } = key;

        public Sender Sender { get; } = sender;

        public Share Share { get; } = share;

        public TimeSpan Deadline { get; } = deadline;
    }
}
