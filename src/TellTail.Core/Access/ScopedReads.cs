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
/// How the event store changes case (<see cref="IEventQuery.CaseMappingAsync"/>, as live tail reads it), for what needs
/// only that and none of the store's reads: the key of what is kept of what was read through a scope
/// (<see cref="ScopeKeyAsync(AccessScope, CancellationToken)"/>).
/// </summary>
/// <param name="read">How the store changes case (<see cref="IEventQuery.CaseMappingAsync"/>).</param>
/// <param name="now">How the store changes case now (<see cref="IEventQuery.CaseMappingNowAsync"/>; <paramref name="read"/>
/// when not given).</param>
public sealed class CaseMappingSource(Func<CancellationToken, Task<CaseMapping>> read, Func<CancellationToken, Task<CaseMapping>>? now = null)
{
    /// <summary>The store's case mapping; fails as <see cref="IEventQuery.CaseMappingAsync"/> does.</summary>
    public Task<CaseMapping> GetAsync(CancellationToken cancellationToken) => read(cancellationToken);

    /// <summary>
    /// The key of what <paramref name="scope"/> lets through on this store (<see cref="AccessScope.KeyOn"/>): the case
    /// mapping is read only for a restricted scope whose filters change case. Fails as
    /// <see cref="IEventQuery.CaseMappingAsync"/> does.
    /// </summary>
    public async Task<string> ScopeKeyAsync(AccessScope scope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.KeyOn(scope.IsRestricted && scope.ChangesCase ? await read(cancellationToken) : null);
    }

    /// <summary>
    /// <see cref="ScopeKeyAsync(AccessScope, CancellationToken)"/>, where state is kept under <paramref name="kept"/>: a key
    /// other than it, of a scope whose filters change case, is read again from how the store changes case now
    /// (<see cref="IEventQuery.CaseMappingNowAsync"/>), so a node that kept a mapping from before the store changed it
    /// (an upgrade it hasn't read yet) doesn't start that state afresh, nor again when it reads the new one.
    /// </summary>
    public async Task<string> ScopeKeyAsync(AccessScope scope, string? kept, CancellationToken cancellationToken)
    {
        var key = await ScopeKeyAsync(scope, cancellationToken);
        return key == kept || !scope.IsRestricted || !scope.ChangesCase ? key : scope.KeyOn(await (now ?? read)(cancellationToken));
    }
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
        using var restricted = RestrictedReads.Enter();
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
        // The query's where is its filter, on the events before any stage (and each joined query's, on the events it reads):
        // the scope's own properties, parsed apart, are never a piped query's field of the same name.
        var query = aggregation.Query.WithEventFilter(scope.RestrictEvents);
        using var restricted = RestrictedReads.Enter();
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

    public Task<CaseMapping> CaseMappingNowAsync(CancellationToken cancellationToken = default) => inner.CaseMappingNowAsync(cancellationToken);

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
        using var restricted = RestrictedReads.Enter();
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
        using var restricted = RestrictedReads.Enter();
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
        using var restricted = RestrictedReads.Enter();
        return await inner.GetServiceMapAsync(query with { Scope = scope.RestrictSpans(query.Scope) }, cancellationToken);
    }
}

/// <summary>
/// Metrics through a caller's <see cref="AccessScope"/> (#399, #428): narrowed by what its policies let through of data
/// points (<see cref="AccessScope.SeriesFilter"/>: a policy's metric filter, else its row filter when that reads only
/// service, environment and resource attributes), refused when a row filter reads anything else and its policy has no
/// metric filter. A metric filter that reads the time (#433) lets through only the points whose whole interval it allows
/// (<see cref="WholeInterval"/>), and a query that finds none because its metric's are cumulative is refused with the
/// reason (<see cref="ExplainNoneAsync"/>). The series carrying a hidden attribute or resource attribute are left out
/// (<see cref="AccessScope.HiddenSeries"/>), a query reading one is refused, and hidden names are never listed. The
/// stores apply the scope to the points read, before anything else of the query (<see cref="MetricListQuery.Scope"/>,
/// <see cref="MetricAttributeQuery.Scope"/>, the query's <c>where</c>).
/// </summary>
public sealed class ScopedMetricQuery(IMetricQuery inner, IAccessScopeSource source) : IMetricQuery
{
    public async Task<IReadOnlyList<MetricInfo>> ListMetricsAsync(MetricListQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var caller = await source.GetAsync(cancellationToken);
        var scope = Scope(caller, query.Scope);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.ListMetricsAsync(query with { Scope = scope }, cancellationToken);
    }

