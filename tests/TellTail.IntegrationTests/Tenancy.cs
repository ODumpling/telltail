using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>The system clock, moved on by <see cref="Advance"/>, elapsed time too; timers run in real time.</summary>
internal sealed class MovableClock : TimeProvider
{
    private long _offset;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offset, by.Ticks);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => System.GetElapsedTime(0).Ticks + Interlocked.Read(ref _offset);

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _offset));
}

/// <summary>A server with tenants on (<c>Tenants:Enabled</c>) at names under <see cref="Domain"/>, and clients of its hosts.</summary>
internal static class Tenancy
{
    public const string Domain = "logs.test";
    public const string ConsoleHost = $"admin.{Domain}";
    public const string SuperAdmin = "root";
    public const string SuperAdminPassword = "a super-admin's password";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Dictionary<string, string> Settings(params (string Key, string Value)[] more)
    {
        var settings = new Dictionary<string, string>
        {
            ["Tenants:Enabled"] = "true",
            ["Tenants:BaseDomain"] = Domain,
            ["Tenants:RefreshInterval"] = "00:00:01",
            ["Tenants:MaxTenants"] = "10",
            ["Alerts:Enabled"] = "false",
            ["Auth:LoginAttemptsPerMinute"] = "1000",
        };
        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }

        return settings;
    }

    /// <summary>
    /// Has the console's single sign-on (<c>Tenants:Console:Oidc</c>) talk to <paramref name="provider"/>: the console starts with
    /// the server, so its hook is set as the server's services are made.
    /// </summary>
    public static void UseConsoleOidc(this IServiceCollection services, FakeOidcProvider provider, Action<IServiceCollection>? more = null) =>
        services.AddSingleton(sp =>
        {
            var apps = ActivatorUtilities.CreateInstance<TenantApps>(sp);
            apps.ConfigureConsoleServices = console =>
            {
                console.Configure<OpenIdConnectOptions>(ConsoleOidc.Scheme, o => o.BackchannelHttpHandler = provider);
                more?.Invoke(console);
            };
            return apps;
        });

    /// <summary>Changes the console's services (it starts with the server, so its hook is set as the server's services are made).</summary>
    public static void UseConsoleServices(this IServiceCollection services, Action<IServiceCollection> console) =>
        services.AddSingleton(sp =>
        {
            var apps = ActivatorUtilities.CreateInstance<TenantApps>(sp);
            apps.ConfigureConsoleServices = console;
            return apps;
        });

    /// <summary>A client of one host of the server, as a browser at that address: its own cookies, and the CSRF header.</summary>
    public static HttpClient At(this TellTailFactory server, string host, bool cookies = true)
    {
        var client = server.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"http://{host}/"), HandleCookies = cookies, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return client;
    }

    public static HttpClient Tenant(this TellTailFactory server, string slug, bool cookies = true) => server.At($"{slug}.{Domain}", cookies);

    /// <summary>A client of the console, signed in as the super-admin <see cref="SuperAdmin"/> (added if there is none yet).</summary>
    public static async Task<HttpClient> SuperAdminAsync(this TellTailFactory server)
    {
        await server.Services.GetRequiredService<TenantRegistry>().AddSuperAdminAsync(SuperAdmin, SuperAdminPassword, Ct);
        await server.ConsoleAsync();
        var client = server.At(ConsoleHost);
        (await client.PostAsJsonAsync("/api/console/session", new { userName = SuperAdmin, password = SuperAdminPassword }, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    /// <summary>Waits until the console answers: it starts once the server has.</summary>
    public static async Task ConsoleAsync(this TellTailFactory server)
    {
        _ = server.Server;
        await EventuallyAsync(() => Task.FromResult(server.Services.GetRequiredService<TenantSupervisor>().Console is not null), "the console");
    }

    /// <summary>Creates a tenant whose first Admin is <see cref="TellTailFactory.AdminUserName"/>, and returns a client signed in as them.</summary>
    public static async Task<HttpClient> CreateTenantAsync(this TellTailFactory server, HttpClient superAdmin, string slug, string? name = null)
    {
        var response = await superAdmin.PostAsJsonAsync("/api/tenants", NewTenant(slug, name), Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{slug}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return await server.SignInAsync(slug);
    }

    public static object NewTenant(string slug, string? name = null) =>
        new { slug, name, admin = new { userName = TellTailFactory.AdminUserName, password = TellTailFactory.AdminPassword } };

    /// <summary>A client of the tenant's host signed in as its first Admin.</summary>
    public static async Task<HttpClient> SignInAsync(this TellTailFactory server, string slug)
    {
        var client = server.Tenant(slug);
        var login = await client.PostAsJsonAsync(
            "/api/auth/login", new { userName = TellTailFactory.AdminUserName, password = TellTailFactory.AdminPassword }, Ct);
        Assert.True(login.IsSuccessStatusCode, $"{slug}: {login.StatusCode}");
        return client;
    }

    /// <summary>The tenant's container.</summary>
    public static IServiceProvider TenantServices(this TellTailFactory server, string slug) =>
        server.Services.GetRequiredService<TenantSupervisor>().Route(slug).App?.Services ?? throw new InvalidOperationException($"The tenant {slug} isn't running.");

    /// <summary>A new API key of the host <paramref name="admin"/> is signed in to.</summary>
    public static async Task<string> ApiKeyAsync(HttpClient admin, params string[] permissions)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = "key", permissions = permissions.Length == 0 ? ["ingest"] : permissions }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
    }

    /// <summary>Sends events with an API key; the status says whether they were taken.</summary>
    public static async Task<HttpStatusCode> IngestAsync(HttpClient client, string? key, params string[] messages)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json") { Content = JsonContent.Create(messages.Select(message => new { message })) };
        request.Headers.Authorization = key is null ? null : new AuthenticationHeaderValue("Bearer", key);
        return (await client.SendAsync(request, Ct)).StatusCode;
    }

    /// <summary>The messages of every event the client can see.</summary>
    public static async Task<List<string>> MessagesAsync(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<JsonElement>("/api/events?limit=1000", Ct)).GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).Order()];

    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    public static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < Timeout, $"Timed out waiting for {what}.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>A live tail connection to <paramref name="host"/>, with the given headers (a cookie, a bearer token).</summary>
    public static HubConnection Tail(this TellTailFactory server, string host, params (string Name, string Value)[] headers) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri($"http://{host}{TailHub.Path}"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.HttpMessageHandlerFactory = _ => server.Server.CreateHandler();
                options.WebSocketFactory = async (context, cancellationToken) =>
                {
                    var client = server.Server.CreateWebSocketClient();
                    client.ConfigureRequest = request =>
                    {
                        request.Host = new(host);
                        foreach (var (name, value) in headers)
                        {
                            request.Headers[name] = value;
                        }
                    };
                    return await client.ConnectAsync(context.Uri, cancellationToken);
                };
                options.Headers[UserAuthentication.CsrfHeader] = "1";
                foreach (var (name, value) in headers)
                {
                    options.Headers[name] = value;
                }
            })
            .Build();

    /// <summary>The sign-in cookie (<c>name=value</c>) of a host's first Admin.</summary>
    public static async Task<string> CookieAsync(this TellTailFactory server, string host)
    {
        var login = await server.At(host, cookies: false).PostAsJsonAsync(
            "/api/auth/login", new { userName = TellTailFactory.AdminUserName, password = TellTailFactory.AdminPassword }, Ct);
        login.EnsureSuccessStatusCode();
        return login.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith(UserAuthentication.CookieName + "=", StringComparison.Ordinal));
    }
}
