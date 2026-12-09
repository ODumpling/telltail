using System.Collections.Concurrent;
using System.Security.Cryptography;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// An in-memory <see cref="ISegmentArchive"/>: objects by key (with when each was written, by <see cref="Clock"/>, and
/// an entity tag that is its MD5, as for a single-part upload), with counters and a hook before each download.
/// </summary>
public sealed class FakeSegmentArchive : ISegmentArchive
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _written = new(StringComparer.Ordinal);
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

    public async Task UploadAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken)
    {
        if (BeforeUpload is { } before)
        {
            await before(key, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var bytes = File.ReadAllBytes(localPath);
        Assert.Equal(MD5.HashData(bytes), md5);
        Objects[key] = bytes[..Math.Max(0, bytes.Length - Truncate)];
        _written[key] = Clock();
        Interlocked.Increment(ref _uploads);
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
        Interlocked.Increment(ref _deletes);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ArchiveObject>>(
        [
            .. Objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(o => new ArchiveObject(o.Key, o.Value.Length, _written.GetValueOrDefault(o.Key), Convert.ToHexStringLower(MD5.HashData(o.Value)))),
        ]);

    public Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken) =>
        Task.FromResult(Objects.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal)));

    /// <summary>Sets when <paramref name="key"/> was last written.</summary>
    public void Touch(string key, DateTimeOffset at) => _written[key] = at;
}
