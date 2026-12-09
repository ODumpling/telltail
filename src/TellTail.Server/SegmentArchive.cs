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
        builder.Services.AddSingleton<ISegmentArchive>(sp => new S3SegmentArchive(sp.GetRequiredService<IOptions<StorageOptions>>().Value.Archive));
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
/// carry their MD5 (<c>Content-MD5</c>), so the service refuses a body damaged on the way. Single uploads: a segment can
/// be up to 5 GiB (compaction keeps them far smaller).
/// </summary>
internal sealed class S3SegmentArchive : ISegmentArchive, IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;

    public S3SegmentArchive(ArchiveOptions options)
    {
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

    public async Task UploadAsync(string key, string localPath, byte[] md5, CancellationToken cancellationToken)
    {
        await _client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = _bucket,
                Key = key,
                FilePath = localPath,
                MD5Digest = Convert.ToBase64String(md5),
                // Segments and exported tables are Parquet; snapshot manifests JSON; sidecars binary.
                ContentType = key.EndsWith(".parquet", StringComparison.Ordinal) ? "application/vnd.apache.parquet"
                    : key.EndsWith(".json", StringComparison.Ordinal) ? "application/json"
                    : "application/octet-stream",

                // A plain body with its Content-Length, not aws-chunked with a streaming signature, which some
                // S3-compatible services handle poorly. Content-MD5 checks the body.
                UseChunkEncoding = false,
            },
            cancellationToken);
    }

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
            objects.AddRange((response.S3Objects ?? []).Select(o => new ArchiveObject(o.Key, o.Size ?? 0)));
            request.ContinuationToken = response.NextContinuationToken;
        }
        while (response.IsTruncated == true);

        return objects;
    }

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
