using System.Diagnostics.Metrics;
using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Core.Storage;
using TellTail.Data.Retention;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// Tiered storage for the embedded store (<c>Storage:Archive</c>): the archive the store reads from, the job that moves
/// segments to it (<see cref="SegmentArchiver"/>), its metrics and its settings' checks.
/// </summary>
public static class SegmentArchiving
{
    /// <summary>
    /// Registers the archive (<see cref="ISegmentArchive"/>, a bucket of an S3-compatible service) when
    /// <c>Storage:Archive:Bucket</c> is set, and the archive job, for the embedded store. Settings are checked at startup.
    /// </summary>
    internal static void AddSegmentArchiving(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton<ISegmentArchive>(sp => new S3SegmentArchive(
            sp.GetRequiredService<IOptions<StorageOptions>>().Value.Archive, sp.GetRequiredService<ILogger<S3SegmentArchive>>()));
        builder.Services.AddSingleton<StorageArchiveMetrics>();
        builder.Services.AddSingleton<SegmentArchiver>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SegmentArchiver>());
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(StorageArchiveMetrics.MeterName));
    }

    /// <summary>Gives <paramref name="store"/> its archive when one is configured (<c>Storage:Archive:Bucket</c>).</summary>
    internal static void UseConfiguredArchive(DuckDbEventStore store, IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<StorageOptions>>().Value.Archive;
        if (!string.IsNullOrWhiteSpace(options.Bucket))
        {
            store.UseArchive(services.GetRequiredService<ISegmentArchive>(), options.Prefix, options.CacheBytes, options.MaxQueryBytes);
        }
    }
}

/// <summary>
/// Checks <c>Storage:Archive</c> at startup, against the store the server actually runs on: <paramref name="resolvedProvider"/>
/// (<c>Storage:Provider</c>, or ClickHouse after a migration's cutover with it unset), else <see cref="StorageOptions.Provider"/>.
/// </summary>
internal sealed class ArchiveOptionsValidator(string? resolvedProvider = null) : IValidateOptions<StorageOptions>
{
    public ValidateOptionsResult Validate(string? name, StorageOptions options)
    {
        var archive = options.Archive;
        var errors = new List<string>();
        var provider = resolvedProvider ?? options.Provider;
        if (archive.Enabled && !provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add(
                "Storage:Archive is for the embedded store, and this server runs on ClickHouse"
                + (options.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase) ? "" : " (switched by a migration's cutover)")
                + "; use ClickHouse's own tiered storage (storage policies with an S3 disk), and turn off Storage:Archive:Enabled.");
        }

        if (archive.Enabled && string.IsNullOrWhiteSpace(archive.Bucket))
        {
            errors.Add("Storage:Archive:Enabled needs Storage:Archive:Bucket.");
        }

        if (archive.After < TimeSpan.FromHours(1))
        {
            errors.Add("Storage:Archive:After must be at least 01:00:00.");
        }

        if (archive.Interval <= TimeSpan.Zero)
        {
            errors.Add("Storage:Archive:Interval must be positive.");
        }

        if (archive.StallTimeout < TimeSpan.FromSeconds(10))
        {
            errors.Add("Storage:Archive:StallTimeout must be at least 00:00:10.");
        }

        if (archive.CacheBytes < 0)
        {
            errors.Add("Storage:Archive:CacheBytes can't be negative.");
        }

        if (archive.MaxQueryBytes is <= 0)
        {
            errors.Add("Storage:Archive:MaxQueryBytes must be positive (unset: CacheBytes, at least 10 GiB).");
        }

        if (!string.IsNullOrWhiteSpace(archive.ServiceUrl))
        {
            if (!(Uri.TryCreate(archive.ServiceUrl.Trim(), UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps)))
            {
                errors.Add("Storage:Archive:ServiceUrl must be an http or https URL.");
            }
            else if (url.UserInfo.Length > 0 || Authority(archive.ServiceUrl.Trim()).Contains('@'))
            {
                // It would be logged with the URL (SDK errors name it): credentials go in AccessKeyId and SecretAccessKey.
                // An empty user name (https://@host) leaves UserInfo empty: the authority as written is checked too.
                errors.Add("Storage:Archive:ServiceUrl must not hold a user name or password; set AccessKeyId and SecretAccessKey.");
            }
        }

