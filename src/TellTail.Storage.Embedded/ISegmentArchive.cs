namespace TellTail.Storage.Embedded;

/// <summary>
/// The object store archived segments live in (a bucket of an S3-compatible service in the server). Keys are as given:
/// the caller adds any prefix.
/// </summary>
public interface ISegmentArchive
{
    /// <summary>
    /// Stores the file at <paramref name="localPath"/> as <paramref name="key"/>, replacing any object there. The upload is
    /// checked in transit: the service refuses a body that doesn't match <paramref name="md5"/>, the file's MD5 (which
    /// the store also keeps, and checks each download against).
    /// </summary>
    Task UploadAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken);

    /// <summary>The object's size in bytes, or <c>null</c> when there is none.</summary>
    Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken);

    /// <summary>Writes the object to <paramref name="destination"/>.</summary>
    /// <exception cref="FileNotFoundException">There is no such object.</exception>
    Task DownloadAsync(string key, Stream destination, CancellationToken cancellationToken);

    /// <summary>Deletes the object; no error when there is none.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Every object whose key starts with <paramref name="prefix"/>, with its size. Event data snapshots
    /// (<see cref="EventSnapshots"/>) list their destination with it; the archive itself never lists.
    /// </summary>
    Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken);
}

/// <summary>An object in object storage: its key and size in bytes.</summary>
public sealed record ArchiveObject(string Key, long Size);

/// <summary>An archived segment couldn't be read or written (download, upload or check failed).</summary>
public sealed class SegmentArchiveException(string message, Exception? inner = null) : IOException(message, inner);
