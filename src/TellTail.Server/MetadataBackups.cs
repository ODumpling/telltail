using System.Globalization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using TellTail.Core;
using TellTail.Core.Cluster;
using TellTail.Core.Rollups;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Migration;
using TellTail.Shipping;

namespace TellTail.Server;

/// <summary><c>Backup:*</c> (read at startup): scheduled, encrypted backups of the metadata store to a folder.</summary>
public sealed class BackupOptions
{
    public const string SectionName = "Backup";

    /// <summary>Longest <see cref="Interval"/>.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(30);

    /// <summary>Shortest <see cref="Interval"/>.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

    /// <summary>Writes a backup every <see cref="Interval"/> (on the cluster leader). Needs <see cref="Passphrase"/> or <see cref="PassphraseFile"/>.</summary>
    public bool Enabled { get; set; }

    /// <summary>Folder for scheduled backups, relative to the data folder (or absolute).</summary>
    public string Directory { get; set; } = "backups";

    /// <summary>Time between scheduled backups (1 minute to 30 days); the first is due an interval after the newest in the folder.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>Scheduled backups kept (newest first); older ones are deleted after each backup.</summary>
    public int Retain { get; set; } = 7;

    /// <summary>Also delete scheduled backups older than this (the one just written is always kept); zero keeps them by count only.</summary>
    public TimeSpan MaxAge { get; set; }

    /// <summary>The passphrase scheduled backups are encrypted with (at least 12 characters). Never logged.</summary>
    public string? Passphrase { get; set; }

    /// <summary>A file whose first line is the passphrase instead (relative to the content root), read before each backup.</summary>
    public string? PassphraseFile { get; set; }
}

/// <summary>A scheduled backup: when it ran, and the file it wrote or why it failed.</summary>
public sealed record BackupRun(DateTimeOffset At, bool Succeeded, string? File, int Rows, string? Error);

/// <summary>A scheduled backup file in <see cref="BackupOptions.Directory"/>.</summary>
public sealed record BackupFile(string Name, long Size, DateTimeOffset CreatedAt);

