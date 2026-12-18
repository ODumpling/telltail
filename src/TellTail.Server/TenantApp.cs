using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace TellTail.Server;

/// <summary>
/// A web application inside the process's: its own container, configuration, jobs and request pipeline, without a server of
/// its own. <see cref="TenantFront"/> hands it the requests for its host name (<see cref="InvokeAsync"/>). A tenant is one
/// (<see cref="StartAsync"/> with the whole of <see cref="TellTailApp"/>), and so is the super-admins' console.
/// </summary>
/// <remarks>
/// Nothing of the caller's reaches it: it is built from an empty builder (no configuration files, environment variables,
/// command line or console signals), started and called outside the caller's execution context (no ambient
/// <see cref="HttpContext"/> or <see cref="Activity"/>), and gets each request as a new <see cref="HttpContext"/> of its own
/// with only the server's features (<see cref="ServerFeatures"/>).
/// </remarks>
internal sealed class TenantApp : IAsyncDisposable
{
    /// <summary>How long requests may take to finish once the app is stopping, before they are cut off.</summary>
    internal static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// What a request keeps of the server: the request, the response and the connection themselves. Not the rest, which is
    /// state of the process's own pipeline: its services, user, endpoint, route values, and what was parsed or cached.
    /// </summary>
    private static readonly Type[] ServerFeatures =
    [
        typeof(IHttpRequestFeature), typeof(IHttpResponseFeature), typeof(IHttpResponseBodyFeature), typeof(IRequestBodyPipeFeature),
        // Without it a JSON body reads as none.
        typeof(IHttpRequestBodyDetectionFeature),
        typeof(IHttpRequestIdentifierFeature), typeof(IHttpRequestLifetimeFeature), typeof(IHttpConnectionFeature),
        typeof(IHttpRequestTrailersFeature), typeof(IHttpResponseTrailersFeature), typeof(IHttpResetFeature),
        typeof(IHttpUpgradeFeature), typeof(IHttpExtendedConnectFeature), typeof(IHttpWebSocketFeature),
        typeof(IHttpMaxRequestBodySizeFeature), typeof(IHttpBodyControlFeature),
        typeof(IHttpMinRequestBodyDataRateFeature), typeof(IHttpMinResponseDataRateFeature),
        typeof(ITlsConnectionFeature), typeof(ITlsHandshakeFeature), typeof(IConnectionCompleteFeature),
    ];

    private readonly WebApplication _app;
    private readonly RequestDelegate _pipeline;
    private readonly IHttpContextFactory _contexts;
    private readonly Action<DateTimeOffset>? _requestFailed;

    // Identifies this app in a connection's items: what one app remembers about a connection (a Windows sign-in) is its own.
    private readonly object _connectionKey = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<object, IHttpRequestLifetimeFeature?> _inFlight = new(ReferenceEqualityComparer.Instance);
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed;
    private int _disposed;

    private TenantApp(WebApplication app, RequestDelegate pipeline, Action<DateTimeOffset>? requestFailed)
    {
        _app = app;
        _pipeline = pipeline;
        _contexts = app.Services.GetRequiredService<IHttpContextFactory>();
        _requestFailed = requestFailed;
    }

    /// <summary>The app's own services. Only for what the app itself would do (see <see cref="RunAsync"/>).</summary>
    internal IServiceProvider Services => _app.Services;

    /// <summary>Cancelled once the app is stopping, also when it stops itself (a job of it failed).</summary>
    public CancellationToken Stopping => _app.Lifetime.ApplicationStopping;

    /// <summary>Requests being answered.</summary>
    internal int InFlight
    {
        get
        {
            lock (_gate)
            {
                return _inFlight.Count;
            }
        }
    }

    /// <summary>Builds and starts an app with the services and pipeline of <paramref name="add"/> and <paramref name="use"/>.</summary>
    /// <param name="settings">All of its configuration.</param>
    /// <param name="requestFailed">Told when a request threw.</param>
    public static Task<TenantApp> StartAsync(
        TenantProcess process,
        IReadOnlyDictionary<string, string?> settings,
        Action<WebApplicationBuilder> add,
        Action<WebApplication> use,
        Action<DateTimeOffset>? requestFailed,
        CancellationToken cancellationToken) =>
        Detached(() => StartCoreAsync(process, settings, add, use, requestFailed, cancellationToken));

