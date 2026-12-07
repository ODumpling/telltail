using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Core.Cluster;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Inputs;

namespace TellTail.Server;

public static class S3Ingest
{
    /// <summary>Registers the object storage inputs (<see cref="S3InputOptions"/>); none run unless configured.</summary>
    public static IHostApplicationBuilder AddS3Ingest(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<S3InputOptions>()
            .BindConfiguration(S3InputOptions.SectionName)
            .Configure<IConfiguration>((options, configuration) => options.Buckets = InputValidation.Bind<S3BucketOptions>(
                configuration, $"{S3InputOptions.SectionName}:Buckets", (input, key) => input.Key = key))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<S3InputOptions>, S3InputOptionsValidator>();
        builder.Services.AddSingleton<IObjectStoreFactory, AwsObjectStoreFactory>();
        builder.Services.AddSingleton<S3Inputs>();
        // Registered after the batch writer, so it stops (and stops reading) before the writer drains the queue.
        builder.Services.AddHostedService(sp => sp.GetRequiredService<S3Inputs>());
        return builder;
    }
}

/// <summary>
/// The configured object storage inputs (<see cref="S3InputOptions"/>), one <see cref="S3BucketReader"/> each, run by the
/// leader only (<see cref="ILeaderElection"/>): two nodes reading one bucket would store its objects twice. A new leader
/// carries on from the progress the last one saved.
/// </summary>
internal sealed partial class S3Inputs(
    IOptions<S3InputOptions> options,
    IObjectStoreFactory stores,
    IInputSink sink,
    IServiceScopeFactory scopes,
    ILeaderElection leadership,
    IngestMetrics metrics,
    InputStatuses statuses,
    TimeProvider time,
    ILoggerFactory loggers) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Buckets.Count == 0 ? Task.CompletedTask : leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken);

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        var readers = options.Value.Buckets.Select(o => new S3BucketReader(
            o, stores, sink, scopes, metrics.S3, statuses.Get("s3", o.Name!), time, loggers.CreateLogger<S3BucketReader>())).ToList();
        try
        {
            await Task.WhenAll(readers.Select(r => Task.Run(() => r.RunAsync(cancellationToken), CancellationToken.None)));
        }
        finally
        {
            foreach (var input in options.Value.Buckets)
            {
                statuses.Get("s3", input.Name!).Idle();
            }
        }
    }
}

/// <summary>An object a listing found.</summary>
internal sealed record StoredObject(string Key, string ETag, long Size, DateTimeOffset LastModified);

/// <summary>An object being read; disposing it ends the download.</summary>
internal sealed class ObjectContent(Stream stream, string? contentEncoding, string? contentType, IDisposable? owner = null) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;

    public string? ContentEncoding { get; } = contentEncoding;

    public string? ContentType { get; } = contentType;

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        owner?.Dispose();
    }
}

/// <summary>The object changed (a new ETag) or was deleted since it was listed: the next poll sees what's there now.</summary>
internal sealed class ObjectGoneException(string key) : Exception($"The object {key} changed or was deleted since it was listed.");

/// <summary>One bucket of an S3-compatible service (a seam: the tests use a fake one).</summary>
internal interface IObjectStore : IDisposable
{
    /// <summary>The objects under <paramref name="prefix"/>, in key order.</summary>
    IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>Opens the object as it is at <paramref name="etag"/>; throws <see cref="ObjectGoneException"/> when it isn't any more.</summary>
    Task<ObjectContent> OpenAsync(string key, string etag, CancellationToken cancellationToken);

    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>Copies the object to <paramref name="destinationKey"/>, then deletes it.</summary>
    Task MoveAsync(string key, string destinationKey, CancellationToken cancellationToken);
}

internal interface IObjectStoreFactory
{
    IObjectStore Create(S3BucketOptions options);
}

