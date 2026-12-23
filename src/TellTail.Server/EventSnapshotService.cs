using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Core.Cluster;
using TellTail.Core.Storage;
using TellTail.Data.Audit;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary><c>Snapshots:*</c> (read at startup): snapshots of the embedded store's event data, on a schedule or on request.</summary>
public sealed class SnapshotOptions
{
    public const string SectionName = "Snapshots";

    /// <summary>Longest <see cref="Interval"/>.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(30);

    /// <summary>Shortest <see cref="Interval"/>.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    /// <summary>Takes a snapshot every <see cref="Interval"/>. Embedded store only; needs <see cref="Destination"/>.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Where snapshots go: a folder (an absolute path, outside the data folder; best on another volume), or
    /// <c>s3://bucket/prefix</c> through the <c>Storage:Archive</c> connection settings. Unset: no snapshots are taken. One
    /// store owns a destination (<see cref="EventSnapshots.OwnerKey"/>): it must be empty, or this store's.
    /// </summary>
    public string? Destination { get; set; }

    /// <summary>Time between scheduled snapshots (1 minute to 30 days); the first is due an interval after the newest.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Scheduled snapshots kept (newest first) after each one, and on-request ones to the same number apart from them;
    /// files only older ones need are deleted.
    /// </summary>
    public int Retain { get; set; } = 7;

    /// <summary>Also delete snapshots older than this (the one just taken is always kept); zero keeps them by count only.</summary>
    public TimeSpan MaxAge { get; set; }

    /// <summary>
    /// The share (0-100) of the files a snapshot reuses from earlier ones that it downloads and checks against their
    /// SHA-256, the longest unchecked first; a damaged one is copied again. 0 checks none.
    /// </summary>
    public int VerifyPercent { get; set; } = EventSnapshots.DefaultVerifyPercent;
}

/// <summary>
/// Opens the object storage client for snapshots in <c>bucket</c>: the tiered storage client (<see cref="S3SegmentArchive"/>)
/// with the <c>Storage:Archive</c> connection settings. Tests swap it.
/// </summary>
public delegate ISegmentArchive SnapshotBucketClient(string bucket);

/// <summary>Parses and opens <see cref="SnapshotOptions.Destination"/>s.</summary>
public static class SnapshotDestinations
{
    public const string Scheme = "s3://";

    /// <summary>Whether <paramref name="destination"/> is <c>s3://bucket/prefix</c>, and its bucket and prefix.</summary>
    public static bool TryParseBucket(string destination, out string bucket, out string prefix)
    {
        bucket = prefix = "";
        if (!destination.Trim().StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rest = destination.Trim()[Scheme.Length..];
        var slash = rest.IndexOf('/');
        bucket = slash < 0 ? rest : rest[..slash];
        prefix = DuckDbEventStore.NormalizePrefix(slash < 0 ? "" : rest[(slash + 1)..]);
        return true;
    }

    /// <summary>
    /// Why <paramref name="destination"/> can't hold snapshots of the store in <paramref name="dataPath"/>, or <c>null</c>.
    /// </summary>
    public static string? Check(string? destination, ArchiveOptions archive, string dataPath)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            return "Snapshots:Destination must be set.";
        }

