using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Query;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Stands in for a slow query: while <see cref="Stalled"/>, each read waits until its token is cancelled (a timeout, a
/// client that went away), then runs on the real store with that cancelled token, which must refuse it. Counts the
/// cancellations it saw.
/// </summary>
public sealed class StalledQueries(IEventQuery events, ITraceQuery traces, IServicePerformanceQuery performance, IProfileQuery profiles)
    : IEventQuery, ITraceQuery, IServicePerformanceQuery, IProfileQuery
{
    private int _cancelled;
    private int _started;
    private int _stallsLeft;

    public bool Stalled { get; set; } = true;

    public int Cancelled => Volatile.Read(ref _cancelled);

    /// <summary>Queries that have reached the store (and stall there while <see cref="Stalled"/>).</summary>
    public int Started => Volatile.Read(ref _started);

    /// <summary>
    /// Puts a <see cref="StalledQueries"/> in front of the store's <see cref="IEventQuery"/> and
    /// <see cref="ITraceQuery"/> (and <see cref="IServicePerformanceQuery"/>, <see cref="IProfileQuery"/>) in its
    /// <see cref="StoreReads"/>, which requests (through their access scope) and alerts read; resolve it as <see cref="StalledQueries"/>.
    /// </summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            // The query side of the configured store (the embedded store's writes go through DualWriteStore).
            var store = (object?)sp.GetService<DuckDbEventStore>() ?? sp.GetRequiredService<ClickHouseEventStore>();
            return new StalledQueries((IEventQuery)store, (ITraceQuery)store, (IServicePerformanceQuery)store, (IProfileQuery)store);
        });
        services.AddSingleton(sp =>
        {
            var stalled = sp.GetRequiredService<StalledQueries>();
            var store = (object?)sp.GetService<DuckDbEventStore>() ?? sp.GetRequiredService<ClickHouseEventStore>();
            return new StoreReads(stalled, stalled, (IMetricQuery)store, stalled, stalled, (IErrorGroupQuery)store);
        });
    }

    public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
        RunAsync(ct => events.SearchAsync(search, ct), cancellationToken);

    public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
        RunAsync(ct => events.AggregateAsync(aggregation, ct), cancellationToken);

    public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
        RunAsync(ct => events.ListPropertiesAsync(sampleSize, ct), cancellationToken);

    public Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default) =>
        RunAsync(ct => events.UsageAsync(query, ct), cancellationToken);

    public Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        RunAsync(ct => performance.GetServicesAsync(query, ct), cancellationToken);

    public Task<ServiceOperationStats> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        RunAsync(ct => performance.GetOperationsAsync(query, ct), cancellationToken);

    public Task<IReadOnlyList<LatencyBucket>> GetLatencyHistogramAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        RunAsync(ct => performance.GetLatencyHistogramAsync(query, ct), cancellationToken);

    public Task<IReadOnlyList<RequestStatsPoint>> GetRequestSeriesAsync(
        ServicePerformanceQuery query, TimeSpan step, CancellationToken cancellationToken = default) =>
        RunAsync(ct => performance.GetRequestSeriesAsync(query, step, ct), cancellationToken);

    public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default) =>
        RunAsync(ct => traces.GetTraceAsync(traceId, limit, ct), cancellationToken);

    public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit, Predicate? filter, CancellationToken cancellationToken) =>
        RunAsync(ct => traces.GetTraceAsync(traceId, limit, filter, ct), cancellationToken);

    public Task<IReadOnlyList<TraceSummary>> ListTracesAsync(TraceSearch search, CancellationToken cancellationToken = default) =>
        RunAsync(ct => traces.ListTracesAsync(search, ct), cancellationToken);

    public Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default) =>
        RunAsync(ct => profiles.ListProfileTypesAsync(query, ct), cancellationToken);

    public Task<ProfileStacks> ReadStacksAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default) =>
        RunAsync(ct => profiles.ReadStacksAsync(filter, maxStacks, maxSize, ct), cancellationToken);

    public Task<IReadOnlyList<ProfilePoint>> ReadSeriesAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default) =>
        RunAsync(ct => profiles.ReadSeriesAsync(filter, step, ct), cancellationToken);

    public Task<ServiceMap> GetServiceMapAsync(ServiceMapQuery query, CancellationToken cancellationToken = default) =>
        RunAsync(ct => traces.GetServiceMapAsync(query, ct), cancellationToken);

    /// <summary>Stalls the next <paramref name="count"/> reads (as if <see cref="Stalled"/>), then none.</summary>
    public void StallNext(int count) => Volatile.Write(ref _stallsLeft, count);

    private bool TakeStall()
    {
        int left;
        do
        {
            left = Volatile.Read(ref _stallsLeft);
            if (left <= 0)
            {
                return false;
            }
        }
        while (Interlocked.CompareExchange(ref _stallsLeft, left - 1, left) != left);
        return true;
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> query, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _started);
        if (Stalled || TakeStall())
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref _cancelled);
            }
        }

        return await query(cancellationToken);
    }
}