    public async Task<MetricAttributes> ListMetricAttributesAsync(MetricAttributeQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var caller = await source.GetAsync(cancellationToken);
        var scope = Scope(caller, query.Scope);
        MetricAttributes found;
        using (RestrictedReads.EnterFor(caller))
        {
            found = await inner.ListMetricAttributesAsync(query with { Scope = scope }, cancellationToken);
        }

        // HiddenSeries leaves out the series carrying a hidden key; the names are taken out too, should one slip through.
        return caller.HiddenAttributes.Count == 0 && caller.HiddenResources.Count == 0 ? found : new MetricAttributes(
            [.. found.Attributes.Where(a => !caller.HiddenAttributes.Contains(a))],
            [.. found.Resource.Where(r => !caller.HiddenResources.Contains(r))]);
    }

    public async Task<AggregateResult> QueryMetricAsync(MetricAggregation aggregation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aggregation);
        var caller = await source.GetAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return await inner.QueryMetricAsync(aggregation, cancellationToken);
        }

        Check(caller, aggregation.Query);
        var query = aggregation.Query with { Where = caller.RestrictMetrics(aggregation.Query.Where) };
        using var restricted = RestrictedReads.Enter();
        return await inner.QueryMetricAsync(aggregation with { Query = query }, cancellationToken);
    }

    /// <summary>
    /// Refuses <paramref name="query"/> as <see cref="QueryMetricAsync"/> would (metrics refused, or a hidden name read),
    /// before anything about the metric is looked up: so a refused query never comes back empty or with its metric's type.
    /// </summary>
    /// <exception cref="AccessDeniedException">The caller's scope refuses the query.</exception>
    public async Task CheckAsync(MetricQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        Check(await source.GetAsync(cancellationToken), query);
    }

    /// <summary>
    /// For a caller whose policies' metric filters read the time (#433), refuses with
    /// <see cref="AccessScope.CumulativeRefused"/> a query whose metric has no point they may read in the range, when it has
    /// cumulative points at times those filters allow (<see cref="AccessScope.RestrictMetricsAtTheirTime"/>): such points
    /// hold what happened before their time, so none is let through, but that isn't "no data".
    /// </summary>
    /// <remarks>
    /// Only the metric's name and the range are looked at, not the query's own conditions: so all it tells is whether the
    /// name has cumulative points at times the caller may see, and it reads no clock (a condition's <c>now()</c>). One more
    /// list of the name, run only when the query found nothing (two with <paramref name="listFirst"/>: the caller's own list
    /// first, and only for a caller this applies to, council r8).
    /// </remarks>
    /// <exception cref="AccessDeniedException">So.</exception>
    public async Task ExplainNoneAsync(
        MetricQuery query, DateTimeOffset? from, DateTimeOffset? to, CancellationToken cancellationToken = default, bool listFirst = false)
    {
        ArgumentNullException.ThrowIfNull(query);
        var caller = await source.GetAsync(cancellationToken);
        if (!caller.IsRestricted || !caller.SeriesReadsTime)
        {
            return;
        }

        Check(caller, query);
        if (listFirst && (await ListMetricsAsync(new MetricListQuery { Name = query.Metric, From = from, To = to, Limit = 1 }, cancellationToken)).Count > 0)
        {
            // A point of the metric the caller may read: the query's own conditions are why it found none.
            return;
        }

        // Read as the caller's other reads are (#430: no archived segments, unless the archive lets restricted reads have them).
        using var restricted = RestrictedReads.Enter();
        // Any cumulative point (or sum or histogram of unspecified temporality, let through only as one), not the newest
        // point's temporality: a list picks that among points of one time as it finds them, so two of the same time, one
        // cumulative, would answer either way; and a delta it can't let through would tell when its interval ends.
        // And only one the policies don't let through (as when a branch lets its whole series through whatever the time):
        // else a point ingested since the query found nothing, or one a time-free branch allows, would be refused for.
        var cumulative = new AndPredicate(new CumulativePoint(default), new NotPredicate(caller.RestrictMetrics(null)!, default), default);
        var allowed = caller.RestrictMetricsAtTheirTime();
        var there = await inner.ListMetricsAsync(
            new MetricListQuery
            {
                Name = query.Metric,
                From = from,
                To = to,
                Scope = allowed is null ? cumulative : new AndPredicate(allowed, cumulative, allowed.Span),
                Limit = 1,
            },
            cancellationToken);
        if (there.Count > 0)
        {
            throw new CumulativeRefusedException();
        }
    }

    private static void Check(AccessScope caller, MetricQuery query)
    {
        if (caller.IsRestricted)
        {
            caller.Demand(AccessNeed.Series);
            caller.CheckReads(query);
        }
    }

    // A read's scope narrowed to the caller's: refused when their row filter reads more than what is fixed per series.
    private static Predicate? Scope(AccessScope caller, Predicate? scope)
    {
        if (!caller.IsRestricted)
        {
            return scope;
        }

        caller.Demand(AccessNeed.Series);
        caller.CheckReads(scope);
        return caller.RestrictMetrics(scope);
    }
}

