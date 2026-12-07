namespace TellTail.Data.Inputs;

/// <summary>
/// An object storage input (<c>Ingest:S3:Buckets:&lt;n&gt;</c>) the leader has started reading: where it reads and from
/// when. Its objects' progress is in <see cref="S3InputObject"/>. Never backed up: restoring an older copy would read
/// again every object finished since.
/// </summary>
public sealed class S3InputState
{
    public const int MaxNameLength = 100;
    public const int MaxBucketLength = 255;
    public const int MaxPrefixLength = 1024;
    public const int MaxEndpointLength = 500;

    /// <summary>The input's configured name.</summary>
    public required string Name { get; set; }

    /// <summary>The bucket read; a different one in the configuration starts the input over.</summary>
    public required string Bucket { get; set; }

    /// <summary>The key prefix read; a different one in the configuration starts the input over.</summary>
    public string Prefix { get; set; } = "";

    /// <summary>The service URL (empty for AWS); a different one in the configuration starts the input over.</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>Objects last modified before this are skipped (<c>StartFrom=Now</c>); null reads every object.</summary>
    public DateTimeOffset? Since { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>An object an <see cref="S3InputState"/> has read, or is part-way through.</summary>
public sealed class S3InputObject
{
    /// <summary>S3 keys are at most 1024 bytes of UTF-8.</summary>
    public const int MaxKeyLength = 1024;
    public const int MaxETagLength = 200;
    public const int MaxErrorLength = 1000;

    /// <summary>The input's name (<see cref="S3InputState.Name"/>).</summary>
    public required string Input { get; set; }

    public required string Key { get; set; }

    /// <summary>The version read: an object written again (a new ETag) is read again from its start.</summary>
    public required string ETag { get; set; }

    /// <summary>Lines of the object already stored (read past, not stored again, when the object is resumed).</summary>
    public long Lines { get; set; }

    /// <summary>
    /// For an object read uncompressed: its bytes up to the end of the last line stored, so resuming downloads only the
    /// rest (a range request). 0 for a compressed one, resumed by reading it again and skipping <see cref="Lines"/>.
    /// </summary>
    public long Offset { get; set; }

    /// <summary>Read to its end (or given up as unreadable).</summary>
    public bool Completed { get; set; }

    /// <summary>
    /// Given up as unreadable (not gzip, corrupt, too large, access denied, archived, or failing too often): not read
    /// again until it changes, and never deleted or moved.
    /// </summary>
    public bool Unreadable { get; set; }

    /// <summary>Downloads or reads of this version that failed in a row (reset by one that gets to its end).</summary>
    public int Failures { get; set; }

    /// <summary>After a failure: not tried again before this (backing off as <see cref="Failures"/> grow).</summary>
    public DateTimeOffset? RetryAt { get; set; }

    /// <summary>Why the last download or read failed, or why the object was given up.</summary>
    public string? Error { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