        if (!TryParseBucket(destination, out var bucket, out var prefix))
        {
            if (!Path.IsPathFullyQualified(destination.Trim()))
            {
                return "Snapshots:Destination must be an absolute folder path (outside the data folder, best on another volume) or s3://bucket/prefix.";
            }

            // Neither inside the other: the store's files aren't the destination's, and retention there never reaches the store.
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination.Trim()));
            var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataPath));
            return DuckDbEventStore.IsInside(folder, data) || DuckDbEventStore.IsInside(data, folder)
                ? $"Snapshots:Destination ({folder}) and the data folder ({data}) can't be one inside the other: choose a folder of its own, best on another volume."
                : null;
        }

        if (bucket.Length == 0 || bucket.Contains('?') || bucket.Contains('#'))
        {
            return "Snapshots:Destination must be a folder or s3://bucket/prefix.";
        }

        // In the archive's bucket, each needs a prefix of its own: retention deletes what no snapshot names under its prefix.
        var archivePrefix = DuckDbEventStore.NormalizePrefix(archive.Prefix);
        if (string.Equals(bucket, archive.Bucket?.Trim(), StringComparison.Ordinal)
            && (prefix.StartsWith(archivePrefix, StringComparison.Ordinal) || archivePrefix.StartsWith(prefix, StringComparison.Ordinal)))
        {
            return "Snapshots:Destination is in the tiered storage bucket: give snapshots and Storage:Archive:Prefix prefixes of their own, neither inside the other.";
        }

        return null;
    }

    /// <summary>The target <paramref name="destination"/> (checked by <see cref="Check"/>) names.</summary>
    public static ISnapshotTarget Open(string destination, SnapshotBucketClient buckets) =>
        TryParseBucket(destination, out var bucket, out var prefix)
            ? new ObjectStorageSnapshotTarget(buckets(bucket), bucket, prefix)
            : new DirectorySnapshotTarget(Path.GetFullPath(destination.Trim()));

    /// <summary>Where <paramref name="destination"/> is, for people (no I/O).</summary>
    public static string Describe(string destination) =>
        TryParseBucket(destination, out var bucket, out var prefix) ? $"{Scheme}{bucket}/{prefix}" : Path.GetFullPath(destination.Trim());

    /// <summary>The <c>Storage:Archive</c> connection settings for another bucket.</summary>
    public static ArchiveOptions Connection(ArchiveOptions archive, string bucket) => new()
    {
        Bucket = bucket,
        ServiceUrl = archive.ServiceUrl,
        Region = archive.Region,
        ForcePathStyle = archive.ForcePathStyle,
        AccessKeyId = archive.AccessKeyId,
        SecretAccessKey = archive.SecretAccessKey,
        StallTimeout = archive.StallTimeout,
    };
}

/// <summary>
/// A snapshot run: when, whether it worked, the snapshot it took (or meant to: <paramref name="Id"/> is set from the start)
/// or why it failed, and what retention deleted.
/// </summary>
/// <param name="Scheduled">Taken by the schedule, rather than on request.</param>
/// <param name="Warning">It worked, but retention afterwards didn't (why).</param>
public sealed record SnapshotRun(
    DateTimeOffset At, bool Succeeded, bool Scheduled, string? Id, int Files, int CopiedFiles, long CopiedBytes, int SnapshotsDeleted, string? Error,
    string? Warning = null);

