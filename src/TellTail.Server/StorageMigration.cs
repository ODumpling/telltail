using System.Globalization;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Migration.Events;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>A ClickHouse server and database as entered in Settings › Storage. The password is never returned or logged.</summary>
public sealed record ClickHouseTarget(string Host, int Port, bool Secure, string Database, string Username, string? Password)
{
    public string ConnectionString => new ClickHouseConnectionStringBuilder
    {
        Host = Host,
        Port = (ushort)Port,
        Protocol = Secure ? "https" : "http",
        Database = Database,
        Username = Username,
        Password = Password ?? "",
    }.ConnectionString;

    /// <summary><c>host:port/database</c>, for the audit log and messages.</summary>
    public string Name => $"{Host}:{Port}/{Database}";
}

/// <summary>Where a migration goes, as shown to admins (no password).</summary>
public sealed record MigrationTarget(string Host, int Port, bool Secure, string Database, string Username)
{
    public static MigrationTarget Of(string connectionString)
    {
        var settings = new ClickHouseClientSettings(connectionString);
        return new MigrationTarget(
            settings.Host, settings.Port, string.Equals(settings.Protocol, "https", StringComparison.OrdinalIgnoreCase), settings.Database, settings.Username);
    }
}

/// <summary>
/// The embedded → ClickHouse event migration run inside the server (Settings › Storage), on top of
/// <see cref="ClickHouseMigration"/> and its state file, so it resumes where the CLI left off and vice versa:
/// <list type="bullet">
/// <item>Copy: in the background, the segments sealed before the start, then those sealed since (after a write
/// barrier, so none of their rows is still being dual-written). Restarted with the server unless paused; the pause
/// is a marker file next to the state, so it survives restarts too.</item>
/// <item>Cutover: needs the embedded store to itself, which this process has: it holds ingest writes
/// (<see cref="DualWriteStore.HoldWritesAsync"/>; requests wait in the ingest queue), seals the hot tables, copies
/// what is left, verifies per segment and per day and records the switch. From then on new batches go to ClickHouse
/// first; reads move to ClickHouse at the next start. Switching reads live would mean swapping every store and query
/// service under running requests; a restart is simpler and safe.</item>
/// </list>
/// </summary>
public sealed partial class StorageMigration(
    DuckDbEventStore store, DualWriteStore writes, string dataPath, TimeProvider time, ILogger<StorageMigration> logger)
    : IHostedService, IDisposable
{
    public const string PausedFileName = "migration/clickhouse.paused";

    /// <summary>How long a connection check waits for ClickHouse.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private volatile bool _stopRequested;
    private Task _copy = Task.CompletedTask;
    private string? _error;
    private string? _current;
    private DateTimeOffset _runStartedAt;
    private long _runRows;
    private bool _cuttingOver;
    private bool _cutOverHere;
    private MigrationVerification? _verification;

    /// <summary><c>host:port/database</c> of the migration started here, if any.</summary>
    public string? TargetName
    {
        get
        {
            try
            {
                return ReadState() is { } state && MigrationTarget.Of(state.ConnectionString) is var t ? $"{t.Host}:{t.Port}/{t.Database}" : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }

    private string PausedPath => Path.Combine(dataPath, PausedFileName);

    private bool Copying => !_copy.IsCompleted;

    /// <summary>Resumes a migration in progress unless it was paused (in the background: startup doesn't wait for ClickHouse).</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (ReadState() is { Phase: EventMigrationPhase.Backfilling } && !File.Exists(PausedPath))
        {
            LaunchCopy(null);
        }

        return Task.CompletedTask;
    }

    // The copy stops after the segment in progress (see StopCopyAsync); only if shutdown runs out of time is it cancelled.
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopRequested = true;
        await using (cancellationToken.Register(_stopping.Cancel))
        {
            await _copy.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await Stop();
    }

    // The host may dispose its services before stopping them (a failed start): stop the copy, keep the tokens usable.
    public void Dispose() => Stop().GetAwaiter().GetResult();

    private Task Stop() => _stopping.CancelAsync();

    /// <summary>
    /// Checks that ClickHouse answers within <see cref="ProbeTimeout"/> with these credentials and, for a new
    /// migration (<paramref name="requireEmpty"/>), that the database holds no events or spans yet.
    /// </summary>
    public static async Task<(bool Ok, string Message)> ProbeAsync(string connectionString, bool requireEmpty, CancellationToken cancellationToken)
    {
        var settings = new ClickHouseClientSettings(connectionString);
        var name = $"{settings.Host}:{settings.Port}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            // The database may not exist yet (the migration creates it).
            using var client = new ClickHouseClient(new ClickHouseClientSettings(settings) { Database = "default", Timeout = ProbeTimeout });
            var version = Convert.ToString(await client.ExecuteScalarAsync("SELECT version()", null, null, timeout.Token), CultureInfo.InvariantCulture) ?? "";
            version = version.Length <= 32 && version.All(c => char.IsAsciiDigit(c) || c == '.') ? version : "(unknown version)";
            var parameters = new ClickHouseParameterCollection();
            parameters.AddParameter("database", settings.Database);
            var exists = Convert.ToInt64(
                await client.ExecuteScalarAsync("SELECT count() FROM system.databases WHERE name = {database:String}", parameters, null, timeout.Token),
                CultureInfo.InvariantCulture) > 0;
            var rows = Convert.ToInt64(
                await client.ExecuteScalarAsync(
                    "SELECT coalesce(sum(total_rows), 0) FROM system.tables WHERE database = {database:String} AND name IN ('events', 'spans')",
                    parameters, null, timeout.Token),
                CultureInfo.InvariantCulture);
            if (requireEmpty && rows > 0)
            {
                return (false, $"Connected to ClickHouse {version}, but database {settings.Database} already holds events or spans. Choose an empty database.");
            }

            return (true, $"Connected to ClickHouse {version}. " + (exists ? $"Database {settings.Database} exists." : $"Database {settings.Database} will be created."));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, $"No answer from {name} within {ProbeTimeout.TotalSeconds:0} seconds. Check the host, port and that it serves HTTP(S).");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (false, $"Couldn't connect to {name}: {Describe(e)}");
        }
    }

    /// <summary>Starts a migration to <paramref name="target"/>: checks it, creates the schema, records the snapshot, starts copying.</summary>
    /// <returns><c>null</c> on success, else why not.</returns>
    public Task<MigrationRefusal?> BeginAsync(ClickHouseTarget target, CancellationToken cancellationToken) => ExclusiveAsync(async () =>
    {
        if (ReadState() is not null)
        {
            return Conflict("A migration was already started. Resume it, or delete migration/clickhouse.json in the data folder to start over.");
        }

        var (ok, message) = await ProbeAsync(target.ConnectionString, requireEmpty: true, cancellationToken);
        if (!ok)
        {
            return new MigrationRefusal(StatusCodes.Status400BadRequest, message);
        }

        var migration = await OpenAsync(target.ConnectionString, cancellationToken);
        if (migration.Refusal is not null)
        {
            return migration.Refusal;
        }

        File.Delete(PausedPath);
        _verification = null;
        LaunchCopy(migration.Migration);
        return null;
    });

    /// <summary>Stops copying (the segment being copied is redone on resume) and remembers that across restarts. Dual-writing goes on.</summary>
    public Task<MigrationRefusal?> PauseAsync() => ExclusiveAsync(async () =>
    {
        if (ReadState() is not { Phase: EventMigrationPhase.Backfilling })
        {
            return Conflict("No migration is in progress.");
        }

        await File.WriteAllTextAsync(PausedPath, "", CancellationToken.None);
        await StopCopyAsync();
        return null;
    });

    /// <summary>Copies what is left (after a pause, a failure or a restart).</summary>
    public Task<MigrationRefusal?> ResumeAsync(CancellationToken cancellationToken) => ExclusiveAsync(async () =>
    {
        if (ReadState() is not { Phase: EventMigrationPhase.Backfilling } state)
        {
            return Conflict("No migration is in progress.");
        }

        if (Copying)
        {
            return null;
        }

        var (ok, message) = await ProbeAsync(state.ConnectionString, requireEmpty: false, cancellationToken);
        if (!ok)
        {
            return new MigrationRefusal(StatusCodes.Status400BadRequest, message);
        }

        var migration = await OpenAsync(null, cancellationToken);
        if (migration.Refusal is not null)
        {
            return migration.Refusal;
        }

        File.Delete(PausedPath);
        LaunchCopy(migration.Migration);
        return null;
    });

    /// <summary>
    /// Holds ingest writes, seals, copies the rest, verifies and records the switch (see the class summary). Runs to
    /// the end even if the caller goes away. The verification is kept for <see cref="GetStatusAsync"/>, passed or not.
    /// </summary>
    public Task<MigrationRefusal?> CutOverAsync() => ExclusiveAsync(async () =>
    {
        var cancellationToken = _stopping.Token;
        if (ReadState() is not { Phase: EventMigrationPhase.Backfilling } state)
        {
            return Conflict("No migration is in progress.");
        }

        if (Copying)
        {
            return Conflict("Segments are still being copied. Wait until the copy finishes, then cut over.");
        }

        if (state.Snapshot.Any(p => !state.Copied.ContainsKey(p) && File.Exists(Path.Combine(dataPath, p))))
        {
            return Conflict("Not every segment is copied yet. Resume the copy and wait until it finishes, then cut over.");
        }

        var (ok, message) = await ProbeAsync(state.ConnectionString, requireEmpty: false, cancellationToken);
        if (!ok)
        {
            return new MigrationRefusal(StatusCodes.Status400BadRequest, message);
        }

        var opened = await OpenAsync(null, cancellationToken);
        if (opened.Refusal is not null)
        {
            return opened.Refusal;
        }

        using var migration = opened.Migration!;
        _cuttingOver = true;
        _stopRequested = false;
        _error = null;
        StartRun();
        try
        {
            using (await writes.HoldWritesAsync(cancellationToken))
            {
                LogCutOverStarted();
                var days = await migration.CutOverAsync(store, new SyncProgress(OnCopied), cancellationToken);
                writes.WriteClickHouseFirst();
                _cutOverHere = true;
                _verification = new MigrationVerification(true, time.GetUtcNow(), days, null);
            }

            File.Delete(PausedPath);
            LogCutOver();
            return null;
        }
        catch (VerificationFailedException e)
        {
            _verification = new MigrationVerification(false, time.GetUtcNow(), e.Days, e.Message);
            return Conflict($"{e.Message} Ingest has resumed; fix the cause and try again.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogCutOverFailed(e);
            return new MigrationRefusal(
                StatusCodes.Status500InternalServerError, $"The cutover failed and nothing was switched: {Describe(e)}");
        }
        finally
        {
            _cuttingOver = false;
            _current = null;
        }
    });

    public async Task<MigrationStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        EventMigrationState? state;
        try
        {
            state = ReadState();
        }
        catch (System.Text.Json.JsonException)
        {
            return new MigrationStatus(MigrationPhases.Failed, null, null, null, null, [], "The migration's state file can't be read.", null, false);
        }

        if (state is null)
        {
            return new MigrationStatus(MigrationPhases.None, null, null, null, null, [], _error, null, false);
        }

        var catalog = (await store.ListSegmentsAsync(cancellationToken)).Concat(await store.ListSpanSegmentsAsync(cancellationToken)).ToList();
        var done = catalog.Where(s => state.Copied.ContainsKey(s.Path)).ToList();
        var rowsTotal = catalog.Sum(s => s.Rows);
        var rowsDone = done.Sum(s => s.Rows);
        double? rate = null;
        double? eta = null;
        if ((Copying || _cuttingOver) && time.GetUtcNow() - _runStartedAt is { TotalSeconds: > 0 } elapsed && _runRows > 0)
        {
            rate = _runRows / elapsed.TotalSeconds;
            eta = Math.Max(0, rowsTotal - rowsDone) / rate;
        }

        var phase = state.Phase == EventMigrationPhase.CutOver ? MigrationPhases.CutOver
            : _cuttingOver ? MigrationPhases.CuttingOver
            : Copying ? MigrationPhases.Copying
            : File.Exists(PausedPath) ? MigrationPhases.Paused
            : _error is not null ? MigrationPhases.Failed
            : state.Snapshot.All(p => state.Copied.ContainsKey(p) || !File.Exists(Path.Combine(dataPath, p))) ? MigrationPhases.Ready
            : MigrationPhases.Stopped;

        return new MigrationStatus(
            phase,
            MigrationTarget.Of(state.ConnectionString),
            state.StartedAt,
            state.CutOverAt,
            new MigrationProgress(done.Count, catalog.Count, rowsDone, rowsTotal, rate, eta, _current),
            [.. state.Copied.Values.OrderByDescending(c => c.CopiedAt).Take(20)],
            _error,
            _verification,
            _cutOverHere);
    }

    private EventMigrationState? ReadState() => EventMigrationState.Read(dataPath);

    private async Task<MigrationRefusal?> ExclusiveAsync(Func<Task<MigrationRefusal?>> operation)
    {
        await _operations.WaitAsync(_stopping.Token);
        try
        {
            return await operation();
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task<(ClickHouseMigration? Migration, MigrationRefusal? Refusal)> OpenAsync(string? connectionString, CancellationToken cancellationToken)
    {
        try
        {
            return (await ClickHouseMigration.OpenAsync(dataPath, connectionString, cancellationToken), null);
        }
        catch (EventMigrationException e)
        {
            return (null, Conflict(e.Message));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (null, new MigrationRefusal(StatusCodes.Status400BadRequest, Describe(e)));
        }
    }

    // Called with the operations lock held (or at startup).
    private void LaunchCopy(ClickHouseMigration? opened)
    {
        _stopRequested = false;
        _error = null;
        StartRun();
        var cancellationToken = _stopping.Token;
        _copy = Task.Run(() => CopyAsync(opened, cancellationToken), CancellationToken.None);
    }

    /// <summary>
    /// Stops the copy once the segment in progress is copied and checkpointed. Cancelling mid-segment would leave its
    /// insert running in ClickHouse, and an immediate resume could then store the same rows twice.
    /// </summary>
    private async Task StopCopyAsync()
    {
        _stopRequested = true;
        await _copy.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task CopyAsync(ClickHouseMigration? opened, CancellationToken cancellationToken)
    {
        ClickHouseMigration? migration = opened;
        try
        {
            migration ??= await ClickHouseMigration.OpenAsync(dataPath, null, cancellationToken);
            var progress = new SyncProgress(OnCopied);
            await migration.BackfillAsync(progress, cancellationToken);
            ThrowIfStopRequested();

            // Segments sealed since the start may hold rows also dual-written. Waiting for the batch being written (a
            // barrier) means every row in the segments listed here has finished its dual-write, so none is stored twice.
            var sealedSince = (await store.ListSegmentsAsync(cancellationToken)).Concat(await store.ListSpanSegmentsAsync(cancellationToken))
                .OrderBy(s => s.MinTimestamp).Select(s => s.Path).ToList();
            using (await writes.HoldWritesAsync(cancellationToken))
            {
            }

            await migration.CatchUpAsync(sealedSince, progress, cancellationToken);
            LogCopied();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _stopRequested)
        {
        }
        catch (Exception e)
        {
            _error = Describe(e);
            LogCopyFailed(e);
        }
        finally
        {
            _current = null;
            migration?.Dispose();
        }
    }

    private void StartRun()
    {
        _runStartedAt = time.GetUtcNow();
        _runRows = 0;
        _current = null;
    }

    // Reported after each segment's checkpoint: where a pause takes effect.
    private void OnCopied(EventMigrationProgress progress)
    {
        _runRows += progress.Rows;
        _current = progress.Path;
        ThrowIfStopRequested();
    }

    private void ThrowIfStopRequested()
    {
        if (_stopRequested)
        {
            throw new OperationCanceledException("Paused.");
        }
    }

    private static MigrationRefusal Conflict(string message) => new(StatusCodes.Status409Conflict, message);

    /// <summary>
    /// An error for the admin, worded here: never text from the target (it could echo the credentials). Local file
    /// errors and the migration's own refusals keep their message; the server log has the full exception.
    /// </summary>
    private static string Describe(Exception e)
    {
        var inner = e.GetBaseException();
        return e switch
        {
            EventMigrationException => e.Message,
            ClickHouseServerException { ErrorCode: 516 } => "ClickHouse refused the user name or password.",
            ClickHouseServerException { ErrorCode: 497 } => "The ClickHouse user lacks a permission the migration needs (error 497).",
            ClickHouseServerException server => $"ClickHouse returned error {server.ErrorCode}; its server log has the details.",
            HttpRequestException when inner is System.Net.Sockets.SocketException socket => $"Couldn't connect ({socket.SocketErrorCode}).",
            HttpRequestException => "The server didn't answer as ClickHouse over HTTP(S). Check the port and the HTTPS setting.",
            IOException or UnauthorizedAccessException => e.Message,
            _ => $"Unexpected error ({e.GetType().Name}); the server log has the details.",
        };
    }

    [LoggerMessage(LogLevel.Information, "ClickHouse migration: every sealed segment is copied; ready to cut over")]
    private partial void LogCopied();

    [LoggerMessage(LogLevel.Error, "ClickHouse migration: copying failed; resume it from Settings › Storage")]
    private partial void LogCopyFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: cutover started; ingest writes are held until it ends")]
    private partial void LogCutOverStarted();

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: cut over. New events go to ClickHouse; restart the server to read from it")]
    private partial void LogCutOver();

    [LoggerMessage(LogLevel.Error, "ClickHouse migration: the cutover failed; nothing was switched")]
    private partial void LogCutOverFailed(Exception exception);

    /// <summary>Reports on the calling thread.</summary>
    private sealed class SyncProgress(Action<EventMigrationProgress> report) : IProgress<EventMigrationProgress>
    {
        public void Report(EventMigrationProgress value) => report(value);
    }
}

/// <summary>Why a migration request was refused: HTTP status and a message for the admin.</summary>
public sealed record MigrationRefusal(int Status, string Message);

public static class MigrationPhases
{
    public const string None = "none";
    public const string Copying = "copying";
    public const string Paused = "paused";
    public const string Stopped = "stopped";
    public const string Failed = "failed";
    public const string Ready = "ready";
    public const string CuttingOver = "cuttingOver";
    public const string CutOver = "cutOver";
}

/// <summary>Sealed segments (events and spans) as cataloged now, and how many are in ClickHouse; rate and ETA while copying.</summary>
public sealed record MigrationProgress(
    int SegmentsDone, int SegmentsTotal, long RowsDone, long RowsTotal, double? RowsPerSecond, double? EtaSeconds, string? Current);

/// <summary>The cutover's per-day counts; <paramref name="Message"/> says why it failed.</summary>
public sealed record MigrationVerification(bool Passed, DateTimeOffset At, IReadOnlyList<DayCount> Days, string? Message);

/// <param name="RecentSegments">The newest per-segment checkpoints: each was verified present in ClickHouse.</param>
/// <param name="RestartRequired">This process cut over: new events go to ClickHouse, reads move at the next start.</param>
public sealed record MigrationStatus(
    string Phase,
    MigrationTarget? Target,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CutOverAt,
    MigrationProgress? Progress,
    IReadOnlyList<SegmentCheckpoint> RecentSegments,
    string? Error,
    MigrationVerification? Verification,
    bool RestartRequired);
