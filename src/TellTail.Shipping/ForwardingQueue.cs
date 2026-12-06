using System.Buffers.Binary;

namespace TellTail.Shipping;

/// <summary>
/// One forwarding output's durable FIFO on this node: append-only segment files of records and a persisted read cursor.
/// </summary>
/// <remarks>
/// <para>
/// A segment (<c>&lt;sequence&gt;.seg</c>) starts with an 8-byte header, then records of a 16-byte header (payload length,
/// CRC-32 of the payload, enqueue time in Unix milliseconds) and the payload (one event). Appends are flushed to disk
/// before <see cref="Append"/> returns; a segment is never appended to after a restart (a new one is started), so a record
/// torn by a crash is only ever at the end of an old segment, where reading stops: the rest of that segment is skipped.
/// Segment numbers only grow, also across restarts and when the queue empties, so a saved cursor never refers to a newer
/// segment that reused its number.
/// </para>
/// <para>
/// The cursor (<c>cursor</c>: segment, offset) moves when a batch is committed and is written through a temporary file
/// without flushing, so after a crash some sent events may be sent again (at-least-once). Fully read segments are deleted.
/// Over <c>maxBytes</c> of segment files, whole segments are dropped oldest first (the one being written is kept), after
/// each write: the files can exceed <c>maxBytes</c> by up to about one segment plus one write.
/// </para>
/// <para>
/// Opening fails (<see cref="IOException"/>) when a segment file or the cursor can't be read, so that opening again retries
/// rather than losing it; only a file that isn't a segment (a wrong header) is deleted. A segment that something else deletes
/// while the queue is open reads as damaged: its events are skipped (and counted), never stalling the queue.
/// </para>
/// <para>Thread-safe: one writer (<see cref="Append"/>) and one reader (<see cref="Peek"/> / <see cref="Commit"/>).</para>
/// </remarks>
public sealed class ForwardingQueue : IDisposable
{
    public const int MaxRecordBytes = 64 * 1024 * 1024;

    internal const int FileHeaderBytes = 8;
    internal const int RecordHeaderBytes = 16;

    private const string Extension = ".seg";
    private const string CursorFile = "cursor";

    /// <summary>A queue that holds no more than this many bytes when empty starts a new segment rather than growing one.</summary>
    private const long EmptyRollBytes = 1024 * 1024;

    private static readonly byte[] Magic = "TTFQ\u0001\0\0\0"u8.ToArray();

    private readonly object _lock = new();
    private readonly List<Segment> _segments = [];
    private readonly long _maxBytes;
    private readonly long _segmentBytes;
    private FileStream? _writer;
    private long _cursorSequence;
    private long _cursorOffset;
    private long _nextSequence = 1;
    private long? _headEnqueuedAt;
    private bool _disposed;

    private sealed class Segment(long sequence, string path)
    {
        public long Sequence { get; } = sequence;

        public string Path { get; } = path;

        /// <summary>Bytes of whole records (and the file header); anything after is never read.</summary>
        public long Length { get; set; } = FileHeaderBytes;

        /// <summary>Records in <see cref="Length"/>.</summary>
        public long Events { get; set; }

        /// <summary>Records already read and committed (only the first segment has any).</summary>
        public long Consumed { get; set; }

        /// <summary>No more appends: a fully read sealed segment is deleted.</summary>
        public bool Sealed { get; set; }

        /// <summary>When the first record not committed when the segment was opened (or started) was queued.</summary>
        public long? FirstEnqueuedAt { get; set; }
    }

    /// <summary>One record read by <see cref="Peek"/>: the event as queued, when it was queued, and where it ends.</summary>
    public readonly record struct Record(byte[] Payload, long EnqueuedAt, long End);

    /// <summary>
    /// Records read from the cursor on, all from one segment. <see cref="Damaged"/>: the segment's next record couldn't be read
    /// (torn or corrupt), so committing every record also skips the rest of the segment.
    /// </summary>
    public sealed record Batch(long Sequence, long Start, IReadOnlyList<Record> Records, bool Damaged);

    private ForwardingQueue(string directory, long maxBytes, long segmentBytes)
    {
        Directory = directory;
        _maxBytes = maxBytes;
        _segmentBytes = segmentBytes;
    }

    public string Directory { get; }

