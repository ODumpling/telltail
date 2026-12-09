using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// The object storage client's uploads, against a fake service (<see cref="FakeS3"/>): the parts of a multipart upload
/// (boundaries, the last part, the part limit), each part's MD5, aborting a failed one without hiding why it failed, and
/// writes only when nothing is there.
/// </summary>
public sealed class S3SegmentArchiveTests : IDisposable
{
    private const long MiB = 1L << 20;

    private readonly string _folder = Directory.CreateTempSubdirectory("telltail-s3-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Parts_cover_the_file_in_order_within_the_part_limit()
    {
        Assert.Empty(S3SegmentArchive.PlanParts(0, 400));
        Assert.Equal([(1, 0L, 400L), (2, 400L, 400L)], S3SegmentArchive.PlanParts(800, 400));
        Assert.Equal([(1, 0L, 400L), (2, 400L, 400L), (3, 800L, 200L)], S3SegmentArchive.PlanParts(1000, 400));
        Assert.Equal([(1, 0L, 1L)], S3SegmentArchive.PlanParts(1, 400));

        // At the limit: 10,000 parts of the size asked for. One part more: larger parts, a whole number of MiB.
        var atLimit = S3SegmentArchive.PlanParts(S3SegmentArchive.MaxParts * 128 * MiB, 128 * MiB);
        Assert.Equal(S3SegmentArchive.MaxParts, atLimit.Count);
        Assert.All(atLimit, p => Assert.Equal(128 * MiB, p.Size));
        foreach (var length in new[] { (S3SegmentArchive.MaxParts * 128 * MiB) + 1, 5L << 40 })
        {
            var parts = S3SegmentArchive.PlanParts(length, 128 * MiB);
            Assert.InRange(parts.Count, 1, S3SegmentArchive.MaxParts);
            Assert.Equal(0, parts[0].Size % MiB);
            Assert.True(parts[0].Size > 128 * MiB);
            Assert.All(parts.SkipLast(1), p => Assert.Equal(parts[0].Size, p.Size));
            Assert.Equal(length, parts.Sum(p => p.Size));
            Assert.Equal(Enumerable.Range(1, parts.Count), parts.Select(p => p.Number));
            Assert.All(parts.Skip(1).Zip(parts), pair => Assert.Equal(pair.Second.Offset + pair.Second.Size, pair.First.Offset));
        }
    }

    [Fact]
    public async Task A_large_file_goes_up_in_parts_each_with_its_md5()
    {
        var (s3, fake) = FakeS3.Create();
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400 };
        var (path, bytes) = await FileOf(1001);

        var etag = await archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct);

        Assert.Equal("whole-3", etag);
        var parts = fake.Requests.OfType<UploadPartRequest>().ToList();
        Assert.Equal([(1L, 0L, 400L), (2L, 400L, 400L), (3L, 800L, 201L)], parts.Select(p => (Long(p.PartNumber), Long(p.FilePosition), Long(p.PartSize))));
        foreach (var part in parts)
        {
            var slice = bytes.AsSpan((int)Long(part.FilePosition), (int)Long(part.PartSize));
            Assert.Equal(Convert.ToBase64String(MD5.HashData(slice)), part.MD5Digest);
            Assert.True(part.UseChunkEncoding == false);
            Assert.Equal("upload-1", part.UploadId);
        }

