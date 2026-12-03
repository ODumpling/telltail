using Microsoft.Extensions.Options;
using TellTail.Core.Events;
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
    /// apply (<see cref="QueryLimits"/>).
    /// </summary>
    private static async Task<IResult> Run(
        QueryRequest request, IEventQuery events, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        AggregateQuery query;
        try
        {
            query = TqlParser.ParseAggregate(request.Query ?? "");
        }
        catch (TqlException ex)
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["query"] = [ex.Message] },
                title: "Invalid query",
                extensions: new Dictionary<string, object?> { ["position"] = ex.Span.Start, ["length"] = ex.Span.Length });
        }

        if (limits.Value.CheckRange(request.From, request.To, time) is { } tooWide)
        {
            return tooWide;
        }

        var result = await events.AggregateAsync(
            new EventAggregation
            {
                Query = query,
                From = request.From,
                To = request.To,
                Limit = limits.Value.CapRows(request.Limit ?? EventAggregation.DefaultLimit),
            },
            cancellationToken);
        return TypedResults.Ok(result);
    }

    /// <param name="Limit">Most rows, default <see cref="EventAggregation.DefaultLimit"/>, at most <see cref="EventAggregation.MaxLimit"/> and <c>Query:MaxRows</c>.</param>
    public sealed record QueryRequest(string? Query, DateTimeOffset? From, DateTimeOffset? To, int? Limit);
}
