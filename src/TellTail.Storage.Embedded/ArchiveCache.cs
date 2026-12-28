using System.Security.Cryptography;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Archived segments downloaded for queries (<c>&lt;data&gt;/archive-cache</c>), at most <c>capacity</c> bytes: once
/// over, the least recently used segments no query has pinned are deleted. Pinned ones stay, so a query reading more
/// than the capacity still runs (the cache is over until it ends).
/// </summary>
/// <remarks>
/// Each download goes to its own file name (never reused), so deleting an evicted file can't race a new download of the
/// same segment. Concurrent requests for one segment share a download; it is cancelled only when every request waiting
/// on it is. A download is checked against the size and MD5 the catalog recorded before it can be read (segments
/// archived before the MD5 was recorded: the size only), the MD5 computed as it is written. A download that fails the
/// check is remembered for <see cref="DamagedRetryAfter"/> (or until the segment is dropped): requests for it meanwhile
/// fail at once with the same error rather than downloading the damaged object again. The folder is emptied when the
/// cache is created (at startup): what was there isn't tracked.
/// </remarks>
internal sealed class ArchiveCache
{
    public const string FolderName = "archive-cache";

    private readonly string _folder;
    private readonly long _capacity;
    private readonly ISegmentArchive _archive;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    // Downloaded entries, most recently used first.
    private readonly LinkedList<Entry> _lru = new();
    private readonly List<string> _undeleted = [];

    // Objects whose download failed the size or MD5 check, by key: what the catalog expected, when, and the error.
    private readonly Dictionary<string, Damaged> _damaged = new(StringComparer.Ordinal);
    private long _bytes;
    private long _sequence;
    private long _hits;
    private long _misses;
    private long _evictions;
    private long _downloadedBytes;
    private long _failures;

    public ArchiveCache(string folder, long capacity, ISegmentArchive archive)
    {
        _folder = folder;
        _capacity = Math.Max(0, capacity);
        _archive = archive;
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
            // Left over: an untracked file can't be read again (names aren't reused); the next start tries again.
        }
        catch (UnauthorizedAccessException)
        {
        }

