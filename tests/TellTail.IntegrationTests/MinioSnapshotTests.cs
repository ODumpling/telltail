using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using TellTail.Core.Storage;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>An S3-compatible service (MinIO), one per class. Skipped (per test) without Docker.</summary>
public sealed class MinioFixture : IAsyncLifetime
{
    private const string User = "telltail";
    private const string Password = "telltail-test-secret";
    private const ushort Port = 9000;

    private IContainer? _minio;

    public async ValueTask InitializeAsync()
    {
        try
        {
            _minio = new ContainerBuilder("minio/minio:RELEASE.2025-04-22T22-12-26Z")
                .WithEnvironment("MINIO_ROOT_USER", User)
                .WithEnvironment("MINIO_ROOT_PASSWORD", Password)
                .WithCommand("server", "/data")
                .WithPortBinding(Port, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/minio/health/ready")))
                .Build();
            await _minio.StartAsync();
        }
        catch (DockerUnavailableException)
        {
            _minio = null;
        }
    }

    /// <summary>Connection settings for a new, empty bucket.</summary>
    public async Task<ArchiveOptions> NewBucketAsync(CancellationToken cancellationToken)
    {
        if (_minio is null)
        {
            Assert.Skip("Docker is not available.");
        }

        var options = new ArchiveOptions
        {
            Bucket = "telltail-" + Guid.NewGuid().ToString("N")[..12],
            ServiceUrl = $"http://{_minio.Hostname}:{_minio.GetMappedPublicPort(Port)}",
            ForcePathStyle = true,
            AccessKeyId = User,
            SecretAccessKey = Password,
        };
        using var client = new AmazonS3Client(
            new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey),
            new AmazonS3Config { ServiceURL = options.ServiceUrl, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        await client.PutBucketAsync(options.Bucket, cancellationToken);
        return options;
    }

    public async ValueTask DisposeAsync()
    {
        if (_minio is not null)
        {
            await _minio.DisposeAsync();
        }
    }
}

/// <summary>
/// The object storage client and snapshots against a real S3-compatible service: a multipart upload with each part's MD5,
/// conditional writes, and a snapshot claimed, taken and restored.
/// </summary>
public sealed class MinioSnapshotTests(MinioFixture minio) : IClassFixture<MinioFixture>, IDisposable
{
    private const long MiB = 1L << 20;

    private readonly string _folder = Directory.CreateTempSubdirectory("telltail-minio-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_large_file_goes_up_in_parts_and_comes_back_whole()
    {
        var options = await minio.NewBucketAsync(Ct);

        // Parts of at least 5 MiB (the service's least, but for the last).
        using var archive = new S3SegmentArchive(options) { MultipartThreshold = 6 * MiB, PartSize = 5 * MiB };
        var bytes = RandomNumberGenerator.GetBytes((int)(11 * MiB) + 7);
        var path = Path.Combine(_folder, "big.parquet");
        await File.WriteAllBytesAsync(path, bytes, Ct);

        var etag = await archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct);

        using var back = new MemoryStream();
        await archive.DownloadAsync("snaps/files/big.parquet", back, Ct);
        Assert.Equal(bytes, back.ToArray());
        var listed = Assert.Single(await archive.ListAsync("snaps/", Ct));
        Assert.Equal(etag, listed.ETag);
        Assert.Equal(bytes.Length, listed.Size);
    }

    [Fact]
    public async Task A_conditional_write_succeeds_only_once()
    {
        var options = await minio.NewBucketAsync(Ct);
        using var archive = new S3SegmentArchive(options);
        var path = Path.Combine(_folder, "owner.json");
        await File.WriteAllTextAsync(path, "{}", Ct);
        var md5 = MD5.HashData(await File.ReadAllBytesAsync(path, Ct));

        Assert.True(await archive.UploadIfAbsentAsync("owner.json", path, md5, Ct));
        Assert.False(await archive.UploadIfAbsentAsync("owner.json", path, md5, Ct));
    }

    [Fact]
    public async Task A_snapshot_claims_the_prefix_and_restores()
    {
        var options = await minio.NewBucketAsync(Ct);
        using var target = new ObjectStorageSnapshotTarget(new S3SegmentArchive(options), options.Bucket!, "snapshots");
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<string> expected;
        using (var store = DuckDbEventStore.Open(Path.Combine(_folder, "data")))
        {
            await store.AppendAsync([SnapshotStoreTests.Event(now.AddDays(-1), "api", "sealed")], Ct);
            await store.SealAsync(Ct);
            await store.AppendAsync([SnapshotStoreTests.Event(now.AddHours(-1), "api", "hot")], Ct);
            expected = await SnapshotStoreTests.Answers(store);

            await EventSnapshots.CreateAsync(store, target, now, "test", Ct);
            var second = await EventSnapshots.CreateAsync(store, target, now.AddMinutes(1), "test", Ct);
            Assert.Equal(0, second.CopiedFiles);
        }

        using (var other = DuckDbEventStore.Open(Path.Combine(_folder, "other")))
        {
            var refused = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(other, target, now, "test", Ct));
            Assert.Equal(SnapshotError.NotOwner, refused.Error);
        }

        var restorePath = Path.Combine(_folder, "restored");
        await EventSnapshots.RestoreAsync(target, null, restorePath, null, Ct);
        using var restored = DuckDbEventStore.Open(restorePath);
        Assert.Equal(expected, await SnapshotStoreTests.Answers(restored));
    }
}