/// <summary>
/// Takes event data snapshots (<see cref="EventSnapshots"/>) of the embedded store into <see cref="SnapshotOptions.Destination"/>,
/// on request (<see cref="TryReserve"/>, in the background) or on the schedule (<see cref="SnapshotScheduler"/>), one at a
/// time, applying retention after each. Every run is logged and audit-logged (<c>snapshot.create</c>, as the system) and
/// kept in <see cref="LastRun"/>. The embedded store runs on one node only, so every request reaches this one.
/// </summary>
public sealed partial class EventSnapshotService(
    DuckDbEventStore store,
    IOptions<SnapshotOptions> options,
    SnapshotBucketClient buckets,
    IServiceScopeFactory scopes,
    IHostApplicationLifetime lifetime,
    FailureText failures,
    TimeProvider time,
    ILogger<EventSnapshotService> logger) : IAsyncDisposable
{
    /// <summary>How long a listing of the destination is reused for the status (runs refresh it).</summary>
    public static readonly TimeSpan ListingTtl = TimeSpan.FromMinutes(1);

    /// <summary>How long shutdown waits for a snapshot to stop.</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromMinutes(2);

    /// <summary>How many runs <see cref="RecentRuns"/> keeps.</summary>
    public const int RecentRunCount = 20;

    private static readonly string Version = BuildInfo.FromAssembly(typeof(EventSnapshotService).Assembly).Version;

    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly Lock _targetGate = new();
    private ISnapshotTarget? _target;
    private volatile SnapshotRun? _lastRun;
    private volatile SnapshotRun? _lastSuccess;
    private volatile string? _currentId;
    private volatile CachedListing? _listing;
    private readonly Lock _recentGate = new();
    private readonly LinkedList<SnapshotRun> _recent = new();
    private Task<SnapshotRun>? _current;

    /// <summary>Whether a destination is set: without one no snapshot is taken.</summary>
    public bool Configured => !string.IsNullOrWhiteSpace(options.Value.Destination);

    /// <summary>Where snapshots go, for people; <c>null</c> without a destination.</summary>
    public string? Location => Configured ? SnapshotDestinations.Describe(options.Value.Destination!) : null;

    /// <summary>Whether a snapshot is being taken now.</summary>
    public bool Running => _running.CurrentCount == 0;

    /// <summary>The id of the snapshot being taken now, or <c>null</c>.</summary>
    public string? CurrentId => _currentId;

    /// <summary>This server's last snapshot run since it started.</summary>
    public SnapshotRun? LastRun => _lastRun;

    /// <summary>This server's last <see cref="RecentRunCount"/> runs since it started, newest first (a run looked up by id).</summary>
    public IReadOnlyList<SnapshotRun> RecentRuns
    {
        get
        {
            lock (_recentGate)
            {
                return [.. _recent];
            }
        }
    }

    /// <summary>This server's last snapshot run that worked.</summary>
    public SnapshotRun? LastSuccess => _lastSuccess;

    /// <summary>This store's id in manifests.</summary>
    public string StoreId => store.SnapshotStoreId;

    /// <summary>The run started last on request (for tests).</summary>
    internal Task<SnapshotRun>? Current => Volatile.Read(ref _current);

    /// <summary>
    /// Reserves the next snapshot, unless one is running: <see cref="SnapshotReservation.Start"/> takes it in the background
    /// (it stops when the server does); disposing it unstarted gives it up.
    /// </summary>
    /// <exception cref="InvalidOperationException">No destination is set.</exception>
    public SnapshotReservation? TryReserve()
    {
        if (!Configured)
        {
            throw new InvalidOperationException("Snapshots:Destination isn't set.");
        }

        if (!_running.Wait(0, CancellationToken.None))
        {
            return null;
        }

        var id = EventSnapshots.NewId(time.GetUtcNow());
        _currentId = id;
        return new SnapshotReservation(this, id);
    }

    /// <summary>A scheduled snapshot: waits for one in progress to finish first.</summary>
    public async Task<SnapshotRun> RunScheduledAsync(CancellationToken cancellationToken)
    {
        await _running.WaitAsync(cancellationToken);
        try
        {
            var id = EventSnapshots.NewId(time.GetUtcNow());
            _currentId = id;
            return await RunHeldAsync(scheduled: true, id, cancellationToken);
        }
        finally
        {
            _currentId = null;
            _running.Release();
        }
    }

    /// <summary>
    /// The complete snapshots in the destination, newest first: the last listing if it is recent
    /// (<see cref="ListingTtl"/>) unless <paramref name="refresh"/>.
    /// </summary>
    public async Task<SnapshotListing> ListAsync(bool refresh, CancellationToken cancellationToken)
    {
        if (!refresh && _listing is { } cached && time.GetUtcNow() - cached.At < ListingTtl)
        {
            return cached.Listing;
        }

        var listing = await EventSnapshots.ListAsync(Target, cancellationToken);
        _listing = new CachedListing(listing, time.GetUtcNow());
        return listing;
    }

    /// <summary>When the next scheduled snapshot is due: an interval after the newest scheduled one in the destination, or now.</summary>
    public DateTimeOffset NextDue(SnapshotListing listing) =>
        listing.Snapshots.FirstOrDefault(s => s.Scheduled) is { } newest ? newest.CreatedAt + options.Value.Interval : time.GetUtcNow();

    /// <inheritdoc cref="NextDue(SnapshotListing)"/>
    public async Task<DateTimeOffset> NextDueAsync(CancellationToken cancellationToken)
    {
        try
        {
            return NextDue(await ListAsync(refresh: true, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return time.GetUtcNow();
        }
    }

    /// <summary>Waits (up to <see cref="StopWait"/>) for a snapshot in progress, which stops with the server, to end.</summary>
    public async ValueTask DisposeAsync()
    {
        if (await _running.WaitAsync(StopWait))
        {
            _running.Release();
        }
        else
        {
            LogStillRunning();
        }

        lock (_targetGate)
        {
            (_target as IDisposable)?.Dispose();
            _target = null;
        }
    }

    private ISnapshotTarget Target
    {
        get
        {
            lock (_targetGate)
            {
                return _target ??= SnapshotDestinations.Open(
                    options.Value.Destination ?? throw new InvalidOperationException("Snapshots:Destination isn't set."), buckets);
            }
        }
    }

    private void Start(string id) => Volatile.Write(ref _current, Task.Run(async () =>
    {
        try
        {
            return await RunHeldAsync(scheduled: false, id, lifetime.ApplicationStopping);
        }
        finally
        {
            _currentId = null;
            _running.Release();
        }
    }));

    private void Abandon()
    {
        _currentId = null;
        _running.Release();
    }

    private async Task<SnapshotRun> RunHeldAsync(bool scheduled, string id, CancellationToken cancellationToken)
    {
        var started = time.GetUtcNow();
        var settings = options.Value;
        var how = scheduled ? "Scheduled" : "On request";
        SnapshotRun run;
        try
        {
            var target = Target;
            var manifest = await EventSnapshots.CreateAsync(
                store,
                target,
                new SnapshotCreateOptions
                {
                    Now = started,
                    Id = id,
                    ServerVersion = Version,
                    Scheduled = scheduled,
                    VerifyPercent = settings.VerifyPercent,
                    Retention = token => RestoredRetention.ForSnapshotAsync(scopes, store, time, token),
                },
                cancellationToken);
            string? warning = null;
            var pruned = new SnapshotPruneResult(0, 0, 0);
            try
            {
                pruned = await EventSnapshots.PruneAsync(
                    store, target, new SnapshotRetention { Retain = settings.Retain, MaxAge = settings.MaxAge, Now = time.GetUtcNow(), Keep = manifest.Id }, cancellationToken);
                if (pruned.Draining)
                {
                    warning = "Another server still holds a lease in the destination (it was taken over from it while it was writing there): retention deletes no files until that lease is released or stale.";
                }

                if (pruned.Unreadable > 0)
                {
                    warning = (warning is null ? "" : warning + " ") + $"{pruned.Unreadable} manifest(s) in the destination can't be read (see snapshot verify): until they are removed or repaired, retention deletes no segment files, only partly written files and the tables of deleted snapshots.";
                }

                if (manifest.UnrepairedFiles.Count > 0)
                {
                    warning = (warning is null ? "" : warning + " ")
                        + $"{manifest.UnrepairedFiles.Count} file(s) a check found damaged can't be copied again (the store no longer has them): the snapshots naming them can't be restored.";
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                warning = $"Retention failed: {failures.Of(ex)}";
                LogPruneFailed(ex);
            }

            run = new SnapshotRun(started, true, scheduled, manifest.Id, manifest.Files.Count, manifest.CopiedFiles, manifest.CopiedBytes, pruned.SnapshotsDeleted, null, warning);
            LogTaken(manifest.Id, Location!, manifest.Files.Count, manifest.CopiedFiles, manifest.CopiedBytes, manifest.VerifiedFiles, manifest.RepairedFiles.Count, pruned.SnapshotsDeleted, pruned.FilesDeleted);
            if (manifest.RepairedFiles.Count > 0)
            {
                LogRepaired(manifest.RepairedFiles.Count, string.Join(", ", manifest.RepairedFiles));
            }

            if (manifest.UnrepairedFiles.Count > 0)
            {
                LogUnrepaired(manifest.UnrepairedFiles.Count, string.Join(", ", manifest.UnrepairedFiles));
            }

            _lastSuccess = run;
            await AuditAsync(
                AuditOutcome.Success,
                to => $"{how}: snapshot {manifest.Id}{to}; {Count(manifest.Segments, "segment")}, "
                + $"{Count(manifest.HotRows, "unsealed row")}, {Count(manifest.Files.Count, "file")} ({manifest.CopiedFiles.ToString(CultureInfo.InvariantCulture)} copied, "
                + $"{manifest.CopiedBytes.ToString(CultureInfo.InvariantCulture)} bytes; {Count(manifest.VerifiedFiles, "reused file")} checked, "
                + $"{manifest.RepairedFiles.Count.ToString(CultureInfo.InvariantCulture)} copied again); deleted {Count(pruned.SnapshotsDeleted, "older snapshot")}"
                + (warning is null ? "" : ". Retention afterwards didn't complete (see the server log)"));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run = new SnapshotRun(started, false, scheduled, id, 0, 0, 0, 0, failures.Of(ex));
            LogFailed(ex, id, Location!);
            try
            {
                // Not the exception's message: it may carry what the destination said. The log has it.
                var why = ex is SnapshotException refused ? $" ({refused.Error})" : "";
                await AuditAsync(AuditOutcome.Failure, to => $"{how}: snapshot {id}{to} failed{why}; see the server log");
            }
            catch (Exception auditError)
            {
                LogAuditFailed(auditError);
            }
        }

        _lastRun = run;
        lock (_recentGate)
        {
            _recent.AddFirst(run);
            if (_recent.Count > RecentRunCount)
            {
                _recent.RemoveLast();
            }
        }

        try
        {
            await ListAsync(refresh: true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _listing = null;
        }

        return run;
    }

    /// <summary><paramref name="details"/> is given where to (<c> to /backups</c>): nothing in a tenant (<see cref="TenantContainer.Shown"/>).</summary>
    private async Task AuditAsync(AuditOutcome outcome, Func<string, string> details)
    {
        await using var scope = scopes.CreateAsyncScope();
        var to = scope.ServiceProvider.GetService<TenantContext>().Shown(Location) is { } location ? $" to {location}" : "";
        await scope.ServiceProvider.GetRequiredService<IAuditLog>().RecordAsync(
            AuditActions.SnapshotCreate, SnapshotEndpoints.Target, details(to), outcome, AuditActor.System("event snapshot"), CancellationToken.None);
    }

    private static string Count(long n, string noun) => n == 1 ? $"1 {noun}" : $"{n.ToString(CultureInfo.InvariantCulture)} {noun}s";

    [LoggerMessage(LogLevel.Information, "Took event data snapshot {Id} in {Location}: {Files} files, {Copied} copied ({Bytes} bytes), {Verified} reused files checked, {Repaired} copied again; deleted {Snapshots} older snapshots and {Deleted} files")]
    private partial void LogTaken(string id, string location, int files, int copied, long bytes, int verified, int repaired, int snapshots, int deleted);

    [LoggerMessage(LogLevel.Warning, "{Count} file(s) of earlier snapshots were damaged or missing in the destination and were copied again: {Files}")]
    private partial void LogRepaired(int count, string files);

    [LoggerMessage(LogLevel.Error, "{Count} file(s) a check found damaged in the destination can't be copied again, as the store no longer has them; the snapshots naming them can't be restored: {Files}")]
    private partial void LogUnrepaired(int count, string files);

    [LoggerMessage(LogLevel.Error, "Event data snapshot {Id} to {Location} failed")]
    private partial void LogFailed(Exception exception, string id, string location);

    [LoggerMessage(LogLevel.Warning, "Event data snapshot taken, but deleting older ones failed; the next snapshot tries again")]
    private partial void LogPruneFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Couldn't audit the event data snapshot")]
    private partial void LogAuditFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "An event data snapshot was still running at shutdown; stopping without it")]
    private partial void LogStillRunning();

    private sealed record CachedListing(SnapshotListing Listing, DateTimeOffset At);

    /// <summary>A snapshot reserved by <see cref="TryReserve"/>: start it, or dispose it to give it up.</summary>
    public sealed class SnapshotReservation : IDisposable
    {
        private readonly EventSnapshotService _service;
        private int _done;

        internal SnapshotReservation(EventSnapshotService service, string id)
        {
            _service = service;
            Id = id;
        }

        /// <summary>The id the snapshot will have.</summary>
        public string Id { get; }

        /// <summary>Takes the snapshot in the background.</summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                _service.Start(Id);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                _service.Abandon();
            }
        }
    }
}

