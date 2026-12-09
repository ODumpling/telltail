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
    /// the store also keeps, and checks each download against). Returns the stored object's entity tag, when the service
    /// gives one (what <see cref="ListAsync"/> lists for it afterwards).
    /// </summary>
    Task<string?> UploadAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken);

    /// <summary>
    /// As <see cref="UploadAsync(string, string, byte[], CancellationToken)"/>, calling <paramref name="beforeAttempt"/>
    /// before each request it sends (a part, or the file; again before one sent again after a failure): a caller that
    /// must stop meanwhile (its lease in a snapshot destination lapsed, say) throws from it, and nothing more is sent.
    /// </summary>
    Task<string?> UploadAsync(string key, string localPath, byte[] md5, Action beforeAttempt, CancellationToken cancellationToken)
    {
        beforeAttempt();
        return UploadAsync(key, localPath, md5, cancellationToken);
    }

    /// <summary>
    /// Stores the file as <paramref name="key"/> only if there is no object there, with a conditional write
    /// (<c>If-None-Match: *</c>), so two writers can't both succeed: <c>false</c> when there is one.
    /// </summary>
    /// <exception cref="NotSupportedException">The service refuses conditional writes (it doesn't implement them).</exception>
    Task<bool> UploadIfAbsentAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken);

    /// <summary>The object's size in bytes, or <c>null</c> when there is none.</summary>
    Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken);

    /// <summary>Writes the object to <paramref name="destination"/>.</summary>
    /// <exception cref="FileNotFoundException">There is no such object.</exception>
    Task DownloadAsync(string key, Stream destination, CancellationToken cancellationToken);

    /// <summary>Deletes the object; no error when there is none.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Every object whose key starts with <paramref name="prefix"/>, with its size, when it was last written and its
    /// entity tag. Event data snapshots (<see cref="EventSnapshots"/>) list their destination with it; the archive itself
    /// never lists.
    /// </summary>
    Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>Whether any object's key starts with <paramref name="prefix"/> (one small listing request).</summary>
    Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken);
}

/// <summary>
/// An object in object storage (or a file in a snapshot folder): its key, size in bytes, when it was last written, and
/// its entity tag when the service gives one (often the body's MD5 in hex, but not with some kinds of server-side
/// encryption or for multipart uploads: compare it only with the tag the service gave for the same object before). For a
/// file in a snapshot folder, the tag is its last-written time (in ticks), which changes whenever it is rewritten.
/// </summary>
public sealed record ArchiveObject(string Key, long Size, DateTimeOffset LastModified, string? ETag = null);

/// <summary>An archived segment couldn't be read or written (download, upload or check failed).</summary>
public sealed class SegmentArchiveException(string message, Exception? inner = null) : IOException(message, inner);