        if (string.IsNullOrEmpty(archive.AccessKeyId) != string.IsNullOrEmpty(archive.SecretAccessKey))
        {
            errors.Add("Storage:Archive:AccessKeyId and SecretAccessKey go together.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    /// <summary>The authority of an absolute URL as written: from after <c>://</c> to the first <c>/</c>, <c>\</c>, <c>?</c> or <c>#</c>.</summary>
    private static ReadOnlySpan<char> Authority(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal);
        var rest = start < 0 ? url.AsSpan() : url.AsSpan(start + 3);
        var end = rest.IndexOfAny(['/', '\\', '?', '#']);
        return end < 0 ? rest : rest[..end];
    }
}

/// <summary>
/// The archive in a bucket of AWS S3 or another S3-compatible service at <see cref="ArchiveOptions.ServiceUrl"/>. Uploads
/// carry their MD5 (<c>Content-MD5</c>), so the service refuses a body damaged on the way. Files over
/// <see cref="MultipartThreshold"/> (snapshots of large segments) are uploaded in parts, each with its own MD5.
/// </summary>
internal sealed class S3SegmentArchive : ISegmentArchive, IDisposable
{
    /// <summary>The most parts a multipart upload may have.</summary>
    internal const int MaxParts = 10_000;

    private readonly IAmazonS3 _client;
    private readonly string _bucket;
    private readonly ILogger? _logger;

    public S3SegmentArchive(ArchiveOptions options, ILogger? logger = null)
    {
        _logger = logger;
        StallTimeout = options.StallTimeout;
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.ForcePathStyle,
            // Checksums only where the API requires them: many S3-compatible services don't support the newer ones.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (!string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            config.ServiceURL = options.ServiceUrl.Trim();
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(options.Region) ? "us-east-1" : options.Region.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region.Trim());
        }

