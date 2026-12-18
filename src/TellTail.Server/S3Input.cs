using System.Globalization;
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
using TellTail.Core;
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
    FailureText failures,
    TimeProvider time,
    ILoggerFactory loggers) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Buckets.Count == 0 ? Task.CompletedTask : leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken);

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        var readers = options.Value.Buckets.Select(o => new S3BucketReader(
            o, stores, sink, scopes, metrics.S3, statuses.Get("s3", o.Name!), failures, time, loggers.CreateLogger<S3BucketReader>())).ToList();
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

/// <summary>An object being read, from byte <see cref="Start"/>; disposing it ends the download.</summary>
internal sealed class ObjectContent(Stream stream, string? contentEncoding, string? contentType, long start = 0, IDisposable? owner = null) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;

    public string? ContentEncoding { get; } = contentEncoding;

    public string? ContentType { get; } = contentType;

    /// <summary>Where in the object <see cref="Stream"/> starts: the range asked for, or 0 when the service sent all of it.</summary>
    public long Start { get; } = start;

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync();
        owner?.Dispose();
    }
}

/// <summary>The object changed (a new ETag) or was deleted since it was listed: the next poll sees what's there now.</summary>
internal sealed class ObjectGoneException(string key) : Exception($"The object {key} changed or was deleted since it was listed.");

/// <summary>
/// Downloading the object was refused in a way trying again won't fix until it changes: access denied (a KMS key the
/// input may not use, say) or archived (Glacier: <c>InvalidObjectState</c>). Not found, the object is gone
/// (<see cref="ObjectGoneException"/>).
/// </summary>
internal sealed class ObjectUnreadableException(string key, string reason, Exception? inner = null) : Exception($"{key} can't be downloaded: {reason}", inner);

