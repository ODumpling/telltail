using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Query;

namespace TellTail.Core.Access;

/// <summary>Where a scoped read finds its caller's <see cref="AccessScope"/> (once per request, or fixed).</summary>
public interface IAccessScopeSource
{
    ValueTask<AccessScope> GetAsync(CancellationToken cancellationToken);
}

/// <summary>A scope known up front: an alert rule's, a test's.</summary>
public sealed class FixedAccessScope(AccessScope scope) : IAccessScopeSource
{
    public AccessScope Scope { get; } = scope;

    public ValueTask<AccessScope> GetAsync(CancellationToken cancellationToken) => ValueTask.FromResult(Scope);
}

/// <summary>
/// The store's read services as they are, for what reads everything on its own behalf (alert evaluation applies the
/// rule's scope itself, ingest, retention, migrations, background jobs). Requests read through the scoped services
/// (<see cref="ScopedEventQuery"/>, ...), which every endpoint gets for <see cref="IEventQuery"/> and the other read
/// interfaces: reading through this from a request skips the caller's access policy.
/// </summary>
public sealed record StoreReads(
    IEventQuery Events,
    ITraceQuery Traces,
    IMetricQuery Metrics,
    IProfileQuery Profiles,
    IServicePerformanceQuery ServicePerformance,
    IErrorGroupQuery ErrorGroups)
{
    /// <summary>The events read through <paramref name="scope"/> (the store's own when it is unrestricted).</summary>
    public IEventQuery EventsFor(AccessScope scope) => scope.IsRestricted ? new ScopedEventQuery(Events, new FixedAccessScope(scope)) : Events;

    /// <summary>The metrics read through <paramref name="scope"/>.</summary>
    public IMetricQuery MetricsFor(AccessScope scope) => scope.IsRestricted ? new ScopedMetricQuery(Metrics, new FixedAccessScope(scope)) : Metrics;

    /// <summary>The error groups read through <paramref name="scope"/>.</summary>
    public IErrorGroupQuery ErrorGroupsFor(AccessScope scope) => scope.IsRestricted ? new ScopedErrorGroupQuery(ErrorGroups, new FixedAccessScope(scope)) : ErrorGroups;
}

/// <summary>
/// Events through a caller's <see cref="AccessScope"/>: the scope's filter ANDed before every search's and aggregate's
/// own (on the events themselves, before any stage of a piped query), hidden attributes refused in the query
/// (<see cref="AccessScope.CheckReads"/>) and removed from the events returned; autocomplete from the newest events the
/// caller may read; storage usage refused.
/// </summary>
public sealed class ScopedEventQuery(IEventQuery inner, IAccessScopeSource source) : IEventQuery
{
    public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return await inner.SearchAsync(search, cancellationToken);
        }

        scope.Demand(AccessNeed.Scoped);
        scope.CheckReads(search.Filter);
        return scope.Strip(await inner.SearchAsync(search with { Filter = scope.RestrictEvents(search.Filter) }, cancellationToken));
    }

    public async Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aggregation);
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return await inner.AggregateAsync(aggregation, cancellationToken);
        }

        scope.Demand(AccessNeed.Scoped);
        scope.CheckReads(aggregation.Query);
        // The query's where is its filter, on the events before any stage: the scope's own properties, parsed apart, are
        // never a piped query's field of the same name.
        var query = aggregation.Query with { Where = scope.RestrictEvents(aggregation.Query.Where) };
        return await inner.AggregateAsync(aggregation with { Query = query }, cancellationToken);
    }

    public async Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default)
    {
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return await inner.ListPropertiesAsync(sampleSize, cancellationToken);
        }

        // The newest events the caller may read, without what they may not see: names and values of other rows never show.
        var sample = await SearchAsync(new EventSearch { Limit = Math.Clamp(sampleSize, 1, EventSearch.MaxLimit) }, cancellationToken);
        return scope.Strip(PropertyCatalog.FromEvents([.. sample]));
    }

    public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default) => inner.CaseMappingAsync(cancellationToken);

    public async Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default)
    {
        var scope = await source.GetAsync(cancellationToken);
        scope.Demand(AccessNeed.Unrestricted);
        return await inner.UsageAsync(query, cancellationToken);
    }
}

/// <summary>
/// Traces through a caller's <see cref="AccessScope"/>: only spans within the scope's filter are matched, summarized
/// and returned (the stores apply it, <see cref="TraceSearch.Scope"/>), hidden attributes refused in the filter and
/// removed from spans. The service map is made of the allowed spans only (<see cref="ServiceMapQuery.Scope"/>), and is
/// refused to a scope hiding an attribute it reads (<see cref="ServiceMapAttributes"/>).
/// </summary>
public sealed class ScopedTraceQuery(ITraceQuery inner, IAccessScopeSource source) : ITraceQuery
{
    /// <summary>The span attributes the service map reads (what a call is to: another service, a database, a queue, an address).</summary>
    public static readonly IReadOnlyList<string> ServiceMapAttributes =
        ["peer.service", "db.system.name", "db.system", "messaging.system", "server.address", "net.peer.name"];

