using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TellTail.Core.Events;
using TellTail.Ingest.Pipelines;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Hosts the server in-memory with a throwaway web root holding a stub index.html,
/// so SPA hosting is testable without building web/, and a data folder in a temp dir.
/// Ingest API keys are optional unless <see cref="RequireApiKey"/> is set. Sign-in is required as in production:
/// use <see cref="CreateAuthenticatedClient"/> for everything but ingest, health and version.
/// </summary>
public class TellTailFactory : WebApplicationFactory<Program>
{
    public const string IndexMarker = "<!-- telltail-test-index -->";
    public const string AdminUserName = "admin";
    public const string AdminPassword = "correct horse battery";

    private readonly string _webRoot = Directory.CreateTempSubdirectory("telltail-wwwroot-").FullName;
    private readonly bool _ownsDataPath;
    private readonly IReadOnlyDictionary<string, string> _settings;
    private readonly TaskCompletionSource _servicesDisposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AppError _appError = new();
    private readonly ListenersReached _listenersReached = new();
    private IHostApplicationLifetime? _lifetime;
    private Task? _shutDownOrTimedOut;
    private bool _servicesCreated;
    private int _cleanedUp;

    public TellTailFactory()
        : this(Directory.CreateTempSubdirectory("telltail-data-").FullName, ownsDataPath: true, settings: null)
    {
    }

    /// <summary>
    /// Uses an existing data folder (left in place on dispose), e.g. to simulate a restart,
    /// with optional extra configuration (e.g. <c>Storage:Seal:MaxRows</c>).
    /// </summary>
    public static TellTailFactory WithDataPath(
        string dataPath, IReadOnlyDictionary<string, string>? settings = null, bool requireApiKey = false, Action<IServiceCollection>? services = null) =>
        new(dataPath, ownsDataPath: false, settings) { RequireApiKey = requireApiKey, TestServices = services };

    /// <summary>Own temp data folder, extra configuration and service overrides (e.g. a fake <c>IEventStore</c>).</summary>
    public static TellTailFactory With(IReadOnlyDictionary<string, string> settings, Action<IServiceCollection>? services = null) =>
        new(Directory.CreateTempSubdirectory("telltail-data-").FullName, ownsDataPath: true, settings) { TestServices = services };

