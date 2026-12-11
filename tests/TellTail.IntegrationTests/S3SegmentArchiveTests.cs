using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using TellTail.Server;
using Microsoft.Extensions.Logging;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// The object storage client against a fake service (<see cref="FakeS3"/>): the parts of a multipart upload (boundaries,
/// the last part, the part limit), each part's MD5, aborting a failed one without hiding why it failed; writes only when
/// nothing is there, and a destination claimed only where the service honors them.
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
        Assert.Single(fake.Requests.OfType<UploadPartRequest>(), p => Long(p.PartNumber) == 2);
        Assert.Equal("upload-1", Assert.Single(fake.Requests.OfType<AbortMultipartUploadRequest>()).UploadId);
        Assert.Empty(fake.Requests.OfType<CompleteMultipartUploadRequest>());
    }

    [Fact]
    public async Task A_part_or_file_the_service_lost_or_couldnt_take_is_sent_again()
    {
        var (s3, fake) = FakeS3.Create();
        var failures = new ConcurrentQueue<Exception>([
            new AmazonS3Exception("Client disconnected before response was ready") { StatusCode = (HttpStatusCode)499, ErrorCode = "ClientDisconnected" },
            new AmazonS3Exception("Slow down.") { StatusCode = HttpStatusCode.ServiceUnavailable, ErrorCode = "SlowDown" },
        ]);
        fake.FailPart = part => Long(part.PartNumber) == 2 && failures.TryDequeue(out var failure) ? failure : null;
        var putFailures = 1;
        fake.FailPut = _ => Interlocked.Decrement(ref putFailures) >= 0 ? new HttpRequestException("The connection was reset.", new IOException("reset")) : null;
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400, RetryDelay = _ => TimeSpan.Zero };
        var (path, bytes) = await FileOf(1200);
        var (small, smallBytes) = await FileOf(10);

        Assert.Equal("whole-3", await archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct));
        Assert.NotNull(await archive.UploadAsync("snaps/files/small.parquet", small, MD5.HashData(smallBytes), Ct));

        Assert.Equal([1L, 2L, 2L, 2L, 3L], fake.Requests.OfType<UploadPartRequest>().Select(p => Long(p.PartNumber)));
        Assert.Equal(["\"etag-1\"", "\"etag-2\"", "\"etag-3\""], Assert.Single(fake.Requests.OfType<CompleteMultipartUploadRequest>()).PartETags.Select(p => p.ETag));
        Assert.Empty(fake.Requests.OfType<AbortMultipartUploadRequest>());
        Assert.Equal(2, fake.Requests.OfType<PutObjectRequest>().Count());
        Assert.Equal(smallBytes, fake.Objects["snaps/files/small.parquet"]);
    }

    [Fact]
    public async Task A_slow_upload_that_keeps_sending_is_never_cut_off()
    {
        // Each part, and the file sent in one request, takes far longer than the stall time, but reports progress all along.
        var (s3, fake) = FakeS3.Create();
        fake.Transfer = (request, ct) => SendSlowly(request, reports: 8, every: TimeSpan.FromMilliseconds(100), ct);
        var log = new ListLogger();
        using var archive = new S3SegmentArchive(s3, "bucket", log)
        {
            MultipartThreshold = 1000,
            PartSize = 400,
            StallTimeout = TimeSpan.FromMilliseconds(400),
            RetryDelay = _ => TimeSpan.Zero,
        };
        var (path, bytes) = await FileOf(1200);
        var (small, smallBytes) = await FileOf(10);

        Assert.Equal("whole-3", await archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct));
        Assert.NotNull(await archive.UploadAsync("snaps/files/small.parquet", small, MD5.HashData(smallBytes), Ct));

        Assert.Equal(0, archive.Retries);
        Assert.Empty(log.Entries);
        Assert.Equal([1L, 2L, 3L], fake.Requests.OfType<UploadPartRequest>().Select(p => Long(p.PartNumber)));
        Assert.Single(fake.Requests.OfType<PutObjectRequest>());
        Assert.Empty(fake.Requests.OfType<AbortMultipartUploadRequest>());
    }

    [Fact]
    public async Task An_upload_that_stops_sending_is_given_up_and_sent_again_with_a_warning()
    {
        // Part 1 and the small file send a little, then nothing more (a connection that stalls without closing), once.
        var (s3, fake) = FakeS3.Create();
        var stalled = new ConcurrentDictionary<string, int>();
        var always = false;
        fake.Transfer = async (request, ct) =>
        {
            await SendSlowly(request, reports: 2, every: TimeSpan.FromMilliseconds(50), ct);
            var which = request switch { UploadPartRequest { PartNumber: 1 } => "part 1", PutObjectRequest => "put", _ => null };
            if (which is not null && (always || stalled.AddOrUpdate(which, 1, (_, n) => n + 1) == 1))
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
        };
        var log = new ListLogger();
        using var archive = new S3SegmentArchive(s3, "bucket", log)
        {
            MultipartThreshold = 1000,
            PartSize = 400,
            StallTimeout = TimeSpan.FromMilliseconds(300),
            RetryDelay = _ => TimeSpan.Zero,
        };
        var (path, bytes) = await FileOf(1200);
        var (small, smallBytes) = await FileOf(10);

        Assert.Equal("whole-3", await archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct));
        Assert.NotNull(await archive.UploadAsync("snaps/files/small.parquet", small, MD5.HashData(smallBytes), Ct));

        Assert.Equal([1L, 1L, 2L, 3L], fake.Requests.OfType<UploadPartRequest>().Select(p => Long(p.PartNumber)));
        Assert.Equal(2, fake.Requests.OfType<PutObjectRequest>().Count());
        Assert.Equal(2, archive.Retries);
        Assert.Collection(
            log.Entries,
            e => Assert.Equal((LogLevel.Warning, "The upload of snaps/files/big.parquet (part 1) sent nothing for 00:00:00.3000000: sending it again (attempt 2 of 3)."), e),
            e => Assert.Equal((LogLevel.Warning, "The upload of snaps/files/small.parquet sent nothing for 00:00:00.3000000: sending it again (attempt 2 of 3)."), e));

        // Stalled every time: a timeout once the attempts are spent (not a cancellation), and the upload aborted.
        always = true;
        var error = await Assert.ThrowsAsync<TimeoutException>(() => archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(4 + 3, fake.Requests.OfType<UploadPartRequest>().Count());
        Assert.Single(fake.Requests.OfType<AbortMultipartUploadRequest>());
    }

    [Fact]
    public async Task A_cancelled_upload_is_not_sent_again()
    {
        var (s3, fake) = FakeS3.Create();
        fake.Transfer = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400, RetryDelay = _ => TimeSpan.Zero };
        var (path, bytes) = await FileOf(1200);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), cancel.Token));

        Assert.Single(fake.Requests.OfType<UploadPartRequest>());
    }

    [Fact]
    public async Task A_caller_can_stop_an_upload_before_a_request_is_sent_again()
    {
        // Part 2 is lost once; before it is sent again, the caller (a snapshot whose lease lapsed) says stop.
        var (s3, fake) = FakeS3.Create();
        var lost = 1;
        fake.FailPart = part => Long(part.PartNumber) == 2 && Interlocked.Decrement(ref lost) >= 0
            ? new AmazonS3Exception("Service unavailable.") { StatusCode = HttpStatusCode.ServiceUnavailable }
            : null;
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400, RetryDelay = _ => TimeSpan.Zero };
        var (path, bytes) = await FileOf(1200);
        var attempts = 0;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => archive.UploadAsync(
            "snaps/files/big.parquet", path, MD5.HashData(bytes), () => { if (++attempts == 3) { throw new InvalidOperationException("The lease lapsed."); } }, Ct));

        Assert.Equal("The lease lapsed.", error.Message);
        Assert.Equal([1L, 2L], fake.Requests.OfType<UploadPartRequest>().Select(p => Long(p.PartNumber)));
        Assert.Single(fake.Requests.OfType<AbortMultipartUploadRequest>());

        // A snapshot destination in object storage passes its check through, once for each request.
        ISnapshotTarget target = new ObjectStorageSnapshotTarget(archive, "bucket", "snaps");
        var (small, _) = await FileOf(10);
        var checks = 0;
        await target.PutAsync("files/small.parquet", small, null, () => checks++, Ct);
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task Aborting_a_failed_upload_never_waits_long_on_an_unresponsive_service()
    {
        var (s3, fake) = FakeS3.Create();
        fake.FailPart = part => Long(part.PartNumber) == 2 ? new AmazonS3Exception("The part was refused.") : null;
        fake.StallAbort = true;
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400, AbortTimeout = TimeSpan.FromMilliseconds(200) };
        var (path, bytes) = await FileOf(1200);
        var watch = Stopwatch.StartNew();

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => archive.UploadAsync("snaps/files/big.parquet", path, MD5.HashData(bytes), Ct));

        Assert.Equal("The part was refused.", error.Message);
        Assert.Single(fake.Requests.OfType<AbortMultipartUploadRequest>());
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    /// <summary>Reports progress as the client does while it sends a body, <paramref name="reports"/> times.</summary>
    private static async Task SendSlowly(AmazonWebServiceRequest request, int reports, TimeSpan every, CancellationToken cancellationToken)
    {
        var progress = request switch
        {
            UploadPartRequest part => part.StreamTransferProgress,
            PutObjectRequest put => put.StreamTransferProgress,
            _ => null,
        };
        for (var i = 1; i <= reports; i++)
        {
            await Task.Delay(every, cancellationToken);
            progress?.Invoke(request, new StreamTransferProgressArgs(100, i * 100, reports * 100));
        }
    }

    /// <summary>Keeps what is logged, as level and message.</summary>
    private sealed class ListLogger : ILogger
    {
        private readonly ConcurrentQueue<(LogLevel, string)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries => [.. _entries];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((logLevel, formatter(state, exception)));
    }

    [Theory]
    [InlineData(499, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(400, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    public void Only_failures_that_may_pass_are_sent_again(int status, bool transient)
    {
        Assert.Equal(transient, S3SegmentArchive.Transient(new AmazonS3Exception("x") { StatusCode = (HttpStatusCode)status }));
        Assert.True(S3SegmentArchive.Transient(new HttpRequestException("reset", new System.Net.Sockets.SocketException())));
        Assert.True(S3SegmentArchive.Transient(new IOException("The response ended prematurely.")));
        Assert.False(S3SegmentArchive.Transient(new FileNotFoundException("gone")));
        Assert.False(S3SegmentArchive.Transient(new InvalidOperationException("no")));
    }

    [Fact]
    public async Task A_small_file_goes_up_in_one_request_with_its_md5()
    {
        var (s3, fake) = FakeS3.Create();
        using var archive = new S3SegmentArchive(s3, "bucket") { MultipartThreshold = 1000, PartSize = 400 };
        var (path, bytes) = await FileOf(1000);

        Assert.Equal(Convert.ToHexStringLower(MD5.HashData(bytes)), await archive.UploadAsync("snaps/files/small.parquet", path, MD5.HashData(bytes), Ct));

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
        var (s3, fake) = FakeS3.Create();
        using var archive = new S3SegmentArchive(s3, "bucket");

        Assert.True(await archive.UploadIfAbsentAsync("owner.json", path, md5, Ct));
        Assert.False(await archive.UploadIfAbsentAsync("owner.json", path, md5, Ct));
        Assert.All(fake.Requests.OfType<PutObjectRequest>(), put => Assert.Equal("*", put.IfNoneMatch));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotImplemented, "NotImplemented", "A header you provided implies functionality that is not implemented.")]
    [InlineData(HttpStatusCode.BadRequest, "NotImplemented", "Not implemented.")]
    [InlineData(HttpStatusCode.BadRequest, "InvalidArgument", "The If-None-Match header isn't supported.")]
    public async Task A_service_refusing_conditional_writes_is_reported_never_worked_around(HttpStatusCode status, string code, string message)
    {
        var (path, bytes) = await FileOf(10);
        var (s3, fake) = FakeS3.Create();
        fake.FailPut = put => put.IfNoneMatch == "*" ? new AmazonS3Exception(message) { StatusCode = status, ErrorCode = code } : null;
        using var archive = new S3SegmentArchive(s3, "bucket");

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => archive.UploadIfAbsentAsync("owner.json", path, MD5.HashData(bytes), Ct));

        Assert.Contains(code, error.Message, StringComparison.Ordinal);
        Assert.Empty(fake.Objects);
        Assert.Single(fake.Requests.OfType<PutObjectRequest>());
    }

    [Fact]
    public async Task Another_bad_request_on_a_conditional_write_is_that_error_not_missing_support()
    {
        // A bucket policy refusing unencrypted writes, say: not about the condition.
        var (path, bytes) = await FileOf(10);
        var (s3, fake) = FakeS3.Create();
        fake.FailPut = _ => new AmazonS3Exception("Server Side Encryption with KMS managed key requires HTTP header x-amz-server-side-encryption : aws:kms")
        {
            StatusCode = HttpStatusCode.BadRequest,
            ErrorCode = "InvalidArgument",
        };
        using var archive = new S3SegmentArchive(s3, "bucket");

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(() => archive.UploadIfAbsentAsync("owner.json", path, MD5.HashData(bytes), Ct));

        Assert.Equal("InvalidArgument", error.ErrorCode);
    }

    [Fact]
    public async Task A_snapshot_sends_nothing_again_once_its_lease_lapsed()
    {
        // A segment file's upload is lost; by the time it would be sent again the lease has lapsed (the machine was
        // suspended, say): the snapshot stops instead.
        var (s3, fake) = FakeS3.Create();
        var clock = new JumpClock();
        var lost = 0;
        fake.FailPut = put =>
        {
            if (!put.Key.Contains("/files/", StringComparison.Ordinal) || Interlocked.Exchange(ref lost, 1) != 0)
            {
                return null;
            }

            clock.Jump(EventSnapshots.LeaseHold + TimeSpan.FromMinutes(1));
            return new AmazonS3Exception("Service unavailable.") { StatusCode = HttpStatusCode.ServiceUnavailable };
        };
        using var target = new ObjectStorageSnapshotTarget(new S3SegmentArchive(s3, "bucket") { RetryDelay = _ => TimeSpan.Zero }, "bucket", "snaps");
        using var store = DuckDbEventStore.Open(Path.Combine(_folder, "store"));
        await store.AppendAsync([SnapshotStoreTests.Event(DateTimeOffset.UtcNow.AddDays(-1), "api", "one")], Ct);
        await store.SealAsync(Ct);

        var error = await Assert.ThrowsAsync<SnapshotException>(() =>
            EventSnapshots.CreateAsync(store, target, new SnapshotCreateOptions { Now = DateTimeOffset.UtcNow, Clock = clock }, Ct));

        Assert.Equal(SnapshotError.NotOwner, error.Error);
        Assert.Contains("couldn't renew its lease", error.Message, StringComparison.Ordinal);
        var files = fake.Requests.OfType<PutObjectRequest>().Where(p => p.Key.Contains("/files/", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(files);
        Assert.Equal(files.Count, files.Select(p => p.Key).Distinct().Count());
        Assert.Empty((await EventSnapshots.ListAsync(target, Ct)).Snapshots);
    }

    /// <summary>The system clock, whose wall time can jump on.</summary>
    private sealed class JumpClock : TimeProvider
    {
        private long _jumped;

        public void Jump(TimeSpan time) => Interlocked.Add(ref _jumped, time.Ticks);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _jumped));
    }

    [Theory]
    [InlineData(ConditionalWrites.Honored)]
    [InlineData(ConditionalWrites.Ignored)]
    [InlineData(ConditionalWrites.Refused)]
    public async Task A_destination_is_claimed_only_where_conditional_writes_hold(ConditionalWrites conditions)
    {
        var (s3, fake) = FakeS3.Create();
        fake.Conditions = conditions;
        using var target = new ObjectStorageSnapshotTarget(new S3SegmentArchive(s3, "bucket"), "bucket", "snaps");
        using var store = DuckDbEventStore.Open(Path.Combine(_folder, "store"));
        await store.AppendAsync([SnapshotStoreTests.Event(DateTimeOffset.UtcNow.AddDays(-1), "api", "one")], Ct);
        await store.SealAsync(Ct);

        if (conditions == ConditionalWrites.Honored)
        {
            var manifest = await EventSnapshots.CreateAsync(store, target, DateTimeOffset.UtcNow, "test", Ct);
            Assert.Equal(store.SnapshotStoreId, (await EventSnapshots.ReadOwnerAsync(target, Ct))!.StoreId);
            Assert.Equal([manifest.Id], (await EventSnapshots.ListAsync(target, Ct)).Snapshots.Select(s => s.Id));
            return;
        }

        // Ignored: the second conditional write of the owner file went through, so another server's could have too.
        var error = await Assert.ThrowsAsync<SnapshotException>(() => EventSnapshots.CreateAsync(store, target, DateTimeOffset.UtcNow, "test", Ct));
        Assert.Equal(SnapshotError.Unsupported, error.Error);
        Assert.Contains("conditional write", error.Message, StringComparison.Ordinal);

        // Ignored: the claim is left (no conditional delete to take it back with); refused: nothing was written.
        Assert.Equal(conditions == ConditionalWrites.Ignored ? 1 : 0, fake.Objects.Count);
        Assert.All(fake.Objects.Keys, k => Assert.EndsWith(EventSnapshots.OwnerKey, k, StringComparison.Ordinal));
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

    /// <summary>
    /// A fake object storage service: keeps objects (put, get, head, list, delete), answers multipart uploads, records
    /// each request, treats conditional writes as <see cref="Conditions"/> says, and fails as told.
    /// </summary>
    public class FakeS3 : DispatchProxy
    {
        private readonly Lock _gate = new();
        private readonly List<object> _requests = [];

        public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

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

        public ConditionalWrites Conditions { get; set; }

        public Func<UploadPartRequest, Exception?>? FailPart { get; set; }

        public Func<PutObjectRequest, Exception?>? FailPut { get; set; }

        /// <summary>
        /// Awaited before a part or a file is taken (with the request and its token): it may report progress through the
        /// request's <c>StreamTransferProgress</c>, as the client does while it sends, take its time, or stall.
        /// </summary>
        public Func<AmazonWebServiceRequest, CancellationToken, Task>? Transfer { get; set; }

        public Exception? AbortError { get; set; }

        /// <summary>Aborts answered only by cancellation: an unresponsive service.</summary>
        public bool StallAbort { get; set; }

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
                UploadPartRequest part => After(part, args, () => FailPart?.Invoke(part) is { } failed
                    ? Task.FromException<UploadPartResponse>(failed)
                    : Task.FromResult(new UploadPartResponse { ETag = $"\"etag-{Long(part.PartNumber)}\"" })),
                CompleteMultipartUploadRequest => Task.FromResult(new CompleteMultipartUploadResponse { ETag = "\"whole-3\"" }),
                AbortMultipartUploadRequest when StallAbort => Stall<AbortMultipartUploadResponse>((CancellationToken)args![1]!),
                AbortMultipartUploadRequest => AbortError is { } error
                    ? Task.FromException<AbortMultipartUploadResponse>(error)
                    : Task.FromResult(new AbortMultipartUploadResponse()),
                PutObjectRequest put => After(put, args, () => Put(put)),
                GetObjectRequest get => Objects.TryGetValue(get.Key, out var body)
                    ? Task.FromResult(new GetObjectResponse { ResponseStream = new MemoryStream(body) })
                    : Task.FromException<GetObjectResponse>(NotFound()),
                GetObjectMetadataRequest head => Objects.TryGetValue(head.Key, out var found)
                    ? Task.FromResult(new GetObjectMetadataResponse { ContentLength = found.Length })
                    : Task.FromException<GetObjectMetadataResponse>(NotFound()),
                ListObjectsV2Request list => Task.FromResult(new ListObjectsV2Response
                {
                    S3Objects =
                    [
                        .. Objects.Where(o => o.Key.StartsWith(list.Prefix ?? "", StringComparison.Ordinal))
                            .OrderBy(o => o.Key, StringComparer.Ordinal)
                            .Take(list.MaxKeys is > 0 and var max ? (int)max : int.MaxValue)
                            .Select(o => new S3Object { Key = o.Key, Size = o.Value.Length, LastModified = DateTime.UtcNow, ETag = $"\"{Convert.ToHexStringLower(MD5.HashData(o.Value))}\"" }),
                    ],
                    IsTruncated = false,
                }),
                DeleteObjectRequest delete => Task.FromResult(Delete(delete.Key)),
                _ => throw new NotSupportedException(targetMethod?.Name),
            };
        }

        private Task<PutObjectResponse> Put(PutObjectRequest put)
        {
            if (FailPut?.Invoke(put) is { } refused)
            {
                return Task.FromException<PutObjectResponse>(refused);
            }

            var body = File.ReadAllBytes(put.FilePath);
            lock (_gate)
            {
                if (put.IfNoneMatch == "*")
                {
                    switch (Conditions)
                    {
                        case ConditionalWrites.Refused:
                            return Task.FromException<PutObjectResponse>(new AmazonS3Exception("Not implemented.") { StatusCode = HttpStatusCode.NotImplemented, ErrorCode = "NotImplemented" });
                        case ConditionalWrites.Honored when Objects.ContainsKey(put.Key):
                            return Task.FromException<PutObjectResponse>(new AmazonS3Exception("At least one of the preconditions failed.") { StatusCode = HttpStatusCode.PreconditionFailed });
                    }
                }

                Objects[put.Key] = body;
            }

            return Task.FromResult(new PutObjectResponse { ETag = $"\"{Convert.ToHexStringLower(MD5.HashData(body))}\"" });
        }

        private DeleteObjectResponse Delete(string key)
        {
            Objects.TryRemove(key, out _);
            return new DeleteObjectResponse();
        }

        private async Task<T> After<T>(AmazonWebServiceRequest request, object?[]? args, Func<Task<T>> then)
        {
            if (Transfer is { } transfer)
            {
                await transfer(request, (CancellationToken)args![1]!);
            }

            return await then();
        }

        private static async Task<T> Stall<T>(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new UnreachableException();
        }

        private static AmazonS3Exception NotFound() => new("Not found.") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };
    }
}
