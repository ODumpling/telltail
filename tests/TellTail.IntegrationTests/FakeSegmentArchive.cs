using System.Collections.Concurrent;
using System.Security.Cryptography;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// An in-memory <see cref="ISegmentArchive"/>: objects by key (with when each was written, by <see cref="Clock"/>, and
/// an entity tag that is its MD5, as for a single-part upload, or with <see cref="KmsETags"/> a random one per write, as
/// with some kinds of server-side encryption), with counters and hooks before each download and upload.
/// </summary>
public sealed class FakeSegmentArchive : ISegmentArchive
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _written = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _etags = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private int _uploads;
    private int _downloads;
    private int _deletes;

    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

    public int Uploads => Volatile.Read(ref _uploads);

    public int Downloads => Volatile.Read(ref _downloads);

    public int Deletes => Volatile.Read(ref _deletes);

    /// <summary>When objects are written (their last-modified time).</summary>
    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Awaited before each download starts writing, with the download's key and token.</summary>
    public Func<string, CancellationToken, Task>? BeforeDownload { get; set; }

    /// <summary>Awaited before each upload, with the upload's key and token.</summary>
    public Func<string, CancellationToken, Task>? BeforeUpload { get; set; }

    /// <summary>When set, uploads store this many bytes fewer than the file has (a damaged upload).</summary>
    public int Truncate { get; set; }

    /// <summary>Entity tags that aren't the body's MD5 (SSE-KMS, SSE-C): a random one each time an object is written.</summary>
    public bool KmsETags { get; set; }

    /// <summary>How the service treats conditional writes (<c>If-None-Match: *</c>).</summary>
    public ConditionalWrites Conditions { get; set; }

    public async Task<string?> UploadAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken)
    {
        if (BeforeUpload is { } before)
        {
            await before(key, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var bytes = File.ReadAllBytes(localPath);
        Assert.Equal(MD5.HashData(bytes), md5);
        lock (_gate)
        {
            return Store(key, bytes);
        }
    }

    public async Task<bool> UploadIfAbsentAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken)
    {
        if (BeforeUpload is { } before)
        {
            await before(key, cancellationToken);
        }

        var bytes = File.ReadAllBytes(localPath);
        Assert.Equal(MD5.HashData(bytes), md5);
        if (Conditions == ConditionalWrites.Refused)
        {
            throw new NotSupportedException("The service refused a conditional write (501 NotImplemented).");
        }

        lock (_gate)
        {
            if (Objects.ContainsKey(key) && Conditions == ConditionalWrites.Honored)
            {
                return false;
            }

            Store(key, bytes);
            return true;
        }
    }

    private string Store(string key, byte[] bytes)
    {
        var stored = bytes[..Math.Max(0, bytes.Length - Truncate)];
        Objects[key] = stored;
        _written[key] = Clock();
        var etag = KmsETags ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : Convert.ToHexStringLower(MD5.HashData(stored));
        _etags[key] = etag;
        Interlocked.Increment(ref _uploads);
        return etag;
    }

    public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(Objects.TryGetValue(key, out var bytes) ? (long?)bytes.Length : null);

    public async Task DownloadAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _downloads);
        if (BeforeDownload is { } before)
        {
            await before(key, cancellationToken);
        }

        if (!Objects.TryGetValue(key, out var bytes))
        {
            throw new FileNotFoundException($"No object {key}.", key);
        }

        await destination.WriteAsync(bytes, cancellationToken);
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Objects.TryRemove(key, out _);
        _written.TryRemove(key, out _);
        _etags.TryRemove(key, out _);
        Interlocked.Increment(ref _deletes);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ArchiveObject>>(
        [
            .. Objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(o => new ArchiveObject(o.Key, o.Value.Length, _written.GetValueOrDefault(o.Key), ETagOf(o.Key, o.Value))),
        ]);

    public Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken) =>
        Task.FromResult(Objects.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)));

    // An object changed in place (by a test, as damage would) has the tag its new body gives; with KMS-like tags, the stored one.
    private string ETagOf(string key, byte[] body) =>
        KmsETags && _etags.TryGetValue(key, out var etag) ? etag : Convert.ToHexStringLower(MD5.HashData(body));

    /// <summary>Sets when <paramref name="key"/> was last written.</summary>
    public void Touch(string key, DateTimeOffset at) => _written[key] = at;
}

/// <summary>How an object storage service treats conditional writes.</summary>
public enum ConditionalWrites
{
    /// <summary>Refuses one over an object (412).</summary>
    Honored,

    /// <summary>Ignores the condition: writes over the object.</summary>
    Ignored,

    /// <summary>Refuses conditional writes altogether (501, or 400).</summary>
    Refused,
}