    public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default) =>
        GetTraceAsync(traceId, limit, null, cancellationToken);

    public async Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit, Predicate? filter, CancellationToken cancellationToken)
    {
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return await inner.GetTraceAsync(traceId, limit, filter, cancellationToken);
        }

        scope.Demand(AccessNeed.Scoped);
        scope.CheckReads(filter);
        return scope.Strip(await inner.GetTraceAsync(traceId, limit, scope.RestrictSpans(filter), cancellationToken));
    }

    public async Task<IReadOnlyList<TraceSummary>> ListTracesAsync(TraceSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return await inner.ListTracesAsync(search, cancellationToken);
        }

        scope.Demand(AccessNeed.Scoped);
        scope.CheckReads(search.Filter);
        scope.CheckReads(search.Scope);
        return await inner.ListTracesAsync(search with { Scope = scope.RestrictSpans(search.Scope) }, cancellationToken);
    }

    public async Task<ServiceMap> GetServiceMapAsync(ServiceMapQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return await inner.GetServiceMapAsync(query, cancellationToken);
        }

        // What a call is to is shown as is: it can't be stripped of a hidden attribute it is named by.
        scope.Demand(AccessNeed.Scoped, ServiceMapAttributes);
        scope.CheckReads(query.Scope);
        return await inner.GetServiceMapAsync(query with { Scope = scope.RestrictSpans(query.Scope) }, cancellationToken);
    }
}

/// <summary>Metrics through a caller's <see cref="AccessScope"/>: refused to any restricted caller (data points aren't events or spans).</summary>
public sealed class ScopedMetricQuery(IMetricQuery inner, IAccessScopeSource source) : IMetricQuery
{
    public async Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default)
    {
        (await source.GetAsync(cancellationToken)).Demand(AccessNeed.Unrestricted);
        return await inner.ListMetricsAsync(query, cancellationToken);
    }

    public async Task<MetricAttributes> ListMetricAttributesAsync(
        string name, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken = default)
    {
        (await source.GetAsync(cancellationToken)).Demand(AccessNeed.Unrestricted);
        return await inner.ListMetricAttributesAsync(name, from, to, cancellationToken);
    }

    public async Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default)
    {
        (await source.GetAsync(cancellationToken)).Demand(AccessNeed.Unrestricted);
        return await inner.QueryMetricAsync(aggregation, cancellationToken);
    }
}

/// <summary>Profiles through a caller's <see cref="AccessScope"/>: refused to a scope that filters rows (samples carry no attributes to hide).</summary>
public sealed class ScopedProfileQuery(IProfileQuery inner, IAccessScopeSource source) : IProfileQuery
{
    public async Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default)
    {
        (await source.GetAsync(cancellationToken)).Demand(AccessNeed.Unfiltered);
        return await inner.ListProfileTypesAsync(query, cancellationToken);
    }

    public async Task<ProfileStacks> ReadStacksAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default)
    {
        (await source.GetAsync(cancellationToken)).Demand(AccessNeed.Unfiltered);
        return await inner.ReadStacksAsync(filter, maxStacks, maxSize, cancellationToken);
    }

    public async Task<IReadOnlyList<ProfilePoint>> ReadSeriesAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default)
    {
        (await source.GetAsync(cancellationToken)).Demand(AccessNeed.Unfiltered);
        return await inner.ReadSeriesAsync(filter, step, cancellationToken);
    }
}

/// <summary>
/// Service performance through a caller's <see cref="AccessScope"/>: only requests within the scope's filter are counted
/// (the stores apply it, <see cref="ServicePerformanceQuery.Scope"/>). It returns span names and numbers, no attributes,
/// so hidden attributes take nothing from it.
/// </summary>
public sealed class ScopedServicePerformanceQuery(IServicePerformanceQuery inner, IAccessScopeSource source) : IServicePerformanceQuery
{
    public async Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        await inner.GetServicesAsync(await ScopeAsync(query, cancellationToken), cancellationToken);

    public async Task<ServiceOperationStats> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        await inner.GetOperationsAsync(await ScopeAsync(query, cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<LatencyBucket>> GetLatencyHistogramAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default) =>
        await inner.GetLatencyHistogramAsync(await ScopeAsync(query, cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<RequestStatsPoint>> GetRequestSeriesAsync(
        ServicePerformanceQuery query, TimeSpan step, CancellationToken cancellationToken = default) =>
        await inner.GetRequestSeriesAsync(await ScopeAsync(query, cancellationToken), step, cancellationToken);

    // The query narrowed to the requests the caller may read.
    private async Task<ServicePerformanceQuery> ScopeAsync(ServicePerformanceQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return query;
        }

        scope.Demand(AccessNeed.Scoped);
        scope.CheckReads(query.Scope);
        return query with { Scope = scope.RestrictSpans(query.Scope) };
    }
}

/// <summary>
/// Error groups through a caller's <see cref="AccessScope"/>: refused to a scope that filters rows (their counts and
/// services span every event and span) or hides an attribute they are made from (<see cref="AccessScope.ErrorGroupSources"/>: their
/// titles, types and culprits show them).
/// </summary>
public sealed class ScopedErrorGroupQuery(IErrorGroupQuery inner, IAccessScopeSource source) : IErrorGroupQuery
{
    /// <summary>Refuses error groups to <paramref name="scope"/> when it filters rows or hides an attribute they are made from.</summary>
    public static void Demand(AccessScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Demand(AccessNeed.Unfiltered, AccessScope.ErrorGroupSources);
    }

    public async Task<ErrorGroupList> ListErrorGroupsAsync(ErrorGroupSearch search, CancellationToken cancellationToken = default)
    {
        Demand(await source.GetAsync(cancellationToken));
        return await inner.ListErrorGroupsAsync(search, cancellationToken);
    }

    public async Task<IReadOnlyList<ErrorGroupBucket>> ErrorGroupTrendAsync(ErrorGroupTrendQuery query, CancellationToken cancellationToken = default)
    {
        Demand(await source.GetAsync(cancellationToken));
        return await inner.ErrorGroupTrendAsync(query, cancellationToken);
    }
}
