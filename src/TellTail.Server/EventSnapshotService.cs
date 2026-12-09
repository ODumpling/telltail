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

    /// <summary>Takes a snapshot every <see cref="Interval"/> (on the cluster leader). Embedded store only.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Where snapshots go: a folder (relative to the data folder, or absolute), or <c>s3://bucket/prefix</c> through the
    /// <c>Storage:Archive</c> connection settings.
    /// </summary>
    public string Destination { get; set; } = "snapshots";

    /// <summary>Time between scheduled snapshots (1 minute to 30 days); the first is due an interval after the newest.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Snapshots kept (newest first) after each one; files only older ones need are deleted.</summary>
    public int Retain { get; set; } = 7;

    /// <summary>Also delete snapshots older than this (the one just taken is always kept); zero keeps them by count only.</summary>
    public TimeSpan MaxAge { get; set; }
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

    /// <summary>Why <paramref name="destination"/> can't hold snapshots, or <c>null</c>.</summary>
    public static string? Check(string? destination, ArchiveOptions archive)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            return "Snapshots:Destination must be set.";
        }

        if (!TryParseBucket(destination, out var bucket, out var prefix))
        {
            return null;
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

    /// <summary>The target <paramref name="destination"/> names; a folder is relative to <paramref name="dataPath"/>.</summary>
    public static ISnapshotTarget Open(string destination, string dataPath, SnapshotBucketClient buckets) =>
        TryParseBucket(destination, out var bucket, out var prefix)
            ? new ObjectStorageSnapshotTarget(buckets(bucket), bucket, prefix)
            : new DirectorySnapshotTarget(Path.GetFullPath(destination.Trim(), dataPath));

    /// <summary>Where <paramref name="destination"/> is, for people (no I/O).</summary>
    public static string Describe(string destination, string dataPath) =>
        TryParseBucket(destination, out var bucket, out var prefix) ? $"{Scheme}{bucket}/{prefix}" : Path.GetFullPath(destination.Trim(), dataPath);

    /// <summary>The <c>Storage:Archive</c> connection settings for another bucket.</summary>
    public static ArchiveOptions Connection(ArchiveOptions archive, string bucket) => new()
    {
        Bucket = bucket,
        ServiceUrl = archive.ServiceUrl,
        Region = archive.Region,
        ForcePathStyle = archive.ForcePathStyle,
        AccessKeyId = archive.AccessKeyId,
        SecretAccessKey = archive.SecretAccessKey,
    };
}

/// <summary>A snapshot run: when, whether it worked, the snapshot it took or why it failed, and what retention deleted.</summary>
/// <param name="Scheduled">Taken by the schedule, rather than on request.</param>
/// <param name="Warning">It worked, but retention afterwards failed (why).</param>
public sealed record SnapshotRun(
    DateTimeOffset At, bool Succeeded, bool Scheduled, string? Id, int Files, int CopiedFiles, long CopiedBytes, int SnapshotsDeleted, string? Error,
    string? Warning = null);

