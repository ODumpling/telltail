using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
    private bool _servicesCreated;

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

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseWebRoot(_webRoot);
        builder.UseSetting("Storage:DataPath", DataPath);
        builder.UseSetting("Ingest:RequireApiKey", RequireApiKey ? "true" : "false");
        builder.UseSetting("Auth:LoginAttemptsPerMinute", "1000");

        // Tests that count segments seal on their own schedule; compaction tests turn it on.
        builder.UseSetting("Storage:Compaction:Enabled", "false");
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        if (TestServices is not null)
        {
            builder.ConfigureTestServices(TestServices);
        }

        builder.ConfigureLogging(logging => logging.AddProvider(_appError));

        // First, so it is created before (and disposed after) the stores.
        builder.ConfigureServices(s => s.Insert(0, ServiceDescriptor.Singleton<IHostedService>(_ =>
        {
            Volatile.Write(ref _servicesCreated, true);
            return new DisposalMarker(_servicesDisposed);
        })));
    }

    /// <summary>
    /// The started host, which the app stops (see <see cref="AppOwnedHost"/>). Throws if the app ended while starting
    /// (its log says why) instead of handing tests a host that never started.
    /// </summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        IHostApplicationLifetime? lifetime;
        try
        {
            lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        }
        catch (ObjectDisposedException)
        {
            lifetime = null; // the app already disposed it
        }

        if (lifetime is not { ApplicationStarted.IsCancellationRequested: true })
        {
            throw new InvalidOperationException("The server stopped while starting.", _appError.Take());
        }

        return new AppOwnedHost(host, lifetime, this);
    }

    /// <summary>
    /// Leaves stopping the host to the app. Its Program, waiting for shutdown, stops and then disposes the host as soon as
    /// stopping is requested; WebApplicationFactory stopped it too, at the same moment, so every hosted service was
    /// stopped twice, and one could be stopped after the app had disposed it, or while the host was still resolving its
    /// services. So stopping asks the app to stop and waits until it has disposed the services.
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
                await factory._servicesDisposed.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("The server's services weren't disposed within a minute of stopping it.");
            }
        }

        // The app disposes the host.
        public void Dispose() => StopAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// The error the app stopped on: Program logs it (critical, under the app's name) and returns instead of throwing, so
    /// the factory would never see it.
    /// </summary>
    private sealed class AppError : ILoggerProvider, ILogger
    {
        private static readonly string AppCategory = typeof(Program).Assembly.GetName().Name!;
        private Exception? _error;

        /// <summary>The error, once: null after the first call.</summary>
        public Exception? Take() => Interlocked.Exchange(ref _error, null);

        public ILogger CreateLogger(string categoryName) => categoryName == AppCategory ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Critical;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Critical && exception is not null)
            {
                Interlocked.CompareExchange(ref _error, exception, null);
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Signals when the app has disposed the server's services (disposed after the stores, so the data folder is free).
    /// </summary>
    private sealed class DisposalMarker(TaskCompletionSource disposed) : IHostedService, IDisposable
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose() => disposed.TrySetResult();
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

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
        {
            return;
        }

        // See DisposalMarker.
        if (Volatile.Read(ref _servicesCreated) && !_servicesDisposed.Task.Wait(TimeSpan.FromSeconds(60)))
        {
            throw new InvalidOperationException("The server's services weren't disposed within a minute of stopping it.");
        }

        Directory.Delete(_webRoot, recursive: true);
        if (_ownsDataPath)
        {
            Directory.Delete(DataPath, recursive: true);
        }

        if (_appError.Take() is { } error)
        {
            throw new InvalidOperationException("The server stopped on an unhandled error.", error);
        }
    }
}
