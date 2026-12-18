using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data.LookupTables;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Server;

public static class QueryEndpoints
{
    public static RouteGroupBuilder MapQueryEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/query", Run).WithName("RunQuery").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        return api;
    }

    /// <summary>
    /// Runs a TQL aggregate query (<c>select count(*) where ... group by time(5m), @Service</c>) over an optional
    /// <c>from</c> (inclusive) / <c>to</c> (exclusive) range; without <c>to</c> it ends at the instant the query ran (at
    /// <c>from</c> when that is later: an empty range), unless <c>openEnd</c>. Returns <c>columns</c> (name + type), <c>rows</c> (arrays
    /// in column order) and <c>truncated</c> when more than <c>limit</c> rows matched. An invalid query is a 400 whose
    /// <c>errors.query</c> says what is wrong and whose <c>position</c>/<c>length</c> say where. <c>Query:*</c> limits
    /// apply (<see cref="QueryLimits"/>). <c>signals</c> (ids) narrows by those saved filters (OR within a group, AND
    /// across groups; <see cref="SignalFilter.Combine"/>), ANDed with the query's <c>where</c>;
    /// unknown ids are ignored; signals and a query too large to run together are a 400
    /// (<see cref="QueryLimits.SignalsTooLarge"/>).
    /// A metric query (<c>metric rate(http.server.requests) group by time(1m)</c>; <see cref="MetricQuery"/>) returns the
    /// same shape; it takes no <c>signals</c> or <c>filters</c>.
    /// <c>variables</c> (a dashboard's: name → values, null or empty for All) are what the query's <c>{{name}}</c> stand
    /// for, bound as literals (<see cref="QueryVariables"/>); without them a <c>{{name}}</c> is an error. <c>filters</c>
    /// (a dashboard's ad-hoc filters: property, operator, value) are ANDed with the query's <c>where</c>, the value bound
    /// as a variable's (<see cref="TqlParser.ParseFilterCondition"/>). With either, the result's <c>query</c> is the query
    /// as run, printed back as TQL (without the signals), to open it elsewhere: left out when that is longer than a query
    /// can be (<see cref="TqlParser.MaxLength"/>), so it couldn't be opened, or (as a safety net) doesn't parse again.
    /// The result's <c>drilldown</c> says how a row opens what it counts (<see cref="Drilldown"/>: the <c>where</c> as
    /// run, the TQL each group key is compared with, the time bucket's width), for dashboards' drilldowns; left out when
    /// the <c>where</c> can't be written out as a filter. Its <c>now()</c> is written in as the instant the query ran
    /// (also given as its <c>now</c>), and so are the signals when they use <c>now()</c> (<c>signalsInWhere</c>).
    /// </summary>
    private static Task<IResult> Run(
        QueryRequest request, IEventQuery events, IMetricQuery metrics, SignalService signals, IOptions<QueryLimitOptions> limits,
        TimeProvider time, LookupTableService lookupTables, LookupTableCache lookupCache, RollupPlanner rollups, RequestAccessScope access, CancellationToken cancellationToken) =>
        RunAsync(request, events, metrics, signals, limits, time, lookupTables, lookupCache, rollups, access, at: null, cancellationToken);

    /// <summary><see cref="Run"/> as of <paramref name="at"/>: what the query's <c>now()</c> is (a scheduled report's slot); null: the time it runs. Reads through <paramref name="access"/>, as <paramref name="events"/> and <paramref name="metrics"/> must.</summary>
    internal static async Task<IResult> RunAsync(
        QueryRequest request, IEventQuery events, IMetricQuery metrics, SignalService signals, IOptions<QueryLimitOptions> limits,
        TimeProvider time, LookupTableService lookupTables, LookupTableCache lookupCache, RollupPlanner rollups, IAccessScopeSource access, DateTimeOffset? at, CancellationToken cancellationToken)
    {
        QueryVariables? variables = null;
        if (request.Variables is { } given)
        {
            if (QueryVariables.Problem(given) is { } problem)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["variables"] = [problem] });
            }

            variables = QueryVariables.Of(given);
        }

        if (TqlParser.IsMetric(request.Query ?? ""))
        {
            return await RunMetricAsync(request, variables, metrics, limits.Value, time, at, cancellationToken);
        }

        AggregateQuery query;
        var computed = await signals.ComputedFieldsAsync(cancellationToken);
        var scope = await access.GetAsync(cancellationToken);
        var infos = await LookupInfosAsync(request.Query ?? "", lookupTables, cancellationToken);
        QueryLookups lookups;
        try
        {
            if (infos.Count > 0)
            {
                // Checked first with the tables' columns only, so a query that doesn't parse (or names a table that isn't there,
                // or one too large) reads no table's rows.
                var columns = QueryLookups.ForChecking(complete: true);
                foreach (var info in infos)
                {
                    _ = TooLarge(info.Rows, info.Bytes) ? columns.AddTooLarge(info.Name, info.Columns, info.Rows, info.Bytes) : columns.AddColumns(info.Name, info.Columns);
                }
                TqlParser.ParseAggregate(request.Query ?? "", computed, variables, columns);
            }

            lookups = await LookupsAsync(infos, lookupCache, cancellationToken);
            query = TqlParser.ParseAggregate(request.Query ?? "", computed, variables, lookups);
            // What the caller's access policies hide can't be read, anywhere in the query (the read would refuse it).
            scope.CheckReads(query);
        }
        catch (TqlException ex)
        {
            return Invalid(ex);
        }

        if (Filters(request.Filters, computed, scope) is { } filters)
        {
            if (filters.Errors is { } filterErrors)
            {
                return TypedResults.ValidationProblem(filterErrors, title: "Invalid filter");
            }

            foreach (var filter in filters.Conditions)
            {
                query = query with { Where = query.Where is null ? filter : new AndPredicate(query.Where, filter, query.Where.Span) };
            }
        }

        // The query as run, for opening it elsewhere: only when something was bound into it.
        var resolved = variables is not null || request.Filters is { Count: > 0 } ? Openable(query.ToQueryText(), text => TqlParser.ParseAggregate(text, computed, lookups: lookups)) : null;

        // One now() for the query and its drilldown's where (written in as this instant), which also ends a range without
        // an end (unless openEnd): events stamped later aren't counted, so a row opened over the result's range lists what
        // it counted. The range is checked as it runs, so the drilldown's range, opened again, passes the same check; a
        // range left open (openEnd) is checked as the event list checks it, against the clock (not now rounded up).
        var now = Drilldown.Instant(at ?? time.GetUtcNow());
        var to = End(request, now);
        if (limits.Value.CheckRange(request.From, to, time) is { } tooWide)
        {
            return tooWide;
        }

        var signalIds = request.Signals?.Distinct().ToArray() ?? [];
        if (signalIds.Length > SignalService.MaxSelected)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [SignalService.InvalidIdsMessage] });
        }

        // The signals' own filter, for the drilldown (written into its where when it uses now()), then ANDed before the
        // query's where as SignalService.CombineAsync does; measured with the whole query.
        var (signalFilter, signalError, signalsTooLarge) = await signals.CombineAsync(signalIds, null, computed, query, cancellationToken);
        if (signalError is null)
        {
            try
            {
                scope.CheckReads(signalFilter);
            }
            catch (TqlException ex)
            {
                signalError = "A chosen signal can't be used: " + ex.Message;
            }
        }

        if (signalError is not null)
        {
            return signalsTooLarge
                ? QueryLimits.SignalsTooLarge(signalError, query: true)
                : TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [signalError] });
        }

        var where = signalFilter is null ? query.Where
            : query.Where is null ? signalFilter
            : new AndPredicate(signalFilter, query.Where, query.Where.Span);

        var aggregation = new EventAggregation
        {
            Query = query with { Where = where },
            From = request.From,
            To = to,
            Now = now,
            Limit = limits.Value.CapRows(request.Limit ?? query.Limit ?? EventAggregation.DefaultLimit),
        };

        // From a rollup that matches, where one has built part of the range (faster; its buckets outlive the events they
        // count); else the events.
        var result = (request.Rollups == false ? null : await rollups.TryAggregateAsync(aggregation, scope, cancellationToken))
            ?? await events.AggregateAsync(aggregation, cancellationToken);
        var drilldown = Drilldown.Of(query, computed, now, signalFilter);
        return TypedResults.Ok(result with { Query = resolved, Drilldown = drilldown is null ? null : drilldown with { From = request.From, To = to } });
    }

    // The lookup tables a piped query's lookup stages name (the first few; more is the parser's error), as stored now.
    private static async Task<List<LookupTableInfo>> LookupInfosAsync(string text, LookupTableService tables, CancellationToken cancellationToken)
    {
        var infos = new List<LookupTableInfo>();
        foreach (var name in TqlParser.LookupReferences(text).Distinct(StringComparer.Ordinal).Take(QueryLookups.MaxLookups + 1))
        {
            if (await tables.FindInfoAsync(name, cancellationToken) is { } info)
            {
                infos.Add(info);
            }
        }

        return infos;
    }

    // The tables, with their rows (as stored now: see LookupTableCache.GetOrReadAsync): a table with more rows or bytes than
    // a query can look up is only described, so the parser says so without it being read. Every query user can look up any
    // table's rows this way (the API to list and read them is the admins').
    internal static async Task<QueryLookups> LookupsAsync(List<LookupTableInfo> infos, LookupTableCache cache, CancellationToken cancellationToken)
    {
        var lookups = new QueryLookups();
        foreach (var info in infos)
        {
            if (TooLarge(info.Rows, info.Bytes))
            {
                lookups.AddTooLarge(info.Name, info.Columns, info.Rows, info.Bytes);
            }
            else if (await cache.GetOrReadAsync(info.Name, info.Version, cancellationToken) is { } data)
            {
                // Measured again as read: a table replaced since its description was read is read as it is now, which
                // can be too large (Sol r4). Its rows are then never bound.
                if (TooLarge(data.RowCount, data.FileBytes))
                {
                    lookups.AddTooLarge(info.Name, data.Columns, data.RowCount, data.FileBytes);
                }
                else
                {
                    lookups.Add(info.Name, data.Columns, data.FirstRows(QueryLookups.MaxRows + 1));
                }
            }
        }

        return lookups;
    }

    // Whether a table is too large for a query to look up: its rows are never bound.
    private static bool TooLarge(int rows, long bytes) => rows > QueryLookups.MaxRows || bytes > QueryLookups.MaxTableBytes;

    // The end of the range a query runs over: the one given; else, with openEnd, none (events stamped after now count
    // too, as the event list shows them); else now, or the start when that is later (an empty range, never a reversed one).
    private static DateTimeOffset? End(QueryRequest request, DateTimeOffset now) =>
        request.To ?? (request.OpenEnd == true ? null : request.From is { } from && from > now ? from : now);

    // The query as run, printed back, if it can be opened elsewhere (Events, the metrics explorer): no longer than a query
    // can be, and parsing again (as it always should); else null, and the dashboard offers no link.
    private static string? Openable(string text, Action<string> parse)
    {
        if (text.Length > TqlParser.MaxLength)
        {
            return null;
        }

        try
        {
            parse(text);
            return text;
        }
        catch (TqlException)
        {
            return null;
        }
    }

    /// <summary>Most ad-hoc filters one query takes.</summary>
    public const int MaxFilters = 20;

    // The ad-hoc filters as conditions, or their errors (keyed filters[i]); null when there are none.
    private static (List<Predicate> Conditions, Dictionary<string, string[]>? Errors)? Filters(
        IReadOnlyList<QueryFilter?>? filters, ComputedFields computed, AccessScope scope)
    {
        if (filters is not { Count: > 0 })
        {
            return null;
        }

        if (filters.Count > MaxFilters)
        {
            return ([], new() { ["filters"] = [$"Give at most {MaxFilters} filters."] });
        }

        var conditions = new List<Predicate>();
        var errors = new Dictionary<string, string[]>();
        for (var i = 0; i < filters.Count; i++)
        {
            var filter = filters[i];
            try
            {
                var condition = TqlParser.ParseFilterCondition(filter?.Property ?? "", filter?.Operator ?? "", filter?.Value ?? "", computed: computed);
                scope.CheckReads(condition);
                conditions.Add(condition);
            }
            catch (TqlException ex)
            {
                errors[$"filters[{i.ToString(System.Globalization.CultureInfo.InvariantCulture)}]"] = [ex.Message];
            }
        }

        return (conditions, errors.Count > 0 ? errors : null);
    }

    // A metric query: no signals (they filter events). Its function is checked against the metric's type once that is known.
    private static async Task<IResult> RunMetricAsync(
        QueryRequest request, QueryVariables? variables, IMetricQuery metrics, QueryLimitOptions limits, TimeProvider time, DateTimeOffset? at,
        CancellationToken cancellationToken)
    {
        try
        {
            var query = TqlParser.ParseMetric(request.Query!, variables);
            if (request.Signals is { Count: > 0 })
            {
                return TypedResults.ValidationProblem(
                    new Dictionary<string, string[]> { ["signals"] = ["Signals filter events; a metric query can't use them."] });
            }

            if (request.Filters is { Count: > 0 })
            {
                return TypedResults.ValidationProblem(
                    new Dictionary<string, string[]> { ["filters"] = ["Ad-hoc filters narrow events; a metric query can't use them."] });
            }

            // As an event query's: one now(), which also ends a range without an end, checked as it runs (open: as listed).
            var now = Drilldown.Instant(at ?? time.GetUtcNow());
            var to = End(request, now);
            if (limits.CheckRange(request.From, to, time) is { } tooWide)
            {
                return tooWide;
            }

            var limit = limits.CapRows(request.Limit ?? MetricAggregation.DefaultLimit);
            var result = await metrics.RunAsync(query, request.From, to, now, limit, cancellationToken);
            var drilldown = Drilldown.Of(query, now);
            return TypedResults.Ok(result with
            {
                Query = variables is null ? null : Openable(query.ToQueryText(), text => TqlParser.ParseMetric(text)),
                Drilldown = drilldown is null ? null : drilldown with { From = request.From, To = to },
            });
        }
        catch (TqlException ex)
        {
            return Invalid(ex);
        }
    }

    private static IResult Invalid(TqlException ex) =>
        TypedResults.ValidationProblem(
            new Dictionary<string, string[]> { ["query"] = [ex.Message] },
            title: "Invalid query",
            extensions: new Dictionary<string, object?> { ["position"] = ex.Span.Start, ["length"] = ex.Span.Length });

    /// <param name="Limit">Most rows: by default the query's <c>limit</c>, else <see cref="EventAggregation.DefaultLimit"/>; at most <see cref="EventAggregation.MaxLimit"/> and <c>Query:MaxRows</c>.</param>
    /// <param name="Signals">Saved signal ids whose filters narrow the query (OR within a group, AND across groups).</param>
    /// <param name="Variables">A dashboard's variables: name → values (null or empty: All), for the query's <c>{{name}}</c>.</param>
    /// <param name="Filters">A dashboard's ad-hoc filters, ANDed with the query's <c>where</c> (event queries only).</param>
    /// <param name="OpenEnd">
    /// Without <c>to</c>, leave the range open, as the event list does (events and points stamped after now count too;
    /// the Events histogram, so its bars add up to the list), instead of ending it at the instant the query ran. The
    /// drilldown's <c>to</c> is then left out, and <c>Query:MaxRange</c> is checked up to the clock, as the list checks
    /// it. Ignored when <c>to</c> is given.
    /// </param>
    /// <param name="Rollups">
    /// <c>false</c>: read the events even where a rollup could answer the query (to compare); by default a matching
    /// rollup answers for the part of the range it has built, and the result says which (<c>rollup</c>).
    /// </param>
    public sealed record QueryRequest(
        string? Query,
        DateTimeOffset? From,
        DateTimeOffset? To,
        int? Limit,
        IReadOnlyList<int>? Signals = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>?>? Variables = null,
        IReadOnlyList<QueryFilter?>? Filters = null,
        bool? OpenEnd = null,
        bool? Rollups = null);

    /// <summary>An ad-hoc filter: <c>property operator value</c>.</summary>
    /// <param name="Property">One property as TQL writes it (<c>@Service</c>, <c>Http.Route</c>, <c>`http.method`</c>).</param>
    /// <param name="Operator">One of <see cref="TqlParser.FilterOperators"/>.</param>
    /// <param name="Value">Text, never parsed as TQL; one that reads as a number also compares as one.</param>
    public sealed record QueryFilter(string? Property, string? Operator, string? Value);
}