        _client = string.IsNullOrEmpty(options.AccessKeyId)
            ? new AmazonS3Client(config)
            : new AmazonS3Client(new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey), config);
        _bucket = (options.Bucket ?? "").Trim();
    }

    /// <summary>Over a client given (tests).</summary>
    internal S3SegmentArchive(IAmazonS3 client, string bucket, ILogger? logger = null)
    {
        _client = client;
        _bucket = bucket;
        _logger = logger;
    }

    /// <summary>Files larger than this are uploaded in parts (a single PUT takes at most 5 GB).</summary>
    internal long MultipartThreshold { get; init; } = 1L << 30;

    /// <summary>The size of each part of a multipart upload, larger for files of over <see cref="MaxParts"/> parts.</summary>
    internal long PartSize { get; init; } = 128L << 20;

    /// <summary>
    /// The parts of a <paramref name="length"/>-byte file: number (from 1), offset and size, each <paramref name="partSize"/>
    /// but the last, the part size raised (to a whole MiB) to keep within <see cref="MaxParts"/>.
    /// </summary>
    internal static IReadOnlyList<(int Number, long Offset, long Size)> PlanParts(long length, long partSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(partSize);
        if ((length + partSize - 1) / partSize > MaxParts)
        {
            const long mebibyte = 1L << 20;
            var least = (length + MaxParts - 1) / MaxParts;
            partSize = (least + mebibyte - 1) / mebibyte * mebibyte;
        }

        var parts = new List<(int, long, long)>();
        for (long offset = 0, number = 1; offset < length; offset += partSize, number++)
        {
            parts.Add(((int)number, offset, Math.Min(partSize, length - offset)));
        }

        return parts;
    }

    public Task<string?> UploadAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken) =>
        UploadFileAsync(key, localPath, md5, null, cancellationToken);

    public Task<string?> UploadAsync(string key, string localPath, byte[] md5, Action beforeAttempt, CancellationToken cancellationToken) =>
        UploadFileAsync(key, localPath, md5, beforeAttempt, cancellationToken);

    private async Task<string?> UploadFileAsync(string key, string localPath, byte[] md5, Action? beforeAttempt, CancellationToken cancellationToken)
    {
        var length = new FileInfo(localPath).Length;
        if (length > MultipartThreshold)
        {
            return await UploadPartsAsync(key, localPath, length, beforeAttempt, cancellationToken);
        }

        var response = await AttemptAsync(
            key,
            beforeAttempt,
            (progress, ct) =>
            {
                var put = Put(key, localPath, md5);
                put.StreamTransferProgress = progress;
                return _client.PutObjectAsync(put, ct);
            },
            cancellationToken);
        return response.ETag?.Trim('"');
    }

    /// <summary>
    /// How many times one upload request (a part, or a file in one request) is sent before its error is thrown, each time
    /// after the client's own retries. Sending a part or a whole file again is harmless: it replaces what was there.
    /// </summary>
    internal int UploadAttempts { get; init; } = 3;

    /// <summary>
    /// How long an upload request may go without sending a byte (<see cref="ArchiveOptions.StallTimeout"/>, 5 minutes by
    /// default) before it is given up and sent again: a connection that stalls without closing can't hold a snapshot or
    /// the archive job up for ever (the client itself never gives up on one), and a slow one that keeps sending, however
    /// slowly, is never cut off. Measured from the start, from each progress report of the client (every 100 KiB sent),
    /// and, once the body is sent, until the answer.
    /// </summary>
    internal TimeSpan StallTimeout { get; init; } = ArchiveOptions.DefaultStallTimeout;

    /// <summary>The wait before sending a request again, after the given failed attempt (1 s, then 4 s).</summary>
    internal Func<int, TimeSpan> RetryDelay { get; init; } = attempt => TimeSpan.FromSeconds(attempt * attempt);

    /// <summary>How long aborting a failed multipart upload may take (it is best-effort): shutdown never waits longer on it.</summary>
    internal TimeSpan AbortTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Upload requests sent again so far (a healthy service needs none).</summary>
    internal int Retries => Volatile.Read(ref _retries);

    private int _retries;

    /// <summary>
    /// Sends an idempotent upload request, again (up to <see cref="UploadAttempts"/>) when it fails in a way that may pass
    /// (<see cref="Transient"/>) or sends nothing for <see cref="StallTimeout"/>, each retry logged as a warning.
    /// <paramref name="beforeAttempt"/> runs before each attempt; what it throws ends the upload. A request still stalled
    /// the last time is a <see cref="TimeoutException"/>, never mistaken for the caller's cancellation.
    /// </summary>
    private async Task<T> AttemptAsync<T>(
        string key, Action? beforeAttempt, Func<EventHandler<StreamTransferProgressArgs>, CancellationToken, Task<T>> send, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            beforeAttempt?.Invoke();
            using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stalled.CancelAfter(StallTimeout);
            void Progress(object? sender, StreamTransferProgressArgs e)
            {
                try
                {
                    stalled.CancelAfter(StallTimeout);
                }
                catch (ObjectDisposedException)
                {
                    // A report after the attempt ended.
                }
            }

            string reason;
            try
            {
                return await send(Progress, stalled.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && (Transient(ex) || (ex is OperationCanceledException && stalled.IsCancellationRequested)))
            {
                var stall = ex is OperationCanceledException;
                if (attempt >= UploadAttempts)
                {
                    if (stall)
                    {
                        throw new TimeoutException(
                            $"The upload of {key} was sent {attempt} times, and each time sent nothing for {StallTimeout}.", ex);
                    }

                    throw;
                }

                reason = stall ? $"sent nothing for {StallTimeout}" : $"failed ({ex.GetType().Name}: {ex.Message})";
            }

            Interlocked.Increment(ref _retries);
            _logger?.LogWarning("The upload of {Key} {Reason}: sending it again (attempt {Attempt} of {Attempts}).", key, reason, attempt + 1, UploadAttempts);
            await Task.Delay(RetryDelay(attempt), cancellationToken);
        }
    }

    /// <summary>
    /// Whether an upload's failure may pass if it is sent again: the connection failed, or the service answered that it
    /// couldn't take the request now (5xx, 408, 429) or that it lost it (499: the request was cancelled at its end, by a
    /// restart say). Anything else (refused, a wrong MD5, no access, a missing file) fails the same way again.
    /// </summary>
    internal static bool Transient(Exception ex)
    {
        if (ex is AmazonServiceException { StatusCode: var status } && (int)status is 408 or 429 or 499 or >= 500)
        {
            return true;
        }

        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is HttpRequestException or System.Net.Sockets.SocketException
                || (e is IOException && e is not FileNotFoundException and not DirectoryNotFoundException))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> UploadIfAbsentAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken)
    {
        var put = Put(key, localPath, md5);
        put.IfNoneMatch = "*";
        try
        {
            await _client.PutObjectAsync(put, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            // There is one (or another conditional write to it is in progress).
            return false;
        }
        catch (AmazonS3Exception ex) when (RefusesConditions(ex))
        {
            // No check-then-write instead: two writers could both find nothing, and both write.
            throw new NotSupportedException(
                $"The service refused a conditional write ({(int)ex.StatusCode} {ex.ErrorCode}: {ex.Message}).", ex);
        }
    }

    /// <summary>
    /// Whether the service refused the conditional write as such: 501 or a NotImplemented error, or a 400 about the
    /// condition (If-None-Match). Any other 400 (a bucket policy requiring encryption, say) is that error, not this.
    /// </summary>
    internal static bool RefusesConditions(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotImplemented
        || ex.ErrorCode is "NotImplemented"
        || (ex.StatusCode == HttpStatusCode.BadRequest && (ex.Message ?? "").Contains("If-None-Match", StringComparison.OrdinalIgnoreCase));

    private PutObjectRequest Put(string key, string localPath, byte[] md5) => new()
    {
        BucketName = _bucket,
        Key = key,
        FilePath = localPath,
        MD5Digest = Convert.ToBase64String(md5),
        ContentType = ContentTypeOf(key),

        // A plain body with its Content-Length, not aws-chunked with a streaming signature, which some S3-compatible
        // services handle poorly. Content-MD5 checks the body.
        UseChunkEncoding = false,
    };

    /// <summary>
    /// A multipart upload, each part checked in transit by its own Content-MD5 (the whole file's MD5 can't be: the
    /// service only sees parts), and sent again when it fails in a way that may pass (<see cref="AttemptAsync"/>). An
    /// upload that fails is aborted, so no parts are left behind; the error that failed it is the one thrown.
    /// </summary>
    private async Task<string?> UploadPartsAsync(string key, string localPath, long length, Action? beforeAttempt, CancellationToken cancellationToken)
    {
        var upload = await _client.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest { BucketName = _bucket, Key = key, ContentType = ContentTypeOf(key) }, cancellationToken);
        try
        {
            var parts = new List<PartETag>();
            await using var read = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
            foreach (var (number, offset, size) in PlanParts(length, PartSize))
            {
                var md5 = await PartMd5Async(read, offset, size, cancellationToken);
                var part = await AttemptAsync(
                    $"{key} (part {number})",
                    beforeAttempt,
                    (progress, ct) => _client.UploadPartAsync(
                        new UploadPartRequest
                        {
                            BucketName = _bucket,
                            Key = key,
                            UploadId = upload.UploadId,
                            PartNumber = number,
                            FilePath = localPath,
                            FilePosition = offset,
                            PartSize = size,
                            MD5Digest = Convert.ToBase64String(md5),
                            UseChunkEncoding = false,
                            StreamTransferProgress = progress,
                        },
                        ct),
                    cancellationToken);
                parts.Add(new PartETag(number, part.ETag));
            }

            var done = await _client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest { BucketName = _bucket, Key = key, UploadId = upload.UploadId, PartETags = parts }, cancellationToken);
            return done.ETag?.Trim('"');
        }
        catch
        {
            try
            {
                // Not the caller's token (it may be why the upload failed), but not for ever either: an unresponsive service
                // can't hold shutdown up.
                using var abort = new CancellationTokenSource(AbortTimeout);
                await _client.AbortMultipartUploadAsync(
                    new AbortMultipartUploadRequest { BucketName = _bucket, Key = key, UploadId = upload.UploadId }, abort.Token);
            }
            catch (Exception)
            {
                // Whatever went wrong aborting (timed out too), the error that failed the upload is the one to report. The
                // service deletes an abandoned upload's parts by its lifecycle rules, if any.
            }

            throw;
        }
    }

    private static async Task<byte[]> PartMd5Async(FileStream file, long position, long size, CancellationToken cancellationToken)
    {
        using var md5 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.MD5);
        var buffer = new byte[1 << 20];
        file.Position = position;
        for (var left = size; left > 0;)
        {
            var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken);
            if (read == 0)
            {
                throw new IOException($"The file ended before the part at {position} could be read: it changed while being uploaded.");
            }

            md5.AppendData(buffer, 0, read);
            left -= read;
        }

        return md5.GetHashAndReset();
    }

    // Segments and exported tables are Parquet; snapshot manifests JSON; sidecars binary.
    private static string ContentTypeOf(string key) =>
        key.EndsWith(".parquet", StringComparison.Ordinal) ? "application/vnd.apache.parquet"
        : key.EndsWith(".json", StringComparison.Ordinal) ? "application/json"
        : "application/octet-stream";

    public async Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var metadata = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = key }, cancellationToken);
            return metadata.ContentLength;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DownloadAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
            await response.ResponseStream.CopyToAsync(destination, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.ErrorCode == "NoSuchKey")
        {
            throw new FileNotFoundException($"The archive has no object {key}.", key, ex);
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    public async Task<IReadOnlyList<ArchiveObject>> ListAsync(string prefix, CancellationToken cancellationToken)
    {
        var objects = new List<ArchiveObject>();
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix };
        ListObjectsV2Response response;
        do
        {
            response = await _client.ListObjectsV2Async(request, cancellationToken);
            objects.AddRange((response.S3Objects ?? []).Select(o => new ArchiveObject(o.Key, o.Size ?? 0, Utc(o.LastModified), o.ETag?.Trim('"'))));
            request.ContinuationToken = response.NextContinuationToken;
        }
        while (response.IsTruncated == true);

        return objects;
    }

    public async Task<bool> AnyAsync(string prefix, CancellationToken cancellationToken)
    {
        var response = await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix, MaxKeys = 1 }, cancellationToken);
        return response.S3Objects is { Count: > 0 };
    }

    // The client gives local (or unspecified, which is UTC) times.
    private static DateTimeOffset Utc(DateTime? time) => time is not { } t ? DateTimeOffset.MinValue
        : new DateTimeOffset(t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime());

    public void Dispose() => _client.Dispose();
}