/// <summary>
/// Backs up and restores the metadata store (<see cref="MetadataBackup"/>) for the API, and writes scheduled backups
/// with retention (<see cref="BackupScheduler"/>). One restore runs at a time: it replaces the metadata (and records
/// itself in the audit log) in one transaction under the <see cref="UserAuthentication.UserGate"/>, with this node's alert
/// evaluations and HTTP check runs paused (<see cref="MetadataRestoreGate"/>; in scaled mode they run on the leader, so
/// only a restore on the leader pauses them), then makes this node's caches read it again (other nodes pick it up on
/// their next refresh).
/// </summary>
public sealed partial class MetadataBackups(
    IServiceScopeFactory scopes,
    IServiceProvider services,
    IOptions<BackupOptions> options,
    UserAuthentication.UserGate gate,
    MetadataRestoreGate restores,
    IHostEnvironment environment,
    FailureText failures,
    TimeProvider time,
    ILogger<MetadataBackups> logger)
{
    /// <summary>Fewest characters a passphrase may have.</summary>
    public const int MinPassphraseLength = 12;

    /// <summary>Largest archive a restore takes.</summary>
    public const long MaxArchiveBytes = MetadataBackup.MaxArchiveBytes;

    private const string FilePrefix = "telltail-metadata-";
    private const string StampFormat = "yyyyMMdd-HHmmss-fff";

    private static readonly string Version = BuildInfo.FromAssembly(typeof(MetadataBackups).Assembly).Version;

    private readonly SemaphoreSlim _scheduled = new(1, 1);
    private readonly SemaphoreSlim _restoring = new(1, 1);
    private volatile BackupRun? _lastRun;
    private volatile BackupRun? _lastSuccess;

    /// <summary>PBKDF2 iterations for new backups (tests use fewer).</summary>
    internal int Iterations { get; set; } = BackupCipher.DefaultIterations;

    /// <summary>
    /// How long a backup's copy (SQLite) keeps trying while the metadata store is locked, and the most a busy refusal's
    /// audit entry waits (tests shorten it). Null: the store's command timeout (and 5 s for the refusal's entry).
    /// </summary>
    internal TimeSpan? BusyTimeout { get; set; }

    /// <summary>How long recording a refusal waits for the metadata store after it was found busy (best effort).</summary>
    internal TimeSpan RefusalAuditTimeout => BusyTimeout is { } wait && wait < TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(5);

    /// <summary>This node's last scheduled backup, if it ran one since it started.</summary>
    public BackupRun? LastRun => _lastRun;

    /// <summary>This node's last successful scheduled backup.</summary>
    public BackupRun? LastSuccess => _lastSuccess;

    /// <summary>The scheduled backups folder (absolute).</summary>
    public string Directory => Path.GetFullPath(options.Value.Directory, EventStorage.ResolveDataPath(services));

    public static string FileName(DateTimeOffset at) =>
        FilePrefix + at.UtcDateTime.ToString(StampFormat, CultureInfo.InvariantCulture) + MetadataBackup.FileExtension;

    /// <summary>Why <paramref name="passphrase"/> can't encrypt a backup, or null.</summary>
    public static string? CheckPassphrase(string? passphrase) =>
        passphrase is null || passphrase.Length < MinPassphraseLength ? $"Use a passphrase of at least {MinPassphraseLength} characters." : null;

    /// <summary>An encrypted backup of the metadata store now.</summary>
    public async Task<(byte[] Archive, BackupSummary Summary)> CreateAsync(string passphrase, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        return await MetadataBackup.CreateAsync(db, passphrase, Version, time.GetUtcNow(), cancellationToken, Iterations, BusyTimeout);
    }

    /// <summary>
    /// Replaces the metadata with the backup read from <paramref name="archive"/> (see <see cref="MetadataBackup.Open(MetadataDbContext, Stream, string)"/>
    /// for what is refused, as a <see cref="BackupException"/>; <see cref="BackupError.Busy"/> while another restore runs)
    /// and records it in the audit log (<c>backup.restore</c>, the request's user) in the same transaction, then reloads
    /// this node's caches.
    /// </summary>
    public async Task<BackupSummary> RestoreAsync(Stream archive, string passphrase, CancellationToken cancellationToken)
    {
        // Taken before decrypting: two restores would hold two decrypted copies (and derive two keys) at once.
        if (!_restoring.Wait(0, CancellationToken.None))
        {
            throw new BackupException(BackupError.Busy, "A restore is already running.");
        }

        try
        {
            BackupContents contents;
            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();

                // Key derivation is deliberately slow: off the request thread.
                contents = await Task.Run(() => MetadataBackup.Open(db, archive, passphrase), cancellationToken);
                var summary = contents.Summary;
                // Only this node's evaluations and runs: in scaled mode the leader's, unless this is the leader (see MetadataRestoreGate).
                using (await restores.PauseAsync(cancellationToken))
                {
                    try
                    {
                        await using var held = await gate.EnterAsync(db, cancellationToken);
                        // Read once nothing else restores: what the event store holds now.
                        var restored = await RestoredRollupsAsync(cancellationToken);
                        await MetadataBackup.RestoreAsync(db, contents, time, cancellationToken, restored);
                        await scope.ServiceProvider.GetRequiredService<IAuditLog>().RecordAsync(
                            AuditActions.BackupRestore,
                            BackupEndpoints.Target,
                            $"{Rows(summary.Rows)} in {summary.Tables.Count} tables from a backup taken {summary.CreatedAt.ToString("u", CultureInfo.InvariantCulture)} (schema {summary.Schema}, {summary.Provider})",
                            cancellationToken: cancellationToken);
                        await held.CommitAsync(cancellationToken);
                    }
                    catch (Exception ex) when (ex is not BackupException && MetadataBackup.IsBusy(ex))
                    {
                        // Taking the write lock, or committing.
                        throw new BackupException(BackupError.Busy, "The metadata store is busy (a lock couldn't be taken); nothing was restored. Try again.", ex);
                    }
                }
            }

            LogRestored(contents.Summary.Rows, contents.Summary.Schema, contents.Summary.CreatedAt);
            await ReloadAsync();
            return contents.Summary;
        }
        finally
        {
            _restoring.Release();
        }
    }

    /// <summary>
    /// The data keys of the rollups the event store holds as restored from a snapshot and no definition has built since
    /// (<see cref="RollupProgress.Restored"/>): a restored definition keeps such a key. None when the store can't list them
    /// (the definitions are then built again from the events, as before snapshots held rollups); a restored rollup this
    /// misses is kept by the next restore while <see cref="RollupRunner.RestoredKeep"/> lasts.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> RestoredRollupsAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<IRollupStore>() is not { } store)
        {
            return new HashSet<Guid>();
        }

        try
        {
            // Not those whose wait is over: the runner may be deleting them.
            var now = time.GetUtcNow();
            return (await store.ListRollupsAsync(cancellationToken))
                .Where(r => r.Value.Restored is { } restored && now - restored < RollupRunner.RestoredKeep).Select(r => r.Key).ToHashSet();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogRestoredRollupsUnlisted(ex);
            return new HashSet<Guid>();
        }
    }

    /// <summary>The scheduled backups in <see cref="Directory"/>, newest first.</summary>
    public IReadOnlyList<BackupFile> Files()
    {
        var folder = Directory;
        if (!System.IO.Directory.Exists(folder))
        {
            return [];
        }

        return
        [
            .. System.IO.Directory.EnumerateFiles(folder, FilePrefix + "*" + MetadataBackup.FileExtension)
                .Select(path => (Path: path, At: StampOf(Path.GetFileName(path))))
                .Where(f => f.At is not null)
                .OrderByDescending(f => f.At)
                .Select(f => new BackupFile(Path.GetFileName(f.Path), new FileInfo(f.Path).Length, f.At!.Value)),
        ];
    }

    /// <summary>When the next scheduled backup is due: an interval after the newest in the folder, or now.</summary>
    public DateTimeOffset NextDue()
    {
        try
        {
            return Files() is [var newest, ..] ? newest.CreatedAt + options.Value.Interval : time.GetUtcNow();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return time.GetUtcNow();
        }
    }

    /// <summary>
    /// Writes a scheduled backup (a temporary file, renamed when complete) and deletes the ones past
    /// <see cref="BackupOptions.Retain"/> and <see cref="BackupOptions.MaxAge"/>. Failures are logged, audited and
    /// kept in <see cref="LastRun"/> (and the <c>backup</c> health check), never thrown.
    /// </summary>
    public async Task<BackupRun> RunScheduledAsync(CancellationToken cancellationToken)
    {
        await _scheduled.WaitAsync(cancellationToken);
        try
        {
            var started = time.GetUtcNow();
            BackupRun run;
            try
            {
                var passphrase = await ReadPassphraseAsync(cancellationToken);
                var (archive, summary) = await CreateAsync(passphrase, cancellationToken);
                var folder = Directory;
                CreatePrivateDirectory(folder);
                DeleteStaleTemporaryFiles(folder);

                var name = FileName(summary.CreatedAt);
                var path = Path.Combine(folder, name);
                var temporary = path + ".tmp";
                await using (var file = new FileStream(temporary, PrivateFile()))
                {
                    await file.WriteAsync(archive, cancellationToken);
                    await file.FlushAsync(cancellationToken);
                    file.Flush(flushToDisk: true);
                }

                File.Move(temporary, path, overwrite: false);
                var deleted = Prune(folder, name, summary.CreatedAt);
                run = new BackupRun(started, true, name, summary.Rows, null);
                LogWritten(path, summary.Rows, deleted);
                await AuditAsync(AuditOutcome.Success, $"Scheduled: {name}, {Rows(summary.Rows)} in {summary.Tables.Count} tables; schema {summary.Schema}", cancellationToken);
                _lastSuccess = run;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                run = new BackupRun(started, false, null, 0, failures.Of(ex));
                LogFailed(ex);
                try
                {
                    await AuditAsync(AuditOutcome.Failure, $"Scheduled: {run.Error}", cancellationToken);
                }
                catch (Exception auditError) when (!cancellationToken.IsCancellationRequested)
                {
                    // The metadata store may be what failed; the log has it.
                    LogAuditFailed(auditError);
                }
            }

            _lastRun = run;
            return run;
        }
        finally
        {
            _scheduled.Release();
        }
    }

    /// <summary>
    /// Deletes temporary files a backup left behind (a crash, a full disk) once they are an interval old (at least an
    /// hour): on a folder the nodes share, a newer one may be the previous leader's, still being written.
    /// </summary>
    private void DeleteStaleTemporaryFiles(string folder)
    {
        var age = options.Value.Interval > TimeSpan.FromHours(1) ? options.Value.Interval : TimeSpan.FromHours(1);
        var before = time.GetUtcNow() - age;
        foreach (var stale in System.IO.Directory.EnumerateFiles(folder, FilePrefix + "*" + MetadataBackup.FileExtension + ".tmp"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(stale) < before.UtcDateTime)
                {
                    File.Delete(stale);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still open (or not ours): the next backup tries again; this one goes ahead.
                LogStaleNotDeleted(stale, ex);
            }
        }
    }

    internal static string Rows(int rows) => rows == 1 ? "1 row" : $"{rows.ToString(CultureInfo.InvariantCulture)} rows";

    private async Task<string> ReadPassphraseAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var passphrase = settings.PassphraseFile is { Length: > 0 } file
            ? SecretFile.FirstLine(await File.ReadAllTextAsync(Path.GetFullPath(file, environment.ContentRootPath), cancellationToken))
            : settings.Passphrase;
        return CheckPassphrase(passphrase) is { } problem ? throw new InvalidOperationException($"Backup passphrase: {problem}") : passphrase!;
    }

    /// <summary>
    /// Deletes backups in the folder (files named like scheduled ones) past the count and age limits, newest first, never
    /// <paramref name="written"/> (the one just written, which counts as kept); returns how many.
    /// </summary>
    private int Prune(string folder, string written, DateTimeOffset now)
    {
        var settings = options.Value;
        var kept = 1;
        var deleted = 0;
        foreach (var file in Files().Where(f => f.Name != written))
        {
            if (kept < settings.Retain && (settings.MaxAge <= TimeSpan.Zero || now - file.CreatedAt <= settings.MaxAge))
            {
                kept++;
                continue;
            }

            File.Delete(Path.Combine(folder, file.Name));
            deleted++;
        }

        return deleted;
    }

    private async Task AuditAsync(AuditOutcome outcome, string details, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IAuditLog>().RecordAsync(
            AuditActions.BackupCreate, BackupEndpoints.Target, details, outcome, AuditActor.System("scheduled backup"), cancellationToken);
    }

    /// <summary>After a restore: this node's caches read the metadata again (other nodes on their next refresh).</summary>
    private async Task ReloadAsync()
    {
        services.GetService<IngestFilters>()?.Invalidate();
        services.GetService<PublicKeyOrigins>()?.Invalidate();
        if (services.GetService<LookupTableCache>() is { } lookupTables)
        {
            // Read here (not by ingest), before the pipelines that use them.
            lookupTables.Invalidate();
            await lookupTables.RefreshAsync(CancellationToken.None);
        }

        services.GetService<ParsingPipelines>()?.Invalidate();
        services.GetService<IngestRedaction>()?.Invalidate();
        services.GetService<HttpCheckScheduler>()?.Invalidate();
        services.GetService<RollupCatalog>()?.Invalidate();
        services.GetService<PinVerdicts>()?.Clear();
        if (services.GetService<PluginSupervisor>() is { } plugins)
        {
            try
            {
                await plugins.ReloadAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Restored: the next refresh picks it up (and logs why this one failed).
                LogReloadFailed(ex);
                plugins.Invalidate();
            }
        }

        if (services.GetService<EventForwarder>() is { } forwarder)
        {
            try
            {
                await forwarder.ReloadAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                LogReloadFailed(ex);
            }
        }
    }

    private static DateTimeOffset? StampOf(string name) =>
        name.StartsWith(FilePrefix, StringComparison.Ordinal) && name.EndsWith(MetadataBackup.FileExtension, StringComparison.Ordinal)
            && DateTime.TryParseExact(
                name[FilePrefix.Length..^MetadataBackup.FileExtension.Length], StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? new DateTimeOffset(at, TimeSpan.Zero)
            : null;

    private static void CreatePrivateDirectory(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(folder);
        }
        else
        {
            System.IO.Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static FileStreamOptions PrivateFile()
    {
        var file = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
        {
            file.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return file;
    }

    [LoggerMessage(LogLevel.Information, "Wrote metadata backup {Path} ({Rows} rows); deleted {Deleted} older backups")]
    private partial void LogWritten(string path, int rows, int deleted);

    [LoggerMessage(LogLevel.Error, "Scheduled metadata backup failed")]
    private partial void LogFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Couldn't delete the stale temporary backup file {Path}")]
    private partial void LogStaleNotDeleted(string path, Exception exception);

    [LoggerMessage(LogLevel.Warning, "Couldn't audit the scheduled metadata backup")]
    private partial void LogAuditFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Restored metadata saved, but reloading it on this node failed; the next refresh picks it up")]
    private partial void LogReloadFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Restored the metadata store from a backup ({Rows} rows, schema {Schema}, taken {CreatedAt})")]
    private partial void LogRestored(int rows, string schema, DateTimeOffset createdAt);

    [LoggerMessage(LogLevel.Warning, "Listing the rollups the event store holds failed: restored rollups are built again from the events, not from buckets restored from a snapshot")]
    private partial void LogRestoredRollupsUnlisted(Exception exception);
}

/// <summary>
/// Writes scheduled metadata backups while this node is the leader (one node writes them cluster-wide): the first an
/// interval after the newest in the folder (at once if there is none), then every <see cref="BackupOptions.Interval"/>.
/// Off unless <see cref="BackupOptions.Enabled"/>.
/// </summary>
public sealed class BackupScheduler(MetadataBackups backups, ILeaderElection leadership, IOptions<BackupOptions> options, TimeProvider time)
    : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Value.Enabled ? leadership.RunWhileLeaderAsync(RunTermAsync, stoppingToken) : Task.CompletedTask;

    private async Task RunTermAsync(CancellationToken cancellationToken)
    {
        var wait = backups.NextDue() - time.GetUtcNow();
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait < options.Value.Interval ? wait : options.Value.Interval, time, cancellationToken);
        }

        using var timer = new PeriodicTimer(options.Value.Interval, time);
        do
        {
            await backups.RunScheduledAsync(cancellationToken);
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }
}

