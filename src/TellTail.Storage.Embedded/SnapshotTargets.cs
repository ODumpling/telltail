using System.Globalization;
using System.Security.Cryptography;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Where event data snapshots are kept (<see cref="EventSnapshots"/>): a folder (<see cref="DirectorySnapshotTarget"/>)
/// or a prefix in a bucket (<see cref="ObjectStorageSnapshotTarget"/>). Keys are relative to it, with forward slashes.
/// </summary>
/// <summary>
/// A key a write would land on under another spelling (<see cref="ISnapshotTarget.AliasedAsync"/>): <paramref name="Stored"/>
/// is what is there, as spelled on disk (a file, or a folder on the way, such as <c>files/Segments</c>).
/// </summary>
public sealed record SnapshotAlias(string Key, string Stored);

public interface ISnapshotTarget
{
    /// <summary>Where it is, for people (a folder's path, or <c>s3://bucket/prefix</c>); never holds credentials.</summary>
    string Location { get; }

    /// <summary>
    /// Every object whose key starts with <paramref name="prefix"/>, with its size, last-written time and version tag
    /// (<see cref="ArchiveObject.ETag"/>: the entity tag in object storage, the last-written time in a folder).
    /// </summary>
    Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Whether anything is there under <paramref name="prefix"/>. With <c>""</c>, anything at all (a folder's subfolders
    /// too) but what a volume or console puts in an empty one: <c>lost+found</c>, <c>System Volume Information</c>, a
    /// recycle bin, a <c>.snapshot</c> folder; an object storage prefix's zero-byte folder marker.
    /// </summary>
    Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Those of <paramref name="keys"/> (which <see cref="ListAsync"/> didn't list), with what is there, where something is stored under another
    /// spelling, which a write would replace or land in: in a folder on a file system that ignores case, <c>files/Segments/a</c>
    /// is where <c>files/segments/a</c> would be written, and an empty <c>files/Segments/</c> where it would go. Object storage
    /// keys are exact, so there are none.
    /// </summary>
    Task<IReadOnlyList<SnapshotAlias>> AliasedAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken);

    /// <summary>Bytes free where it stores objects, or <c>null</c> when that isn't known (object storage).</summary>
    long? AvailableBytes { get; }

    /// <summary>
    /// Stores the file at <paramref name="localPath"/> as <paramref name="key"/>, replacing any object there; a reader
    /// finds either the whole object or none (or the one it replaces), never part of it. <paramref name="md5"/> is the
    /// file's MD5 when the caller has it (computed otherwise, where needed). Returns the stored object's version tag, as
    /// <see cref="ListAsync"/> lists it, when known.
    /// </summary>
    Task<string?> PutAsync(string key, string localPath, byte[]? md5, CancellationToken cancellationToken);

    /// <summary>
    /// As <see cref="PutAsync(string, string, byte[], CancellationToken)"/>, calling <paramref name="beforeAttempt"/> before
    /// each request it sends (object storage sends one again after a failure that may pass): a caller that must stop
    /// meanwhile throws from it, and nothing more is sent.
    /// </summary>
    Task<string?> PutAsync(string key, string localPath, byte[]? md5, Action beforeAttempt, CancellationToken cancellationToken)
    {
        beforeAttempt();
        return PutAsync(key, localPath, md5, cancellationToken);
    }

    /// <summary>
    /// Stores the file as <paramref name="key"/> only if nothing is there (atomically: a rename that doesn't replace in a
    /// folder, a conditional write in object storage): <c>false</c> when something is.
    /// </summary>
    /// <exception cref="NotSupportedException">The storage service doesn't support conditional writes.</exception>
    Task<bool> PutIfAbsentAsync(string key, string localPath, CancellationToken cancellationToken);

    /// <summary>Writes the object to <paramref name="destination"/>.</summary>
    /// <exception cref="FileNotFoundException">There is no such object.</exception>
    Task GetAsync(string key, Stream destination, CancellationToken cancellationToken);

    /// <summary>Deletes the object; no error when there is none.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);
}

/// <summary>
/// Snapshots in a folder (a mounted volume, a network share). Objects are written to a temporary file beside their
/// name, flushed to disk and renamed, so a crash never leaves part of one under its name; the rename, and any folder
/// created for it, are flushed too. On Unix the folders and files are the server user's only. A file's version tag is its
/// last-written time, which a rewrite (or a copy that doesn't keep times) changes.
/// </summary>
public sealed class DirectorySnapshotTarget(string root) : ISnapshotTarget
{
    /// <summary>The suffix of a file being written (<c>&lt;name&gt;.tmp-&lt;random&gt;</c>).</summary>
    public const string PartialSuffix = ".tmp-";

