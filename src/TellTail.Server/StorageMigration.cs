using System.Globalization;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Migration.Events;
using TellTail.Storage.ClickHouse;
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
/// is a marker file next to the state, so it survives restarts too. A pause takes effect once the segment in progress
/// is checkpointed (shown as pausing until then).</item>
/// <item>Cutover: pauses retention on the embedded store for its whole run (a segment deleted midway would fail it).
/// First, with ingest flowing, it copies what was sealed since and counts ClickHouse per day. Then it needs
/// the embedded store to itself, which this process has: it holds ingest writes
/// (<see cref="DualWriteStore.HoldWritesAsync"/>; requests wait in the ingest queue), seals the hot tables, copies
/// what is left, verifies per segment and per day (recounting only days the new segments touch), copies the rollups'
/// buckets (their builder paused from before the hold, and kept paused once switched: <see cref="RollupRunner.PauseAsync"/>)
/// and records the switch. From then on new batches go to ClickHouse first; reads move to ClickHouse at the next start. Switching
/// reads live would mean swapping every store and query service under running requests; a restart is simpler and safe.</item>
/// </list>
/// </summary>
public sealed partial class StorageMigration(
    DuckDbEventStore store, DualWriteStore writes, string dataPath, TimeProvider time, ILogger<StorageMigration> logger, RollupRunner? rollups = null)
    : IHostedService, IDisposable
{
    public const string PausedFileName = "migration/clickhouse.paused";

    /// <summary>How long a connection check waits for ClickHouse.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long shutdown waits for an interrupted cutover to unwind (release ingest, report) once out of time.</summary>
    private static readonly TimeSpan InterruptGrace = TimeSpan.FromSeconds(5);

    private static readonly MigrationRefusal ShuttingDown =
        new(StatusCodes.Status503ServiceUnavailable, "The server is shutting down; try again once it is back.", Retryable: true);

    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private volatile bool _stopRequested;
    private volatile bool _shuttingDown;
    private readonly Lock _requestsLock = new();
    private int _requests;
    private TaskCompletionSource _requestsDone = Done();
    private Task _copy = Task.CompletedTask;
    private string? _error;
    private bool _lostFrameNames;

    // A cutover stopped by lost frame names (_error is its): a name lost since its segment's copy (staged again to check
    // it) leaves the resume the wizard then offers nothing to copy, so its choice is for the cutovers that follow too,
    // saved in the state until one switches or a copy stops at lost frame names (EventMigrationState.CutOverUnknownFrames; #334, #347). A
    // resume after a copy's error chooses for that copy only.
    private bool _cutOverLostFrameNames;
    private string? _current;
    private DateTimeOffset _runStartedAt;
    private long _runRows;
    private bool _cuttingOver;
    private bool _cutOverHere;

    // The rollup builder's pause from a cutover that switched: kept until the server stops (it restarts on ClickHouse).
    private IDisposable? _rollupsPaused;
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
            catch (Exception e) when (IsUnreadable(e))
            {
                return null;
            }
        }
    }

    /// <summary>For the admin: the state file exists but can't be used.</summary>
    private static string StateUnreadable =>
        $"The migration's state file ({EventMigrationState.FileName} in the data folder) can't be read. Restore it from a backup, " +
        "or delete it and start over into an empty ClickHouse database. Until then the server stays on the embedded store.";

    private string PausedPath => Path.Combine(dataPath, PausedFileName);

    private bool Copying => !_copy.IsCompleted;

    /// <summary>
    /// Resumes a migration in progress unless it was paused (in the background: startup doesn't wait for ClickHouse).
    /// An unreadable state file is logged and shown in the wizard; it doesn't stop the server.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (ReadState() is { Phase: EventMigrationPhase.Backfilling } && !File.Exists(PausedPath))
            {
                LaunchCopy(null);
            }
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            LogStateUnreadable(e, EventMigrationState.PathIn(dataPath));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Lets admin requests in progress (a cutover) finish and be audited, and the copy's segment in progress. Only if
    /// shutdown runs out of time are they cancelled: a cutover then reports, and is audited, within <see cref="InterruptGrace"/>.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _shuttingDown = true;
        _stopRequested = true;
        await using (cancellationToken.Register(_stopping.Cancel))
        {
            Task requests;
            lock (_requestsLock)
            {
                requests = _requestsDone.Task;
            }

            await requests.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await requests.WaitAsync(InterruptGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            await _copy.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        await Stop();
    }

    /// <summary>
    /// Runs an admin request's change and its audit entry; shutdown waits for both (see <see cref="StopAsync"/>).
    /// </summary>
    public async Task<T> RequestAsync<T>(Func<Task<T>> request)
    {
        lock (_requestsLock)
        {
            if (_requests++ == 0)
            {
                _requestsDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        try
        {
            return await request();
        }
        finally
        {
            lock (_requestsLock)
            {
                if (--_requests == 0)
                {
                    _requestsDone.TrySetResult();
                }
            }
        }
    }

    private static TaskCompletionSource Done()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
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
        var settings = ClickHouseConnections.Settings(connectionString);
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

        MigrationRefusal? ArchivedRefusal() => store.ArchivedTotals.Segments is > 0 and var archived
            ? Conflict($"{archived} segments are archived in object storage; the migration copies local segment files only. Migrating archived data isn't supported yet.")
            : null;

        if (ArchivedRefusal() is { } refused)
        {
            return refused;
        }

        var (ok, message) = await ProbeAsync(target.ConnectionString, requireEmpty: true, cancellationToken);
        if (!ok)
        {
            return new MigrationRefusal(StatusCodes.Status400BadRequest, message);
        }

        (ClickHouseMigration? Migration, MigrationRefusal? Refusal) migration;

        // Checked again, paused from the check until the state file is written: an archive pass stops (it checks for a
        // pause before archiving each segment and again right before its swap commits) and one archiving a segment now
        // finishes first, so none is archived in between (say during the probe). Once the state file exists, archive
        // passes refuse (rewrites aren't allowed) for the rest of the migration.
        using (await store.PauseRetentionAsync(cancellationToken))
        {
            if (ArchivedRefusal() is { } archivedMeanwhile)
            {
                return archivedMeanwhile;
            }

            migration = await OpenAsync(target.ConnectionString, cancellationToken);
        }

        if (migration.Refusal is not null)
        {
            return migration.Refusal;
        }

        File.Delete(PausedPath);
        _verification = null;
        // A migration started over (its state file deleted) is told nothing an earlier one's cutover was: its new state
        // holds no choice.
        _cutOverLostFrameNames = false;
        LaunchCopy(migration.Migration);
        return null;
    });

    /// <summary>
    /// Stops copying once the segment in progress is copied and checkpointed (until then the status says pausing), and
    /// remembers that across restarts. Returns at once. Dual-writing goes on.
    /// </summary>
    public Task<MigrationRefusal?> PauseAsync() => ExclusiveAsync(async () =>
    {
        if (ReadState() is not { Phase: EventMigrationPhase.Backfilling })
        {
            return Conflict("No migration is in progress.");
        }

        await File.WriteAllTextAsync(PausedPath, "", CancellationToken.None);
        _stopRequested = true;
        return null;
    });

    /// <summary>
    /// Copies what is left (after a pause, a failure or a restart). <paramref name="unknownFrames"/>, for this run only:
    /// what the copy does with profile frame names lost with a frames file (<see cref="MigrationStatus.LostFrameNames"/>);
    /// after a cutover stopped at them, for the cutovers that follow too, saved in the state
    /// (<see cref="EventMigrationState.CutOverUnknownFrames"/>).
    /// </summary>
    public Task<MigrationRefusal?> ResumeAsync(UnknownFrameNames unknownFrames, CancellationToken cancellationToken) => ExclusiveAsync(async () =>
    {
        if (ReadState() is not { Phase: EventMigrationPhase.Backfilling } state)
        {
            return Conflict("No migration is in progress.");
        }

        if (Copying)
        {
            return _stopRequested ? Conflict("Still pausing: the segment being copied finishes first. Resume once it says paused.") : null;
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

        try
        {
            if (_cutOverLostFrameNames)
            {
                migration.Migration!.ChooseCutOverUnknownFrames(unknownFrames);
            }
        }
        catch (Exception e)
        {
            migration.Migration!.Dispose();
            if (!IsUnreadable(e))
            {
                throw;
            }

            LogChoiceNotSaved(e);
            return new MigrationRefusal(StatusCodes.Status500InternalServerError, $"Couldn't save the choice in the state file: {Describe(e)}");
        }

        File.Delete(PausedPath);
        _cutOverLostFrameNames = false;
        LaunchCopy(migration.Migration, unknownFrames);
        return null;
    });

    /// <summary>
    /// Copies what was sealed since the copy, then holds ingest writes, seals, copies the rest, verifies and records the
    /// switch (see the class summary). Runs to the end even if the caller goes away; only shutdown running out of time
    /// interrupts it, before anything is switched. The verification is kept for <see cref="GetStatusAsync"/>, passed or not.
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
        migration.UnknownFrames = migration.State.CutOverUnknownFrames;
        _cutOverLostFrameNames = false;

        // An earlier attempt's check isn't this one's (one refused before or without a check shows none).
        _verification = null;
        _stopRequested = false;
        _error = null;
        _lostFrameNames = false;
        StartRun();
        var progress = new SyncProgress(p => OnCopied(p, pausable: false));
        try
        {
            // Retention deleting a segment the cutover copies or counts would fail it; the pause waits for a pass running now.
            using var retentionPause = await store.PauseRetentionAsync(cancellationToken);
            _cuttingOver = true;

            // Outside the hold, so it only covers what is sealed from here on (see CopyAsync for the barrier).
            var sealedSince = await ListSegmentsAsync(cancellationToken);
            using (await writes.HoldWritesAsync(cancellationToken))
            {
            }

            var baseline = await migration.PrepareCutOverAsync(sealedSince, progress, cancellationToken, store);

            // The cutover copies the rollups' buckets as they are: nothing builds them from here (a pass running now ends
            // first, before ingest is held). Switched, they're built on ClickHouse once the server restarts there, from
            // where the copy left them (late events noted meanwhile included), so the pause is kept until then.
            var rollupsPause = rollups is null ? null : await rollups.PauseAsync(cancellationToken);
            TimeSpan held;
            try
            {
                // What a snapshot restored here carried of how far retention may have deleted events, into the server's
                // record: the store that holds it stays behind (rollups off, no pass took it in yet).
                if (rollups is not null)
                {
                    await rollups.AdoptRestoredRetentionAsync(cancellationToken);
                }

                using (await writes.HoldWritesAsync(cancellationToken))
                {
                    LogCutOverStarted();
                    var holding = time.GetTimestamp();
                    var days = await migration.CutOverAsync(store, progress, cancellationToken, baseline);
                    writes.WriteClickHouseFirst();
                    _cutOverHere = true;
                    (_rollupsPaused, rollupsPause) = (rollupsPause, null);
                    _verification = new MigrationVerification(true, time.GetUtcNow(), days, null);
                    held = time.GetElapsedTime(holding);
                }
            }
            finally
            {
                rollupsPause?.Dispose();
            }

            File.Delete(PausedPath);
            LogCutOver(held);
            return null;
        }
        catch (VerificationFailedException e)
        {
            _verification = new MigrationVerification(false, time.GetUtcNow(), e.Days, e.Summary, e.Recovery);
            return Conflict($"{e.Message} Ingest has resumed. {e.Recovery}", e.Retryable);
        }
        catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown ran out of time. The switch is recorded last, so nothing was switched.
            LogCutOverInterrupted(e);
            return new MigrationRefusal(
                StatusCodes.Status503ServiceUnavailable, "The server shut down during the cutover; nothing was switched. Cut over again once it is back.", Retryable: true);
        }
        catch (RetryableMigrationException e)
        {
            // A condition to wait out or end (a mutation still running, the tables changed during the check): a refusal,
            // as the others, and the message says what to do.
            LogCutOverRefused(e.Message);
            return Conflict($"The cutover stopped; nothing was switched. {e.Message}", retryable: true);
        }
        catch (Exception e)
        {
            LogCutOverFailed(e);
            if (e is LostFrameNamesException)
            {
                // Shown with the status, so the wizard offers resuming with placeholders (then cutting over again).
                _error = Describe(e);
                _lostFrameNames = true;
                _cutOverLostFrameNames = true;
            }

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
        // Before the state file: a copy that ends after it is read would otherwise show its new phase with the old progress.
        var copying = Copying;
        var cuttingOver = _cuttingOver;
        var stopRequested = _stopRequested;
        var cutOverStopped = _cutOverLostFrameNames;
        EventMigrationState? state;
        try
        {
            state = ReadState();
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            return new MigrationStatus(MigrationPhases.Failed, null, null, null, null, [], StateUnreadable, null, false);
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
        if ((copying || cuttingOver) && time.GetUtcNow() - _runStartedAt is { TotalSeconds: > 0 } elapsed && _runRows > 0)
        {
            rate = _runRows / elapsed.TotalSeconds;
            eta = Math.Max(0, rowsTotal - rowsDone) / rate;
        }

        var phase = state.Phase == EventMigrationPhase.CutOver ? MigrationPhases.CutOver
            : cuttingOver ? MigrationPhases.CuttingOver
            : copying ? (stopRequested ? MigrationPhases.Pausing : MigrationPhases.Copying)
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
            // Without the frame ids copied as placeholders that a state an earlier build wrote holds inline (possibly many).
            [.. state.Copied.Values.OrderByDescending(c => c.CopiedAt).Take(20).Select(c => c with { PlaceholderFrames = null })],
            _error,
            _verification,
            _cutOverHere)
        {
            LostFrameNames = _lostFrameNames && _error is not null && !copying,
            CutOverStopped = cutOverStopped && _error is not null && !copying,
            CutOverPlaceholders = state.CutOverUnknownFrames == UnknownFrameNames.Placeholder,
        };
    }

    private EventMigrationState? ReadState() => EventMigrationState.Read(dataPath);

    private static bool IsUnreadable(Exception e) => e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException;

    /// <summary>One change at a time. An unreadable state file and shutdown are refusals, so the endpoint audits them.</summary>
    private async Task<MigrationRefusal?> ExclusiveAsync(Func<Task<MigrationRefusal?>> operation)
    {
        try
        {
            await _operations.WaitAsync(_stopping.Token);
        }
        catch (OperationCanceledException)
        {
            return ShuttingDown;
        }

        try
        {
            return _shuttingDown ? ShuttingDown : await operation();
        }
        catch (System.Text.Json.JsonException e)
        {
            LogStateUnreadable(e, EventMigrationState.PathIn(dataPath));
            return Conflict(StateUnreadable);
        }
        catch (OperationCanceledException e) when (_stopping.IsCancellationRequested)
        {
            LogInterrupted(e);
            return ShuttingDown;
        }
        finally
        {
            _operations.Release();
        }
    }

    // Every signal's segments, for the catch-up (metric points and profile samples are dual-written too).
    private async Task<List<string>> ListSegmentsAsync(CancellationToken cancellationToken) =>
    [
        .. (await store.ListSegmentsAsync(cancellationToken))
            .Concat(await store.ListSpanSegmentsAsync(cancellationToken))
            .Concat(await store.ListMetricSegmentsAsync(cancellationToken))
            .Concat(await store.ListProfileSegmentsAsync(cancellationToken))
            .OrderBy(s => s.MinTimestamp).Select(s => s.Path),
    ];

    private async Task<(ClickHouseMigration? Migration, MigrationRefusal? Refusal)> OpenAsync(string? connectionString, CancellationToken cancellationToken)
    {
        try
        {
            return (WithStore(await ClickHouseMigration.OpenAsync(dataPath, connectionString, cancellationToken)), null);
        }
        catch (EventMigrationException e)
        {
            return (null, Conflict(e.Message, e is RetryableMigrationException));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return (null, new MigrationRefusal(StatusCodes.Status400BadRequest, Describe(e)));
        }
    }

    // Called with the operations lock held (or at startup).
    // Names a lost profile frames file held may be in the hot table, which this process has open.
    private ClickHouseMigration WithStore(ClickHouseMigration migration)
    {
        migration.HotFrameNames = store.ReadHotFrameNamesAsync;
        return migration;
    }

    private void LaunchCopy(ClickHouseMigration? opened, UnknownFrameNames unknownFrames = UnknownFrameNames.Fail)
    {
        _stopRequested = false;
        _error = null;
        _lostFrameNames = false;
        StartRun();
        var cancellationToken = _stopping.Token;
        _copy = Task.Run(() => CopyAsync(opened, unknownFrames, cancellationToken), CancellationToken.None);
    }

    private async Task CopyAsync(ClickHouseMigration? opened, UnknownFrameNames unknownFrames, CancellationToken cancellationToken)
    {
        ClickHouseMigration? migration = opened;
        try
        {
            migration ??= WithStore(await ClickHouseMigration.OpenAsync(dataPath, null, cancellationToken));
            migration.UnknownFrames = unknownFrames;
            var progress = new SyncProgress(p => OnCopied(p, pausable: true));
            await migration.BackfillAsync(progress, cancellationToken);
            ThrowIfStopRequested();

            // Segments sealed since the start may hold rows also dual-written. Waiting for the batch being written (a
            // barrier) means every row in the segments listed here has finished its dual-write, so none is stored twice.
            var sealedSince = await ListSegmentsAsync(cancellationToken);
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
            _lostFrameNames = e is LostFrameNamesException;
            LogCopyFailed(e);

            // Stopped at lost frame names: the wizard offers this error's own choice now, for the copy only, which
            // replaces the cutovers'. Other errors (ClickHouse unreachable, something to wait out) keep it.
            if (e is LostFrameNamesException)
            {
                try
                {
                    migration?.ChooseCutOverUnknownFrames(UnknownFrameNames.Fail);
                }
                catch (Exception write) when (IsUnreadable(write))
                {
                    LogChoiceNotReset(write);
                }
            }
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

    // Reported after each segment's checkpoint: where a pause (or shutdown) stops the copy. Cancelling mid-segment would
    // leave its inserts running in ClickHouse until the redo stops them. A cutover isn't paused.
    private void OnCopied(EventMigrationProgress progress, bool pausable)
    {
        _runRows += progress.Rows;
        _current = progress.Path;
        if (progress.UnknownFrames > 0)
        {
            LogUnknownFramesCopied(progress.Path, progress.UnknownFrames);
        }

        if (pausable)
        {
            ThrowIfStopRequested();
        }
    }

    private void ThrowIfStopRequested()
    {
        if (_stopRequested)
        {
            throw new OperationCanceledException("Paused.");
        }
    }

    private static MigrationRefusal Conflict(string message, bool retryable = false) => new(StatusCodes.Status409Conflict, message, retryable);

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
            OperationCanceledException or TimeoutException => "ClickHouse didn't answer in time.",
            HttpRequestException when inner is System.Net.Sockets.SocketException socket => $"Couldn't connect ({socket.SocketErrorCode}).",
            HttpRequestException => "The server didn't answer as ClickHouse over HTTP(S). Check the port and the HTTPS setting.",
            IOException or UnauthorizedAccessException => e.Message,
            _ => $"Unexpected error ({e.GetType().Name}); the server log has the details.",
        };
    }

    [LoggerMessage(LogLevel.Information, "ClickHouse migration: every sealed segment is copied; ready to cut over")]
    private partial void LogCopied();

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: copied profile segment {Path} with {Count} lost frame names as <unknown frame …>, as asked")]
    private partial void LogUnknownFramesCopied(string path, int count);

    [LoggerMessage(LogLevel.Error, "ClickHouse migration: copying failed; resume it from Settings › Storage")]
    private partial void LogCopyFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: couldn't drop the cutover's placeholder choice after the copy stopped at lost frame names")]
    private partial void LogChoiceNotReset(Exception exception);

    [LoggerMessage(LogLevel.Error, "ClickHouse migration: couldn't save the cutover's placeholder choice; nothing resumed")]
    private partial void LogChoiceNotSaved(Exception exception);

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: cutover started; ingest writes are held until it ends")]
    private partial void LogCutOverStarted();

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: cut over (ingest held for {Held}). New events go to ClickHouse; restart the server to read from it")]
    private partial void LogCutOver(TimeSpan held);

    [LoggerMessage(LogLevel.Error, "ClickHouse migration: the cutover failed; nothing was switched")]
    private partial void LogCutOverFailed(Exception exception);

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: the cutover stopped, nothing was switched; cut over again later: {Reason}")]
    private partial void LogCutOverRefused(string reason);

    [LoggerMessage(LogLevel.Error, "ClickHouse migration: shutdown interrupted the cutover; nothing was switched")]
    private partial void LogCutOverInterrupted(Exception exception);

    [LoggerMessage(LogLevel.Warning, "ClickHouse migration: shutdown interrupted a change before it switched anything")]
    private partial void LogInterrupted(Exception exception);

    [LoggerMessage(LogLevel.Error, "ClickHouse migration: the state file {Path} can't be read; the server stays on the embedded store and the wizard shows the error")]
    private partial void LogStateUnreadable(Exception exception, string path);

    /// <summary>Reports on the calling thread.</summary>
    private sealed class SyncProgress(Action<EventMigrationProgress> report) : IProgress<EventMigrationProgress>
    {
        public void Report(EventMigrationProgress value) => report(value);
    }
}