/// <summary>
/// Archive metrics (meter <see cref="MeterName"/>): segments and bytes archived, archived objects deleted and failed
/// passes (counters), the archived segments and bytes now, and the cache's bytes, hits, misses, evictions, downloaded
/// bytes and failed downloads.
/// </summary>
public sealed class StorageArchiveMetrics
{
    public const string MeterName = "TellTail.Storage";

    private readonly Counter<long> _segments;
    private readonly Counter<long> _bytes;
    private readonly Counter<long> _deleted;
    private readonly Counter<long> _failures;

    public StorageArchiveMetrics(IMeterFactory meterFactory, DuckDbEventStore store)
    {
        var meter = meterFactory.Create(MeterName);
        _segments = meter.CreateCounter<long>("telltail.storage.archive.segments.archived", "{segment}", "Segments moved to object storage.");
        _bytes = meter.CreateCounter<long>("telltail.storage.archive.bytes.archived", "By", "Bytes of segments moved to object storage.");
        _deleted = meter.CreateCounter<long>(
            "telltail.storage.archive.objects.deleted", "{object}", "Archived objects deleted: segments retention or a rewrite removed, or an interrupted upload.");
        _failures = meter.CreateCounter<long>("telltail.storage.archive.failures", "{pass}", "Archive passes that failed (retried).");
        meter.CreateObservableGauge("telltail.storage.archive.segments", () => (long)store.ArchivedTotals.Segments, "{segment}", "Segments in object storage now.");
        meter.CreateObservableGauge("telltail.storage.archive.bytes", () => store.ArchivedTotals.Bytes, "By", "Bytes of segments in object storage now.");
        meter.CreateObservableGauge("telltail.storage.archive.cache.bytes", () => store.ArchiveCache?.Bytes ?? 0, "By", "Archived segments held in the local cache.");
        meter.CreateObservableCounter("telltail.storage.archive.cache.hits", () => store.ArchiveCache?.Hits ?? 0, "{segment}", "Archived segments a query found in the cache.");
        meter.CreateObservableCounter("telltail.storage.archive.cache.misses", () => store.ArchiveCache?.Misses ?? 0, "{segment}", "Archived segments a query had to download.");
        meter.CreateObservableCounter("telltail.storage.archive.cache.evictions", () => store.ArchiveCache?.Evictions ?? 0, "{segment}", "Segments dropped from the cache to stay within its size.");
        meter.CreateObservableCounter("telltail.storage.archive.cache.downloaded", () => store.ArchiveCache?.DownloadedBytes ?? 0, "By", "Bytes downloaded into the cache.");
        meter.CreateObservableCounter(
            "telltail.storage.archive.cache.failures", () => store.ArchiveCache?.Failures ?? 0, "{download}", "Downloads of archived segments that failed (the query failed).");
    }