        var complete = Assert.Single(fake.Requests.OfType<CompleteMultipartUploadRequest>());
        Assert.Equal(["\"etag-1\"", "\"etag-2\"", "\"etag-3\""], complete.PartETags.Select(p => p.ETag));
        Assert.Empty(fake.Requests.OfType<PutObjectRequest>());
        Assert.Empty(fake.Requests.OfType<AbortMultipartUploadRequest>());
    }

    [Fact]
    public async Task A_failed_part_aborts_the_upload_and_its_error_is_the_one_thrown()
    {
        var (s3, fake) = FakeS3.Create();
        fake.FailPart = part => Long(part.PartNumber) == 2 ? new AmazonS3Exception("The part was refused.") : null;
        fake.AbortError = new InvalidOperationException("The abort failed too.");
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400 };
        var (path, bytes) = await FileOf(1200);

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct));

        Assert.Equal("The part was refused.", error.Message);
        Assert.Equal("upload-1", Assert.Single(fake.Requests.OfType<AbortMultipartUploadRequest>()).UploadId);
        Assert.Empty(fake.Requests.OfType<CompleteMultipartUploadRequest>());
    }

    [Fact]
    public async Task A_small_file_goes_up_in_one_request_with_its_md5()
    {
        var (s3, fake) = FakeS3.Create();
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400 };
        var (path, bytes) = await FileOf(1000);

        Assert.Equal("put-etag", await archive.UploadAsync("snaps/files/small.parquet", path, MD5.HashData(bytes), Ct));

        var put = Assert.Single(fake.Requests.OfType<PutObjectRequest>());
        Assert.Equal(Convert.ToBase64String(MD5.HashData(bytes)), put.MD5Digest);
        Assert.True(put.UseChunkEncoding == false);
        Assert.Null(put.IfNoneMatch);
        Assert.Empty(fake.Requests.OfType<InitiateMultipartUploadRequest>());
    }

    [Fact]
    public async Task A_conditional_write_succeeds_only_when_nothing_is_there()
    {
        var (path, bytes) = await FileOf(10);
        var md5 = MD5.HashData(bytes);

        // Conditional writes: the service refuses one over an object.
        var (s3, fake) = FakeS3.Create();
        using (var archive = new S3SegmentArchive(s3, "bucket"))
        {
            Assert.True(await archive.UploadIfAbsentAsync("owner.json", path, md5, Ct));
            Assert.Equal("*", Assert.Single(fake.Requests.OfType<PutObjectRequest>()).IfNoneMatch);
            fake.FailPut = put => put.IfNoneMatch == "*" ? new AmazonS3Exception("There is one.") { StatusCode = HttpStatusCode.PreconditionFailed } : null;
            Assert.False(await archive.UploadIfAbsentAsync("owner.json", path, md5, Ct));
        }

        // A service without them: checks first.
        foreach (var present in new[] { false, true })
        {
            var (plain, service) = FakeS3.Create();
            service.FailPut = put => put.IfNoneMatch == "*" ? new AmazonS3Exception("Not implemented.") { StatusCode = HttpStatusCode.NotImplemented } : null;
            service.Present = present;
            using var archive = new S3SegmentArchive(plain, "bucket");
            Assert.Equal(!present, await archive.UploadIfAbsentAsync("owner.json", path, md5, Ct));
            Assert.Equal(present ? 1 : 2, service.Requests.OfType<PutObjectRequest>().Count());
        }
    }

    private async Task<(string Path, byte[] Bytes)> FileOf(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(path, bytes, Ct);
        return (path, bytes);
    }

    // The SDK's numbers are nullable in some versions: compare them as long either way.
    private static long Long(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);

    /// <summary>A fake object storage service: records each request, answers the ones uploads make, fails as told.</summary>
    public class FakeS3 : DispatchProxy
    {
        private readonly Lock _gate = new();
        private readonly List<object> _requests = [];

        public IReadOnlyList<object> Requests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _requests];
                }
            }
        }

        public Func<UploadPartRequest, Exception?>? FailPart { get; set; }

        public Func<PutObjectRequest, Exception?>? FailPut { get; set; }

        public Exception? AbortError { get; set; }

        /// <summary>Whether a HEAD finds the object.</summary>
        public bool Present { get; set; }

        public static (IAmazonS3 Client, FakeS3 Fake) Create()
        {
            var client = Create<IAmazonS3, FakeS3>();
            return (client, (FakeS3)(object)client);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDisposable.Dispose))
            {
                return null;
            }

            var request = args?.FirstOrDefault();
            lock (_gate)
            {
                _requests.Add(request ?? targetMethod?.Name ?? "?");
            }

            return request switch
            {
                InitiateMultipartUploadRequest => Task.FromResult(new InitiateMultipartUploadResponse { UploadId = "upload-1" }),
                UploadPartRequest part => FailPart?.Invoke(part) is { } failed
                    ? Task.FromException<UploadPartResponse>(failed)
                    : Task.FromResult(new UploadPartResponse { ETag = $"\"etag-{Long(part.PartNumber)}\"" }),
                CompleteMultipartUploadRequest => Task.FromResult(new CompleteMultipartUploadResponse { ETag = "\"whole-3\"" }),
                AbortMultipartUploadRequest => AbortError is { } error
                    ? Task.FromException<AbortMultipartUploadResponse>(error)
                    : Task.FromResult(new AbortMultipartUploadResponse()),
                PutObjectRequest put => FailPut?.Invoke(put) is { } refused
                    ? Task.FromException<PutObjectResponse>(refused)
                    : Task.FromResult(new PutObjectResponse { ETag = "\"put-etag\"" }),
                GetObjectMetadataRequest => Present
                    ? Task.FromResult(new GetObjectMetadataResponse { ContentLength = 10 })
                    : Task.FromException<GetObjectMetadataResponse>(new AmazonS3Exception("Not found.") { StatusCode = HttpStatusCode.NotFound }),
                _ => throw new NotSupportedException(targetMethod?.Name),
            };
        }
    }
}