/// <summary>
/// Takes event data snapshots (<see cref="EventSnapshots"/>) of the embedded store into <see cref="SnapshotOptions.Destination"/>,
/// on request (<see cref="TryStart"/>, in the background) or on the schedule (<see cref="SnapshotScheduler"/>, the leader),
/// one at a time, applying retention after each. Every run is logged and audit-logged (<c>snapshot.create</c>, as the
/// system) and kept in <see cref="LastRun"/>.
/// </summary>
public sealed partial class EventSnapshotService(
    DuckDbEventStore store,
    IOptions<SnapshotOptions> options,
    SnapshotBucketClient buckets,
    IServiceScopeFactory scopes,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<EventSnapshotService> logger)
{
    private static readonly string Version = BuildInfo.FromAssembly(typeof(EventSnapshotService).Assembly).Version;

    private readonly SemaphoreSlim _running = new(1, 1);
    private volatile SnapshotRun? _lastRun;
    private volatile SnapshotRun? _lastSuccess;
    private Task<SnapshotRun>? _current;

    /// <summary>Where snapshots go, for people.</summary>
    public string Location => SnapshotDestinations.Describe(options.Value.Destination, store.DataPath);

    /// <summary>Whether a snapshot is being taken on this node now.</summary>
    public bool Running => _running.CurrentCount == 0;

    /// <summary>This node's last snapshot run since it started.</summary>
    public SnapshotRun? LastRun => _lastRun;

    /// <summary>This node's last snapshot run that worked.</summary>
    public SnapshotRun? LastSuccess => _lastSuccess;

    /// <summary>The run <see cref="TryStart"/> started last (for tests).</summary>
    internal Task<SnapshotRun>? Current => Volatile.Read(ref _current);

    /// <summary>Starts a snapshot in the background, unless one is running; it stops when the server does.</summary>
    public bool TryStart()
    {
        if (!_running.Wait(0, CancellationToken.None))
        {
            return false;
        }

        Volatile.Write(ref _current, Task.Run(async () =>
        {
            try
            {
                return await RunHeldAsync(scheduled: false, lifetime.ApplicationStopping);
            }
            finally
            {
                _running.Release();
            }
        }));
        return true;
    }

    /// <summary>A scheduled snapshot: waits for one in progress to finish first.</summary>
    public async Task<SnapshotRun> RunScheduledAsync(CancellationToken cancellationToken)
    {
        await _running.WaitAsync(cancellationToken);
        try
        {
            return await RunHeldAsync(scheduled: true, cancellationToken);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>The complete snapshots in the destination, newest first.</summary>
    public async Task<SnapshotListing> ListAsync(CancellationToken cancellationToken)
    {
        using var target = OpenTarget();
        return await EventSnapshots.ListAsync(target.Target, cancellationToken);
    }

    /// <summary>When the next scheduled snapshot is due: an interval after the newest in the destination, or now.</summary>
    public async Task<DateTimeOffset> NextDueAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await ListAsync(cancellationToken)).Snapshots is [var newest, ..] ? newest.CreatedAt + options.Value.Interval : time.GetUtcNow();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return time.GetUtcNow();
        }
    }

    private async Task<SnapshotRun> RunHeldAsync(bool scheduled, CancellationToken cancellationToken)
    {
        var started = time.GetUtcNow();
        var settings = options.Value;
        SnapshotRun run;
        try
        {
            using var target = OpenTarget();
            var manifest = await EventSnapshots.CreateAsync(store, target.Target, started, Version, cancellationToken);
            string? warning = null;
            var pruned = new SnapshotPruneResult(0, 0, 0);
            try
            {
                pruned = await EventSnapshots.PruneAsync(target.Target, settings.Retain, settings.MaxAge, time.GetUtcNow(), manifest.Id, cancellationToken);
                if (pruned.Unreadable > 0)
                {
                    warning = $"{pruned.Unreadable} manifest(s) in the destination can't be read, so only expired manifests were deleted, not their files.";
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                warning = $"Retention failed: {ex.Message}";
                LogPruneFailed(ex);
            }

            run = new SnapshotRun(started, true, scheduled, manifest.Id, manifest.Files.Count, manifest.CopiedFiles, manifest.CopiedBytes, pruned.SnapshotsDeleted, null, warning);
            LogTaken(manifest.Id, Location, manifest.Files.Count, manifest.CopiedFiles, manifest.CopiedBytes, pruned.SnapshotsDeleted, pruned.FilesDeleted);
            _lastSuccess = run;
            await AuditAsync(
                AuditOutcome.Success,
                $"{(scheduled ? "Scheduled" : "On request")}: snapshot {manifest.Id} to {Location}; {Count(manifest.Segments, "segment")}, "
                + $"{Count(manifest.HotRows, "unsealed row")}, {Count(manifest.Files.Count, "file")} ({manifest.CopiedFiles.ToString(CultureInfo.InvariantCulture)} copied, "
                + $"{manifest.CopiedBytes.ToString(CultureInfo.InvariantCulture)} bytes); deleted {Count(pruned.SnapshotsDeleted, "older snapshot")}"
                + (warning is null ? "" : $". {warning}"),
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            run = new SnapshotRun(started, false, scheduled, null, 0, 0, 0, 0, ex.Message);
            LogFailed(ex, Location);
            try
            {
                await AuditAsync(AuditOutcome.Failure, $"{(scheduled ? "Scheduled" : "On request")}: {ex.Message}", cancellationToken);
            }
            catch (Exception auditError) when (!cancellationToken.IsCancellationRequested)
            {
                LogAuditFailed(auditError);
            }
        }

        _lastRun = run;
        return run;
    }

    private OpenedTarget OpenTarget() => new(SnapshotDestinations.Open(options.Value.Destination, store.DataPath, buckets));

    private async Task AuditAsync(AuditOutcome outcome, string details, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAuditLog>().RecordAsync(
            AuditActions.SnapshotCreate, SnapshotEndpoints.Target, details, outcome, AuditActor.System("event snapshot"), cancellationToken);
    }

    private static string Count(long n, string noun) => n == 1 ? $"1 {noun}" : $"{n.ToString(CultureInfo.InvariantCulture)} {noun}s";

    [LoggerMessage(LogLevel.Information, "Took event data snapshot {Id} in {Location}: {Files} files, {Copied} copied ({Bytes} bytes); deleted {Snapshots} older snapshots and {Deleted} files")]
    private partial void LogTaken(string id, string location, int files, int copied, long bytes, int snapshots, int deleted);

    [LoggerMessage(LogLevel.Error, "Event data snapshot to {Location} failed")]
    private partial void LogFailed(Exception exception, string location);

    [LoggerMessage(LogLevel.Warning, "Event data snapshot taken, but deleting older ones failed; the next snapshot tries again")]
    private partial void LogPruneFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Couldn't audit the event data snapshot")]
    private partial void LogAuditFailed(Exception exception);

    /// <summary>A target, disposed (its object storage client) with this.</summary>
    private readonly struct OpenedTarget(ISnapshotTarget target) : IDisposable
    {
        public ISnapshotTarget Target => target;

        public void Dispose() => (target as IDisposable)?.Dispose();
    }
}

/// <summary>
/// Takes scheduled snapshots while this node is the leader: the first an interval after the newest in the destination
/// (at once if there is none), then every <see cref="SnapshotOptions.Interval"/>. Off unless <see cref="SnapshotOptions.Enabled"/>.
/// </summary>
public sealed class SnapshotScheduler(EventSnapshotService snapshots, ILeaderElection leadership, IOptions<SnapshotOptions> options, TimeProvider time)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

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

/// <summary>Checks <c>Snapshots</c> at startup, against the store the server runs on (<paramref name="provider"/>).</summary>
internal sealed class SnapshotOptionsValidator(IOptions<StorageOptions> storage, string provider) : IValidateOptions<SnapshotOptions>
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

        if (SnapshotDestinations.Check(options.Destination, storage.Value.Archive) is { } problem)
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
        builder.Services.AddSingleton<IValidateOptions<SnapshotOptions>>(sp => new SnapshotOptionsValidator(sp.GetRequiredService<IOptions<StorageOptions>>(), provider));
        if (!provider.Equals(StorageOptions.EmbeddedProvider, StringComparison.OrdinalIgnoreCase))
        {
            return builder;
        }

        builder.Services.TryAddSingleton<SnapshotBucketClient>(sp =>
        {
            var archive = sp.GetRequiredService<IOptions<StorageOptions>>().Value.Archive;
            return bucket => new S3SegmentArchive(SnapshotDestinations.Connection(archive, bucket));
        });
        builder.Services.AddSingleton<EventSnapshotService>();
        builder.Services.AddHostedService<SnapshotScheduler>();
        builder.Services.AddHealthChecks().AddCheck<SnapshotHealthCheck>("snapshot");
        return builder;
    }
}
