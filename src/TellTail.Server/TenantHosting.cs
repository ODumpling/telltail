using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;
using TellTail.Core.Storage;
using TellTail.Data.Tenants;

namespace TellTail.Server;

/// <summary>
/// Multi-tenancy (<c>Tenants:Enabled</c>): several isolated TellTails in one process. A tenant is the whole server once more
/// (<see cref="TellTailApp"/>) in a container of its own, over stores of its own, so no query, job or cache has to know
/// about tenants to keep them apart. This server's own data is the <em>default tenant</em>'s, served as before.
/// </summary>
/// <remarks>
/// The pieces: <see cref="TenantFront"/> takes each request to the tenant its host name names; <see cref="TenantSupervisor"/>
/// keeps tenants running as the <see cref="TenantRegistry"/> says; <see cref="TenantStorage"/> makes and removes their
/// stores; <see cref="TenantConfiguration"/> decides what settings they get; super-admins manage them in the
/// <see cref="TenantConsole"/>. Off, none of this is registered.
/// </remarks>
public static class TenantHosting
{
    /// <summary>
    /// Metric streams the process exports at most. A tenant has some 70 instruments, and the exporter never uses the place
    /// of one again: every start of a tenant takes new ones. Its default, 1,000, would do for 15 tenants, and the process
    /// and tenants started later would have no metrics. This is enough for over 10,000 starts and takes 16 MB.
    /// </summary>
    private const int MaxMetricStreams = 1_000_000;

    /// <summary>Registers tenants when they are on; after the rest of the server, whose jobs then stop after theirs.</summary>
    /// <exception cref="InvalidOperationException">The settings can't be used: the server doesn't start.</exception>
    public static WebApplicationBuilder AddTenants(this WebApplicationBuilder builder)
    {
        var options = TenantOptions.From(builder.Configuration);
        if (!options.Enabled)
        {
            return builder;
        }

        if (options.Problems().Concat(TenantConfiguration.DefaultsProblems(builder.Configuration)).ToList() is [_, ..] problems)
        {
            throw new InvalidOperationException(string.Join(" ", problems));
        }

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new TenantStorage(sp.GetRequiredService<IConfiguration>(), EventStorage.ResolveDataPath(sp)));
        builder.Services.AddSingleton<TenantRegistry>();
        builder.Services.AddSingleton<TenantApps>();
        builder.Services.AddSingleton<TenantSupervisor>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<TenantSupervisor>());
        builder.Services.AddSingleton<IStartupFilter, TenantFront>();
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.SetMaxMetricStreams(MaxMetricStreams));

        // DuckDB takes 80% of the machine's memory for one store unless told otherwise: the default tenant's leaves room.
        builder.Services.PostConfigure<StorageOptions>(storage => storage.MemoryBytes ??= TenantOptions.DefaultTenantMemory(TenantOptions.MachineBytes));
        return builder;
    }

    /// <summary>Brings the registry up to date and reads it, when tenants are on; before the server takes requests.</summary>
    public static async Task InitializeTenantsAsync(this WebApplication app)
    {
        if (app.Services.GetService<TenantRegistry>() is { } registry)
        {
            await registry.InitializeAsync(app.Lifetime.ApplicationStopping);
            await app.Services.GetRequiredService<TenantSupervisor>().LoadAsync(app.Lifetime.ApplicationStopping);
        }
    }
}

/// <summary>Builds and starts the apps inside the process: tenants, and the super-admins' console.</summary>
internal sealed class TenantApps(TenantOptions options, TenantStorage storage, TenantRegistry registry, IConfiguration configuration)
{
    /// <summary>Tests only: changes a tenant's services (what their factory swaps reaches the process's container alone).</summary>
    internal Action<IServiceCollection, string>? ConfigureServices { get; set; }

    public async Task<(TenantApp App, TenantErrors Errors)> StartTenantAsync(IServiceProvider process, TenantStores stores, CancellationToken cancellationToken)
    {
        var settings = TenantConfiguration.Build(configuration, options, stores, storage.DataPath);
        var tenant = new TenantContext(stores.Tenant.Id, stores.Tenant.Slug, ProcessOf(process));
        var app = await TenantApp.StartAsync(
            tenant.Process,
            settings,
            builder =>
            {
                builder.UseTenant(tenant);
                builder.AddTellTail();
                ConfigureServices?.Invoke(builder.Services, tenant.Slug);
            },
            app => app.UseTellTail(cancellationToken),
            tenant.Errors.Add,
            cancellationToken);
        return (app, tenant.Errors);
    }

    /// <summary>Tests only: changes the console's services, as <see cref="ConfigureServices"/> does a tenant's.</summary>
    internal Action<IServiceCollection>? ConfigureConsoleServices { get; set; }

