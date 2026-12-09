using System.Collections.Concurrent;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>An in-memory <see cref="ISegmentArchive"/>: objects by key, with counters and a hook before each download.</summary>
public sealed class FakeSegmentArchive : ISegmentArchive
{
    private int _uploads;
    private int _downloads;
    private int _deletes;

    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

    public int Uploads => Volatile.Read(ref _uploads);

    public int Downloads => Volatile.Read(ref _downloads);

    public int Deletes => Volatile.Read(ref _deletes);

    /// <summary>Awaited before each download starts writing, with the download's key and token.</summary>
    public Func<string, CancellationToken, Task>? BeforeDownload { get; set; }

    /// <summary>When set, uploads store this many bytes fewer than the file has (a damaged upload).</summary>
    public int Truncate { get; set; }

    public Task UploadAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = File.ReadAllBytes(localPath);
        Assert.Equal(System.Security.Cryptography.MD5.HashData(bytes), md5);
        Objects[key] = bytes[..Math.Max(0, bytes.Length - Truncate)];
        Interlocked.Increment(ref _uploads);
        return Task.CompletedTask;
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
        Interlocked.Increment(ref _deletes);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ArchiveObject>>(
            [.. Objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(o => new ArchiveObject(o.Key, o.Value.Length))]);
}