    private TellTailFactory(string dataPath, bool ownsDataPath, IReadOnlyDictionary<string, string>? settings)
    {
        DataPath = dataPath;
        _ownsDataPath = ownsDataPath;
        _settings = settings ?? new Dictionary<string, string>();
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), $"<!doctype html><html><body>{IndexMarker}</body></html>");
    }

    public string DataPath { get; }

    public bool RequireApiKey { get; init; }

    /// <summary>Completes once the server's services are disposed: the app stopped (see <see cref="DisposalMarker"/>).</summary>
    internal Task ServicesDisposed => _servicesDisposed.Task;

    private Action<IServiceCollection>? TestServices { get; init; }

    /// <summary>Not supported: use <see cref="With"/> or <see cref="WithDataPath"/>.</summary>
    /// <remarks>
    /// A derived factory would share this one's <see cref="DisposalMarker"/> and lifetime and start the host without
    /// <see cref="CreateHost"/>. The base method isn't virtual, so this only hides it: calls through a
    /// <c>WebApplicationFactory&lt;Program&gt;</c> reference still reach it.
    /// </remarks>
    public new WebApplicationFactory<Program> WithWebHostBuilder(Action<IWebHostBuilder> configuration) =>
        throw new NotSupportedException($"Use {nameof(TellTailFactory)}.{nameof(With)} or {nameof(WithDataPath)} instead.");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseWebRoot(_webRoot);
        builder.UseSetting("Storage:DataPath", DataPath);
        builder.UseSetting("Ingest:RequireApiKey", RequireApiKey ? "true" : "false");
        builder.UseSetting("Auth:LoginAttemptsPerMinute", "1000");

        // Tests that count segments seal on their own schedule; compaction tests turn it on.
        builder.UseSetting("Storage:Compaction:Enabled", "false");

        // Rollup tests run the leader's pass themselves (RollupRunner.RunAsync), as of a time they pick, and save the
        // hours of late events themselves (RollupLateEvents.FlushAsync), so nothing else saves or takes them meanwhile.
        builder.UseSetting("Rollups:Enabled", "false");
        builder.ConfigureTestServices(s =>
        {
            foreach (var saver in s.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(RollupLateEventsSaver)).ToList())
            {
                s.Remove(saver);
            }
        });

        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        // The user agent patterns' 50 ms limit, and an extract pattern's 100 ms, can run out on a busy test machine, and
        // the fields are then left out.
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton(sp => new UserAgents(
                sp.GetRequiredService<ILogger<UserAgents>>(), sp.GetRequiredService<TimeProvider>(), parse: null, matchTimeout: TimeSpan.FromSeconds(30)));
            s.AddSingleton(sp => new PipelineServices(
                sp.GetRequiredService<GeoIpDatabases>(),
                sp.GetRequiredService<UserAgents>(),
                sp.GetRequiredService<LookupTableCache>(),
                matchTimeout: TimeSpan.FromSeconds(30)));
        });

        if (TestServices is not null)
        {
            builder.ConfigureTestServices(TestServices);
        }

        // After the app's and the test's listeners: the ingest writer hands events to them in order (see IngestJsonAsync).
        builder.ConfigureTestServices(s => s.AddSingleton<ICommittedEventsListener>(_listenersReached));

        builder.ConfigureLogging(logging => logging.AddProvider(_appError));

        builder.ConfigureServices(s =>
        {
            // See DisposalMarker.
            s.Insert(0, ServiceDescriptor.Singleton<ILoggerProvider>(_ =>
            {
                Volatile.Write(ref _servicesCreated, true);
                return new DisposalMarker(_servicesDisposed);
            }));

            // The lifetime outlives the services that hold it: CreateHost reads it after the app may have disposed them.
            s.Insert(0, ServiceDescriptor.Singleton<IHostedService>(services =>
            {
                Volatile.Write(ref _lifetime, services.GetRequiredService<IHostApplicationLifetime>());
                return new LifetimeCapture();
            }));
        });
    }

    /// <summary>
    /// The started host, which the app stops (see <see cref="AppOwnedHost"/>). Throws if the app ended while starting
    /// (its log says why) instead of handing tests a host that never started.
    /// </summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        IHost host;
        try
        {
            host = base.CreateHost(builder);
        }
        catch (ObjectDisposedException disposed)
        {
            // Waiting for the app to start, the factory read its services after the app had failed and disposed them.
            throw new InvalidOperationException("The server stopped while starting.", _appError.Take() ?? disposed);
        }

        if (Volatile.Read(ref _lifetime) is not { ApplicationStarted.IsCancellationRequested: true } lifetime)
        {
            throw new InvalidOperationException("The server stopped while starting.", _appError.Take());
        }

        return new AppOwnedHost(host, lifetime, this);
    }

    /// <summary>
    /// Completes once the app has disposed the server's services or logged that it failed to (nothing is disposed after
    /// that), or faults with <see cref="TimeoutException"/> a minute after the first wait: one deadline for both the
    /// host's stop and the factory's dispose.
    /// </summary>
    private Task WaitForShutdownAsync() =>
        LazyInitializer.EnsureInitialized(
            ref _shutDownOrTimedOut,
            () => Task.WhenAny(_servicesDisposed.Task, _appError.ShutdownFailed).WaitAsync(TimeSpan.FromSeconds(60)));

    /// <summary>
    /// Leaves stopping the host to the app. Its Program, waiting for shutdown, stops and then disposes the host as soon as
    /// stopping is requested; WebApplicationFactory stopped it too, at the same moment, so every hosted service was
    /// stopped twice, and one could be stopped after the app had disposed it, or while the host was still resolving its
    /// services. So stopping asks the app to stop and waits until it has disposed the services. A stop that times out
    /// returns: the factory's Dispose, which runs only if this doesn't throw, reports it and still deletes the folders.
    /// </summary>
    private sealed class AppOwnedHost(IHost host, IHostApplicationLifetime lifetime, TellTailFactory factory) : IHost
    {
        public IServiceProvider Services => host.Services;

        public Task StartAsync(CancellationToken cancellationToken = default) => host.StartAsync(cancellationToken);

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            lifetime.StopApplication();
            try
            {
                await factory.WaitForShutdownAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Reported by the factory's Dispose.
            }
        }

        // The app disposes the host, and logs if that fails (see AppError).
        public void Dispose()
        {
        }
    }

    /// <summary>
    /// The errors the app stopped on: Program logs them (critical, under the app's name) and returns instead of throwing,
    /// so the factory would never see them. Failing to dispose its services is logged as
    /// <see cref="Program.ShutdownFailed"/>: the DisposalMarker then isn't disposed (the container stops at the first
    /// error), so that log ends the wait for it.
    /// </summary>
    private sealed class AppError : ILoggerProvider, ILogger
    {
        private static readonly string AppCategory = typeof(Program).Assembly.GetName().Name!;
        private readonly TaskCompletionSource _shutdownFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? _error;
        private Exception? _shutdownError;

        /// <summary>Completes once the app has logged that disposing its services failed.</summary>
        public Task ShutdownFailed => _shutdownFailed.Task;

        /// <summary>The error the app stopped on, once: null after the first call.</summary>
        public Exception? Take() => Interlocked.Exchange(ref _error, null);

        /// <summary>The error disposing the app's services failed with, once: null after the first call.</summary>
        public Exception? TakeShutdownError() => Interlocked.Exchange(ref _shutdownError, null);

        public ILogger CreateLogger(string categoryName) => categoryName == AppCategory ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Critical;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Critical || exception is null)
            {
                return;
            }

            if (eventId.Id == Program.ShutdownFailed.Id)
            {
                Interlocked.CompareExchange(ref _shutdownError, exception, null);
                _shutdownFailed.TrySetResult();
            }
            else
            {
                Interlocked.CompareExchange(ref _error, exception, null);
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Signals when the app has disposed the server's services, so the data folder is free. A logger provider: the host
    /// creates the loggers while it is built, before any service that holds a file (the metadata store, the event store,
    /// some created before the hosted services), and the container disposes in reverse order of creation.
    /// </summary>
    private sealed class DisposalMarker(TaskCompletionSource disposed) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => NullLogger.Instance;

        public void Dispose() => disposed.TrySetResult();
    }

    private sealed class LifetimeCapture : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>
    /// Posts <paramref name="events"/> to the JSON ingest API with <paramref name="client"/>, then waits until every
    /// committed-events listener's <see cref="ICommittedEventsListener.OnCommitted"/> has returned (or thrown) for them. An
    /// ingest is acknowledged once its events are stored, before the listeners run (<see cref="BatchWriter"/>), so a test
    /// that reads what a listener does there (the late events' hours for rollups: <see cref="RollupLateEvents"/>) waits for this
    /// first. A listener that queues its work on (error groups, forwarding, the live tail) needs its own wait too.
    /// </summary>
    /// <remarks>
    /// Waits for as many more events as the response says were ingested: one made meanwhile, or one before it that didn't
    /// wait, can end the wait early. Every event must be stored: not for ingest filters or pipelines that drop events, nor
    /// a tenant's host (its app has no such listener).
    /// </remarks>
    public async Task IngestJsonAsync(HttpClient client, object events, JsonSerializerOptions? options = null)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var before = _listenersReached.Count;
        var response = await client.PostAsJsonAsync("/api/ingest/json", events, options, cancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"Ingest: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancellationToken)}");
        var ingested = (await response.Content.ReadFromJsonAsync<EventEndpoints.IngestResult>(cancellationToken))!.Ingested;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_listenersReached.Count < before + ingested)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The committed-events listeners weren't handed the {ingested} events ingested.");
            await Task.Delay(5, cancellationToken);
        }
    }

    /// <summary>
    /// A client signed in as the admin (completing first-run setup if no user exists yet) that sends the CSRF header.
    /// Synchronous so test classes can create it in a field initializer (the in-memory server has no sync context).
    /// </summary>
    public HttpClient CreateAuthenticatedClient() => SignIn().GetAwaiter().GetResult();

    /// <summary>
    /// A client signed in as a new user with <paramref name="role"/> (created by the admin), named
    /// <paramref name="userName"/> (default: the role in lower case) with password <see cref="AdminPassword"/>.
    /// </summary>
    public HttpClient CreateAuthenticatedClient(string role, string? userName = null) => SignInAs(role, userName).GetAwaiter().GetResult();

    /// <summary>
    /// The sign-in cookie (<c>name=value</c>) of a new user with <paramref name="role"/>, for clients that send their own
    /// headers (e.g. a SignalR hub connection).
    /// </summary>
    public async Task<string> SignInCookieAsync(string role, string? userName = null)
    {
        userName ??= role.ToLowerInvariant();
        var admin = await SignIn();
        (await admin.PostAsJsonAsync("/api/users", new { userName, password = AdminPassword, role })).EnsureSuccessStatusCode();
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var login = await client.PostAsJsonAsync("/api/auth/login", new { userName, password = AdminPassword });
        login.EnsureSuccessStatusCode();
        return login.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
    }

    private async Task<HttpClient> SignInAs(string role, string? userName)
    {
        userName ??= role.ToLowerInvariant();
        var admin = await SignIn();
        (await admin.PostAsJsonAsync("/api/users", new { userName, password = AdminPassword, role })).EnsureSuccessStatusCode();
        return await SignIn(userName);
    }

    private async Task<HttpClient> SignIn(string userName = AdminUserName)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var credentials = new { userName, password = AdminPassword };
        if (userName != AdminUserName)
        {
            (await client.PostAsJsonAsync("/api/auth/login", credentials)).EnsureSuccessStatusCode();
            return client;
        }

        var setup = await client.PostAsJsonAsync("/api/auth/setup", new { userName, password = AdminPassword });
        if (setup.StatusCode == HttpStatusCode.Conflict)
        {
            (await client.PostAsJsonAsync("/api/auth/login", credentials)).EnsureSuccessStatusCode();
        }
        else
        {
            setup.EnsureSuccessStatusCode();
        }

        return client;
    }

    /// <summary>
    /// Waits for the app to dispose the server's services, deletes the folders, then throws everything that went wrong:
    /// the app's error, failing to dispose the services, the wait timing out, failed deletes. Runs once: a sync Dispose
    /// comes here twice (directly, and through DisposeAsync).
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing || Interlocked.Exchange(ref _cleanedUp, 1) == 1)
        {
            return;
        }

        var errors = new List<Exception>();
        if (Volatile.Read(ref _servicesCreated))
        {
            try
            {
                WaitForShutdownAsync().GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                errors.Add(new InvalidOperationException(
                    $"The server's services weren't disposed within a minute of stopping it (data folder: {DataPath}).", _appError.Take()));
            }
        }

        if (_appError.Take() is { } error)
        {
            errors.Add(new InvalidOperationException("The server stopped on an unhandled error.", error));
        }

        if (_appError.TakeShutdownError() is { } shutdownError)
        {
            errors.Add(new InvalidOperationException("The server failed to dispose its services.", shutdownError));
        }

        // Pooled connections keep telltail.db open, so the folder can't be deleted on Windows, after the server is gone.
        // Safe while other tests run: clearing a pool doesn't close connections in use, they just aren't returned to it.
        SqliteConnection.ClearAllPools();
        foreach (var folder in _ownsDataPath ? [_webRoot, DataPath] : new[] { _webRoot })
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(ex);
            }
        }

        if (errors.Count > 0)
        {
            throw errors.Count == 1 ? errors[0] : new AggregateException(errors);
        }
    }

    /// <summary>
    /// The last committed-events listener: counts the events the ingest writer hands it, which it has handed to every
    /// listener before it.
    /// </summary>
    private sealed class ListenersReached : ICommittedEventsListener
    {
        private long _count;

        public long Count => Interlocked.Read(ref _count);

        public void OnCommitted(IReadOnlyList<LogEvent> events) => Interlocked.Add(ref _count, events.Count);
    }
}