/// <summary>One bucket of an S3-compatible service (a seam: the tests use a fake one).</summary>
internal interface IObjectStore : IDisposable
{
    /// <summary>The objects under <paramref name="prefix"/>, in key order.</summary>
    IAsyncEnumerable<StoredObject> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>The service's own time (the <c>Date</c> of a listing under <paramref name="prefix"/>), or null when it gives none.</summary>
    Task<DateTimeOffset?> ServiceTimeAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Opens the object as it is at <paramref name="etag"/>, from byte <paramref name="offset"/> (a range request; a
    /// service may send all of it anyway: see <see cref="ObjectContent.Start"/>). Throws <see cref="ObjectGoneException"/>
    /// when it isn't at that ETag any more, <see cref="ObjectUnreadableException"/> when it can't be downloaded at all.
    /// </summary>
    Task<ObjectContent> OpenAsync(string key, string etag, long offset, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the object, only as it is at <paramref name="etag"/> where the service takes conditional deletes (throwing
    /// <see cref="ObjectGoneException"/> when it changed); elsewhere whatever it is now.
    /// </summary>
    Task DeleteAsync(string key, string etag, CancellationToken cancellationToken);

    /// <summary>Copies the object, as it is at <paramref name="etag"/>, to <paramref name="destinationKey"/>, then deletes it (<see cref="DeleteAsync"/>).</summary>
    Task MoveAsync(string key, string etag, string destinationKey, CancellationToken cancellationToken);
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
/// stored so far (and, read uncompressed, the bytes up to them); after the last, that the object is done. An object is read
/// again only when it changes (a new ETag). Stopped part-way (a restart, a new leader), an uncompressed object is
/// downloaded again from the end of its last stored line (a range request), a compressed one from its start with the lines
/// already stored skipped, so at most the batch being stored when it stopped is stored twice. At the end of a leadership
/// term (the server stopping, too), the batch being stored gets up to <see cref="DrainTimeout"/> to be stored and its
/// progress saved.</item>
/// <item>Objects are streamed (gzip decompressed on the fly) a line at a time, never held whole, and read up to
/// <see cref="S3BucketOptions.MaxObjectBytes"/> (decompressed).</item>
/// <item>An object that can't be downloaded or read is skipped, the next ones read: the failure is saved on its row and it
/// is tried again after a back-off (a poll interval, doubling to an hour); after <see cref="MaxFailures"/> failures in a
/// row, or at once when trying again won't help (access denied, archived; not gzip, corrupt; over
/// <see cref="S3BucketOptions.MaxObjectBytes"/>), it is given up as unreadable (counted, logged; what was read of it
/// before is kept) until it changes. Progress (a batch stored) starts the failures in a row over. One deleted or written
/// again since it was listed is passed over quietly (the next poll lists what is there now). Only a failure to list the
/// bucket, store events (the API key too) or save progress ends the poll; the next one tries again.</item>
/// <item>Health (<see cref="InputStatus"/>) shows a failed poll until one succeeds; an object that failed, waits to be
/// tried again or whose delete or move failed, for that poll; and an object given up, for that poll and then until another is
/// read to its end.</item>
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
    FailureText failures,
    TimeProvider time,
    ILogger<S3BucketReader> logger)
{
    /// <summary>A batch is stored (and the progress saved) once it has this many events...</summary>
    internal const int BatchLines = 5000;

    /// <summary>...or once the lines read since the last one take this many bytes (blank lines don't count).</summary>
    internal const long BatchBytes = 16 * 1024 * 1024;

    /// <summary>Failures in a row after which an object is given up as unreadable (until it changes).</summary>
    internal const int MaxFailures = 5;

    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    /// <summary>
    /// The largest object a copy (<c>CopyObject</c>) takes, so <c>AfterRead=Move</c> can move: a larger one is read and
    /// left where it is (multipart copies aren't made).
    /// </summary>
    internal const long MaxMoveBytes = 5L * 1024 * 1024 * 1024;

    /// <summary><c>StartFrom=Now</c> without the service's time: the server's, less this, so a server clock ahead of the service's skips nothing new.</summary>
    internal static readonly TimeSpan ClockMargin = TimeSpan.FromMinutes(5);

    /// <summary>At the end of a term, how long the batch being stored may take before it is given up (and stored again by the next leader).</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private readonly string _name = options.Name!;
    private readonly List<(string Name, JsonElement Value)> _properties = InputPayloads.Properties(options.Properties);
    private State? _state;

    /// <summary>
    /// For the health check: an object that failed, is waiting to be tried again, or whose delete or move failed, in this
    /// poll.
    /// </summary>
    private string? _objectError;

    /// <summary>For the health check: the last object given up, until an object is next read to its end.</summary>
    private string? _gaveUp;

    /// <summary>
    /// Whether <see cref="_gaveUp"/> was set from the saved progress: once a term, by its first poll that lists the bucket,
    /// so a restart or a new leader is still degraded by an object given up before it (and once cleared, it stays so).
    /// </summary>
    private bool _gaveUpRestored;

    /// <summary>The input's saved state: when it starts from, and the objects read, part-way read or failing.</summary>
    private sealed record State(DateTimeOffset? Since, Dictionary<string, S3InputObject> Objects);

    /// <summary>Polls until <paramref name="cancellationToken"/> fires (the leadership term ends, or the server stops).</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        LogStarted(_name, options.Bucket!, options.PrefixOrEmpty);
        IObjectStore? store = null;

        // A batch being stored when the term ends gets DrainTimeout to be stored and its progress saved.
        using var storing = new CancellationTokenSource();
        using var drain = cancellationToken.Register(() => storing.CancelAfter(DrainTimeout));
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    store ??= stores.Create(options);
                    _objectError = null;
                    await PollAsync(store, cancellationToken, storing.Token);
                    if ((_objectError ?? _gaveUp) is { } error)
                    {
                        status.Failed(time.GetUtcNow(), error);
                    }
                    else
                    {
                        status.Succeeded(time.GetUtcNow());
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    status.Failed(time.GetUtcNow(), ex is S3PollException ? ex.Message : failures.Of(ex));
                    LogPollFailed(ex, _name, options.PollInterval);
                    _state = null;
                }

                await Task.Delay(options.PollInterval, time, cancellationToken);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The term ended (what was being stored, stored or not, is in the saved progress).
        }
        finally
        {
            store?.Dispose();
        }
    }

    /// <summary>One poll: lists the objects, reads the new ones.</summary>
    /// <param name="storeToken">Cancels a batch's store and progress save: <see cref="DrainTimeout"/> after <paramref name="cancellationToken"/>.</param>
    internal async Task PollAsync(IObjectStore store, CancellationToken cancellationToken, CancellationToken storeToken)
    {
        var state = _state ??= await LoadAsync(store, cancellationToken);
        var pending = new List<StoredObject>();
        var done = new List<StoredObject>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        var waiting = 0;
        var now = time.GetUtcNow();
        S3InputObject? lastGivenUp = null;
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
                var read = state.Objects.GetValueOrDefault(item.Key) is { } r && r.ETag == item.ETag ? r : null;
                if (read is { Completed: true })
                {
                    done.Add(item);
                    if (read.Unreadable && (lastGivenUp is null || read.UpdatedAt > lastGivenUp.UpdatedAt))
                    {
                        lastGivenUp = read;
                    }
                }
                else if (read?.RetryAt is { } retryAt && retryAt > now)
                {
                    waiting++;
                    _objectError ??= $"{read.Error} Trying it again from {retryAt:O}.";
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

        if (!_gaveUpRestored)
        {
            _gaveUpRestored = true;
            if (lastGivenUp is { } given)
            {
                // Saved as the give-up said it, with the key (a download's failure) or without (a corrupt or too large object).
                var error = given.Error ?? "Can't be read.";
                _gaveUp ??= $"{(error.Contains(given.Key, StringComparison.Ordinal) ? error : $"{given.Key}: {error}")} Given up until it changes.";
            }
        }

        await ForgetUnlistedAsync(state, listed, cancellationToken);

        // Read before (a delete or move that failed last time is tried again).
        if (options.AfterRead != S3AfterRead.Keep)
        {
            foreach (var item in done.Where(o => !state.Objects[o.Key].Unreadable))
            {
                await AfterReadAsync(store, state, item, justRead: false, cancellationToken);
            }
        }

        status.Backlog = pending.Count + waiting;
        foreach (var item in pending.OrderBy(o => o.LastModified).ThenBy(o => o.Key, StringComparer.Ordinal))
        {
            try
            {
                await ReadAsync(store, state, item, cancellationToken, storeToken);
            }
            catch (ObjectReadException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // This object only: the next ones are read, it is tried again later (or given up).
                await FailedAsync(state, item, ex, cancellationToken);
            }

            status.Backlog--;
        }
    }

    /// <summary>Reads one object, from its first line not yet stored.</summary>
    private async Task ReadAsync(IObjectStore store, State state, StoredObject item, CancellationToken cancellationToken, CancellationToken storeToken)
    {
        var read = state.Objects.GetValueOrDefault(item.Key) is { } r && r.ETag == item.ETag ? r : null;
        long skip = read?.Lines ?? 0, offset = read?.Offset ?? 0;
        if (offset > 0 && offset >= item.Size)
        {
            // Every line stored, but not yet saved as done.
            await StoreAsync(state, item, [], skip, offset, completed: true, gaveUp: null, storeToken);
        }
        else
        {
            var content = await OpenAsync(store, state, item, offset, cancellationToken);
            if (content is not null && content.Start != 0 && (content.Start != offset || IsGzip(item.Key, content)))
            {
                // Not the range asked for, or compressed after all: read it from its start, skipping the lines stored.
                await content.DisposeAsync();
                content = await OpenAsync(store, state, item, 0, cancellationToken);
            }

            if (content is null)
            {
                return;
            }

            if (await ReadLinesAsync(state, item, content, skip, cancellationToken, storeToken) is { } gaveUp)
            {
                metrics.GaveUp(_name, gaveUp.Reason);
                GaveUp($"{gaveUp.Error} Given up until it changes.");
                return;
            }

            metrics.Read(_name, item.Size);
        }

        _gaveUp = null;
        if (options.AfterRead != S3AfterRead.Keep)
        {
            await AfterReadAsync(store, state, item, justRead: true, cancellationToken);
        }
    }

    /// <summary>
    /// Opens the object from <paramref name="offset"/>; null when it changed or went since it was listed (its row is
    /// forgotten: the next poll lists what is there now).
    /// </summary>
    private async Task<ObjectContent?> OpenAsync(IObjectStore store, State state, StoredObject item, long offset, CancellationToken cancellationToken)
    {
        try
        {
            return await store.OpenAsync(item.Key, item.ETag, offset, cancellationToken);
        }
        catch (ObjectGoneException)
        {
            LogGone(_name, item.Key);
            await ForgetAsync(state, [item.Key], cancellationToken);
            return null;
        }
        catch (ObjectUnreadableException ex)
        {
            throw new ObjectReadException(ex.Message, permanent: true, "refused", ex);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ObjectReadException($"Downloading {item.Key} failed: {ex.Message}", permanent: false, "failures", ex);
        }
    }

    /// <summary>
    /// Reads and stores the object's lines after the first <paramref name="skip"/> (those before <see cref="ObjectContent.Start"/>
    /// are among them), then saves it as done; returns why it was given up (the <c>reason</c> of
    /// <see cref="S3InputMetrics.GaveUp"/>, and the error saved), or null.
    /// </summary>
    /// <remarks>
    /// At most <see cref="S3BucketOptions.MaxObjectBytes"/> are taken from the (decompressed) stream, whatever its lines,
    /// so a runaway compressed object (a newline-free gzip bomb, say) is given up after reading that much.
    /// </remarks>
    private async Task<(string Reason, string Error)?> ReadLinesAsync(
        State state, StoredObject item, ObjectContent content, long skip, CancellationToken cancellationToken, CancellationToken storeToken)
    {
        await using (content)
        {
            var path = $"s3://{options.Bucket}/{item.Key}";
            var gzip = IsGzip(item.Key, content);
            await using var gunzip = gzip ? new GZipStream(content.Stream, CompressionMode.Decompress, leaveOpen: true) : null;
            await using var reader = new BoundedLineReader(gunzip ?? content.Stream, options.MaxLineBytes, Math.Max(0, options.MaxObjectBytes - content.Start));

            // Resumed by a range: the lines before it aren't read at all, so are counted as read.
            long lines = content.Start > 0 ? skip : 0, bytes = 0;
            var skipTo = content.Start > 0 ? 0 : skip;
            var batch = new List<LogEvent>();
            int malformed = 0, tooLong = 0;
            string? gaveUp = null;
            long Offset() => gzip ? 0 : content.Start + reader.Position;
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
                        LogUnreadable(ex, _name, item.Key);
                        gaveUp = "corrupt";
                        break;
                    }

                    if (line is not { } l)
                    {
                        if (reader.TooLarge)
                        {
                            LogTooLarge(_name, item.Key, options.MaxObjectBytes);
                            gaveUp = "too_large";
                        }

                        break;
                    }

                    lines++;
                    if (lines <= skipTo || string.IsNullOrWhiteSpace(l.Text))
                    {
                        continue;
                    }

                    bytes += l.Text.Length;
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

                    if (batch.Count >= BatchLines || bytes * 2 >= BatchBytes)
                    {
                        await StoreAsync(state, item, batch, lines, Offset(), completed: false, gaveUp: null, storeToken);
                        bytes = 0;
                    }
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not S3PollException)
            {
                throw new ObjectReadException($"Reading {item.Key} failed: {ex.Message}", permanent: false, "failures", ex);
            }
            finally
            {
                metrics.Malformed(_name, malformed, "invalid");
                metrics.Malformed(_name, tooLong, "too_long");
            }

            var error = gaveUp switch
            {
                "corrupt" => "Not gzip, or corrupt.",
                "too_large" => $"Larger than MaxObjectBytes ({options.MaxObjectBytes} bytes, decompressed); read up to there.",
                _ => null,
            };
            await StoreAsync(state, item, batch, Math.Max(lines, skip), Offset(), completed: true, error, storeToken);
            return gaveUp is null ? null : (gaveUp, $"{item.Key}: {error}");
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

    private bool IsGzip(string key, ObjectContent content) => options.Compression switch
    {
        S3Compression.Gzip => true,
        S3Compression.None => false,
        _ => key.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
            || (content.ContentEncoding?.Contains("gzip", StringComparison.OrdinalIgnoreCase) ?? false)
            || content.ContentType?.Trim() is { } type && (type.StartsWith("application/gzip", StringComparison.OrdinalIgnoreCase)
                || type.StartsWith("application/x-gzip", StringComparison.OrdinalIgnoreCase)),
    };

    /// <summary>
    /// Stores <paramref name="batch"/> (then empties it), then saves that the object's first <paramref name="lines"/> (up to
    /// byte <paramref name="offset"/>) are stored; <paramref name="gaveUp"/> says why it is given up.
    /// </summary>
    private async Task StoreAsync(
        State state, StoredObject item, List<LogEvent> batch, long lines, long offset, bool completed, string? gaveUp, CancellationToken storeToken)
    {
        try
        {
            await sink.StoreAsync(batch.ToList(), options.ApiKey, storeToken);
        }
        catch (Exception ex) when (!storeToken.IsCancellationRequested)
        {
            metrics.Failed(_name, "store");
            throw new S3PollException(ex is InputKeyException ? ex.Message : $"Storing lines of {item.Key} failed: {ex.Message}", ex);
        }

        metrics.Stored(_name, batch.Count);
        batch.Clear();

        // Progress: the failures in a row (and the back-off) start over, so an object read a bit further on each try of a
        // flaky connection is never given up. Lines never go down; nor does the offset, unless this save has none (read
        // compressed, from its start), which clears it: a row resumed uncompressed, then read as gzip at the same ETag
        // (Compression or the Content-Encoding changed), is saved (else read again every poll, never done), and a later
        // uncompressed read starts at 0 skipping the lines stored, not at an offset that isn't where they end.
        var now = time.GetUtcNow();
        var error = completed ? gaveUp : null;
        await SaveAsync(
            state,
            item,
            rows => rows
                .Where(o => o.Lines <= lines && (offset == 0 || o.Offset <= offset) && !o.Completed)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(o => o.Lines, lines)
                        .SetProperty(o => o.Offset, offset)
                        .SetProperty(o => o.Completed, completed)
                        .SetProperty(o => o.Unreadable, gaveUp != null)
                        .SetProperty(o => o.Failures, 0)
                        .SetProperty(o => o.RetryAt, (DateTimeOffset?)null)
                        .SetProperty(o => o.Error, error)
                        .SetProperty(o => o.UpdatedAt, now),
                    storeToken),
            storeToken);
    }

    /// <summary>Saves that downloading or reading the object failed: it is tried again after a back-off, or given up.</summary>
    private async Task FailedAsync(State state, StoredObject item, ObjectReadException failure, CancellationToken cancellationToken)
    {
        var failures = (state.Objects.GetValueOrDefault(item.Key) is { } read && read.ETag == item.ETag ? read.Failures : 0) + 1;
        var giveUp = failure.Permanent || failures >= MaxFailures;
        var now = time.GetUtcNow();
        DateTimeOffset? retryAt = giveUp ? null : now + RetryDelay(failures);
        var error = failure.Message.Length > S3InputObject.MaxErrorLength ? failure.Message[..S3InputObject.MaxErrorLength] : failure.Message;
        await SaveAsync(
            state,
            item,
            rows => rows
                .Where(o => !o.Completed)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(o => o.Failures, failures)
                        .SetProperty(o => o.Error, error)
                        .SetProperty(o => o.Completed, giveUp)
                        .SetProperty(o => o.Unreadable, giveUp)
                        .SetProperty(o => o.RetryAt, retryAt)
                        .SetProperty(o => o.UpdatedAt, now),
                    cancellationToken),
            cancellationToken);

        metrics.Failed(_name, "read");
        if (giveUp)
        {
            metrics.GaveUp(_name, failure.Reason);
            LogGaveUp(failure, _name, item.Key, failures);
            GaveUp($"{failure.Message} Given up until it changes.");
        }
        else
        {
            LogObjectFailed(failure, _name, item.Key, failures, retryAt!.Value);
            _objectError ??= $"{failure.Message} Trying it again from {retryAt:O}.";
        }
    }

