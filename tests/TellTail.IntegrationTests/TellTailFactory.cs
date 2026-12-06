using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

        // First, so it is created before (and disposed after) the stores.
        builder.ConfigureServices(s => s.Insert(0, ServiceDescriptor.Singleton<IHostedService>(_ =>
        {
            Volatile.Write(ref _servicesCreated, true);
            return new ServicesDisposed(_servicesDisposed);
        })));
    }

    /// <summary>
    /// Signals when the server's services are disposed. Disposing the factory stops the host, and the app's own Program,
    /// waiting for shutdown, then stops and disposes the host too, at the same time; whichever disposes the services first
    /// does it, and the other returns at once. So the factory's dispose can return while the app is still disposing them
    /// (the data folder still open, say): it waits for this, disposed after the stores.
    /// </summary>
    private sealed class ServicesDisposed(TaskCompletionSource disposed) : IHostedService, IDisposable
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

        // See ServicesDisposed.
        if (Volatile.Read(ref _servicesCreated) && !_servicesDisposed.Task.Wait(TimeSpan.FromSeconds(60)))
        {
            throw new InvalidOperationException("The server's services weren't disposed within a minute of stopping it.");
        }

        Directory.Delete(_webRoot, recursive: true);
        if (_ownsDataPath)
        {
            Directory.Delete(DataPath, recursive: true);
        }
    }
}