    /// <summary>Opens (or creates) the queue in <paramref name="directory"/>.</summary>
    /// <param name="segmentBytes">Size at which a new segment is started; default: an eighth of <paramref name="maxBytes"/>, 64 KiB–16 MiB.</param>
    public static ForwardingQueue Open(string directory, long maxBytes, long? segmentBytes = null)
    {
        var queue = new ForwardingQueue(directory, maxBytes, segmentBytes ?? Math.Clamp(maxBytes / 8, 64 * 1024, 16 * 1024 * 1024));
        queue.Load();
        return queue;
    }

    /// <summary>Events queued and not yet committed.</summary>
    public long Events
    {
        get
        {
            lock (_lock)
            {
                return _segments.Sum(s => s.Events - s.Consumed);
            }
        }
    }

    /// <summary>Bytes of the queue's segment files (what <c>maxBytes</c> limits).</summary>
    public long Bytes
    {
        get
        {
            lock (_lock)
            {
                return _segments.Sum(s => s.Length);
            }
        }
    }

    /// <summary>When the oldest event not yet committed was queued (Unix milliseconds), or null when the queue is empty.</summary>
    public long? OldestEnqueuedAt
    {
        get
        {
            lock (_lock)
            {
                return _segments.All(s => s.Events == s.Consumed)
                    ? null
                    : _headEnqueuedAt ?? _segments.FirstOrDefault(s => s.Events > s.Consumed)?.FirstEnqueuedAt;
            }
        }
    }

    /// <summary>
    /// Appends <paramref name="payloads"/> (one event each) and flushes them to disk; returns how many queued events were
    /// dropped to stay within the size limit.
    /// </summary>
    /// <exception cref="IOException">Writing failed; none of <paramref name="payloads"/> is queued.</exception>
    public long Append(IReadOnlyList<byte[]> payloads, long enqueuedAt)
    {
        if (payloads.Count == 0)
        {
            return 0;
        }

        var size = payloads.Sum(p => (long)RecordHeaderBytes + p.Length);
        var buffer = new byte[size];
        var at = 0;
        foreach (var payload in payloads)
        {
            if (payload.Length is 0 or > MaxRecordBytes)
            {
                throw new ArgumentException($"An event must be 1 byte to {MaxRecordBytes} bytes.", nameof(payloads));
            }

            WriteHeader(buffer.AsSpan(at), payload, enqueuedAt);
            payload.CopyTo(buffer.AsSpan(at + RecordHeaderBytes));
            at += RecordHeaderBytes + payload.Length;
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var active = ActiveSegment();
            try
            {
                _writer!.Write(buffer);
                _writer.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                // Part of the batch may be on disk past Length, where it is never read: seal, so the next append starts afresh.
                SealActive();
                throw;
            }

            active.Length += size;
            active.Events += payloads.Count;
            active.FirstEnqueuedAt ??= enqueuedAt;
            return EnforceLimit();
        }
    }

    /// <summary>
    /// Reads up to <paramref name="maxEvents"/> records (at least one, then while within <paramref name="maxBytes"/>) from the
    /// cursor on, without moving it; null when the queue is empty. A head segment deleted by something else gives a damaged
    /// batch with no records.
    /// </summary>
    public Batch? Peek(int maxEvents, long maxBytes)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Segment? head = null;
            long start = 0, end = 0;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var removed = false;
                while (_segments.Count > 0)
                {
                    var first = _segments[0];
                    if (_cursorOffset < first.Length)
                    {
                        (head, start, end) = (first, _cursorOffset, first.Length);
                        break;
                    }

                    if (!first.Sealed)
                    {
                        break;
                    }

                    RemoveHead();
                    removed = true;
                }

                if (removed)
                {
                    // Never left pointing at a deleted segment.
                    SaveCursor();
                }