/// <summary>
/// Profiles through a caller's <see cref="AccessScope"/>: narrowed by its row filter when that reads only where samples were
/// sent from (<see cref="AccessScope.ResourceFilter"/>: service, environment, resource attributes, time), refused when it
/// reads anything else (samples have no attributes or messages to filter on). Samples carry no attributes to hide.
/// </summary>
public sealed class ScopedProfileQuery(IProfileQuery inner, IAccessScopeSource source) : IProfileQuery
{
    public async Task<IReadOnlyList<ProfileTypeInfo>> ListProfileTypesAsync(ProfileTypeQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var (caller, scope) = await ScopeAsync(query.Scope, cancellationToken);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.ListProfileTypesAsync(query with { Scope = scope }, cancellationToken);
    }

    public async Task<ProfileStacks> ReadStacksAsync(ProfileFilter filter, int maxStacks, long maxSize, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var (caller, scope) = await ScopeAsync(filter.Scope, cancellationToken);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.ReadStacksAsync(filter with { Scope = scope }, maxStacks, maxSize, cancellationToken);
    }

    public async Task<IReadOnlyList<ProfilePoint>> ReadSeriesAsync(ProfileFilter filter, TimeSpan step, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var (caller, scope) = await ScopeAsync(filter.Scope, cancellationToken);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.ReadSeriesAsync(filter with { Scope = scope }, step, cancellationToken);
    }

    // The read's scope narrowed to the caller's: refused when their row filter reads more than where samples were sent from.
    private async Task<(AccessScope Caller, Predicate? Scope)> ScopeAsync(Predicate? scope, CancellationToken cancellationToken)
    {
        var caller = await source.GetAsync(cancellationToken);
        if (!caller.IsRestricted)
        {
            return (caller, scope);
        }

        caller.Demand(AccessNeed.Resources);
        caller.CheckReads(scope);
        return (caller, caller.ResourceFilter is { } filter ? scope is null ? filter : new AndPredicate(filter, scope, scope.Span) : scope);
    }
}