/// <summary>Why a migration request was refused: HTTP status and a message for the admin.</summary>
/// <param name="Retryable">
/// Nothing to fix: the same request can succeed once a condition passes (waited out or ended as the message says), so the
/// wizard shows it as a warning; the problem says <c>retryable: true</c>.
/// </param>
public sealed record MigrationRefusal(int Status, string Message, bool Retryable = false);

public static class MigrationPhases
{
    public const string None = "none";
    public const string Copying = "copying";
    public const string Pausing = "pausing";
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

/// <summary>
/// The cutover's per-day counts; <paramref name="Message"/> says why it failed and <paramref name="Recovery"/> what to do
/// (<see cref="VerificationFailedException.Recovery"/>).
/// </summary>
public sealed record MigrationVerification(bool Passed, DateTimeOffset At, IReadOnlyList<DayCount> Days, string? Message, string? Recovery = null);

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
    bool RestartRequired)
{
    /// <summary>
    /// The copy stopped at a profile segment whose frames file is lost, some of its frame names nowhere else (<see cref="Error"/>
    /// names the file): resuming with <c>unknownFrames=placeholder</c> copies them as <c>&lt;unknown frame …&gt;</c>.
    /// </summary>
    public bool LostFrameNames { get; init; }

    /// <summary>
    /// The <see cref="Error"/> is a cutover's (stopped at lost frame names, with <see cref="LostFrameNames"/>): the copy
    /// had finished; the cutover stopped, nothing switched.
    /// </summary>
    public bool CutOverStopped { get; init; }

    /// <summary>
    /// The next cutover copies frame names lost since the copy as <c>&lt;unknown frame …&gt;</c>, as the admin chose after
    /// one stopped at them (<see cref="EventMigrationState.CutOverUnknownFrames"/>): until a cutover switches or a copy stops at lost frame names.
    /// </summary>
    public bool CutOverPlaceholders { get; init; }
}
