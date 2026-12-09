using System.Security.Cryptography;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Where event data snapshots are kept (<see cref="EventSnapshots"/>): a folder (<see cref="DirectorySnapshotTarget"/>)
/// or a prefix in a bucket (<see cref="ObjectStorageSnapshotTarget"/>). Keys are relative to it, with forward slashes.
/// </summary>
public interface ISnapshotTarget
{
    /// <summary>Where it is, for people (a folder's path, or <c>s3://bucket/prefix</c>); never holds credentials.</summary>
    string Location { get; }

    /// <summary>Every object whose key starts with <paramref name="prefix"/>, with its size, last-written time and entity tag.</summary>
    Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>Bytes free where it stores objects, or <c>null</c> when that isn't known (object storage).</summary>
    long? AvailableBytes { get; }

    /// <summary>
    /// Stores the file at <paramref name="localPath"/> as <paramref name="key"/>, replacing any object there; a reader
    /// finds either the whole object or none (or the one it replaces), never part of it.
    /// </summary>
    Task PutAsync(string key, string localPath, CancellationToken cancellationToken);

    /// <summary>Writes the object to <paramref name="destination"/>.</summary>
    /// <exception cref="FileNotFoundException">There is no such object.</exception>
    Task GetAsync(string key, Stream destination, CancellationToken cancellationToken);

    /// <summary>Deletes the object; no error when there is none.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>
/// Snapshots in a folder (a mounted volume, a network share). Objects are written to a temporary file beside their
/// name, flushed to disk and renamed, so a crash never leaves part of one under its name; on Unix the folders and files
/// are the server user's only.
/// </summary>
public sealed class DirectorySnapshotTarget(string root) : ISnapshotTarget
{
    /// <summary>The suffix of a file being written (<c>&lt;name&gt;.tmp-&lt;random&gt;</c>).</summary>
    public const string PartialSuffix = ".tmp-";

    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));

    public string Location => _root;

    /// <summary>Bytes free on the folder's volume (tests swap it); <c>null</c> when that can't be told (some network shares).</summary>
    public Func<string, long?> FreeSpace { get; init; } = FreeSpaceOf;

    public long? AvailableBytes => FreeSpace(_root);

    /// <summary>Bytes free on the volume <paramref name="path"/> (a folder, which may not exist yet) is on, or <c>null</c>.</summary>
    public static long? FreeSpaceOf(string path)
    {
        try
        {
            var folder = Path.GetFullPath(path);
            while (!Directory.Exists(folder) && Path.GetDirectoryName(folder) is { } parent)
            {
                folder = parent;
            }

            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        // Prefixes here end at a folder ("manifests/") or are a key's start within one: list the folder they name.
        var slash = prefix.LastIndexOf('/');
        var folder = slash < 0 ? _root : PathOf(prefix[..slash]);
        if (!Directory.Exists(folder))
        {
            return Task.FromResult<IReadOnlyList<ArchiveObject>>([]);
        }

        var objects = new List<ArchiveObject>();
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = Path.GetRelativePath(_root, file).Replace('\\', '/');
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                try
                {
                    var info = new FileInfo(file);
                    objects.Add(new ArchiveObject(key, info.Length, info.LastWriteTimeUtc));
                }
                catch (FileNotFoundException)
                {
                    // Deleted while listing.
                }
            }
        }

        return Task.FromResult<IReadOnlyList<ArchiveObject>>(objects);
    }

    public async Task PutAsync(string key, string localPath, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        CreatePrivateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + PartialSuffix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        try
        {
            await using (var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous))
            await using (var file = new FileStream(temporary, PrivateFile()))
            {
                await source.CopyToAsync(file, cancellationToken);
                await file.FlushAsync(cancellationToken);
                file.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);

            // The rename too: a manifest is written only once the files it names are durable.
            DurableFolder.Flush(Path.GetDirectoryName(path)!);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    public async Task GetAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        FileStream file;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new FileNotFoundException($"There is no {key} in {_root}.", key, ex);
        }

        await using (file)
        {
            await file.CopyToAsync(destination, cancellationToken);
        }
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }

        // Leave no empty folders behind (segments are filed by day): best effort, stopping at the root.
        for (var folder = Path.GetDirectoryName(path); folder is not null && folder.Length > _root.Length; folder = Path.GetDirectoryName(folder))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    break;
                }

                Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>The full path of <paramref name="key"/>, which must stay inside the folder.</summary>
    private string PathOf(string key)
    {
        var path = Path.GetFullPath(key, _root);
        return path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? path
            : throw new ArgumentException($"The key {key} is outside the snapshot folder.", nameof(key));
    }

    private static void CreatePrivateDirectory(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static FileStreamOptions PrivateFile()
    {
        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return file;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Snapshots under <paramref name="prefix"/> in a bucket, through the same object storage client as tiered storage
/// (<see cref="ISegmentArchive"/>). Each upload carries its MD5, so the service refuses a body damaged on the way, and
/// a PUT replaces an object whole, so a reader never finds part of one.
/// </summary>
public sealed class ObjectStorageSnapshotTarget(ISegmentArchive client, string bucket, string? prefix) : ISnapshotTarget, IDisposable
{
    private readonly string _prefix = DuckDbEventStore.NormalizePrefix(prefix);

    public string Location => $"s3://{bucket}/{_prefix}";

    public long? AvailableBytes => null;

    public async Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken) =>
        [.. (await client.ListAsync(_prefix + prefix, cancellationToken)).Select(o => o with { Key = o.Key[_prefix.Length..] })];

    public async Task PutAsync(string key, string localPath, CancellationToken cancellationToken)
    {
        byte[] md5;
        await using (var read = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous))
        {
            md5 = await MD5.HashDataAsync(read, cancellationToken);
        }

        await client.UploadAsync(_prefix + key, localPath, md5, cancellationToken);
    }

    public Task GetAsync(string key, Stream destination, CancellationToken cancellationToken) =>
        client.DownloadAsync(_prefix + key, destination, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken) => client.DeleteAsync(_prefix + key, cancellationToken);

    public void Dispose() => (client as IDisposable)?.Dispose();
}
