using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TellTail.Core;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data.Tenants;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Marks a tenant's container (<see cref="TenantApp"/>): registered there and nowhere else, so what must differ in a tenant
/// asks whether there is one. The process's own container, which is the default tenant's, has none.
/// </summary>
internal sealed class TenantContext(Guid id, string slug, TenantProcess process)
{
    /// <summary>What metrics and traces name the tenant with.</summary>
    public const string Tag = "telltail.tenant";

    public Guid Id { get; } = id;

    public string Slug { get; } = slug;

    public TenantProcess Process { get; } = process;

    public TenantErrors Errors { get; } = new();
}

/// <summary>What a tenant's container takes from the process it runs in. Nothing here leads to another tenant.</summary>
internal sealed record TenantProcess(
    ILoggerFactory Loggers,
    IFeatureCollection ServerFeatures,
    KestrelServerOptions Kestrel,
    OtlpGrpc.OtlpGrpcListener GrpcListener,
    string EnvironmentName,
    string ContentRootPath,
    string? WebRootPath,
    TimeSpan ShutdownTimeout);

/// <summary>A tenant's errors since it started: what its container logged at error or above, and requests that threw.</summary>
internal sealed class TenantErrors
{
    private long _count;
    private long _lastTicks;

    public long Count => Interlocked.Read(ref _count);

    public DateTimeOffset? LastAt => Interlocked.Read(ref _lastTicks) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    public void Add(DateTimeOffset at)
    {
        Interlocked.Increment(ref _count);
        Interlocked.Exchange(ref _lastTicks, at.UtcTicks);
    }
}

internal static class TenantContainer
{
    /// <summary>
    /// What an endpoint says of where the server keeps something (a folder, a bucket): null in a tenant
    /// (<paramref name="tenant"/> set), whose Admins may not be the operator's.
    /// </summary>
    public static string? Shown(this TenantContext? tenant, string? location) => tenant is null ? location : null;

    /// <summary>The tenant whose container <paramref name="builder"/> builds; null for the process's own.</summary>
    public static TenantContext? Tenant(this IHostApplicationBuilder builder) =>
        builder.Properties.TryGetValue(typeof(TenantContext), out var tenant) ? (TenantContext)tenant : null;

    /// <summary>Marks <paramref name="builder"/> as <paramref name="tenant"/>'s, with its loggers and meters.</summary>
    public static void UseTenant(this IHostApplicationBuilder builder, TenantContext tenant)
    {
        builder.Properties[typeof(TenantContext)] = tenant;
        builder.Services.AddSingleton(tenant);
        builder.Services.AddSingleton<FailureText, TenantFailureText>();
        builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(new TenantLoggerFactory(tenant.Process.Loggers, tenant.Slug, tenant.Errors)));
        builder.Services.Replace(ServiceDescriptor.Singleton<IMeterFactory>(_ => new TenantMeterFactory(tenant.Slug)));
    }
}

/// <summary>
/// In a tenant, whose Admins may not be the operator's: only messages written for users, not those of stores and files. What
/// is kept from them is logged here, whoever caught it, as that is where they are told it is.
/// </summary>
internal sealed partial class TenantFailureText(TimeProvider time, ILogger<TenantFailureText> logger) : FailureText
{
    public const string Unexplained = "It failed on the server, whose log says why.";

    /// <summary>How often the same failure is logged at most: what fails every minute would fill the log.</summary>
    internal static readonly TimeSpan LogInterval = TimeSpan.FromHours(1);

    private const int MaxRemembered = 100;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, long> _logged = new(StringComparer.Ordinal);

    public override string Of(Exception exception)
    {
        if (exception is TqlException or QueryTimeoutException or QueryTooLargeException or AccessDeniedException)
        {
            return exception.Message;
        }

        if (IsNews($"{exception.GetType().FullName}: {exception.Message}"))
        {
            LogUnexplained(exception);
        }

        return Unexplained;
    }

    private bool IsNews(string failure)
    {
        var now = time.GetTimestamp();
        lock (_lock)
        {
            if (_logged.TryGetValue(failure, out var at) && time.GetElapsedTime(at, now) < LogInterval)
            {
                return false;
            }

            if (_logged.Count >= MaxRemembered)
            {
                _logged.Clear();
            }

            _logged[failure] = now;
            return true;
        }
    }

    [LoggerMessage(LogLevel.Warning, "A failure that users are only told is explained here (logged once an hour)")]
    private partial void LogUnexplained(Exception exception);
}

/// <summary>
/// Writes a tenant's logs through the process's loggers (its providers, levels and filters), each message starting with
/// <c>[slug]</c> and, for those that keep structure, with the scope <see cref="TenantContext.Tag"/>.
/// </summary>
internal sealed class TenantLoggerFactory(ILoggerFactory process, string slug, TenantErrors errors) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new TenantLogger(process.CreateLogger(categoryName), slug, errors);

    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("A tenant logs through the process's providers.");

    // The process's loggers outlive the tenant.
    public void Dispose()
    {
    }

    private sealed class TenantLogger(ILogger inner, string slug, TenantErrors errors) : ILogger
    {
        private readonly KeyValuePair<string, object?>[] _scope = [new(TenantContext.Tag, slug)];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel is >= LogLevel.Error and not LogLevel.None)
            {
                errors.Add(DateTimeOffset.UtcNow);
            }

            if (!inner.IsEnabled(logLevel))
            {
                return;
            }

            using var scope = inner.BeginScope(_scope);
            inner.Log(logLevel, eventId, state, exception, (s, e) => $"[{slug}] {formatter(s, e)}");
        }
    }
}

/// <summary>
/// A tenant's meters: named as the process's, so its export covers them, and tagged <see cref="TenantContext.Tag"/>, so
/// tenants' series stay apart.
/// </summary>
internal sealed class TenantMeterFactory(string slug) : IMeterFactory
{
    private readonly ConcurrentDictionary<(string Name, string? Version), Lazy<Meter>> _meters = new();
    private volatile bool _disposed;

    public Meter Create(MeterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _meters.GetOrAdd((options.Name, options.Version), _ => new Lazy<Meter>(() => new Meter(new MeterOptions(options.Name)
        {
            Version = options.Version,
            Tags = [.. options.Tags ?? [], new(TenantContext.Tag, slug)],
            TelemetrySchemaUrl = options.TelemetrySchemaUrl,
            Scope = this,
        }))).Value;
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var meter in _meters.Values)
        {
            meter.Value.Dispose();
        }
    }
}