                if (head is null)
                {
                    return null;
                }
            }

            try
            {
                var batch = Read(head, start, end, maxEvents, maxBytes);
                if (batch.Records.Count > 0)
                {
                    lock (_lock)
                    {
                        if (_cursorSequence == batch.Sequence && _cursorOffset == batch.Start)
                        {
                            _headEnqueuedAt = batch.Records[0].EnqueuedAt;
                        }
                    }
                }

                return batch;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                lock (_lock)
                {
                    // Still the head: deleted by something else (or its folder was). Read as damaged, so committing it
                    // skips the segment rather than stalling on it. Else dropped meanwhile (size limit): read on from the new head.
                    if (!_disposed && _segments.Count > 0 && ReferenceEquals(_segments[0], head) && _cursorOffset == start)
                    {
                        return new Batch(head.Sequence, start, [], Damaged: true);
                    }
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Commits the first <paramref name="count"/> records of <paramref name="batch"/> (sent, or dropped); with every record of a
    /// damaged batch, the rest of its segment is skipped. Returns the events skipped that way. A batch whose events were
    /// dropped meanwhile (size limit) is ignored.
    /// </summary>
    public long Commit(Batch batch, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, batch.Records.Count);
        lock (_lock)
        {
            if (_disposed || _segments.Count == 0 || _cursorSequence != batch.Sequence || _cursorOffset != batch.Start)
            {
                return 0;
            }

            var head = _segments[0];
            long skipped = 0;
            if (count == batch.Records.Count && batch.Damaged)
            {
                skipped = Math.Max(0, head.Events - head.Consumed - count);
                head.Consumed = head.Events;
                _cursorOffset = head.Length;
                if (!head.Sealed)
                {
                    // The writer's own segment can't be damaged short of a disk fault: stop writing to it.
                    SealActive();
                }
            }
            else if (count > 0)
            {
                head.Consumed += count;
                _cursorOffset = batch.Records[count - 1].End;
            }
            else
            {
                return 0;
            }

            _headEnqueuedAt = count < batch.Records.Count ? batch.Records[count].EnqueuedAt : null;
            if (head.Sealed && _cursorOffset >= head.Length)
            {
                RemoveHead();
            }

            SaveCursor();
            return skipped;
        }
    }

    /// <summary>Closes the queue and deletes its folder (once, see <see cref="TryDeleteDirectory"/>).</summary>
    public bool Delete()
    {
        Dispose();
        return TryDeleteDirectory(Directory, out _);
    }

    /// <summary>Deletes a queue's folder, without waiting or retrying; false (and why) when it couldn't, say a file is still open.</summary>
    public static bool TryDeleteDirectory(string directory, out Exception? error)
    {
        error = null;
        try
        {
            if (System.IO.Directory.Exists(directory))
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return false;
        }
    }

    /// <summary>Closes the segment being written; never throws (every append was flushed already).</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            CloseWriter();
        }
    }

    private static void WriteHeader(Span<byte> header, ReadOnlySpan<byte> payload, long enqueuedAt)
    {
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], Crc32.Compute(payload));
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], enqueuedAt);
    }

    private static Batch Read(Segment segment, long start, long end, int maxEvents, long maxBytes)
    {
        var records = new List<Record>();
        var damaged = false;
        using var stream = new FileStream(segment.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        stream.Position = start;
        Span<byte> header = stackalloc byte[RecordHeaderBytes];
        long position = start, bytes = 0;
        while (position < end && records.Count < Math.Max(1, maxEvents))
        {
            var length = position + RecordHeaderBytes <= end && Fill(stream, header)
                ? BinaryPrimitives.ReadInt32LittleEndian(header)
                : -1;
            if (length <= 0 || length > MaxRecordBytes || position + RecordHeaderBytes + length > end)
            {
                damaged = true;
                break;
            }

            if (records.Count > 0 && bytes + length > maxBytes)
            {
                break;
            }

            var payload = new byte[length];
            if (!Fill(stream, payload) || Crc32.Compute(payload) != BinaryPrimitives.ReadUInt32LittleEndian(header[4..]))
            {
                damaged = true;
                break;
            }

            position += RecordHeaderBytes + length;
            bytes += length;
            records.Add(new Record(payload, BinaryPrimitives.ReadInt64LittleEndian(header[8..]), position));
        }

        return new Batch(segment.Sequence, start, records, damaged);
    }

    private static bool Fill(Stream stream, Span<byte> buffer)
    {
        try
        {
            stream.ReadExactly(buffer);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    /// <summary>The segment appends go to, started when there is none (or it is big enough).</summary>
    private Segment ActiveSegment()
    {
        var active = _writer is null ? null : _segments[^1];
        var empty = _segments.Count == 1 && _cursorOffset >= _segments[0].Length;
        if (active is not null && active.Length < _segmentBytes && !(empty && active.Length >= Math.Min(_segmentBytes, EmptyRollBytes)))
        {
            return active;
        }

        SealActive();
        var sequence = _nextSequence;
        var segment = new Segment(sequence, Path.Combine(Directory, sequence.ToString("D16", System.Globalization.CultureInfo.InvariantCulture) + Extension));
        System.IO.Directory.CreateDirectory(Directory);
        var writer = new FileStream(segment.Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete, 1);
        try
        {
            writer.Write(Magic);
            writer.Flush(flushToDisk: true);
        }
        catch
        {
            writer.Dispose();
            File.Delete(segment.Path);
            throw;
        }

        _writer = writer;
        _nextSequence = sequence + 1;
        _segments.Add(segment);
        if (_segments.Count == 1)
        {
            (_cursorSequence, _cursorOffset) = (segment.Sequence, FileHeaderBytes);
        }

        // A fully read segment that was being written is done with now.
        if (_segments.Count > 1 && _segments[0].Sealed && _cursorOffset >= _segments[0].Length)
        {
            RemoveHead();
            SaveCursor();
        }

        return segment;
    }

    private void CloseWriter()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing is lost: appends are flushed before they count, and bytes past a segment's Length are never read.
        }

        _writer = null;
    }

    private void SealActive()
    {
        CloseWriter();
        if (_segments.Count > 0)
        {
            _segments[^1].Sealed = true;
        }
    }

    /// <summary>Drops the oldest segments while the files exceed the limit; returns the unread events dropped.</summary>
    private long EnforceLimit()
    {
        long dropped = 0;
        while (_segments.Count > 1 && _segments.Sum(s => s.Length) > _maxBytes)
        {
            var head = _segments[0];
            dropped += head.Events - head.Consumed;
            RemoveHead();
        }

        if (dropped > 0)
        {
            SaveCursor();
        }

        return dropped;
    }

    /// <summary>
    /// Deletes the first segment and moves the cursor to the start of the next, or of the next one to be started when it was
    /// the last (so a restart drops a file whose delete failed, rather than reading it again).
    /// </summary>
    private void RemoveHead()
    {
        var head = _segments[0];
        _segments.RemoveAt(0);
        if (!head.Sealed)
        {
            SealActive();
        }

        TryDelete(head.Path);
        _headEnqueuedAt = null;
        (_cursorSequence, _cursorOffset) = _segments.Count > 0 ? (_segments[0].Sequence, FileHeaderBytes) : (_nextSequence, FileHeaderBytes);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Left for the next start, which drops segments before the cursor.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void SaveCursor()
    {
        Span<byte> data = stackalloc byte[20];
        BinaryPrimitives.WriteInt64LittleEndian(data, _cursorSequence);
        BinaryPrimitives.WriteInt64LittleEndian(data[8..], _cursorOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(data[16..], Crc32.Compute(data[..16]));
        var path = Path.Combine(Directory, CursorFile);
        try
        {
            File.WriteAllBytes(path + ".tmp", data.ToArray());
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An older cursor only means sending some events again after a restart.
        }
    }

    /// <summary>The saved cursor; null when there is none, or it is damaged (a wrong size or checksum).</summary>
    /// <exception cref="IOException">The cursor exists but couldn't be read: opening fails and is retried, rather than taking
    /// the queue for new (which could number a new segment like one the cursor still refers to).</exception>
    private (long Sequence, long Offset)? ReadCursor()
    {
        byte[] data;
        try
        {
            data = File.ReadAllBytes(Path.Combine(Directory, CursorFile));
        }
        catch (FileNotFoundException)
        {
            return null;
        }

        return data.Length == 20 && Crc32.Compute(data.AsSpan(0, 16)) == BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16))
            ? (BinaryPrimitives.ReadInt64LittleEndian(data), BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(8)))
            : null;
    }

    private static long ParseSequence(string path) =>
        long.TryParse(Path.GetFileNameWithoutExtension(path), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var sequence)
            ? sequence
            : -1;

    /// <summary>Reads the segments on disk (all sealed: appends start a new one) and the cursor.</summary>
    /// <exception cref="IOException">A segment file couldn't be read: nothing was deleted, and opening again retries.</exception>
    private void Load()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var files = System.IO.Directory.EnumerateFiles(Directory, "*" + Extension)
            .Select(path => (Sequence: ParseSequence(path), Path: path))
            .Where(f => f.Sequence > 0)
            .OrderBy(f => f.Sequence)
            .ToList();
        var cursor = ReadCursor();

        // New segments are numbered past every number in use, the cursor's included even when its segment is gone.
        _nextSequence = Math.Max(files.Select(f => f.Sequence).DefaultIfEmpty(0).Max(), Math.Max(cursor?.Sequence ?? 0, 0)) + 1;
        var found = new List<(Segment Segment, long Resume)>();
        var stale = new List<string>();
        foreach (var (sequence, path) in files)
        {
            if (cursor is { } c && sequence < c.Sequence)
            {
                stale.Add(path);
                continue;
            }

            var segment = new Segment(sequence, path) { Sealed = true };
            var readFrom = cursor is { } at && at.Sequence == sequence ? at.Offset : FileHeaderBytes;
            switch (Walk(segment, readFrom, out var resume))
            {
                case WalkResult.Segment:
                    found.Add((segment, resume));
                    break;
                case WalkResult.NotSegment:
                    stale.Add(path);
                    break;
            }
        }

        // Only once every segment was read: an IOException above leaves the folder as it was.
        stale.ForEach(TryDelete);
        foreach (var (segment, resume) in found)
        {
            if (_segments.Count == 0)
            {
                (_cursorSequence, _cursorOffset) = (segment.Sequence, resume);
            }

            _segments.Add(segment);
        }

        while (_segments.Count > 0 && _cursorOffset >= _segments[0].Length)
        {
            RemoveHead();
        }

        if (_segments.Count == 0)
        {
            (_cursorSequence, _cursorOffset) = (_nextSequence, FileHeaderBytes);
        }

        // Never left pointing at a segment that is gone.
        if (cursor != (_cursorSequence, _cursorOffset))
        {
            SaveCursor();
        }
    }

    private enum WalkResult
    {
        Segment,

        /// <summary>Not a segment file (a wrong header): deleted.</summary>
        NotSegment,

        /// <summary>Deleted meanwhile.</summary>
        Missing,
    }

    /// <summary>
    /// Counts the segment's whole records by their headers (payloads are checked when read), and those before
    /// <paramref name="cursor"/>. <paramref name="resume"/> is where reading resumes: the cursor, the end of the whole records
    /// when it is past them, or the start when it isn't on a record boundary (some events are then sent again).
    /// </summary>
    /// <exception cref="IOException">The file couldn't be read; it is left as it is.</exception>
    private static WalkResult Walk(Segment segment, long cursor, out long resume)
    {
        resume = FileHeaderBytes;
        FileStream stream;
        try
        {
            stream = new FileStream(segment.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return WalkResult.Missing;
        }

        using (stream)
        {
            Span<byte> header = stackalloc byte[RecordHeaderBytes];
            if (!Fill(stream, header[..FileHeaderBytes]) || !header[..FileHeaderBytes].SequenceEqual(Magic))
            {
                return WalkResult.NotSegment;
            }

            long position = FileHeaderBytes, consumed = 0;
            long? first = null, firstUnread = null;
            var onBoundary = cursor == FileHeaderBytes;
            var size = stream.Length;
            while (position + RecordHeaderBytes <= size)
            {
                stream.Position = position;
                if (!Fill(stream, header))
                {
                    break;
                }

                var length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length <= 0 || length > MaxRecordBytes || position + RecordHeaderBytes + length > size)
                {
                    break;
                }

                var enqueuedAt = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
                first ??= enqueuedAt;
                if (position >= cursor)
                {
                    firstUnread ??= enqueuedAt;
                }

                position += RecordHeaderBytes + length;
                segment.Events++;
                if (position <= cursor)
                {
                    consumed++;
                    onBoundary |= position == cursor;
                }
            }

            segment.Length = position;
            var valid = onBoundary || cursor >= position;
            segment.Consumed = valid ? consumed : 0;

            // The lag is measured from the first event not sent yet.
            segment.FirstEnqueuedAt = valid ? firstUnread : first;
            resume = valid ? Math.Min(cursor, position) : FileHeaderBytes;
            return WalkResult.Segment;
        }
    }
}

/// <summary>CRC-32 (IEEE 802.3, as zip and PNG use).</summary>
internal static class Crc32
{
    private static readonly uint[] Table = CreateTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] CreateTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB8_8320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