/// <summary>
/// Reads one input's bucket while this node leads: every <see cref="S3BucketOptions.PollInterval"/> it lists the objects
/// under the prefix, and reads those not read yet (oldest first), line by line, storing them in batches
/// (<see cref="IInputSink"/>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Progress is saved in the metadata store (<see cref="S3InputObject"/>): after each stored batch, the lines
/// stored so far; after the last, that the object is done. An object is read again only when it changes (a new ETag).
/// Stopped part-way (a restart, a new leader), it is read again from its start but the lines already stored are skipped,
/// so at most the batch being stored when it stopped is stored twice.</item>
/// <item>Objects are streamed (gzip decompressed on the fly) a line at a time, never held whole.</item>
/// <item>A failure (listing, reading, storing) ends the poll; the next one tries again. An object that can't be
/// decompressed is given up (counted, logged; what was read of it before is kept) until it changes.</item>
/// <item>Rows of objects no longer listed are deleted, so the store holds about one row per object under the prefix;
/// listing every object each poll, its cost grows with them too: keep the prefix small (a lifecycle rule, or
/// <see cref="S3BucketOptions.AfterRead"/>).</item>
/// <item>The input starts over (<see cref="S3BucketOptions.StartFrom"/> applies again, every object is read again) when
/// its bucket, prefix or service URL changes.</item>
/// </list>
/// </remarks>
internal sealed partial class S3BucketReader(
    S3BucketOptions options,
    IObjectStoreFactory stores,
    IInputSink sink,
    IServiceScopeFactory scopes,
    S3InputMetrics metrics,
    InputStatus status,
    TimeProvider time,
    ILogger<S3BucketReader> logger)
{
    /// <summary>A batch is stored (and the progress saved) after this many lines...</summary>
    internal const int BatchLines = 5000;

    /// <summary>...or once its lines take this many bytes.</summary>
    internal const long BatchBytes = 16 * 1024 * 1024;

    private readonly string _name = options.Name!;
    private readonly List<(string Name, JsonElement Value)> _properties = InputPayloads.Properties(options.Properties);
    private State? _state;

    /// <summary>The input's saved state: when it starts from, and the objects read or part-way read.</summary>
    private sealed record State(DateTimeOffset? Since, Dictionary<string, S3InputObject> Objects);

    /// <summary>Polls until <paramref name="cancellationToken"/> fires (the leadership term ends, or the server stops).</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        LogStarted(_name, options.Bucket!, options.PrefixOrEmpty);
        IObjectStore? store = null;
        try
        {
            while (true)
            {
                try
                {
                    store ??= stores.Create(options);
                    await PollAsync(store, cancellationToken);
                    status.Succeeded(time.GetUtcNow());
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    status.Failed(time.GetUtcNow(), ex.Message);
                    LogPollFailed(ex, _name, options.PollInterval);
                    _state = null;
                }

                await Task.Delay(options.PollInterval, time, cancellationToken);
            }
        }
        finally
        {
            store?.Dispose();
        }
    }

    /// <summary>One poll: lists the objects, reads the new ones.</summary>
    internal async Task PollAsync(IObjectStore store, CancellationToken cancellationToken)
    {
        var state = _state ??= await LoadAsync(cancellationToken);
        var pending = new List<StoredObject>();
        var done = new List<StoredObject>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await foreach (var item in store.ListAsync(options.PrefixOrEmpty, cancellationToken))
            {
                // A "folder" (an empty object named like one) holds no lines.
                if (item.Key.EndsWith('/') || item.Key.Length > S3InputObject.MaxKeyLength)
                {
                    continue;
                }

                listed.Add(item.Key);
                if (state.Objects.TryGetValue(item.Key, out var read) && read.ETag == item.ETag && read.Completed)
                {
                    done.Add(item);
                }
                else if (state.Since is not { } since || item.LastModified >= since)
                {
                    pending.Add(item);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            metrics.Failed(_name, "list");
            throw new S3PollException($"Listing the bucket failed: {ex.Message}", ex);
        }

        await ForgetUnlistedAsync(state, listed, cancellationToken);

        // Read before (a delete or move that failed last time is tried again).
        if (options.AfterRead != S3AfterRead.Keep)
        {
            foreach (var item in done.Where(o => !state.Objects[o.Key].Unreadable))
            {
                await AfterReadAsync(store, state, item.Key, cancellationToken);
            }
        }

        status.Backlog = pending.Count;
        foreach (var item in pending.OrderBy(o => o.LastModified).ThenBy(o => o.Key, StringComparer.Ordinal))
        {
            await ReadAsync(store, state, item, cancellationToken);
            status.Backlog--;
        }
    }

    /// <summary>Reads one object, from its first line not yet stored.</summary>
    private async Task ReadAsync(IObjectStore store, State state, StoredObject item, CancellationToken cancellationToken)
    {
        var skip = state.Objects.TryGetValue(item.Key, out var read) && read.ETag == item.ETag ? read.Lines : 0;
        ObjectContent content;
        try
        {
            content = await store.OpenAsync(item.Key, item.ETag, cancellationToken);
        }
        catch (ObjectGoneException)
        {
            return;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            metrics.Failed(_name, "read");
            throw new S3PollException($"Reading {item.Key} failed: {ex.Message}", ex);
        }

        await using (content)
        {
            var path = $"s3://{options.Bucket}/{item.Key}";
            var gzip = options.Compression == S3Compression.Gzip || (options.Compression == S3Compression.Auto && IsGzip(item.Key, content));
            Stream stream = gzip ? new GZipStream(content.Stream, CompressionMode.Decompress, leaveOpen: true) : content.Stream;
            await using var reader = new BoundedLineReader(stream, options.MaxLineBytes);
            var batch = new List<LogEvent>();
            long lines = 0, stored = skip, bytes = 0;
            int malformed = 0, tooLong = 0;
            var gaveUp = false;
            try
            {
                while (true)
                {
                    (string Text, bool Truncated)? line;
                    try
                    {
                        line = await reader.ReadLineAsync(cancellationToken);
                    }
                    catch (InvalidDataException ex)
                    {
                        // Not gzip after all, or corrupt: reading it again won't help.
                        metrics.GaveUp(_name);
                        LogUnreadable(ex, _name, item.Key);
                        gaveUp = true;
                        break;
                    }

                    if (line is not { } l)
                    {
                        break;
                    }

                    lines++;
                    if (lines <= skip)
                    {
                        continue;
                    }

                    bytes += l.Text.Length;
                    if (!string.IsNullOrWhiteSpace(l.Text))
                    {
                        if (l.Truncated && options.Format != InputFormat.Text)
                        {
                            tooLong++;
                        }
                        else if (InputPayloads.DecodeLine(l.Text, options.Format, time.GetUtcNow()) is { } e)
                        {
                            batch.Add(Describe(e, path, l.Truncated));
                        }
                        else
                        {
                            malformed++;
                        }
                    }

                    if (lines - stored >= BatchLines || bytes * 2 >= BatchBytes)
                    {
                        await StoreAsync(state, item, batch, lines, completed: false, unreadable: false, cancellationToken);
                        stored = lines;
                        bytes = 0;
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not S3PollException)
            {
                metrics.Failed(_name, "read");
                throw new S3PollException($"Reading {item.Key} failed: {ex.Message}", ex);
            }
            finally
            {
                metrics.Malformed(_name, malformed, "invalid");
                metrics.Malformed(_name, tooLong, "too_long");
            }

            await StoreAsync(state, item, batch, Math.Max(lines, skip), completed: true, gaveUp, cancellationToken);
            if (gaveUp)
            {
                return;
            }

            metrics.Read(_name, item.Size);
        }

        if (options.AfterRead != S3AfterRead.Keep)
        {
            await AfterReadAsync(store, state, item.Key, cancellationToken);
        }
    }

    /// <summary>The event with the configured properties, where it was read from and, for a cut line, <c>log.truncated</c>.</summary>
    private LogEvent Describe(LogEvent e, string path, bool truncated)
    {
        var attributes = new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal)
        {
            [LineParser.FilePathAttribute] = JsonSerializer.SerializeToElement(path),
        };
        if (truncated)
        {
            attributes[LineParser.TruncatedAttribute] = JsonSerializer.SerializeToElement(true);
        }

        foreach (var (name, value) in _properties)
        {
            attributes[name] = value;
        }

        return e with { Attributes = attributes };
    }

    private static bool IsGzip(string key, ObjectContent content) =>
        key.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
        || (content.ContentEncoding?.Contains("gzip", StringComparison.OrdinalIgnoreCase) ?? false)
        || content.ContentType?.Trim() is { } type && (type.StartsWith("application/gzip", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("application/x-gzip", StringComparison.OrdinalIgnoreCase));

    /// <summary>Stores <paramref name="batch"/> (then empties it), then saves that the object's first <paramref name="lines"/> are stored.</summary>
    private async Task StoreAsync(State state, StoredObject item, List<LogEvent> batch, long lines, bool completed, bool unreadable, CancellationToken cancellationToken)
    {
        try
        {
            await sink.StoreAsync(batch.ToList(), options.ApiKey, null, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            metrics.Failed(_name, "store");
            throw new S3PollException(ex is InputKeyException ? ex.Message : $"Storing lines of {item.Key} failed: {ex.Message}", ex);
        }

        metrics.Stored(_name, batch.Count);
        batch.Clear();
        var at = time.GetUtcNow();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var row = await db.S3InputObjects.FindAsync([_name, item.Key], cancellationToken);
            if (row is null)
            {
                row = new S3InputObject { Input = _name, Key = item.Key, ETag = item.ETag };
                db.S3InputObjects.Add(row);
            }

            row.ETag = item.ETag;
            row.Lines = lines;
            row.Completed = completed;
            row.Unreadable = unreadable;
            row.UpdatedAt = at;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new S3PollException($"Saving the progress of {item.Key} failed: {ex.Message}", ex);
        }

        state.Objects[item.Key] = new S3InputObject { Input = _name, Key = item.Key, ETag = item.ETag, Lines = lines, Completed = completed, Unreadable = unreadable, UpdatedAt = at };
    }

    /// <summary>Deletes or moves a read object (<see cref="S3BucketOptions.AfterRead"/>), then forgets it.</summary>
    private async Task AfterReadAsync(IObjectStore store, State state, string key, CancellationToken cancellationToken)
    {
        try
        {
            if (options.AfterRead == S3AfterRead.Delete)
            {
                await store.DeleteAsync(key, cancellationToken);
            }
            else
            {
                await store.MoveAsync(key, options.MoveToPrefix + key[options.PrefixOrEmpty.Length..], cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Kept as read: tried again next poll.
            metrics.Failed(_name, "read");
            LogAfterReadFailed(ex, _name, options.AfterRead, key);
            return;
        }

        await ForgetAsync(state, [key], cancellationToken);
    }

    /// <summary>Deletes the rows of objects not in <paramref name="keep"/> (gone from the bucket).</summary>
    private Task ForgetUnlistedAsync(State state, HashSet<string> keep, CancellationToken cancellationToken) =>
        ForgetAsync(state, [.. state.Objects.Keys.Where(k => !keep.Contains(k))], cancellationToken);

    private async Task ForgetAsync(State state, IReadOnlyList<string> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        foreach (var chunk in keys.Chunk(500))
        {
            await db.S3InputObjects.Where(o => o.Input == _name && chunk.Contains(o.Key)).ExecuteDeleteAsync(cancellationToken);
        }

        foreach (var key in keys)
        {
            state.Objects.Remove(key);
        }
    }

    /// <summary>The saved state; a new input, or one whose bucket, prefix or service URL changed, starts (over) here.</summary>
    private async Task<State> LoadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var input = await db.S3Inputs.FindAsync([_name], cancellationToken);
        if (input is null || input.Bucket != options.Bucket || input.Prefix != options.PrefixOrEmpty || input.Endpoint != options.Endpoint)
        {
            if (input is not null)
            {
                LogStartingOver(_name);
                await db.S3InputObjects.Where(o => o.Input == _name).ExecuteDeleteAsync(cancellationToken);
                db.S3Inputs.Remove(input);
                await db.SaveChangesAsync(cancellationToken);
            }

            var now = time.GetUtcNow();
            input = new S3InputState
            {
                Name = _name,
                Bucket = options.Bucket!,
                Prefix = options.PrefixOrEmpty,
                Endpoint = options.Endpoint,
                // Whole seconds: services keep LastModified to the second, so an object written just after this is never earlier.
                Since = options.StartFrom == S3StartFrom.Now ? now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)) : null,
                CreatedAt = now,
            };
            db.S3Inputs.Add(input);
            await db.SaveChangesAsync(cancellationToken);
        }

        var objects = await db.S3InputObjects.AsNoTracking().Where(o => o.Input == _name).ToDictionaryAsync(o => o.Key, StringComparer.Ordinal, cancellationToken);
        return new State(input.Since, objects);
    }

    [LoggerMessage(LogLevel.Information, "Object storage input {Name} reading bucket {Bucket}, prefix '{Prefix}' (this node leads)")]
    private partial void LogStarted(string name, string bucket, string prefix);

    [LoggerMessage(LogLevel.Information, "Object storage input {Name}: its bucket, prefix or service URL changed; starting over")]
    private partial void LogStartingOver(string name);

    [LoggerMessage(LogLevel.Error, "Object storage input {Name}: the poll failed; trying again in {PollInterval}")]
    private partial void LogPollFailed(Exception exception, string name, TimeSpan pollInterval);

    [LoggerMessage(LogLevel.Warning, "Object storage input {Name}: {Key} can't be read (not gzip, or corrupt); skipped until it changes")]
    private partial void LogUnreadable(Exception exception, string name, string key);

    [LoggerMessage(LogLevel.Warning, "Object storage input {Name}: {AfterRead} of {Key} failed; trying again next poll")]
    private partial void LogAfterReadFailed(Exception exception, string name, S3AfterRead afterRead, string key);
}

/// <summary>The <see cref="IObjectStore"/> of the AWS SDK: AWS S3, or another S3-compatible service at a service URL.</summary>
internal sealed class AwsObjectStoreFactory : IObjectStoreFactory
{
    public IObjectStore Create(S3BucketOptions options)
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
            config.ServiceURL = options.Endpoint;
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(options.Region) ? "us-east-1" : options.Region.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region.Trim());
        }

        var client = string.IsNullOrEmpty(options.AccessKeyId)
            ? new AmazonS3Client(config)
            : new AmazonS3Client(new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey), config);
        return new Store(client, options.Bucket!.Trim());
    }

    private sealed class Store(AmazonS3Client client, string bucket) : IObjectStore
    {
        public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string? token = null;
            do
            {
                var response = await client.ListObjectsV2Async(
                    new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, ContinuationToken = token }, cancellationToken);
                foreach (var item in response.S3Objects ?? [])
                {
                    yield return new StoredObject(item.Key, item.ETag ?? "", item.Size ?? 0, Utc(item.LastModified));
                }

                token = response.IsTruncated == true ? response.NextContinuationToken : null;
            }
            while (token is not null);
        }

        public async Task<ObjectContent> OpenAsync(string key, string etag, CancellationToken cancellationToken)
        {
            GetObjectResponse response;
            try
            {
                response = await client.GetObjectAsync(
                    new GetObjectRequest { BucketName = bucket, Key = key, EtagToMatch = string.IsNullOrEmpty(etag) ? null : etag }, cancellationToken);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
            {
                throw new ObjectGoneException(key);
            }

            return new ObjectContent(response.ResponseStream, response.Headers.ContentEncoding, response.Headers.ContentType, response);
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
            client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = key }, cancellationToken);

        public async Task MoveAsync(string key, string destinationKey, CancellationToken cancellationToken)
        {
            await client.CopyObjectAsync(
                new CopyObjectRequest { SourceBucket = bucket, SourceKey = key, DestinationBucket = bucket, DestinationKey = destinationKey }, cancellationToken);
            await DeleteAsync(key, cancellationToken);
        }

        public void Dispose() => client.Dispose();

        private static DateTimeOffset Utc(DateTime? time) => time switch
        {
            null => DateTimeOffset.MinValue,
            { Kind: DateTimeKind.Unspecified } t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)),
            { } t => new DateTimeOffset(t.ToUniversalTime()),
        };
    }
}

/// <summary>Why a poll of an object storage input ended (the message says what failed).</summary>
internal sealed class S3PollException(string message, Exception? inner = null) : Exception(message, inner);
