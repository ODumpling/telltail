using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.Server;

public static class QueryEndpoints
{
    public static RouteGroupBuilder MapQueryEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/query", Run).WithName("RunQuery").RequireAuthorization(UserAuthentication.ReadPolicy);
        return api;
    }

    /// <summary>
    /// Runs a TQL aggregate query (<c>select count(*) where ... group by time(5m), @Service</c>) over an optional
    /// <c>from</c> (inclusive) / <c>to</c> (exclusive) range. Returns <c>columns</c> (name + type), <c>rows</c> (arrays
    /// in column order) and <c>truncated</c> when more than <c>limit</c> rows matched. An invalid query is a 400 whose
    /// <c>errors.query</c> says what is wrong and whose <c>position</c>/<c>length</c> say where.
    /// </summary>
    private static async Task<IResult> Run(QueryRequest request, IEventQuery events, CancellationToken cancellationToken)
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

        var result = await events.AggregateAsync(
            new EventAggregation
            {
                Query = query,
                From = request.From,
                To = request.To,
                Limit = request.Limit ?? EventAggregation.DefaultLimit,
            },
            cancellationToken);
        return TypedResults.Ok(result);
    }

    /// <param name="Limit">Most rows, default <see cref="EventAggregation.DefaultLimit"/>, at most <see cref="EventAggregation.MaxLimit"/>.</param>
    public sealed record QueryRequest(string? Query, DateTimeOffset? From, DateTimeOffset? To, int? Limit);
}