        Directory.CreateDirectory(folder);
    }

    public ISegmentArchive Archive => _archive;

    /// <summary>The most bytes the cache keeps (it goes over only while running queries read more).</summary>
    public long Capacity => _capacity;

    /// <summary>Bytes of downloaded segments in the cache now.</summary>
    public long Bytes
    {
        get
        {
            lock (_gate)
            {
                return _bytes;
            }
        }
    }

    public long Hits => Interlocked.Read(ref _hits);

    public long Misses => Interlocked.Read(ref _misses);

    public long Evictions => Interlocked.Read(ref _evictions);

    public long DownloadedBytes => Interlocked.Read(ref _downloadedBytes);

    public long Failures => Interlocked.Read(ref _failures);

    /// <summary>
    /// How long a download that failed its size or MD5 check is remembered: requests for the same object (under the same
    /// catalog entry) meanwhile fail without downloading it again. A restored object is read once it has passed.
    /// </summary>
    public TimeSpan DamagedRetryAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The archived segment <paramref name="key"/> (cataloged as <paramref name="relativePath"/>, <paramref name="bytes"/>
    /// long, its MD5 <paramref name="md5"/> in hex, if recorded) as a local file, downloaded if it isn't cached; it stays
    /// until the pin is disposed.
    /// </summary>
    public async Task<Pin> AcquireAsync(string key, string relativePath, long bytes, string? md5, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry!) || entry.Abandoned)
            {
                if (_damaged.TryGetValue(key, out var damaged))
                {
                    if (damaged.Bytes == bytes && damaged.Md5 == md5 && Environment.TickCount64 - damaged.At < (long)DamagedRetryAfter.TotalMilliseconds)
                    {
                        throw new SegmentArchiveException(damaged.Message);
                    }

                    _damaged.Remove(key);
                }

                Interlocked.Increment(ref _misses);
                var name = $"{Path.GetFileNameWithoutExtension(relativePath)}-{++_sequence}{Path.GetExtension(relativePath)}";
                entry = new Entry(key, Path.Combine(_folder, Path.GetDirectoryName(relativePath) ?? "", name), bytes, md5);
                _entries[key] = entry;
                var started = entry;
                entry.Download = Task.Run(() => DownloadAsync(started), CancellationToken.None);
            }
            else
            {
                Interlocked.Increment(ref _hits);
            }

            entry.Pins++;
            if (!entry.Download!.IsCompleted)
            {
                entry.Waiters++;
            }

            if (entry.Node is { } node)
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
        }

        try
        {
            await entry.Download.WaitAsync(cancellationToken);
        }
        catch
        {
            lock (_gate)
            {
                entry.Pins--;
                if (!entry.Download.IsCompleted && --entry.Waiters == 0)
                {
                    // Nobody waits for it any more: stop it (a later request starts a new one).
                    entry.Abandoned = true;
                    entry.Cancel.Cancel();
                }
            }

            throw;
        }

        lock (_gate)
        {
            entry.Waiters = 0;
        }

        return new Pin(this, entry);
    }

    /// <summary>Forgets <paramref name="key"/> (its segment is no longer cataloged), deleting its file unless pinned.</summary>
    public void Drop(string key)
    {
        string? delete = null;
        lock (_gate)
        {
            _damaged.Remove(key);
            if (_entries.TryGetValue(key, out var entry))
            {
                _entries.Remove(key);
                entry.Abandoned = true;
                if (entry.Node is { } node)
                {
                    _lru.Remove(node);
                    entry.Node = null;
                    _bytes -= entry.Bytes;
                    if (entry.Pins == 0)
                    {
                        delete = entry.Path;
                    }
                    else
                    {
                        entry.DeleteOnRelease = true;
                    }
                }
            }
        }

        if (delete is not null)
        {
            Delete([delete]);
        }
    }

    private async Task DownloadAsync(Entry entry)
    {
        var temp = entry.Path + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(entry.Path)!);
            long length;
            string actual;
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            await using (var hashing = new HashingStream(file))
            {
                // Hashed as it is written, rather than read back afterwards.
                await _archive.DownloadAsync(entry.Key, hashing, entry.Cancel.Token);
                (length, actual) = (hashing.Length, hashing.Md5());
            }

            if (length != entry.Bytes)
            {
                // Without either size: the message reaches whoever ran the query, and a caller under access policies with
                // Storage:Archive:RestrictedReads (or reading a rollup's build error) mustn't learn a segment's size from it (#430).
                throw Damage(entry, $"The archived segment {entry.Key} isn't the size the catalog records: it is damaged or was replaced. Restore the object from a bucket version or replica.");
            }

            if (entry.Md5 is { } expected && !string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw Damage(
                    entry,
                    $"The archived segment {entry.Key} is damaged: its MD5 is {actual}, but it was uploaded as {expected}. Restore the object from a bucket version or replica.");
            }

            File.Move(temp, entry.Path);
            Interlocked.Add(ref _downloadedBytes, length);
            var orphan = false;
            lock (_gate)
            {
                if (_entries.TryGetValue(entry.Key, out var current) && current == entry)
                {
                    // Done even if every request gave up on it just too late.
                    entry.Abandoned = false;
                    entry.Node = _lru.AddFirst(entry);
                    _bytes += entry.Bytes;
                }
                else
                {
                    // Dropped (or replaced) while downloading: deleted once unpinned.
                    entry.DeleteOnRelease = true;
                    orphan = entry.Pins == 0;
                }
            }

            if (orphan)
            {
                Delete([entry.Path]);
            }
        }
        catch (Exception e)
        {
            TryDelete(temp);
            lock (_gate)
            {
                if (_entries.TryGetValue(entry.Key, out var current) && current == entry)
                {
                    _entries.Remove(entry.Key);
                }

                entry.Abandoned = true;
            }

            if (!entry.Cancel.IsCancellationRequested)
            {
                Interlocked.Increment(ref _failures);
            }

            if (e is OperationCanceledException or SegmentArchiveException)
            {
                throw;
            }

            throw new SegmentArchiveException($"The archived segment {entry.Key} couldn't be downloaded: {e.Message}", e);
        }

        Evict();
    }

    /// <summary>Remembers that <paramref name="entry"/>'s object failed its check (for <see cref="DamagedRetryAfter"/>).</summary>
    private SegmentArchiveException Damage(Entry entry, string message)
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            // Bounded: expired ones go as others are added, and each key is an archived segment's (dropped with it).
            foreach (var expired in _damaged.Where(d => now - d.Value.At >= (long)DamagedRetryAfter.TotalMilliseconds).Select(d => d.Key).ToList())
            {
                _damaged.Remove(expired);
            }

            // Not if the segment was dropped (or replaced) meanwhile.
            if (_entries.TryGetValue(entry.Key, out var current) && current == entry)
            {
                _damaged[entry.Key] = new Damaged(entry.Bytes, entry.Md5, now, message);
            }
        }

        return new SegmentArchiveException(message);
    }

    private void Release(Entry entry)
    {
        string? delete = null;
        lock (_gate)
        {
            if (--entry.Pins == 0 && entry.DeleteOnRelease)
            {
                delete = entry.Path;
            }
        }

        if (delete is not null)
        {
            Delete([delete]);
        }

        Evict();
    }

    private void Evict()
    {
        var delete = new List<string>();
        lock (_gate)
        {
            delete.AddRange(_undeleted);
            _undeleted.Clear();
            for (var node = _lru.Last; node is not null && _bytes > _capacity;)
            {
                var previous = node.Previous;
                var entry = node.Value;
                if (entry.Pins == 0)
                {
                    _lru.Remove(node);
                    entry.Node = null;
                    if (_entries.TryGetValue(entry.Key, out var current) && current == entry)
                    {
                        _entries.Remove(entry.Key);
                    }

                    _bytes -= entry.Bytes;
                    delete.Add(entry.Path);
                    Interlocked.Increment(ref _evictions);
                }

                node = previous;
            }
        }

        Delete(delete);
    }

    private void Delete(List<string> paths)
    {
        var failed = paths.Where(p => !TryDelete(p)).ToList();
        if (failed.Count > 0)
        {
            lock (_gate)
            {
                _undeleted.AddRange(failed);
            }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A download that failed its check: what the catalog expected, when (<see cref="Environment.TickCount64"/>), and the error.</summary>
    private sealed record Damaged(long Bytes, string? Md5, long At, string Message);

    /// <summary>Writes through to a stream, counting the bytes and computing their MD5.</summary>
    private sealed class HashingStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private long _length;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        /// <summary>The MD5 of what was written (hex, lower case); once, when done.</summary>
        public string Md5() => Convert.ToHexStringLower(_md5.GetHashAndReset());

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            _md5.AppendData(buffer);
            _length += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            _md5.AppendData(buffer.Span);
            _length += buffer.Length;
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _md5.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    internal sealed class Entry(string key, string path, long bytes, string? md5)
    {
        public string Key { get; } = key;

        public string? Md5 { get; } = md5;

        public string Path { get; } = path;

        public long Bytes { get; } = bytes;

        public CancellationTokenSource Cancel { get; } = new();

        public Task? Download { get; set; }

        public LinkedListNode<Entry>? Node { get; set; }

        public int Pins { get; set; }

        public int Waiters { get; set; }

        /// <summary>Cancelled, failed or dropped: a new request starts over.</summary>
        public bool Abandoned { get; set; }

        public bool DeleteOnRelease { get; set; }
    }

    /// <summary>A downloaded segment kept in the cache until disposed.</summary>
    public sealed class Pin : IDisposable
    {
        private readonly ArchiveCache _cache;
        private readonly Entry _entry;
        private int _disposed;

        internal Pin(ArchiveCache cache, Entry entry)
        {
            _cache = cache;
            _entry = entry;
        }

        public string Path => _entry.Path;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _cache.Release(_entry);
            }
        }
    }
}
