using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using TellTail.Core.Storage;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// An S3-compatible service (MinIO, which honors conditional writes), one per class. Without Docker the tests are skipped,
/// except in CI (<c>CI=true</c>), where they fail: a green run there means they ran against the real service.
/// </summary>
public sealed class MinioFixture : IAsyncLifetime
{
    private const string User = "telltail";
    private const string Password = "telltail-test-secret";
    private const ushort Port = 9000;

    // The upstream images are no longer published on Docker Hub; this is MinIO RELEASE.2025-07-23, frozen.
    private const string Image = "bitnamilegacy/minio:2025.7.23-debian-12-r5";

    private IContainer? _minio;
    private DockerUnavailableException? _unavailable;

    public async ValueTask InitializeAsync()
    {
        try
        {
            _minio = new ContainerBuilder(Image)
                .WithEnvironment("MINIO_ROOT_USER", User)
                .WithEnvironment("MINIO_ROOT_PASSWORD", Password)

                // Without it the image's setup starts a server of its own to configure its client and stops it once
                // done, before starting the real one: the readiness check can pass on the setup server, and the first
                // test then fails mid-request as it shuts down (499 "Client disconnected before response was ready").
                // The tests make their own buckets, so the setup has nothing to do.
                .WithEnvironment("MINIO_SKIP_CLIENT", "yes")
                .WithPortBinding(Port, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/minio/health/ready")))
                .Build();
            await _minio.StartAsync();
        }
        catch (DockerUnavailableException ex)
        {
            _minio = null;
            _unavailable = ex;
        }
    }

    /// <summary>Connection settings for a new, empty bucket.</summary>
    public async Task<ArchiveOptions> NewBucketAsync(CancellationToken cancellationToken)
    {
        if (_minio is null)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Fail($"Docker is not available in CI, so the object storage tests can't run: {_unavailable?.Message}");
            }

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

        // Against a healthy service nothing is sent twice (the retries mustn't hide a broken fixture).
        Assert.Equal(0, archive.Retries);
    }

    [Fact]
    public async Task A_conditional_write_succeeds_only_once()
    {
        var options = await minio.NewBucketAsync(Ct);
        using var archive = new S3SegmentArchive(options);
        var first = Path.Combine(_folder, "first.json");
        var second = Path.Combine(_folder, "second.json");
        await File.WriteAllTextAsync(first, "{\"writer\":\"first\"}", Ct);
        await File.WriteAllTextAsync(second, "{\"writer\":\"second\"}", Ct);

        Assert.True(await archive.UploadIfAbsentAsync("owner.json", first, MD5.HashData(await File.ReadAllBytesAsync(first, Ct)), Ct));
        Assert.False(await archive.UploadIfAbsentAsync("owner.json", second, MD5.HashData(await File.ReadAllBytesAsync(second, Ct)), Ct));

        // The first write stands.
        using var back = new MemoryStream();
        await archive.DownloadAsync("owner.json", back, Ct);
        Assert.Equal(await File.ReadAllBytesAsync(first, Ct), back.ToArray());
    }

    [Fact]
    public async Task A_snapshot_claims_the_prefix_and_restores()
    {
        var options = await minio.NewBucketAsync(Ct);
        var archive = new S3SegmentArchive(options);
        using var target = new ObjectStorageSnapshotTarget(archive, options.Bucket!, "snapshots");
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

            // The second conditional write of the owner file was refused, as it must be: recorded.
            Assert.True((await EventSnapshots.ReadOwnerAsync(target, Ct))!.Probed);
            Assert.Empty(await target.ListAsync(EventSnapshots.LeasesPrefix, Ct));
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
        Assert.Equal(0, archive.Retries);
    }
}
