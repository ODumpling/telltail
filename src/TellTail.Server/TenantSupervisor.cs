using System.Collections.Concurrent;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TellTail.Core;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;
using TellTail.Data.Users;
using TellTail.Query.Sql;

namespace TellTail.Server;

/// <summary>What a tenant is doing on this node.</summary>
internal enum TenantStatus
{
    /// <summary>Not meant to run: disabled, or being made or removed.</summary>
    Stopped,

    Starting,
    Running,

    /// <summary>It couldn't start, or stopped by itself; it is started again after a while.</summary>
    Failed,
}

/// <summary>How much a tenant holds and takes in, in numbers only: nothing of what its events say.</summary>
internal sealed record TenantOverview(int Users, long Events, long StorageBytes, double EventsPerMinute, DateTimeOffset? LastEventAt);

/// <summary>A tenant as this node sees it.</summary>
internal sealed record TenantReport(
    Tenant Tenant, TenantStatus Status, string? Error, DateTimeOffset? NextAttemptAt, long Errors, DateTimeOffset? LastErrorAt, TenantOverview? Overview);

/// <summary>Why a change to a tenant was refused: the HTTP status and what to tell the super-admin.</summary>
internal sealed record TenantRefusal(int StatusCode, string Title, string? Detail = null);

/// <summary>
/// Runs the tenants: keeps a <see cref="TenantApp"/> going for each active one in the registry, and carries out what
/// super-admins change. Every node reads the registry every <see cref="TenantOptions.RefreshInterval"/>, so a change made on
/// one reaches the others. A tenant that fails to start, or stops by itself, is tried again (after 5 seconds, then twice
/// as long each time up to 5 minutes, until it has run for that long) and holds nothing else up.
/// </summary>
internal sealed partial class TenantSupervisor(
    TenantOptions options,
    TenantStorage storage,
    TenantRedisUsers redisUsers,
    TenantRegistry registry,
    TenantApps apps,
    IConfiguration configuration,
    IServiceProvider services,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<TenantSupervisor> logger) : BackgroundService
{
    /// <summary>Tenants starting at once: each opens stores, runs migrations and reads its caches.</summary>
    private const int MaxStarting = 2;

    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(5);

    /// <summary>How long a node that can't read the registry still trusts what it read, when others may have changed it.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(1);

    /// <summary>How long one read of the registry may take, with the wait for a change to it that is under way.</summary>
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long after its disable every node has stopped a tenant. The last to are those that can't read the registry: after
    /// <see cref="StaleAfter"/> and one more try (<see cref="NextRead"/>), and then requests and jobs still get to finish.
    /// </summary>
    internal static readonly TimeSpan StoppedAfter = StaleAfter + TimeSpan.FromMinutes(1);

    /// <summary>How long a node may take to make a tenant before another one takes it for given up.</summary>
    internal static readonly TimeSpan CreateTimeout = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan OverviewLifetime = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OverviewTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(6);

    private readonly bool _cluster = ClusterOptions.From(configuration).Enabled;
    private readonly ConcurrentDictionary<Guid, Slot> _slots = new();
    private readonly SemaphoreSlim _starting = new(MaxStarting, MaxStarting);

    // Held while what should run is decided (the registry read or written, and slots marked), never while a tenant starts or
    // stops: a read that began before a change can't undo it.
    private readonly SemaphoreSlim _deciding = new(1, 1);
    private volatile IReadOnlyDictionary<string, Slot> _routes = new Dictionary<string, Slot>(StringComparer.Ordinal);
    private volatile TenantApp? _console;
    private volatile bool _stopped;
    private long _readAt = long.MinValue;

    /// <summary>The super-admins' console, once it runs.</summary>
    public TenantApp? Console => _console;

    /// <summary>
    /// The active tenant at <paramref name="slug"/>: whether there is one, and its app when it can take requests. In a
    /// cluster, a node that hasn't been able to read the registry for a while serves none: one may have been disabled.
    /// </summary>
    public (bool Found, TenantApp? App) Route(string slug) =>
        _routes.TryGetValue(slug, out var slot) ? (true, Stale ? null : slot.App) : (false, null);

    /// <summary>Whether this node hasn't been able to read the registry for so long that others count on it having stopped its tenants.</summary>
    private bool Stale => _cluster && time.GetElapsedTime(Interlocked.Read(ref _readAt)) >= StaleAfter;

    /// <summary>
    /// Learns which tenants there are before the server takes requests, so theirs are asked to come back (503) until they
    /// run, as for any tenant that isn't running, and not told that there is no such tenant (404).
    /// </summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        var asked = time.GetTimestamp();
        var tenants = await registry.ListAsync(cancellationToken);
        Interlocked.Exchange(ref _readAt, asked);
        _routes = tenants.Where(t => t.State == TenantState.Active).ToDictionary(t => t.Slug, t => _slots.GetOrAdd(t.Id, _ => new Slot(t)), StringComparer.Ordinal);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // After the default tenant: the process's server, and what tenants take from it, is up then.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        using (stoppingToken.Register(() => started.TrySetCanceled(stoppingToken)))
        {
            await started.Task;
        }

        // Before the server drains its requests: tenants' live tails would hold it up until they are told.
        using var stopping = lifetime.ApplicationStopping.Register(() =>
        {
            _console?.BeginStop();
            foreach (var slot in _slots.Values)
            {
                slot.App?.BeginStop();
            }
        });

        var pruned = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (_console is null)
            {
                try
                {
                    _console = await apps.StartConsoleAsync(services, this, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogConsoleFailed(ex);
                }
            }

            var read = false;
            try
            {
                await ReconcileAsync(stoppingToken);
                read = true;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                LogRegistryUnreadable(ex);
                StopStale();
            }

            // Not while the registry can't be read: the next try may be due just in time (NextRead).
            if (read && time.GetUtcNow() is var now && now - pruned >= PruneInterval)
            {
                pruned = now;
                try
                {
                    using var pruning = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    pruning.CancelAfter(ReadTimeout);
                    await registry.PruneAuditAsync(pruning.Token);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    LogPruneFailed(ex);
                }
            }

            await Task.Delay(_cluster ? NextRead(options.RefreshInterval, time.GetElapsedTime(Interlocked.Read(ref _readAt))) : options.RefreshInterval, time, stoppingToken);
        }
    }

    /// <summary>
    /// How long to wait before the registry is read again: not past the moment at which what was read
    /// <paramref name="sinceRead"/> ago goes stale, so that this node knows then whether to stop its tenants.
    /// </summary>
    internal static TimeSpan NextRead(TimeSpan refreshInterval, TimeSpan sinceRead) =>
        StaleAfter - sinceRead is var left && left > TimeSpan.Zero && left < refreshInterval ? left : refreshInterval;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _stopped = true;

        // Their routes stay: until the process is gone they answer 503.
        await Task.WhenAll(_slots.Values.Select(slot =>
        {
            slot.Wanted = false;
            return StopAsync(slot, cancellationToken);
        }));
        if (_console is { } console)
        {
            _console = null;
            await console.StopAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Once <see cref="Stale"/>, this node takes no requests for its tenants. One of them may have been disabled on another
    /// node, which ends its open live tails and its jobs too: so all are stopped, until the registry can be read again.
    /// </summary>
    /// <remarks>
    /// Without <see cref="_deciding"/>: a change that hangs on the registry holds that, and others count on this in time. One
    /// that gets through meanwhile and starts a tenant is looked at again the next time round.
    /// </remarks>
    private void StopStale()
    {
        // One being created isn't active, unless it is served already: then only the answer to that was lost.
        var routes = _routes;
        if (!Stale || _slots.Values.Where(s => (!s.Creating || routes.GetValueOrDefault(s.Tenant.Slug) == s) && (s.App is not null || s.CancelStart is not null)).ToList() is not { Count: > 0 } running)
        {
            return;
        }

        LogStale(running.Count);
        foreach (var slot in running)
        {
            slot.Wanted = false;
            InBackground(() => StopAsync(slot, lifetime.ApplicationStopping));
        }
    }

    /// <summary>Reads the registry, then starts what should run and stops what shouldn't, without waiting for either.</summary>
    internal async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        // Waiting for a change under way is part of the read's time: it may hang on the registry too.
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reading.CancelAfter(ReadTimeout);
        await _deciding.WaitAsync(reading.Token);
        try
        {
            // As of when it was asked: what another node changes while the answer is on its way isn't in it.
            var asked = time.GetTimestamp();
            var tenants = await registry.ListAsync(reading.Token);
            Interlocked.Exchange(ref _readAt, asked);
            var routes = new Dictionary<string, Slot>(StringComparer.Ordinal);
            foreach (var tenant in tenants)
            {
                // Those that don't run too: what this node holds of one goes when it is deleted on another.
                var slot = _slots.GetOrAdd(tenant.Id, _ => new Slot(tenant));
                if ((slot.Tenant.StorageProvider, slot.Tenant.MetadataProvider) != (tenant.StorageProvider, tenant.MetadataProvider))
                {
                    // Its data was moved (MigrateCommand): what failed it is likely gone, so it is tried now, not after the wait.
                    slot.NextAttemptAt = null;
                    slot.Failures = 0;
                }

                slot.Tenant = tenant;
                if (tenant.State != TenantState.Active)
                {
                    continue;
                }

                slot.Wanted = true;
                routes[tenant.Slug] = slot;
                if (slot.App is null && !slot.Busy && (slot.NextAttemptAt is not { } at || at <= time.GetUtcNow()))
                {
                    InBackground(() => StartAsync(slot));
                }
            }

            _routes = routes;
            var known = tenants.Select(t => t.Id).ToHashSet();
            foreach (var (id, slot) in _slots)
            {
                if (routes.GetValueOrDefault(slot.Tenant.Slug) == slot || slot.Creating)
                {
                    continue;
                }

                slot.Wanted = false;
                var gone = !known.Contains(id);
                if (slot.App is not null || slot.CancelStart is not null || gone || (slot.Status != TenantStatus.Stopped && !slot.Busy))
                {
                    InBackground(() => StopLeftoverAsync(id, slot, gone));
                }
            }
        }
        finally
        {
            _deciding.Release();
        }
    }

    /// <summary>Stops a tenant another node disabled, and forgets one it deleted.</summary>
    private async Task StopLeftoverAsync(Guid id, Slot slot, bool gone)
    {
        await StopAsync(slot, lifetime.ApplicationStopping);
        if (gone && !slot.Wanted && _slots.TryRemove(id, out _) && slot.Tenant.State != TenantState.Adopting && storage.Of(slot.Tenant) is { KeptInFolder: false } stores)
        {
            // This node's queues: the one that deleted the tenant couldn't reach them. Not those of an adoption that was given
            // up (ForgetAsync): it puts them back.
            TenantStorage.DropFolder(stores);
        }
    }

    private void InBackground(Func<Task> work) => _ = Task.Run(async () =>
    {
        try
        {
            await work();
        }
        catch (Exception ex)
        {
            LogBackgroundFailed(ex);
        }
    });

    /// <summary>Starts the tenant if it is wanted and not running; a failure is kept in the slot, not thrown.</summary>
    private async Task StartAsync(Slot slot)
    {
        await slot.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (slot.App is not null || !slot.Wanted || _stopped)
            {
                return;
            }

            slot.Status = TenantStatus.Starting;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            slot.CancelStart = cancel;
            try
            {
                await StartAppAsync(slot, cancel.Token);
                slot.Error = null;
                slot.NextAttemptAt = null;
                LogStarted(slot.Tenant.Slug);
            }
            catch (Exception) when (cancel.IsCancellationRequested)
            {
                slot.Status = TenantStatus.Stopped;
            }
            catch (Exception ex)
            {
                Failed(slot, ex);
            }
            finally
            {
                slot.CancelStart = null;
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>
    /// What super-admins are told of a failure: a <see cref="TenantStorageException"/>'s own words (it names what is missing;
    /// its inner exception is for the log), else the cause's.
    /// </summary>
    private string Shown(Exception exception) =>
        services.GetRequiredService<FailureText>().Of(exception is TenantStorageException ? exception : exception.GetBaseException());

    private void Failed(Slot slot, Exception exception)
    {
        var wait = TimeSpan.FromTicks(Math.Min(LastRetry.Ticks, FirstRetry.Ticks << Math.Min(slot.Failures, 10)));
        slot.Failures++;
        slot.Error = Shown(exception);
        slot.NextAttemptAt = time.GetUtcNow() + wait;
        slot.Status = TenantStatus.Failed;
        LogStartFailed(exception, slot.Tenant.Slug, wait);
    }

    /// <summary>Opens the tenant's stores and starts its app; the caller holds the slot's gate.</summary>
    private async Task<TenantApp> StartAppAsync(Slot slot, CancellationToken cancellationToken)
    {
        await _starting.WaitAsync(cancellationToken);
        try
        {
            var stores = storage.Of(slot.Tenant);
            await storage.CheckAsync(stores, cancellationToken);
            await storage.EnsureUsersAsync(stores, cancellationToken);
            stores = stores with { Redis = await redisUsers.EnsureAsync(slot.Tenant, cancellationToken) };
            TenantApp app;
            try
            {
                (app, slot.Errors) = await apps.StartTenantAsync(services, stores, cancellationToken);
            }
            catch
            {
                TenantStorage.ReleaseFiles(stores);
                redisUsers.Forget(slot.Tenant);
                throw;
            }

            slot.Overview = null;
            slot.Status = TenantStatus.Running;
            slot.StartedAt = time.GetTimestamp();
            slot.App = app;

            // A job that fails stops its host, as it does the process; here that is one tenant, started again.
            app.Stopping.Register(() =>
            {
                if (slot.Wanted && !lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    InBackground(() => StoppedByItselfAsync(slot, app));
                }
            });
            return app;
        }
        finally
        {
            _starting.Release();
        }
    }

    private async Task StoppedByItselfAsync(Slot slot, TenantApp app)
    {
        await slot.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (slot.App == app)
            {
                // One that stops soon after every start waits ever longer, as one that can't start does.
                if (time.GetElapsedTime(slot.StartedAt) >= LastRetry)
                {
                    slot.Failures = 0;
                }

                await StopAppAsync(slot, app, lifetime.ApplicationStopping);
                Failed(slot, new InvalidOperationException("The tenant stopped by itself: one of its background jobs failed. The server's log says which."));
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>Stops the tenant and waits until it is gone. The caller has marked it unwanted, so nothing starts it meanwhile.</summary>
    private async Task StopAsync(Slot slot, CancellationToken cancellationToken)
    {
        try
        {
            slot.CancelStart?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It just finished starting, or failed to.
        }

        await slot.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (slot.App is { } app)
            {
                await StopAppAsync(slot, app, cancellationToken);
                LogStopped(slot.Tenant.Slug);
            }

            slot.Status = TenantStatus.Stopped;
            slot.Error = null;
            slot.NextAttemptAt = null;
            slot.Failures = 0;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private async Task StopAppAsync(Slot slot, TenantApp app, CancellationToken cancellationToken)
    {
        slot.App = null;
        try
        {
            await app.StopAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            LogStopFailed(ex, slot.Tenant.Slug);
        }
        finally
        {
            TenantStorage.ReleaseFiles(storage.Of(slot.Tenant));
            redisUsers.Forget(slot.Tenant);
        }
    }

    // What super-admins do (TenantConsole), on this node; the others follow when they next read the registry.

    /// <summary>The most tenants there can be; null without a limit.</summary>
    internal int? Limit => options.Limit(storage.Embedded);

    /// <summary>
    /// Makes a tenant with its first Admin, and serves it once it runs. Whatever fails is undone; what can't be undone stays
    /// in the registry, to be deleted.
    /// </summary>
    /// <returns>The tenant, or why there is none: a refusal, or what is wrong with the Admin's user name or password.</returns>
    public async Task<(Tenant? Tenant, TenantRefusal? Refusal, IResult? Invalid)> CreateAsync(
        string slug, string name, string? userName, string? password, AuditActor actor, CancellationToken cancellationToken)
    {
        Tenant? tenant;
        Slot slot;
        await _deciding.WaitAsync(cancellationToken);
        try
        {
            if (Limit is { } limit && (await registry.ListAsync(cancellationToken)).Count >= limit)
            {
                return (null, new(StatusCodes.Status409Conflict, $"There can be at most {limit} tenants", options.MaxTenants is null
                    ? "That many fit in this machine's memory (Tenants:MemoryBytes each, beside the default tenant); set Tenants:MaxTenants to allow more."
                    : "Set Tenants:MaxTenants to allow more."), null);
            }

            tenant = await registry.AddAsync(slug, name, cancellationToken);
            if (tenant is null)
            {
                return (null, new(StatusCodes.Status409Conflict, $"There is a tenant {slug} already"), null);
            }

            // From here on the end of the request doesn't stop it: it finishes, or is undone.
            slot = new Slot(tenant) { Creating = true, Wanted = true };
            _slots[tenant.Id] = slot;
        }
        finally
        {
            _deciding.Release();
        }

        var stores = storage.Of(tenant);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        timeout.CancelAfter(CreateTimeout);
        IResult? invalid = null;
        try
        {
            await storage.CreateAsync(stores, timeout.Token);
            TenantApp app;
            await slot.Gate.WaitAsync(timeout.Token);
            try
            {
                app = await StartAppAsync(slot, timeout.Token);
            }
            finally
            {
                slot.Gate.Release();
            }

            invalid = await AddAdminAsync(app, userName, password, "Created the tenant's first Admin", actor, timeout.Token);
            if (invalid is null)
            {
                await ActivateAsync(slot, TenantState.Provisioning, timeout.Token);
                LogCreated(slug);
                return (slot.Tenant, null, null);
            }
        }
        catch (Exception ex)
        {
            LogCreateFailed(ex, slug);
            if (!await UndoAsync(slot, stores))
            {
                return (slot.Tenant, null, null);
            }

            return (null, new(StatusCodes.Status500InternalServerError, $"The tenant {slug} couldn't be created", Shown(ex)), null);
        }

        await UndoAsync(slot, stores);
        return (null, null, invalid);
    }

    /// <summary>Calls the slot's tenant active, in the registry and here; false when it isn't in the state <paramref name="from"/> (any more).</summary>
    private async Task<bool> ActivateAsync(Slot slot, TenantState from, CancellationToken cancellationToken)
    {
        await _deciding.WaitAsync(cancellationToken);
        try
        {
            if (await registry.SetStateAsync(slot.Tenant.Id, [from], TenantState.Active, cancellationToken) is not { } active)
            {
                return from == TenantState.Provisioning ? throw new InvalidOperationException("The tenant was deleted while it was being created.") : false;
            }

            // Nothing that may fail from here on: it is active, and others may know already.
            Activated(slot, active);
            return true;
        }
        finally
        {
            _deciding.Release();
        }
    }

    /// <summary>Serves the tenant here, as the registry has it as active. The caller holds <see cref="_deciding"/>.</summary>
    private void Activated(Slot slot, Tenant active)
    {
        slot.Tenant = active;
        slot.Wanted = true;
        slot.Creating = false;
        _slots[active.Id] = slot;
        _routes = new Dictionary<string, Slot>(_routes, StringComparer.Ordinal) { [active.Slug] = slot };
    }

    /// <summary>
    /// Removes what was made of a tenant; what can't be removed stays in the registry. False, with nothing removed, when the
    /// tenant is there after all: it was made active, and only the answer to that was lost. It may be disabled again by now.
    /// </summary>
    private async Task<bool> UndoAsync(Slot slot, TenantStores stores)
    {
        try
        {
            // First, and only if it isn't active: another node may be serving it by now.
            var kept = false;
            await _deciding.WaitAsync(CancellationToken.None);
            try
            {
                if (await registry.SetStateAsync(slot.Tenant.Id, [TenantState.Provisioning], TenantState.Deleting, CancellationToken.None) is null
                    && await registry.FindAsync(slot.Tenant.Slug, CancellationToken.None) is { State: not TenantState.Deleting } there && there.Id == slot.Tenant.Id)
                {
                    if (there.State == TenantState.Active)
                    {
                        Activated(slot, there);
                        return false;
                    }

                    // It may have been served here for a moment, if this node read that it was active.
                    kept = true;
                    Unroute(there);
                    slot.Tenant = there;
                }

                slot.Wanted = false;
                slot.Creating = !kept;
            }
            finally
            {
                _deciding.Release();
            }

            await StopAsync(slot, CancellationToken.None);
            if (kept)
            {
                return false;
            }

            await storage.DropAsync(stores, CancellationToken.None);
            await redisUsers.DropAsync(stores.Tenant, CancellationToken.None);
            await registry.RemoveAsync(stores.Tenant.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogUndoFailed(ex, stores.Tenant.Slug);
            slot.Wanted = false;
            await StopAsync(slot, CancellationToken.None);
        }

        _slots.TryRemove(stores.Tenant.Id, out _);
        return true;
    }

    /// <summary>Adds an Admin to a running tenant; both null once done.</summary>
    public async Task<(TenantRefusal? Refusal, IResult? Invalid)> AddAdminAsync(
        Tenant tenant, string? userName, string? password, AuditActor actor, CancellationToken cancellationToken)
    {
        // By its id: a tenant made since with the same name is another one.
        var slot = _routes.GetValueOrDefault(tenant.Slug) is { } routed && routed.Tenant.Id == tenant.Id ? routed : null;
        return slot is null || Stale || slot.App is not { } app
            ? (new(StatusCodes.Status409Conflict, slot is null ? $"The tenant {tenant.Slug} isn't active" : $"The tenant {tenant.Slug} isn't running now; try again shortly"), null)
            : (null, await AddAdminAsync(app, userName, password, "Added an Admin", actor, cancellationToken));
    }

    // In the tenant's own container, with its own rules and audit log; the actor is named as a super-admin there.
    private static Task<IResult?> AddAdminAsync(
        TenantApp app, string? userName, string? password, string details, AuditActor actor, CancellationToken cancellationToken) =>
        app.RunAsync(async services =>
        {
            var db = services.GetRequiredService<MetadataDbContext>();
            await using var held = await services.GetRequiredService<UserAuthentication.UserGate>().EnterAsync(db, cancellationToken);
            var (user, errors) = await UserEndpoints.CreateUserAsync(
                services.GetRequiredService<UserManager<TellTailUser>>(),
                userName,
                password,
                Role.Admin,
                created => services.GetRequiredService<IAuditLog>().RecordAsync(
                    AuditActions.UserCreate, UserEndpoints.Target(created), details, actor: actor, cancellationToken: cancellationToken));
            if (user is null)
            {
                return errors;
            }

            await held.CommitAsync(cancellationToken);
            return null;
        });

    /// <summary>Records what a super-admin did to a tenant in its own audit log too, if it runs here: best effort, the registry's has it.</summary>
    public Task NoteAsync(Tenant tenant, string action, string? details, AuditActor actor) =>
        _slots.GetValueOrDefault(tenant.Id)?.App is { } app ? NoteAsync(app, tenant, action, details, actor) : Task.CompletedTask;

    private async Task NoteAsync(TenantApp app, Tenant tenant, string action, string? details, AuditActor actor)
    {
        try
        {
            await app.RunAsync(async services =>
            {
                await services.GetRequiredService<IAuditLog>().RecordAsync(
                    action, TenantConsole.TargetOf(tenant), details, actor: actor, cancellationToken: lifetime.ApplicationStopping);
                return true;
            });
        }
        catch (Exception ex)
        {
            LogNoteFailed(ex, tenant.Slug);
        }
    }

    /// <summary>Stops serving the tenant, here before this returns and on other nodes when they next read the registry (all have by <see cref="StoppedAfter"/>); its data stays. Null once done.</summary>
    public async Task<TenantRefusal?> DisableAsync(Tenant tenant, AuditActor actor, CancellationToken cancellationToken)
    {
        Slot? slot;
        await _deciding.WaitAsync(cancellationToken);
        try
        {
            if (await registry.SetStateAsync(tenant.Id, [TenantState.Active], TenantState.Disabled, cancellationToken) is null)
            {
                return new(StatusCodes.Status409Conflict, $"The tenant {tenant.Slug} isn't active");
            }

            slot = Unroute(tenant);
        }
        finally
        {
            _deciding.Release();
        }

        if (slot is not null)
        {
            if (slot.App is { } app)
            {
                await NoteAsync(app, tenant, TenantAuditActions.TenantDisable, null, actor);
            }

            // Not the request's token: a tenant half stopped helps nobody.
            await StopAsync(slot, lifetime.ApplicationStopping);
        }

        return null;
    }

    /// <summary>Serves a disabled tenant again; null once it started, or failed to (its status says so).</summary>
    public async Task<TenantRefusal?> EnableAsync(Tenant tenant, AuditActor actor, CancellationToken cancellationToken)
    {
        var slot = _slots.GetOrAdd(tenant.Id, _ => new Slot(tenant));
        if (!await ActivateAsync(slot, TenantState.Disabled, cancellationToken))
        {
            return new(StatusCodes.Status409Conflict, $"The tenant {tenant.Slug} isn't disabled");
        }

        await StartAsync(slot);
        await NoteAsync(tenant, TenantAuditActions.TenantEnable, null, actor);
        return null;
    }

    /// <summary>Removes a tenant that isn't active, with all of its data; null once done.</summary>
    public async Task<TenantRefusal?> DeleteAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        if (tenant.State == TenantState.Active)
        {
            return new(StatusCodes.Status409Conflict, $"Disable the tenant {tenant.Slug} first", "Only a disabled tenant can be deleted.");
        }

        if (_slots.TryGetValue(tenant.Id, out var making) && making.Creating)
        {
            return new(StatusCodes.Status409Conflict, $"The tenant {tenant.Slug} is being created");
        }

        if (tenant.State == TenantState.Adopting
            && (tenant.StateChangedAt + CreateTimeout > time.GetUtcNow() || await storage.AnyExistsAsync(storage.Of(tenant), cancellationToken)))
        {
            return new(
                StatusCodes.Status409Conflict, $"The tenant {tenant.Slug} is being adopted",
                "If that was cut off, run the same tenants adopt command again to finish it: what it moved may be the only copy.");
        }

        if (storage.OutOfReach(tenant) is { } outOfReach)
        {
            return new(StatusCodes.Status409Conflict, $"The data of {tenant.Slug} can't be removed now", outOfReach);
        }

        // Other nodes may still be stopping a tenant, or making one.
        var wait = !_cluster ? TimeSpan.Zero : tenant.State switch
        {
            TenantState.Disabled => StoppedAfter,
            TenantState.Provisioning => CreateTimeout + StaleAfter,
            _ => TimeSpan.Zero,
        };
        if (tenant.StateChangedAt + wait - time.GetUtcNow() is var left && left > TimeSpan.Zero)
        {
            return new(
                StatusCodes.Status409Conflict, $"The tenant {tenant.Slug} can't be deleted yet",
                $"Other nodes may still be stopping it: try again in {Math.Ceiling(left.TotalSeconds):0} seconds.");
        }

        if (tenant.State == TenantState.Adopting)
        {
            return await ForgetAsync(tenant, cancellationToken);
        }

        Slot? slot;
        await _deciding.WaitAsync(cancellationToken);
        try
        {
            // Only as it was looked at: what was decided above doesn't hold for a tenant that was enabled and disabled since.
            if (await registry.SetStateAsync(tenant.Id, [tenant.State], TenantState.Deleting, cancellationToken, since: tenant.StateChangedAt) is null)
            {
                return ChangedMeanwhile(tenant);
            }

            slot = Unroute(tenant);
        }
        finally
        {
            _deciding.Release();
        }

        if (slot is not null)
        {
            await StopAsync(slot, lifetime.ApplicationStopping);
        }

        try
        {
            await storage.DropAsync(storage.Of(tenant), lifetime.ApplicationStopping);
            await redisUsers.DropAsync(tenant, lifetime.ApplicationStopping);
        }
        catch (Exception ex)
        {
            LogDeleteFailed(ex, tenant.Slug);
            return new(
                StatusCodes.Status500InternalServerError, $"The data of {tenant.Slug} couldn't all be removed",
                $"{Shown(ex)} The tenant is no longer served; delete it again to finish.");
        }

        await registry.RemoveAsync(tenant.Id, CancellationToken.None);
        _slots.TryRemove(tenant.Id, out _);
        LogDeleted(tenant.Slug);
        return null;
    }

    /// <summary>
    /// Gives up an adoption that moved nothing. Only its entry goes, unless the adoption went on: what there is of the tenant
    /// by now was moved by a run that was paused for long, which puts it back when it finds the entry gone.
    /// </summary>
    private async Task<TenantRefusal?> ForgetAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        if (!await registry.RemoveAsync(tenant.Id, cancellationToken, since: tenant.StateChangedAt))
        {
            return ChangedMeanwhile(tenant);
        }

        LogForgotten(tenant.Slug);
        return null;
    }

    private static TenantRefusal ChangedMeanwhile(Tenant tenant) =>
        new(StatusCodes.Status409Conflict, $"The tenant {tenant.Slug} was changed meanwhile", "Look at it again, then delete it if it still should go.");

    private Slot? Unroute(Tenant tenant)
    {
        var routes = new Dictionary<string, Slot>(_routes, StringComparer.Ordinal);
        routes.Remove(tenant.Slug);
        _routes = routes;
        if (!_slots.TryGetValue(tenant.Id, out var slot))
        {
            return null;
        }

        slot.Wanted = false;
        return slot;
    }

    /// <summary>The tenant's state here, with its numbers when it runs.</summary>
    public async Task<TenantReport> ReportAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        if (!_slots.TryGetValue(tenant.Id, out var slot))
        {
            return new(tenant, tenant.State == TenantState.Active ? TenantStatus.Starting : TenantStatus.Stopped, null, null, 0, null, null);
        }

        TenantOverview? overview = null;
        if (slot.App is { } app)
        {
            try
            {
                overview = await OverviewAsync(slot, app, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogOverviewFailed(ex, tenant.Slug);
            }
        }

        return new(tenant, slot.Status, slot.Error, slot.NextAttemptAt, slot.Errors?.Count ?? 0, slot.Errors?.LastAt, overview);
    }

    private async Task<TenantOverview> OverviewAsync(Slot slot, TenantApp app, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (slot.Overview is { } cached && now - cached.At < OverviewLifetime)
        {
            return cached.Value;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OverviewTimeout);
        var overview = await app.RunAsync(async services =>
        {
            var token = timeout.Token;
            var users = await services.GetRequiredService<MetadataDbContext>().Users.CountAsync(token);
            var (events, bytes, _) = await services.GetRequiredService<StorageTotals>().ReadAsync(token);
            var query = services.GetRequiredService<StoreReads>().Events;

            // Only the newest event's time leaves this method.
            var newest = events == 0 ? [] : await query.SearchAsync(new EventSearch { Limit = 1 }, token);
            DateTimeOffset? last = newest.Count == 0 ? null : newest[0].Timestamp;
            var recent = last < now - RateWindow || last is null
                ? 0
                : (await query.UsageAsync(new EventUsageQuery { By = UsageGroup.Level, From = now - RateWindow, To = now, Top = 1, IncludeBytes = false }, token)).Total.Events;
            return new TenantOverview(users, events, bytes, recent / RateWindow.TotalMinutes, last);
        });
        slot.Overview = new(now, overview);
        return overview;
    }

    /// <summary>One tenant on this node. Started and stopped only by who holds <see cref="Gate"/>; the rest is marks and what to show.</summary>
    private sealed class Slot(Tenant tenant)
    {
        private volatile Tenant _tenant = tenant;
        private volatile TenantApp? _app;
        private volatile CancellationTokenSource? _cancelStart;
        private volatile CachedOverview? _overview;
        private volatile bool _wanted;
        private volatile bool _creating;

        /// <summary>One start or stop at a time.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public bool Busy => Gate.CurrentCount == 0;

        public Tenant Tenant
        {
            get => _tenant;
            set => _tenant = value;
        }

        /// <summary>Null unless it runs.</summary>
        public TenantApp? App
        {
            get => _app;
            set => _app = value;
        }

        /// <summary>Whether it should run.</summary>
        public bool Wanted
        {
            get => _wanted;
            set => _wanted = value;
        }

        /// <summary>Being created on this node: not active in the registry yet, so not to be stopped for that.</summary>
        public bool Creating
        {
            get => _creating;
            set => _creating = value;
        }

        /// <summary>Set while it starts.</summary>
        public CancellationTokenSource? CancelStart
        {
            get => _cancelStart;
            set => _cancelStart = value;
        }

        public CachedOverview? Overview
        {
            get => _overview;
            set => _overview = value;
        }

        public TenantStatus Status { get; set; } = tenant.State == TenantState.Active ? TenantStatus.Starting : TenantStatus.Stopped;

        public string? Error { get; set; }

        public DateTimeOffset? NextAttemptAt { get; set; }

        /// <summary>Failed starts and unasked stops since it last ran for <see cref="LastRetry"/>.</summary>
        public int Failures { get; set; }

        /// <summary>When it last started (<see cref="TimeProvider.GetTimestamp"/>).</summary>
        public long StartedAt { get; set; }

        public TenantErrors? Errors { get; set; }
    }

    private sealed record CachedOverview(DateTimeOffset At, TenantOverview Value);

    [LoggerMessage(LogLevel.Information, "Tenant {Tenant} is running")]
    private partial void LogStarted(string tenant);

    [LoggerMessage(LogLevel.Error, "Tenant {Tenant} failed; trying again in {Wait}")]
    private partial void LogStartFailed(Exception exception, string tenant, TimeSpan wait);

    [LoggerMessage(LogLevel.Information, "Tenant {Tenant} stopped")]
    private partial void LogStopped(string tenant);

    [LoggerMessage(LogLevel.Error, "Tenant {Tenant} didn't stop cleanly")]
    private partial void LogStopFailed(Exception exception, string tenant);

    [LoggerMessage(LogLevel.Information, "Tenant {Tenant} was created")]
    private partial void LogCreated(string tenant);

    [LoggerMessage(LogLevel.Error, "Creating tenant {Tenant} failed")]
    private partial void LogCreateFailed(Exception exception, string tenant);

    [LoggerMessage(LogLevel.Error, "What was made of tenant {Tenant} before its creation failed couldn't be removed; delete the tenant to try again")]
    private partial void LogUndoFailed(Exception exception, string tenant);

    [LoggerMessage(LogLevel.Information, "Tenant {Tenant} was deleted with its data")]
    private partial void LogDeleted(string tenant);

    [LoggerMessage(LogLevel.Information, "The adoption of tenant {Tenant} was given up; no data was removed")]
    private partial void LogForgotten(string tenant);

    [LoggerMessage(LogLevel.Error, "Deleting the data of tenant {Tenant} failed")]
    private partial void LogDeleteFailed(Exception exception, string tenant);

    [LoggerMessage(LogLevel.Warning, "What a super-admin did to tenant {Tenant} couldn't be recorded in its own audit log; the registry's has it")]
    private partial void LogNoteFailed(Exception exception, string tenant);

    [LoggerMessage(LogLevel.Warning, "Reading the numbers of tenant {Tenant} failed")]
    private partial void LogOverviewFailed(Exception exception, string tenant);

    [LoggerMessage(LogLevel.Error, "The tenant registry couldn't be read for over a minute: stopping the {Count} tenants on this node until it can, as another node may have disabled some")]
    private partial void LogStale(int count);

    [LoggerMessage(LogLevel.Error, "The tenant registry couldn't be read; tenants go on as last read")]
    private partial void LogRegistryUnreadable(Exception exception);

    [LoggerMessage(LogLevel.Warning, "Old entries of the super-admins' audit log couldn't be removed")]
    private partial void LogPruneFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "The super-admins' console couldn't start; trying again shortly")]
    private partial void LogConsoleFailed(Exception exception);

    [LoggerMessage(LogLevel.Error, "A tenant couldn't be started or stopped")]
    private partial void LogBackgroundFailed(Exception exception);
}
