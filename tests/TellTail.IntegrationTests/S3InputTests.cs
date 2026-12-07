using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using DotNet.Testcontainers.Builders;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DotNet.Testcontainers.Containers;
using TellTail.Core.Cluster;
using TellTail.Data;
using TellTail.Data.Inputs;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Object storage inputs (<see cref="S3Inputs"/>) on a real server with a fake bucket: which objects are read and when,
/// progress across failures, what happens to read objects, API keys and leadership. No Docker.
/// </summary>
public sealed class S3InputTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeBucket _bucket = new();
    private readonly string _run = Guid.NewGuid().ToString("N");
    private TellTailFactory? _server;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task New_objects_are_read_once_and_a_changed_object_is_read_again()
    {
        _bucket.Put("app/a.json", Lines("a1", "a2"));
        _bucket.Put("app/b.json.gz", Gzip(Lines("b1", "b2")));
        _bucket.Put("app/b.txt", Encoding.UTF8.GetBytes($"plain {_run}\n"), contentEncoding: "gzip");
        _bucket.Put("app/folder/", []);
        _bucket.Put("other/x.json", Lines("outside"));
        var server = Start(Settings(("Properties:team", "ops"), ("Compression", "Auto")));

        // b.txt says gzip but isn't: given up, the rest read.
        var events = await WaitForEventsAsync(server, 4);
        Assert.Equal(["a1", "a2", "b1", "b2"], Messages(events));
        Assert.All(events, e => Assert.Equal("ops", e.Attributes["team"].GetString()));
        Assert.Contains(events, e => e.Attributes[LineParser.FilePathAttribute].GetString() == "s3://logs/app/b.json.gz");

        _bucket.Put("app/c.json", Lines("c1"));
        Assert.Equal(["a1", "a2", "b1", "b2", "c1"], Messages(await WaitForEventsAsync(server, 5)));

        _bucket.Put("app/a.json", Lines("a1", "a2", "a3"));
        Assert.Equal(["a1", "a1", "a2", "a2", "a3", "b1", "b2", "c1"], Messages(await WaitForEventsAsync(server, 8)));

        var objects = await ObjectsAsync(server);
        Assert.Equal(["app/a.json", "app/b.json.gz", "app/b.txt", "app/c.json"], objects.Select(o => o.Key));
        Assert.All(objects, o => Assert.True(o.Completed));
        Assert.Equal([false, false, true, false], objects.Select(o => o.Unreadable));
        Assert.Equal(3, objects[0].Lines);
    }

    [Fact]
    public async Task Starting_from_now_skips_what_the_bucket_already_holds()
    {
        _bucket.Put("app/old.json", Lines("old"), lastModified: DateTimeOffset.UtcNow.AddHours(-1));
        var server = Start(Settings(("StartFrom", "Now")));
        await PollsAsync(2);

        _bucket.Put("app/new.json", Lines("new"), lastModified: DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(["new"], Messages(await WaitForEventsAsync(server, 1)));

        using var scope = server.Services.CreateScope();
        var input = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().S3Inputs.SingleAsync(Ct);
        Assert.Equal(("archive", "logs", "app/"), (input.Name, input.Bucket, input.Prefix));
        Assert.NotNull(input.Since);
    }

    [Fact]
    public async Task An_object_cut_off_part_way_is_resumed_after_the_lines_already_stored()
    {
        // Two batches' worth; the first download breaks after the first batch was stored.
        var lines = Enumerable.Range(1, S3BucketReader.BatchLines + 1000).Select(i => $"line {i}").ToArray();
        var content = Lines(lines);
        _bucket.Put("app/big.json", content);
        _bucket.BreakFirstReadAfter = content.Length * 3 / 4;
        var server = Start(Settings());

        var events = await WaitForEventsAsync(server, lines.Length);
        Assert.Equal(lines.Length, events.Count);
        Assert.Equal(lines.Length, events.Select(e => e.Message).Distinct().Count());
        Assert.Equal(2, _bucket.Reads);
    }

    [Fact]
    public async Task Read_objects_are_deleted_but_unreadable_ones_are_kept()
    {
        _bucket.Put("app/good.json", Lines("good"));
        _bucket.Put("app/bad.gz", Encoding.UTF8.GetBytes("not gzip at all"));
        var server = Start(Settings(("AfterRead", "Delete")));

        Assert.Equal(["good"], Messages(await WaitForEventsAsync(server, 1)));
        await PollsAsync(2);
        Assert.Equal(["app/bad.gz"], _bucket.Keys);

        // The deleted object's row is gone; the unreadable one's stays (so it isn't read again).
        Assert.Equal(["app/bad.gz"], (await ObjectsAsync(server)).Select(o => o.Key));
    }

    [Fact]
    public async Task Read_objects_are_moved_out_of_the_prefix()
    {
        _bucket.Put("app/2026/a.json", Lines("moved"));
        var server = Start(Settings(("AfterRead", "Move"), ("MoveToPrefix", "done/")));

        Assert.Equal(["moved"], Messages(await WaitForEventsAsync(server, 1)));
        await Until(() => _bucket.Keys.SequenceEqual(["done/2026/a.json"]));
        await PollsAsync(1);
        Assert.Empty(await ObjectsAsync(server));
    }

    [Fact]
    public async Task Lines_that_cant_be_read_are_skipped()
    {
        var text = $"{{\"message\":\"ok {_run}\"}}\nnot json {_run}\n{{\"message\":\"{new string('x', 200)} {_run}\"}}\n";
        _bucket.Put("app/mixed.json", Encoding.UTF8.GetBytes(text));
        var server = Start(Settings(("MaxLineBytes", "100")));

        Assert.Equal(["ok"], Messages(await WaitForEventsAsync(server, 1)));
        Assert.Equal(3, Assert.Single(await ObjectsAsync(server)).Lines);
    }

    [Fact]
    public async Task Events_are_attributed_to_the_configured_api_key()
    {
        // The key is created by a first run of the server, then configured for the input.
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        string token;
        int keyId;
        await using (var setup = TellTailFactory.WithDataPath(dataPath))
        {
            var admin = setup.CreateAuthenticatedClient();
            var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = "archive", appliedProperties = new Dictionary<string, string> { ["tenant"] = "acme" } }, Ct);
            response.EnsureSuccessStatusCode();
            var created = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
            token = created.GetProperty("token").GetString()!;
            keyId = created.GetProperty("apiKey").GetProperty("id").GetInt32();
        }

        _bucket.Put("app/a.json", Lines("keyed"));
        var settings = Settings(("ApiKey", token));
        _server = TellTailFactory.WithDataPath(dataPath, settings, services: Services);
        try
        {
            _server.CreateAuthenticatedClient();
            var e = Assert.Single(await WaitForEventsAsync(_server, 1));
            Assert.Equal((uint)keyId, e.ApiKeyId);
            Assert.Equal("acme", e.Attributes["tenant"].GetString());
        }
        finally
        {
            await _server.DisposeAsync();
            _server = null;
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    [Fact]
    public async Task An_unknown_api_key_stores_nothing_and_degrades_health()
    {
        _bucket.Put("app/a.json", Lines("never"));
        var server = Start(Settings(("ApiKey", "tt_not_a_key")));

        var client = server.CreateClient();
        await Until(async () => await (await client.GetAsync("/health/ready", Ct)).Content.ReadAsStringAsync(Ct) == "Degraded");
        Assert.Empty(await WaitForEventsAsync(server, 0));
        var status = server.Services.GetRequiredService<InputStatuses>().Get("s3", "archive");
        Assert.Contains("not an active API key", status.LastError, StringComparison.Ordinal);
        Assert.Empty(await ObjectsAsync(server));
    }

    [Fact]
    public async Task Only_the_leader_reads_and_a_new_term_carries_on()
    {
        var leadership = new FakeLeadership();
        _bucket.Put("app/a.json", Lines("first"));
        var server = Start(Settings(), services => services.AddSingleton<ILeaderElection>(leadership));

        await PollsAsync(2);
        Assert.Equal(0, _bucket.Lists);

        leadership.Lead();
        Assert.Equal(["first"], Messages(await WaitForEventsAsync(server, 1)));

        leadership.Step_down();
        await PollsAsync(1);
        var lists = _bucket.Lists;
        _bucket.Put("app/b.json", Lines("second"));
        await PollsAsync(2);
        Assert.Equal(lists, _bucket.Lists);
        Assert.Equal(-1, server.Services.GetRequiredService<InputStatuses>().Get("s3", "archive").Backlog);

        leadership.Lead();
        Assert.Equal(["first", "second"], Messages(await WaitForEventsAsync(server, 2)));
    }

    private Dictionary<string, string> Settings(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string>
        {
            ["Ingest:S3:Buckets:0:Name"] = "archive",
            ["Ingest:S3:Buckets:0:Bucket"] = "logs",
            ["Ingest:S3:Buckets:0:Prefix"] = "app/",
            ["Ingest:S3:Buckets:0:Format"] = "Json",
            ["Ingest:S3:Buckets:0:StartFrom"] = "Beginning",
            ["Ingest:S3:Buckets:0:PollInterval"] = "00:00:01",
        };
        foreach (var (key, value) in extra)
        {
            settings[$"Ingest:S3:Buckets:0:{key}"] = value;
        }

        return settings;
    }

    private void Services(IServiceCollection services) => services.AddSingleton<IObjectStoreFactory>(_bucket);

    private TellTailFactory Start(Dictionary<string, string> settings, Action<IServiceCollection>? services = null)
    {
        _server = TellTailFactory.With(settings, s =>
        {
            Services(s);
            services?.Invoke(s);
        });
        _server.CreateAuthenticatedClient();
        return _server;
    }

    private byte[] Lines(params string[] messages) =>
        Encoding.UTF8.GetBytes(string.Concat(messages.Select(m => $"{{\"message\":\"{m} {_run}\"}}\n")));

    private static byte[] Gzip(byte[] content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest))
        {
            gzip.Write(content);
        }

        return output.ToArray();
    }

    private List<string> Messages(List<EventDto> events) =>
        [.. events.Select(e => e.Message.Replace($" {_run}", "", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    private static async Task<List<S3InputObject>> ObjectsAsync(TellTailFactory server)
    {
        using var scope = server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().S3InputObjects.AsNoTracking()
            .OrderBy(o => o.Key).ToListAsync(Ct);
    }

    /// <summary>Waits about <paramref name="polls"/> poll intervals (1 s each).</summary>
    private static Task PollsAsync(int polls) => Task.Delay(TimeSpan.FromSeconds(polls) + TimeSpan.FromMilliseconds(500), Ct);

    private async Task<List<EventDto>> WaitForEventsAsync(TellTailFactory server, int count)
    {
        var client = server.CreateAuthenticatedClient();
        var filter = Uri.EscapeDataString($"@Message ci_contains '{_run}'");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            var events = await AllAsync();
            if (events.Count >= count || DateTime.UtcNow > deadline)
            {
                // A moment more (over a poll), so an event stored twice would show up too.
                await Task.Delay(1500, Ct);
                return await AllAsync();
            }

            await Task.Delay(100, Ct);
        }

        async Task<List<EventDto>> AllAsync()
        {
            List<EventDto> all = [];
            string? next = null;
            do
            {
                var page = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=1000&filter={filter}{(next is null ? "" : $"&after={Uri.EscapeDataString(next)}")}", Ct))!;
                all.AddRange(page.Events);
                next = page.Next;
            }
            while (next is not null);

            return all;
        }
    }

    private static async Task Until(Func<bool> condition) => await Until(() => Task.FromResult(condition()));

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>One in-memory bucket; can break its first download part-way.</summary>
    private sealed class FakeBucket : IObjectStoreFactory, IObjectStore
    {
        private readonly ConcurrentDictionary<string, (byte[] Content, string ETag, DateTimeOffset LastModified, string? ContentEncoding)> _objects = new();
        private int _version;
        private int _lists;
        private int _reads;

        public int Lists => _lists;

        public int Reads => _reads;

        /// <summary>The first download throws after this many bytes.</summary>
        public int? BreakFirstReadAfter { get; set; }

        public List<string> Keys => [.. _objects.Keys.Order(StringComparer.Ordinal)];

        public void Put(string key, byte[] content, DateTimeOffset? lastModified = null, string? contentEncoding = null) =>
            _objects[key] = (content, $"\"etag-{Interlocked.Increment(ref _version)}\"", lastModified ?? DateTimeOffset.UtcNow, contentEncoding);

        public IObjectStore Create(S3BucketOptions options) => this;

        public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _lists);
            await Task.Yield();
            foreach (var (key, o) in _objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                yield return new StoredObject(key, o.ETag, o.Content.Length, o.LastModified);
            }
        }

        public Task<ObjectContent> OpenAsync(string key, string etag, CancellationToken cancellationToken)
        {
            if (!_objects.TryGetValue(key, out var o) || o.ETag != etag)
            {
                throw new ObjectGoneException(key);
            }

            Stream stream = new MemoryStream(o.Content);
            if (Interlocked.Increment(ref _reads) == 1 && BreakFirstReadAfter is { } after)
            {
                stream = new BreakingStream(stream, after);
            }

            return Task.FromResult(new ObjectContent(stream, o.ContentEncoding, null));
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            _objects.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task MoveAsync(string key, string destinationKey, CancellationToken cancellationToken)
        {
            if (_objects.TryRemove(key, out var o))
            {
                _objects[destinationKey] = o;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Throws (as a dropped connection would) once <c>after</c> bytes were read.</summary>
    private sealed class BreakingStream(Stream inner, int after) : Stream
    {
        private int _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read >= after)
            {
                throw new IOException("The connection was reset.");
            }

            var read = inner.Read(buffer, offset, Math.Min(count, after - _read));
            _read += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Leadership the test hands out and takes back.</summary>
    private sealed class FakeLeadership : ILeaderElection
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource<CancellationToken> _term = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? _current;

        public async ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken)
        {
            Task<CancellationToken> term;
            lock (_lock)
            {
                term = _term.Task;
            }

            return await term.WaitAsync(cancellationToken);
        }

        public void Lead()
        {
            lock (_lock)
            {
                _current = new CancellationTokenSource();
                _term.TrySetResult(_current.Token);
            }
        }

        public void Step_down()
        {
            lock (_lock)
            {
                _term = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _current?.Cancel();
            }
        }
    }
}

/// <summary>
/// An object storage input against MinIO with the AWS SDK client (<see cref="AwsObjectStoreFactory"/>): plain and gzip
/// objects are read and then moved. Skipped without Docker.
/// </summary>
public sealed class S3MinioTests : IAsyncDisposable
{
    private const string Bucket = "telltail-logs";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string AccessKey = "telltail";
    private const string SecretKey = "telltail-minio-secret";

    private IContainer? _minio;
    private TellTailFactory? _server;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (_minio is not null)
        {
            await _minio.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Plain_and_gzip_objects_are_read_from_minio_and_moved()
    {
        try
        {
            // Ready once its health endpoint answers (not merely once the port is open).
            _minio = new ContainerBuilder("minio/minio:RELEASE.2023-01-31T02-24-19Z")
                .WithCommand("server", "/data")
                .WithEnvironment("MINIO_ROOT_USER", AccessKey)
                .WithEnvironment("MINIO_ROOT_PASSWORD", SecretKey)
                .WithPortBinding(9000, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9000).ForPath("/minio/health/ready")))
                .Build();
            await _minio.StartAsync(Ct);
        }
        catch (DockerUnavailableException)
        {
            Assert.Skip("Docker is not available.");
        }

        var url = $"http://{_minio.Hostname}:{_minio.GetMappedPublicPort(9000)}";
        using var s3 = new AmazonS3Client(
            new BasicAWSCredentials(AccessKey, SecretKey),
            new AmazonS3Config { ServiceURL = url, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });

        // The container reports ready once its port answers; retry until the bucket can be made.
        await Until(async () =>
        {
            try
            {
                await s3.PutBucketAsync(Bucket, Ct);
                return true;
            }
            catch (AmazonServiceException ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou")
            {
                return true;
            }
            catch (Exception ex) when (ex is AmazonServiceException or HttpRequestException or IOException)
            {
                return false;
            }
        });

        var run = Guid.NewGuid().ToString("N");
        await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "app/plain.log", ContentBody = $"2026-12-07T10:00:00Z ERROR plain {run}\nINFO second {run}\n" }, Ct);
        using (var gz = new MemoryStream())
        {
            using (var gzip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write(Encoding.UTF8.GetBytes($"WARN zipped {run}\n"));
            }

            gz.Position = 0;
            await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "app/zipped.log.gz", InputStream = gz }, Ct);
        }

        _server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:S3:Buckets:0:Name"] = "minio",
            ["Ingest:S3:Buckets:0:Bucket"] = Bucket,
            ["Ingest:S3:Buckets:0:Prefix"] = "app/",
            ["Ingest:S3:Buckets:0:ServiceUrl"] = url,
            ["Ingest:S3:Buckets:0:ForcePathStyle"] = "true",
            ["Ingest:S3:Buckets:0:AccessKeyId"] = AccessKey,
            ["Ingest:S3:Buckets:0:SecretAccessKey"] = SecretKey,
            ["Ingest:S3:Buckets:0:Format"] = "Text",
            ["Ingest:S3:Buckets:0:StartFrom"] = "Beginning",
            ["Ingest:S3:Buckets:0:PollInterval"] = "00:00:01",
            ["Ingest:S3:Buckets:0:AfterRead"] = "Move",
            ["Ingest:S3:Buckets:0:MoveToPrefix"] = "done/",
        });
        var client = _server.CreateAuthenticatedClient();
        var filter = Uri.EscapeDataString($"@Message ci_contains '{run}'");
        List<EventDto> events = [];
        await Until(async () =>
        {
            events = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={filter}", Ct))!.Events;
            return events.Count >= 3;
        });

        Assert.Equal(3, events.Count);
        Assert.Contains(events, e => e.Message == $"2026-12-07T10:00:00Z ERROR plain {run}" && e.Level == "Error");
        Assert.Contains(events, e => e.Message == $"WARN zipped {run}" && e.Level == "Warning");
        await Until(async () =>
        {
            var keys = (await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket }, Ct)).S3Objects?.Select(o => o.Key).Order().ToList() ?? [];
            return keys.SequenceEqual(["done/plain.log", "done/zipped.log.gz"]);
        });
    }

    private static async Task Until(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(250, Ct);
        }
    }
}