    public async Task<TenantApp> StartConsoleAsync(IServiceProvider process, TenantSupervisor supervisor, CancellationToken cancellationToken)
    {
        var console = await TenantApp.StartAsync(
            ProcessOf(process),
            TenantConsole.Settings(configuration),
            builder =>
            {
                TenantConsole.Add(builder, options, supervisor, registry, process.GetRequiredService<ILoggerFactory>(), process.GetRequiredService<TimeProvider>());
                ConfigureConsoleServices?.Invoke(builder.Services);
            },
            app => TenantConsole.Use(app),
            requestFailed: null,
            cancellationToken);
        if (options.Console.Oidc.Enabled)
        {
            try
            {
                await ConsoleOidc.CreateFirstKeyAsync(console.Services, registry, storage, cancellationToken);
            }
            catch
            {
                await console.DisposeAsync();
                throw;
            }
        }

        return console;
    }

    private static TenantProcess ProcessOf(IServiceProvider services)
    {
        var environment = services.GetRequiredService<IWebHostEnvironment>();
        return new(
            services.GetRequiredService<ILoggerFactory>(),
            services.GetRequiredService<IServer>().Features,
            services.GetRequiredService<IOptions<KestrelServerOptions>>().Value,
            services.GetService<OtlpGrpc.OtlpGrpcListener>() ?? new(null),
            environment.EnvironmentName,
            environment.ContentRootPath,
            environment.WebRootPath,
            services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout);
    }
}

/// <summary>
/// Takes each request to the tenant its host name names, before anything of the default tenant's pipeline sees it:
/// <list type="bullet">
/// <item><c>&lt;slug&gt;.&lt;base domain&gt;</c>: that tenant; 503 while it isn't running</item>
/// <item><c>admin.&lt;base domain&gt;</c>: the super-admins' console</item>
/// <item>the base domain, an IP address, <c>localhost</c>, <c>Tenants:DefaultHosts</c>, no host name: the default tenant</item>
/// <item>anything else: 404, the same whether a tenant of that name never was, is disabled or is being removed</item>
/// </list>
/// Nothing but the host name routes: not a header, a path or an API key. The default tenant's names are listed rather than
/// being what is left, so a name that once was a tenant's doesn't start reaching it.
/// </summary>
internal sealed class TenantFront : IStartupFilter
{
    private readonly TenantSupervisor _supervisor;
    private readonly string _suffix;
    private readonly HashSet<string> _defaultHosts;

    public TenantFront(TenantSupervisor supervisor, TenantOptions options)
    {
        _supervisor = supervisor;
        var domain = TenantOptions.NormalizeHost(options.BaseDomain)!;
        _suffix = "." + domain;
        _defaultHosts = new(["localhost", domain, .. (options.DefaultHosts ?? []).Select(h => TenantOptions.NormalizeHost(h)!)], StringComparer.Ordinal);
    }

    internal enum Destination
    {
        DefaultTenant,
        Console,
        Tenant,
        Nowhere,
    }

    /// <summary>Where <paramref name="host"/> (without its port) goes, and for a tenant's name its slug.</summary>
    internal (Destination To, string? Slug) Find(string? host)
    {
        if (TenantOptions.NormalizeHost(host) is not { } name || _defaultHosts.Contains(name) || IPAddress.TryParse(name, out _))
        {
            return (Destination.DefaultTenant, null);
        }

        if (!name.EndsWith(_suffix, StringComparison.Ordinal))
        {
            return (Destination.Nowhere, null);
        }

        var slug = name[..^_suffix.Length];
        return slug == Data.Tenants.Tenant.ConsoleSlug ? (Destination.Console, null)
            : Data.Tenants.Tenant.IsValidSlug(slug) ? (Destination.Tenant, slug)
            : (Destination.Nowhere, null);
    }

    // After the host's own filters (allowed hosts, forwarded headers), which were registered first and so wrap this one.
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    private async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        // As it was sent: Request.Host decodes international names, and throws for one it can't.
        var (to, slug) = Find(new HostString(http.Request.Headers.Host.ToString()).Host);
        TenantApp? target;
        switch (to)
        {
            case Destination.DefaultTenant:
                await next(http);
                return;
            case Destination.Console:
                target = _supervisor.Console;
                break;
            case Destination.Tenant when _supervisor.Route(slug!) is { Found: true } route:
                target = route.App;
                Activity.Current?.SetTag(TenantContext.Tag, slug);
                http.Features.Get<IHttpMetricsTagsFeature>()?.Tags.Add(new(TenantContext.Tag, slug));
                break;
            default:
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
        }

        if (target is null || !await target.InvokeAsync(http))
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            http.Response.Headers.RetryAfter = "5";
        }
    }
}