/// <summary>
/// Takes scheduled snapshots while this node is the leader (the embedded store runs on one node, so always this one): the
/// first an interval after this store's newest scheduled one in the destination (at once if there is none), then every
/// <see cref="SnapshotOptions.Interval"/>. Off unless <see cref="SnapshotOptions.Enabled"/>.
/// </summary>
public sealed class SnapshotScheduler(EventSnapshotService snapshots, ILeaderElection leadership, IOptions<SnapshotOptions> options, TimeProvider time)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled && snapshots.Configured ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        var wait = await snapshots.NextDueAsync(cancellationToken) - time.GetUtcNow();
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait < options.Value.Interval ? wait : options.Value.Interval, time, cancellationToken);
        }

        using var timer = new PeriodicTimer(options.Value.Interval, time);
        do
        {
            await snapshots.RunScheduledAsync(cancellationToken);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }
}

/// <summary>Degraded while the last event data snapshot on this node failed.</summary>
internal sealed class SnapshotHealthCheck(EventSnapshotService snapshots) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(snapshots.LastRun is { Succeeded: false } run
            ? HealthCheckResult.Degraded($"The last event data snapshot failed at {run.At:O}.")
            : HealthCheckResult.Healthy());
}

/// <summary>Checks <c>Snapshots</c> at startup, against the store the server runs on (<paramref name="provider"/>) and its data folder.</summary>
internal sealed class SnapshotOptionsValidator(IOptions<StorageOptions> storage, string provider, Func<string> dataPath) : IValidateOptions<SnapshotOptions>
{
    public ValidateOptionsResult Validate(string? name, SnapshotOptions options)
    {
        var errors = new List<string>();
        if (options.Enabled && !provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Snapshots are for the embedded store, and this server runs on ClickHouse: use ClickHouse's own backups, and turn off Snapshots:Enabled.");
        }

        if (options.Interval < SnapshotOptions.MinInterval || options.Interval > SnapshotOptions.MaxInterval)
        {
            errors.Add("Snapshots:Interval must be from 1 minute to 30 days.");
        }

        if (options.Retain < 1 || options.MaxAge < TimeSpan.Zero)
        {
            errors.Add("Snapshots:Retain must be at least 1, and MaxAge not negative.");
        }

        if (options.VerifyPercent is < 0 or > 100)
        {
            errors.Add("Snapshots:VerifyPercent must be from 0 to 100.");
        }

        if (options.Enabled && string.IsNullOrWhiteSpace(options.Destination))
        {
            errors.Add("Snapshots:Destination must be set to take scheduled snapshots: an absolute folder path (best on another volume than the data folder) or s3://bucket/prefix.");
        }
        else if (!string.IsNullOrWhiteSpace(options.Destination) && SnapshotDestinations.Check(options.Destination, storage.Value.Archive, dataPath()) is { } problem)
        {
            errors.Add(problem);
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

public static class EventSnapshotRegistration
{
    /// <summary>
    /// Snapshot settings (checked at startup) and, on the embedded store (<paramref name="provider"/>), the snapshot
    /// service, its schedule and its health check (<c>snapshot</c>).
    /// </summary>
    internal static IHostApplicationBuilder AddEventSnapshots(this IHostApplicationBuilder builder, string provider)
    {
        builder.Services.AddOptions<SnapshotOptions>().BindConfiguration(SnapshotOptions.SectionName).ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<SnapshotOptions>>(sp =>
            new SnapshotOptionsValidator(sp.GetRequiredService<IOptions<StorageOptions>>(), provider, () => EventStorage.ResolveDataPath(sp)));
        if (!provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase))
        {
            return builder;
        }

        builder.Services.TryAddSingleton<SnapshotBucketClient>(sp =>
        {
            var archive = sp.GetRequiredService<IOptions<StorageOptions>>().Value.Archive;
            var logger = sp.GetRequiredService<ILogger<S3SegmentArchive>>();
            return bucket => new S3SegmentArchive(SnapshotDestinations.Connection(archive, bucket), logger);
        });
        builder.Services.AddSingleton<EventSnapshotService>();
        builder.Services.AddHostedService<SnapshotScheduler>();
        builder.Services.AddHealthChecks().AddCheck<SnapshotHealthCheck>("snapshot");
        return builder;
    }
}