    // What a file system, an operating system or a NAS puts at the top of a volume or share, which doesn't make it in use.
    private static readonly HashSet<string> SystemEntries = new(
        ["lost+found", "System Volume Information", "$RECYCLE.BIN", ".snapshot", ".snapshots", "#recycle", "@Recycle", ".Trashes", ".DS_Store"], StringComparer.OrdinalIgnoreCase);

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
        // Prefixes here end at a folder ("manifests/") or are a key's start within one: list the folder they name (at the
        // top, only the entries whose names start with it).
        var slash = prefix.LastIndexOf('/');
        var folder = slash < 0 ? _root : PathOf(prefix[..slash]);
        if (!Directory.Exists(folder))
        {
            return Task.FromResult<IReadOnlyList<ArchiveObject>>([]);
        }

        var files = slash >= 0 || prefix.Length == 0
            ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            : Directory.EnumerateFileSystemEntries(folder, prefix + "*").SelectMany(e => Directory.Exists(e) ? Directory.EnumerateFiles(e, "*", SearchOption.AllDirectories) : [e]);
        var found = files.Select(file => (File: file, Key: Path.GetRelativePath(_root, file).Replace('\\', '/'))).ToList();
        var spelled = found.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var objects = new List<ArchiveObject>();
        foreach (var (file, listed) in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = listed;

            // Where the file system ignores case, the prefix found a folder spelled otherwise (Files/ for files/): what is
            // in it is at the prefix, so listed under it (a write there would replace it). Where it doesn't, the prefix's
            // spelling names another file (or none), and this one isn't under it.
            if (!key.StartsWith(prefix, StringComparison.Ordinal) && key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && prefix + key[prefix.Length..] is var respelled && !spelled.Contains(respelled) && File.Exists(PathOf(respelled)))
            {
                key = respelled;
            }

            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                try
                {
                    var info = new FileInfo(file);
                    objects.Add(new ArchiveObject(key, info.Length, info.LastWriteTimeUtc, VersionOf(info.LastWriteTimeUtc)));
                }
                catch (FileNotFoundException)
                {
                    // Deleted while listing.
                }
            }
        }