/// <summary>
/// Service performance through a caller's <see cref="AccessScope"/>: only requests within the scope's filter are counted
/// (the stores apply it, <see cref="ServicePerformanceQuery.Scope"/>). It returns span names and numbers, no attributes,
/// so hidden attributes take nothing from it.
/// </summary>
public sealed class ScopedServicePerformanceQuery(IServicePerformanceQuery inner, IAccessScopeSource source) : IServicePerformanceQuery
{
    public async Task<IReadOnlyList<RequestStatsRow>> GetServicesAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default)
    {
        var (caller, scoped) = await ScopeAsync(query, cancellationToken);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.GetServicesAsync(scoped, cancellationToken);
    }

    public async Task<ServiceOperationStats> GetOperationsAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default)
    {
        var (caller, scoped) = await ScopeAsync(query, cancellationToken);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.GetOperationsAsync(scoped, cancellationToken);
    }

    public async Task<IReadOnlyList<LatencyBucket>> GetLatencyHistogramAsync(ServicePerformanceQuery query, CancellationToken cancellationToken = default)
    {
        var (caller, scoped) = await ScopeAsync(query, cancellationToken);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.GetLatencyHistogramAsync(scoped, cancellationToken);
    }

    public async Task<IReadOnlyList<RequestStatsPoint>> GetRequestSeriesAsync(
        ServicePerformanceQuery query, TimeSpan step, CancellationToken cancellationToken = default)
    {
        var (caller, scoped) = await ScopeAsync(query, cancellationToken);
        using var restricted = RestrictedReads.EnterFor(caller);
        return await inner.GetRequestSeriesAsync(scoped, step, cancellationToken);
    }

    // The query narrowed to the requests the caller may read.
    private async Task<(AccessScope Caller, ServicePerformanceQuery Query)> ScopeAsync(ServicePerformanceQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var scope = await source.GetAsync(cancellationToken);
        if (!scope.IsRestricted)
        {
            return (scope, query);
        }

        scope.Demand(AccessNeed.Scoped);
        scope.CheckReads(query.Scope);
        return (scope, query with { Scope = scope.RestrictSpans(query.Scope) });
    }
}

/// <summary>
/// Error groups through a caller's <see cref="AccessScope"/>: counted from the events and spans the scope allows (its
/// filters ANDed onto each half of the occurrences); refused when it hides an attribute they are made from
/// (<see cref="AccessScope.ErrorGroupSources"/>: their titles, types and culprits show them). What is stored of a group
/// (its title, type and culprit, from whichever occurrence came first) isn't the caller's to see when the scope filters
/// rows: the endpoints show those from a sample the caller may read.
/// </summary>
public sealed class ScopedErrorGroupQuery(IErrorGroupQuery inner, IAccessScopeSource source) : IErrorGroupQuery
{
    public async Task<ErrorGroupList> ListErrorGroupsAsync(ErrorGroupSearch search, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(search);
        var scope = await source.GetAsync(cancellationToken);
        if (scope.IsRestricted)
        {
            scope.Demand(AccessNeed.Scoped, AccessScope.ErrorGroupSources);
            scope.CheckReads(search.EventScope);
            scope.CheckReads(search.SpanScope);
            search = search with { EventScope = scope.RestrictEvents(search.EventScope), SpanScope = scope.RestrictSpans(search.SpanScope) };
        }

        using var restricted = RestrictedReads.EnterFor(scope);
        return await inner.ListErrorGroupsAsync(search, cancellationToken);
    }

    public async Task<IReadOnlyList<ErrorGroupBucket>> ErrorGroupTrendAsync(ErrorGroupTrendQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var scope = await source.GetAsync(cancellationToken);
        if (scope.IsRestricted)
        {
            scope.Demand(AccessNeed.Scoped, AccessScope.ErrorGroupSources);
            scope.CheckReads(query.EventScope);
            scope.CheckReads(query.SpanScope);
            query = query with { EventScope = scope.RestrictEvents(query.EventScope), SpanScope = scope.RestrictSpans(query.SpanScope) };
        }

        using var restricted = RestrictedReads.EnterFor(scope);
        return await inner.ErrorGroupTrendAsync(query, cancellationToken);
    }
}
