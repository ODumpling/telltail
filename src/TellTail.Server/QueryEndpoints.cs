using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data.Signals;
using TellTail.Query;

namespace TellTail.Server;

public static class QueryEndpoints
{
    public static RouteGroupBuilder MapQueryEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/query", Run).WithName("RunQuery").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        return api;
    }

    /// <summary>
    /// Runs a TQL aggregate query (<c>select count(*) where ... group by time(5m), @Service</c>) over an optional
    /// <c>from</c> (inclusive) / <c>to</c> (exclusive) range. Returns <c>columns</c> (name + type), <c>rows</c> (arrays
    /// in column order) and <c>truncated</c> when more than <c>limit</c> rows matched. An invalid query is a 400 whose
    /// <c>errors.query</c> says what is wrong and whose <c>position</c>/<c>length</c> say where. <c>Query:*</c> limits
    /// apply (<see cref="QueryLimits"/>). <c>signals</c> (ids) narrows by those saved filters (OR within a group, AND
    /// across groups; <see cref="SignalFilter.Combine"/>), ANDed with the query's <c>where</c>;
    /// unknown ids are ignored.
    /// A metric query (<c>metric rate(http.server.requests) group by time(1m)</c>; <see cref="MetricQuery"/>) returns the
    /// same shape; it takes no <c>signals</c>.
    /// </summary>
    private static async Task<IResult> Run(
        QueryRequest request, IEventQuery events, IMetricQuery metrics, SignalService signals, IOptions<QueryLimitOptions> limits,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (TqlParser.IsMetric(request.Query ?? ""))
        {
            return await RunMetricAsync(request, metrics, limits.Value, time, cancellationToken);
        }

        AggregateQuery query;
        var computed = await signals.ComputedFieldsAsync(cancellationToken);
        try
        {
            query = TqlParser.ParseAggregate(request.Query ?? "", computed);
        }
        catch (TqlException ex)
        {
            return Invalid(ex);
        }

        if (limits.Value.CheckRange(request.From, request.To, time) is { } tooWide)
        {
            return tooWide;
        }

        var signalIds = request.Signals?.Distinct().ToArray() ?? [];
        if (signalIds.Length > SignalService.MaxSelected)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [SignalService.InvalidIdsMessage] });
        }

        var (where, signalError) = await signals.CombineAsync(signalIds, query.Where, computed, cancellationToken);
        if (signalError is not null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [signalError] });
        }

        var result = await events.AggregateAsync(
            new EventAggregation
            {
                Query = query with { Where = where },
                From = request.From,
                To = request.To,
                Now = time.GetUtcNow(),
                Limit = limits.Value.CapRows(request.Limit ?? query.Limit ?? EventAggregation.DefaultLimit),
            },
            cancellationToken);
        return TypedResults.Ok(result);
    }

    // A metric query: no signals (they filter events). Its function is checked against the metric's type once that is known.
    private static async Task<IResult> RunMetricAsync(
        QueryRequest request, IMetricQuery metrics, QueryLimitOptions limits, TimeProvider time, CancellationToken cancellationToken)
    {
        try
        {
            var query = TqlParser.ParseMetric(request.Query!);
            if (request.Signals is { Count: > 0 })
            {
                return TypedResults.ValidationProblem(
                    new Dictionary<string, string[]> { ["signals"] = ["Signals filter events; a metric query can't use them."] });
            }

            if (limits.CheckRange(request.From, request.To, time) is { } tooWide)
            {
                return tooWide;
            }

            var limit = limits.CapRows(request.Limit ?? MetricAggregation.DefaultLimit);
            return TypedResults.Ok(await metrics.RunAsync(query, request.From, request.To, time.GetUtcNow(), limit, cancellationToken));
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
    public sealed record QueryRequest(string? Query, DateTimeOffset? From, DateTimeOffset? To, int? Limit, IReadOnlyList<int>? Signals = null);
}