        return Task.FromResult<IReadOnlyList<ArchiveObject>>(objects);
    }

    public Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken)
    {
        if (prefix.Length == 0)
        {
            return Task.FromResult(Directory.Exists(_root) && Directory.EnumerateFileSystemEntries(_root).Any(e => !SystemEntries.Contains(Path.GetFileName(e))));
        }

        var slash = prefix.LastIndexOf('/');
        var folder = slash < 0 ? _root : PathOf(prefix[..slash]);
        return Task.FromResult(Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Any(f => Path.GetRelativePath(_root, f).Replace('\\', '/').StartsWith(prefix, StringComparison.Ordinal)));
    }

    public Task<IReadOnlyList<SnapshotAlias>> AliasedAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        // Each key from the top: the first of its parts found on disk under another name (a file, or a folder the write
        // would go into: an empty Segments/ left where segments/ would be made) is the alias.
        var stored = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? StoredOtherwise(string relative)
        {
            if (!stored.TryGetValue(relative, out var otherwise))
            {
                var path = PathOf(relative);
                var name = Path.GetFileName(path);
                var names = new DirectoryInfo(Path.GetDirectoryName(path)!)
                    .EnumerateFileSystemInfos(name, new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = 0 })
                    .Select(e => e.Name)
                    .ToList();
                otherwise = names.Count == 0 || names.Contains(name, StringComparer.Ordinal) ? null : relative[..^name.Length] + names[0];
                stored[relative] = otherwise;
            }

            return otherwise;
        }

        var aliased = new List<SnapshotAlias>();
        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = key.Split('/');
            for (var n = 1; n <= parts.Length; n++)
            {
                var relative = string.Join('/', parts[..n]);
                if (!Path.Exists(PathOf(relative)))
                {
                    break;
                }

                if (StoredOtherwise(relative) is { } otherwise)
                {
                    aliased.Add(new SnapshotAlias(key, otherwise));
                    break;
                }
            }
        }

        return Task.FromResult<IReadOnlyList<SnapshotAlias>>(aliased);
    }

    public async Task<string?> PutAsync(string key, string localPath, byte[]? md5, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        var temporary = await WriteTemporaryAsync(path, localPath, cancellationToken);
        try
        {
            File.Move(temporary, path, overwrite: true);

            // The rename too: a manifest is written only once the files it names are durable.
            DurableFolder.Flush(Path.GetDirectoryName(path)!);
            return VersionOf(File.GetLastWriteTimeUtc(path));
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    public async Task<bool> PutIfAbsentAsync(string key, string localPath, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        var temporary = await WriteTemporaryAsync(path, localPath, cancellationToken);
        try
        {
            // Fails if the name exists (a hard link, or a rename that doesn't replace): one writer wins.
            File.Move(temporary, path, overwrite: false);
            DurableFolder.Flush(Path.GetDirectoryName(path)!);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            TryDelete(temporary);
            return false;
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    /// <summary>A file's version tag: its last-written time in ticks.</summary>
    private static string VersionOf(DateTime lastWriteUtc) => lastWriteUtc.Ticks.ToString(CultureInfo.InvariantCulture);

    /// <summary>Copies <paramref name="localPath"/> to a new temporary file beside <paramref name="path"/>, flushed to disk.</summary>
    private static async Task<string> WriteTemporaryAsync(string path, string localPath, CancellationToken cancellationToken)
    {
        DurableFolder.CreateDirectory(Path.GetDirectoryName(path)!, OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temporary = path + PartialSuffix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        try
        {
            await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
            await using var file = new FileStream(temporary, PrivateFile());
            await source.CopyToAsync(file, cancellationToken);
            await file.FlushAsync(cancellationToken);
            file.Flush(flushToDisk: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }

        return temporary;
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
        return DuckDbEventStore.IsInside(_root, path) && !string.Equals(path, _root, DuckDbEventStore.PathComparison)
            ? path
            : throw new ArgumentException($"The key {key} is outside the snapshot folder.", nameof(key));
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
/// (<see cref="ISegmentArchive"/>). Each upload carries its MD5 (each part's, for a large file), so the service refuses a
/// body damaged on the way, and a PUT replaces an object whole, so a reader never finds part of one. An object's version
/// tag is its entity tag, compared only with the one the service gave for it before (with some kinds of server-side
/// encryption it isn't the MD5).
/// </summary>
public sealed class ObjectStorageSnapshotTarget(ISegmentArchive client, string bucket, string? prefix) : ISnapshotTarget, IDisposable
{
    private readonly string _prefix = DuckDbEventStore.NormalizePrefix(prefix);

    public string Location => $"s3://{bucket}/{_prefix}";

    public long? AvailableBytes => null;

    public async Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken) =>
        [.. (await client.ListAsync(_prefix + prefix, cancellationToken)).Select(o => o with { Key = o.Key[_prefix.Length..] })];

    public async Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken)
    {
        if (!await client.AnyAsync(_prefix + prefix, cancellationToken))
        {
            return false;
        }

        // The whole prefix: is it more than the zero-byte folder marker a console's "create folder" leaves ("prefix/")?
        if (prefix.Length > 0 || _prefix.Length == 0 || await client.GetSizeAsync(_prefix, cancellationToken) != 0)
        {
            return true;
        }

        return (await client.ListAsync(_prefix, cancellationToken)).Any(o => o.Key != _prefix);
    }

    public Task<IReadOnlyList<SnapshotAlias>> AliasedAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SnapshotAlias>>([]);

    public async Task<string?> PutAsync(string key, string localPath, byte[]? md5, CancellationToken cancellationToken) =>
        await client.UploadAsync(_prefix + key, localPath, md5 ?? await Md5Async(localPath, cancellationToken), cancellationToken);

    public async Task<string?> PutAsync(string key, string localPath, byte[]? md5, Action beforeAttempt, CancellationToken cancellationToken) =>
        await client.UploadAsync(_prefix + key, localPath, md5 ?? await Md5Async(localPath, cancellationToken), beforeAttempt, cancellationToken);

    public async Task<bool> PutIfAbsentAsync(string key, string localPath, CancellationToken cancellationToken) =>
        await client.UploadIfAbsentAsync(_prefix + key, localPath, await Md5Async(localPath, cancellationToken), cancellationToken);

    private static async Task<byte[]> Md5Async(string localPath, CancellationToken cancellationToken)
    {
        await using var read = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
        return await MD5.HashDataAsync(read, cancellationToken);
    }

    public Task GetAsync(string key, Stream destination, CancellationToken cancellationToken) =>
        client.DownloadAsync(_prefix + key, destination, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken) => client.DeleteAsync(_prefix + key, cancellationToken);

    public void Dispose() => (client as IDisposable)?.Dispose();
}