    /// <summary>
    /// For the health check: an object was given up. Its poll is degraded whatever is read after it in that poll
    /// (<see cref="_objectError"/>), and the polls after it too until another object is read to its end (<see cref="_gaveUp"/>,
    /// set again from the saved progress by a restart or a new leader).
    /// </summary>
    private void GaveUp(string error)
    {
        // Also when the give-up save changed nothing (another leader finished the object first): degraded until another is read.
        _gaveUp = error;
        _objectError ??= error;
    }

    /// <summary>The poll interval, doubling with each failure in a row, up to <see cref="MaxRetryDelay"/>.</summary>
    internal TimeSpan RetryDelay(int failures)
    {
        var delay = options.PollInterval;
        for (var i = 1; i < failures && delay < MaxRetryDelay; i++)
        {
            delay *= 2;
        }

        return delay < MaxRetryDelay ? delay : MaxRetryDelay;
    }

    /// <summary>
    /// Runs <paramref name="update"/> (a conditional <c>UPDATE</c>) on the object's row at the listed ETag, adding the row
    /// first, or starting it over when it is of another version of the object; then reads the row as it now is.
    /// </summary>
    /// <remarks>
    /// The conditions are in the <c>UPDATE</c> itself, so they hold across nodes: a save from a leadership term that has
    /// ended (finishing its last batch while the next leader reads on) can't move progress back, or undo
    /// <see cref="S3InputObject.Completed"/>; it changes nothing, and the row as the other node saved it is kept.
    /// </remarks>
    private async Task SaveAsync(State state, StoredObject item, Func<IQueryable<S3InputObject>, Task<int>> update, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var rows = db.S3InputObjects.Where(o => o.Input == _name && o.Key == item.Key);
            var now = time.GetUtcNow();
            var started = await rows.Where(o => o.ETag != item.ETag).ExecuteUpdateAsync(
                s => s
                    .SetProperty(o => o.ETag, item.ETag)
                    .SetProperty(o => o.Lines, 0)
                    .SetProperty(o => o.Offset, 0)
                    .SetProperty(o => o.Completed, false)
                    .SetProperty(o => o.Unreadable, false)
                    .SetProperty(o => o.Failures, 0)
                    .SetProperty(o => o.RetryAt, (DateTimeOffset?)null)
                    .SetProperty(o => o.Error, (string?)null)
                    .SetProperty(o => o.UpdatedAt, now),
                cancellationToken);
            if (started == 0 && !await rows.AnyAsync(cancellationToken))
            {
                db.S3InputObjects.Add(new S3InputObject { Input = _name, Key = item.Key, ETag = item.ETag, UpdatedAt = now });
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear();
            }

            await update(rows.Where(o => o.ETag == item.ETag));
            state.Objects[item.Key] = await rows.AsNoTracking().SingleAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new S3PollException($"Saving the progress of {item.Key} failed: {failures.Of(ex)}", ex);
        }
    }

    /// <summary>
    /// Deletes or moves a read object (<see cref="S3BucketOptions.AfterRead"/>), then forgets it.
    /// <paramref name="justRead"/>: just read in full (else read in an earlier poll, the delete or move failing then).
    /// </summary>
    private async Task AfterReadAsync(IObjectStore store, State state, StoredObject item, bool justRead, CancellationToken cancellationToken)
    {
        try
        {
            if (options.AfterRead == S3AfterRead.Delete)
            {
                await store.DeleteAsync(item.Key, item.ETag, cancellationToken);
            }
            else if (item.Size > MaxMoveBytes)
            {
                // Over what a copy can take (multipart copies aren't made): left where it is, read.
                if (justRead)
                {
                    LogTooLargeToMove(_name, item.Key, item.Size);
                }

                return;
            }
            else
            {
                await store.MoveAsync(item.Key, item.ETag, options.MoveToPrefix + item.Key[options.PrefixOrEmpty.Length..], cancellationToken);
            }
        }
        catch (ObjectGoneException)
        {
            // Written again since it was read: the next poll reads the new version (then deletes or moves it).
            return;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Kept as read: tried again next poll.
            metrics.Failed(_name, "after_read");
            LogAfterReadFailed(ex, _name, options.AfterRead, item.Key);
            _objectError ??= $"{options.AfterRead} of {item.Key} failed: {ex.Message} Trying it again next poll.";
            return;
        }

        await ForgetAsync(state, [item.Key], cancellationToken);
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
    private async Task<State> LoadAsync(IObjectStore store, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var input = await db.S3Inputs.FindAsync([_name], cancellationToken);

        // The endpoint as saved by an earlier version too (before it was normalised): only a real change starts over.
        if (input is null || input.Bucket != options.Bucket || input.Prefix != options.PrefixOrEmpty
            || S3BucketOptions.NormalizeEndpoint(input.Endpoint) != options.Endpoint)
        {
            if (input is not null)
            {
                LogStartingOver(_name);
                await db.S3InputObjects.Where(o => o.Input == _name).ExecuteDeleteAsync(cancellationToken);
                db.S3Inputs.Remove(input);
                await db.SaveChangesAsync(cancellationToken);
            }

            input = new S3InputState
            {
                Name = _name,
                Bucket = options.Bucket!,
                Prefix = options.PrefixOrEmpty,
                Endpoint = options.Endpoint,
                Since = options.StartFrom == S3StartFrom.Now ? await StartAsync(store, cancellationToken) : null,
                CreatedAt = time.GetUtcNow(),
            };
            db.S3Inputs.Add(input);
            await db.SaveChangesAsync(cancellationToken);
        }
        else if (input.Endpoint != options.Endpoint)
        {
            input.Endpoint = options.Endpoint;
            await db.SaveChangesAsync(cancellationToken);
        }

        var objects = await db.S3InputObjects.AsNoTracking().Where(o => o.Input == _name).ToDictionaryAsync(o => o.Key, StringComparer.Ordinal, cancellationToken);
        return new State(input.Since, objects);
    }

    /// <summary>
    /// When <c>StartFrom=Now</c> starts: the service's time (objects' LastModified is by its clock, not this server's), or
    /// without it this server's less <see cref="ClockMargin"/>; in whole seconds, as services keep LastModified to the
    /// second, so an object written just after this is never earlier.
    /// </summary>
    private async Task<DateTimeOffset> StartAsync(IObjectStore store, CancellationToken cancellationToken)
    {
        DateTimeOffset? serviceTime;
        try
        {
            serviceTime = await store.ServiceTimeAsync(options.PrefixOrEmpty, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            metrics.Failed(_name, "list");
            throw new S3PollException($"Listing the bucket failed: {ex.Message}", ex);
        }

        var start = serviceTime ?? time.GetUtcNow() - ClockMargin;
        return start.AddTicks(-(start.UtcTicks % TimeSpan.TicksPerSecond)).ToUniversalTime();
    }

    [LoggerMessage(LogLevel.Information, "Object storage input {Name} reading bucket {Bucket}, prefix '{Prefix}' (this node leads)")]
    private partial void LogStarted(string name, string bucket, string prefix);

    [LoggerMessage(LogLevel.Information, "Object storage input {Name}: its bucket, prefix or service URL changed; starting over")]
    private partial void LogStartingOver(string name);

    [LoggerMessage(LogLevel.Error, "Object storage input {Name}: the poll failed; trying again in {PollInterval}")]
    private partial void LogPollFailed(Exception exception, string name, TimeSpan pollInterval);

    [LoggerMessage(LogLevel.Error, "Object storage input {Name}: {Key} can't be read (not gzip, or corrupt); skipped until it changes")]
    private partial void LogUnreadable(Exception exception, string name, string key);

    [LoggerMessage(LogLevel.Error, "Object storage input {Name}: {Key} is larger than MaxObjectBytes ({MaxObjectBytes} bytes, decompressed); read up to there, skipped until it changes")]
    private partial void LogTooLarge(string name, string key, long maxObjectBytes);

    [LoggerMessage(LogLevel.Warning, "Object storage input {Name}: reading {Key} failed ({Failures} in a row); the next objects are read, it is tried again from {RetryAt}")]
    private partial void LogObjectFailed(Exception exception, string name, string key, int failures, DateTimeOffset retryAt);

    [LoggerMessage(LogLevel.Error, "Object storage input {Name}: {Key} can't be read ({Failures} failures in a row); skipped until it changes")]
    private partial void LogGaveUp(Exception exception, string name, string key, int failures);

    [LoggerMessage(LogLevel.Warning, "Object storage input {Name}: {AfterRead} of {Key} failed; trying again next poll")]
    private partial void LogAfterReadFailed(Exception exception, string name, S3AfterRead afterRead, string key);

    [LoggerMessage(LogLevel.Warning, "Object storage input {Name}: {Key} ({Size} bytes) is larger than a copy takes (5 GiB), so it isn't moved; it is left where it is, read")]
    private partial void LogTooLargeToMove(string name, string key, long size);

    [LoggerMessage(LogLevel.Debug, "Object storage input {Name}: {Key} was deleted or written again since it was listed; passed over")]
    private partial void LogGone(string name, string key);
}

/// <summary>
/// The <see cref="IObjectStore"/> of the AWS SDK: AWS S3, or another S3-compatible service at a service URL. Deletes are
/// conditional on the ETag read (<c>If-Match</c>) until the service says it doesn't take them (<see cref="RefusesConditionalDelete"/>).
/// </summary>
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
            config.ServiceURL = options.ServiceUrl.Trim();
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

    /// <summary>Errors downloading an object that trying again won't fix until it changes.</summary>
    internal static bool IsPermanent(AmazonS3Exception exception) =>
        exception.ErrorCode is "AccessDenied" or "InvalidObjectState";

    /// <summary>The object is gone: not found (deleted since it was listed), or not at the ETag asked for (written again).</summary>
    internal static bool IsGone(AmazonS3Exception exception) =>
        exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed || exception.ErrorCode is "NoSuchKey" or "PreconditionFailed";

    /// <summary>
    /// A conditional delete the service doesn't take: 501, or <c>NotImplemented</c> or <c>InvalidArgument</c> (as some
    /// services answer an <c>If-Match</c> they don't know). Never a 412: that is the condition working (the object changed).
    /// </summary>
    internal static bool RefusesConditionalDelete(AmazonS3Exception exception) =>
        exception.StatusCode != HttpStatusCode.PreconditionFailed
        && (exception.StatusCode == HttpStatusCode.NotImplemented || exception.ErrorCode is "NotImplemented" or "InvalidArgument");

    /// <summary>The first byte of a <c>Content-Range</c> (<c>bytes 100-199/200</c>); 0 without one.</summary>
    internal static long RangeStart(string? contentRange) =>
        contentRange?.Trim() is { } range && range.StartsWith("bytes ", StringComparison.OrdinalIgnoreCase)
            && range.IndexOf('-', StringComparison.Ordinal) is > 6 and var dash
            && long.TryParse(range.AsSpan(6, dash - 6), NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            ? start
            : 0;

    private sealed class Store : IObjectStore
    {
        private readonly AmazonS3Client _client;
        private readonly string _bucket;
        private bool _conditionalDeletes = true;
        private DateTimeOffset? _lastDate;

        public Store(AmazonS3Client client, string bucket)
        {
            _client = client;
            _bucket = bucket;
            _client.AfterResponseEvent += (_, e) =>
            {
                if (e is WebServiceResponseEventArgs { ResponseHeaders: { } headers })
                {
                    foreach (var (name, value) in headers)
                    {
                        if (string.Equals(name, "Date", StringComparison.OrdinalIgnoreCase)
                            && DateTimeOffset.TryParseExact(value, "r", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                        {
                            _lastDate = date;
                        }
                    }
                }
            };
        }

        public async IAsyncEnumerable<StoredObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string? token = null;
            do
            {
                var response = await _client.ListObjectsV2Async(
                    new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix, ContinuationToken = token }, cancellationToken);
                foreach (var item in response.S3Objects ?? [])
                {
                    yield return new StoredObject(item.Key, item.ETag ?? "", item.Size ?? 0, Utc(item.LastModified));
                }

                token = response.IsTruncated == true ? response.NextContinuationToken : null;
            }
            while (token is not null);
        }

        public async Task<DateTimeOffset?> ServiceTimeAsync(string prefix, CancellationToken cancellationToken)
        {
            _lastDate = null;
            await _client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix, MaxKeys = 1 }, cancellationToken);
            return _lastDate;
        }

        public async Task<ObjectContent> OpenAsync(string key, string etag, long offset, CancellationToken cancellationToken)
        {
            var request = new GetObjectRequest { BucketName = _bucket, Key = key, EtagToMatch = string.IsNullOrEmpty(etag) ? null : etag };
            if (offset > 0)
            {
                request.ByteRange = new ByteRange($"bytes={offset.ToString(CultureInfo.InvariantCulture)}-");
            }

            GetObjectResponse response;
            try
            {
                response = await _client.GetObjectAsync(request, cancellationToken);
            }
            catch (AmazonS3Exception ex) when (IsGone(ex))
            {
                throw new ObjectGoneException(key);
            }
            catch (AmazonS3Exception ex) when (IsPermanent(ex))
            {
                throw new ObjectUnreadableException(key, $"{ex.ErrorCode ?? ((int)ex.StatusCode).ToString(CultureInfo.InvariantCulture)}: {ex.Message}", ex);
            }

            return new ObjectContent(response.ResponseStream, response.Headers.ContentEncoding, response.Headers.ContentType, RangeStart(response.ContentRange), response);
        }

        public async Task DeleteAsync(string key, string etag, CancellationToken cancellationToken)
        {
            if (_conditionalDeletes && !string.IsNullOrEmpty(etag))
            {
                try
                {
                    await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key, IfMatch = etag }, cancellationToken);
                    return;
                }
                catch (AmazonS3Exception ex) when (IsGone(ex))
                {
                    throw new ObjectGoneException(key);
                }
                catch (AmazonS3Exception ex) when (RefusesConditionalDelete(ex))
                {
                    // The service doesn't take conditional deletes: an object written again between its read and its delete
                    // is deleted unread there.
                    _conditionalDeletes = false;
                }
            }

            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = key }, cancellationToken);
        }

        public async Task MoveAsync(string key, string etag, string destinationKey, CancellationToken cancellationToken)
        {
            try
            {
                await _client.CopyObjectAsync(
                    new CopyObjectRequest
                    {
                        SourceBucket = _bucket,
                        SourceKey = key,
                        DestinationBucket = _bucket,
                        DestinationKey = destinationKey,
                        ETagToMatch = string.IsNullOrEmpty(etag) ? null : etag,
                    },
                    cancellationToken);
            }
            catch (AmazonS3Exception ex) when (IsGone(ex))
            {
                throw new ObjectGoneException(key);
            }

            await DeleteAsync(key, etag, cancellationToken);
        }

        public void Dispose() => _client.Dispose();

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

/// <summary>
/// Downloading or reading one object failed: it alone is skipped (tried again later, or at once given up when
/// <see cref="Permanent"/>), the poll goes on.
/// </summary>
internal sealed class ObjectReadException(string message, bool permanent, string reason, Exception? inner = null) : Exception(message, inner)
{
    public bool Permanent { get; } = permanent;

    /// <summary>When the object is given up: the <c>reason</c> of <see cref="S3InputMetrics.GaveUp"/>.</summary>
    public string Reason { get; } = reason;
}
