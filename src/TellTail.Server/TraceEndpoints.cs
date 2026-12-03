using System.Buffers;
using TellTail.Core.Traces;
using TellTail.Query;

namespace TellTail.Server;

public static class TraceEndpoints
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    public static RouteGroupBuilder MapTraceEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/traces", List).WithName("ListTraces").RequireAuthorization(UserAuthentication.ReadPolicy);
        api.MapGet("/traces/{traceId}", GetTrace).WithName("GetTrace").RequireAuthorization(UserAuthentication.ReadPolicy);
        return api;
    }

    /// <summary>
    /// Traces with a span that starts in the optional <c>from</c> (inclusive) / <c>to</c> (exclusive) range and matches
    /// the TQL <c>filter</c> (span built-ins: <c>@Name</c>, <c>@Kind</c>, <c>@Status</c>, <c>@Duration</c> in ms, ...),
    /// newest first or, with <c>sort=duration</c>, longest first. <c>truncated</c> when more than <c>limit</c> match.
    /// An invalid filter is a 400 like <c>GET /api/events</c>; 501 if the storage backend can't list traces.
    /// </summary>
    private static async Task<IResult> List(
        ITraceQuery query, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter, string? sort,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<TraceSort>(sort ?? nameof(TraceSort.Start), ignoreCase: true, out var order) || !Enum.IsDefined(order))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["sort"] = ["Sort by start or duration."] });
        }

        Predicate? predicate = null;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            try
            {
                predicate = TqlParser.Parse(filter, TqlTarget.Spans);
            }
            catch (TqlException ex)
            {
                return TypedResults.ValidationProblem(
                    new Dictionary<string, string[]> { ["filter"] = [ex.Message] },
                    title: "Invalid filter",
                    extensions: new Dictionary<string, object?> { ["position"] = ex.Span.Start, ["length"] = ex.Span.Length });
            }
        }

        var search = new TraceSearch { Limit = Math.Clamp(limit ?? TraceSearch.DefaultLimit, 1, TraceSearch.MaxLimit), From = from, To = to, Filter = predicate, Sort = order };
        try
        {
            // One extra trace tells whether there are more.
            var traces = await query.ListTracesAsync(search with { Limit = search.Limit + 1 }, cancellationToken);
            var truncated = traces.Count > search.Limit;
            return TypedResults.Ok(new TraceListDto(truncated ? traces.Take(search.Limit).ToList() : traces, truncated));
        }
        catch (NotSupportedException ex)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status501NotImplemented, title: ex.Message);
        }
    }

    /// <summary>
    /// One trace's spans (hot and sealed), ordered by start time. <c>truncated</c> is true when the trace has more
    /// than <see cref="ITraceQuery.MaxSpans"/> spans (the earliest are returned). 400 if the id isn't 32 hex digits,
    /// 404 if no span of the trace is stored, 501 if the storage backend has no traces.
    /// </summary>
    private static async Task<IResult> GetTrace(string traceId, ITraceQuery query, CancellationToken cancellationToken)
    {
        if (traceId.Length != 32 || traceId.AsSpan().ContainsAnyExcept(HexDigits))
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["traceId"] = ["A trace id is 32 hexadecimal digits."] });
        }

        if (query is UnsupportedSpanStore)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status501NotImplemented, title: UnsupportedSpanStore.Message);
        }

        traceId = traceId.ToLowerInvariant();
        // One extra span tells whether there are more.
        var spans = await query.GetTraceAsync(traceId, ITraceQuery.MaxSpans + 1, cancellationToken);
        var truncated = spans.Count > ITraceQuery.MaxSpans;
        return spans.Count == 0
            ? TypedResults.NotFound()
            : TypedResults.Ok(new TraceDto(traceId, truncated ? spans.Take(ITraceQuery.MaxSpans).ToList() : spans, truncated));
    }

    public sealed record TraceListDto(IReadOnlyList<TraceSummary> Traces, bool Truncated);

    public sealed record TraceDto(string TraceId, IReadOnlyList<Span> Spans, bool Truncated);
}