    internal void Archived(ArchiveResult result)
    {
        _segments.Add(result.SegmentsArchived);
        _bytes.Add(result.BytesArchived);
        _deleted.Add(result.ObjectsDeleted);
    }

    internal void Failed() => _failures.Add(1);
}

/// <summary>
/// Moves segments to object storage (<see cref="DuckDbEventStore.ArchiveAsync"/>) at startup and every
/// <see cref="ArchiveOptions.Interval"/> while <see cref="ArchiveOptions.Enabled"/>, and deletes the objects of archived
/// segments retention removed (also while disabled, as long as the bucket is set). Leader-only like the other singleton
/// jobs; skips passes while an event migration copies segments.
/// </summary>
public sealed partial class SegmentArchiver(
    DuckDbEventStore store, IServiceScopeFactory scopes, ILeaderElection leadership, IOptions<StorageOptions> options,
    StorageArchiveMetrics metrics, TimeProvider time, ILogger<SegmentArchiver> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>One pass with the current retention policy.</summary>
    public async Task<ArchiveResult> RunAsync(CancellationToken cancellationToken = default)
    {
        RetentionSettings settings;
        using (var scope = scopes.CreateScope())
        {
            settings = await scope.ServiceProvider.GetRequiredService<RetentionSettingsService>().GetAsync(cancellationToken);
        }

        var archive = options.Value.Archive;
        var now = time.GetUtcNow();
        // Disabled: deletes only (nothing is older than the earliest time).
        var before = archive.Enabled ? now - archive.After : DateTimeOffset.MinValue;
        // Counted as it goes: a pass that fails part-way still counts the segments it archived and objects it deleted.
        var result = await store.ArchiveAsync(before, RetentionRunner.ToPolicy(settings), now, metrics.Archived, cancellationToken);
        if (result.SegmentsArchived > 0 || result.ObjectsDeleted > 0)
        {
            LogArchived(result.SegmentsArchived, result.BytesArchived, result.ObjectsDeleted);
        }

        return result;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!store.HasArchive)
        {
            if (store.ArchivedTotals.Segments is > 0 and var archived)
            {
                LogNoArchive(archived);
            }

            return Task.CompletedTask;
        }

        return leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken);
    }

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        var interval = options.Value.Archive.Interval;
        using var timer = new PeriodicTimer(interval > TimeSpan.Zero ? interval : TimeSpan.FromMinutes(10), time);
        do
        {
            try
            {
                await RunAsync(cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                metrics.Failed();
                LogFailed(ex, RetryDelay);
                await Task.Delay(RetryDelay, time, cancellationToken);
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    [LoggerMessage(LogLevel.Information, "Archived {Segments} segments ({Bytes} bytes) to object storage; deleted {Deleted} archived objects")]
    private partial void LogArchived(int segments, long bytes, int deleted);

    [LoggerMessage(LogLevel.Error, "Archive pass failed; retrying in {Delay}")]
    private partial void LogFailed(Exception exception, TimeSpan delay);

    [LoggerMessage(LogLevel.Warning,
        "{Segments} segments are archived in object storage but Storage:Archive:Bucket isn't set: queries over them fail, and retention can't delete their objects")]
    private partial void LogNoArchive(int segments);
}