/// <summary>Degraded while the last scheduled metadata backup on this node failed.</summary>
internal sealed class BackupHealthCheck(MetadataBackups backups) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(backups.LastRun is { Succeeded: false } run
            ? HealthCheckResult.Degraded($"The last scheduled metadata backup failed at {run.At:O}.")
            : HealthCheckResult.Healthy());
}

public static class MetadataBackupRegistration
{
    public static IHostApplicationBuilder AddMetadataBackups(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<BackupOptions>()
            .BindConfiguration(BackupOptions.SectionName)
            .Validate(
                o => o.Interval >= BackupOptions.MinInterval && o.Interval <= BackupOptions.MaxInterval,
                "Backup: Interval must be from 1 minute to 30 days.")
            .Validate(o => o.Retain >= 1 && o.MaxAge >= TimeSpan.Zero, "Backup: Retain must be at least 1, and MaxAge not negative.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Directory), "Backup: Directory must be set.")
            .Validate(
                o => !o.Enabled || !string.IsNullOrEmpty(o.PassphraseFile) || MetadataBackups.CheckPassphrase(o.Passphrase) is null,
                $"Backup: Enabled needs Passphrase (at least {MetadataBackups.MinPassphraseLength} characters) or PassphraseFile.")
            .ValidateOnStart();
        builder.Services.AddSingleton<MetadataBackups>();
        builder.Services.AddHostedService<BackupScheduler>();
        builder.Services.AddHealthChecks().AddCheck<BackupHealthCheck>("backup");
        return builder;
    }
}