    private static async Task<TenantApp> StartCoreAsync(
        TenantProcess process,
        IReadOnlyDictionary<string, string?> settings,
        Action<WebApplicationBuilder> add,
        Action<WebApplication> use,
        Action<DateTimeOffset>? requestFailed,
        CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(TenantApp).Assembly.GetName().Name,
            EnvironmentName = process.EnvironmentName,
            ContentRootPath = process.ContentRootPath,
            WebRootPath = process.WebRootPath,
        });
        builder.Configuration.AddInMemoryCollection(settings);

        var server = new NoServer();
        var capture = new PipelineCapture();
        builder.Services.AddSingleton<IServer>(server);
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        // First, so outermost: what it captures is the whole pipeline.
        builder.Services.AddSingleton<IStartupFilter>(capture);
        builder.Services.AddRouting();
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = process.ShutdownTimeout);
        builder.Services.Configure<KestrelServerOptions>(kestrel => kestrel.Limits.MaxRequestBodySize = process.Kestrel.Limits.MaxRequestBodySize);
        add(builder);

        var app = builder.Build();
        try
        {
            use(app);
            await app.StartAsync(cancellationToken);
            var pipeline = capture.Pipeline ?? throw new InvalidOperationException("The app has no request pipeline.");
            // Only now: the host would log the process's addresses as the app's own.
            server.Features.Set(process.ServerFeatures.Get<IServerAddressesFeature>());
            return new TenantApp(app, pipeline, requestFailed);
        }
        catch
        {
            await DisposeQuietlyAsync(app);
            throw;
        }
    }

    /// <summary>
    /// Answers the request <paramref name="http"/> (the process's) with the app's pipeline; false, without having touched the
    /// response, when the app takes no more requests.
    /// </summary>
    public async Task<bool> InvokeAsync(HttpContext http)
    {
        var request = new object();
        lock (_gate)
        {
            if (_closed)
            {
                return false;
            }

            _inFlight.Add(request, http.Features.Get<IHttpRequestLifetimeFeature>());
        }

        // Registered before anything of the app's, so it runs last: the request's scoped services are disposed on completion
        // too, and the app's container must still be there.
        http.Response.OnCompleted(
            static state =>
            {
                var (app, request) = ((TenantApp, object))state;
                app.Finished(request);
                return Task.CompletedTask;
            },
            (this, request));

        var context = _contexts.Create(Features(http));
        try
        {
            await _pipeline(context);
        }
        catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
        {
            // The server logs it, and answers 500.
            _requestFailed?.Invoke(DateTimeOffset.UtcNow);
            throw;
        }
        finally
        {
            _contexts.Dispose(context);
        }

        return true;
    }

    /// <summary>
    /// Runs <paramref name="work"/> with a scope of the app's services, as one of its jobs would: outside the caller's
    /// execution context, so the app never sees the caller's request (its user, address or trace).
    /// </summary>
    public Task<T> RunAsync<T>(Func<IServiceProvider, Task<T>> work) =>
        Detached(async () =>
        {
            await using var scope = _app.Services.CreateAsyncScope();
            return await work(scope.ServiceProvider);
        });

    /// <summary>Tells the app it is stopping (its live tails end), while requests are still answered.</summary>
    public void BeginStop() => _app.Lifetime.StopApplication();

    /// <summary>
    /// Takes no more requests, lets those being answered finish (for <see cref="DrainTimeout"/>, then cuts them off), then
    /// stops the jobs (the ingest queue is written out) and disposes everything.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        IHttpRequestLifetimeFeature?[] left;
        lock (_gate)
        {
            _closed = true;
            if (_inFlight.Count == 0)
            {
                _drained.TrySetResult();
            }
        }

        BeginStop();
        if (!await WaitAsync(_drained.Task, DrainTimeout, cancellationToken))
        {
            lock (_gate)
            {
                left = [.. _inFlight.Values];
            }

            foreach (var lifetime in left)
            {
                lifetime?.Abort();
            }

            await WaitAsync(_drained.Task, DrainTimeout, cancellationToken);
        }

        try
        {
            await _app.StopAsync(cancellationToken);
        }
        finally
        {
            await DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _app.DisposeAsync();
        }
    }

    private void Finished(object request)
    {
        lock (_gate)
        {
            _inFlight.Remove(request);
            if (_closed && _inFlight.Count == 0)
            {
                _drained.TrySetResult();
            }
        }
    }

    private FeatureCollection Features(HttpContext http)
    {
        var features = new FeatureCollection(ServerFeatures.Length + 4);
        foreach (var type in ServerFeatures)
        {
            if (http.Features[type] is { } feature)
            {
                features[type] = feature;
            }
        }

        if (http.Features.Get<IConnectionItemsFeature>()?.Items is { } items)
        {
            IDictionary<object, object?> own;
            // Requests of one HTTP/2 connection run at once, and the connection's items aren't made for that.
            lock (items)
            {
                if (items.TryGetValue(_connectionKey, out var found))
                {
                    own = (IDictionary<object, object?>)found!;
                }
                else
                {
                    items[_connectionKey] = own = new ConcurrentDictionary<object, object?>();
                }
            }

            features.Set<IConnectionItemsFeature>(new ConnectionItems(own));
        }

        return features;
    }

    /// <summary>Runs <paramref name="work"/> on the thread pool without the caller's execution context.</summary>
    private static async Task<T> Detached<T>(Func<Task<T>> work)
    {
        Task<T> running;
        if (ExecutionContext.IsFlowSuppressed())
        {
            running = Task.Run(work, CancellationToken.None);
        }
        else
        {
            using (ExecutionContext.SuppressFlow())
            {
                running = Task.Run(work, CancellationToken.None);
            }
        }

        return await running;
    }

    private static async Task<bool> WaitAsync(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(timeout, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task DisposeQuietlyAsync(WebApplication app)
    {
        try
        {
            await app.DisposeAsync();
        }
        catch (Exception)
        {
            // The failure to start is what matters, and is what is thrown.
        }
    }

    private sealed class ConnectionItems(IDictionary<object, object?> items) : IConnectionItemsFeature
    {
        public IDictionary<object, object?> Items { get; set; } = items;
    }

    /// <summary>Listens to nothing: requests come from the process's server.</summary>
    private sealed class NoServer : IServer
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    /// <summary>The process's signals are the process's.</summary>
    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class PipelineCapture : IStartupFilter
    {
        public RequestDelegate? Pipeline { get; private set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(pipeline => Pipeline = pipeline);
            next(app);
        };
    }
}
