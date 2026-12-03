using System.Buffers;
using TellTail.Core.Traces;

namespace TellTail.Server;

public static class TraceEndpoints
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    public static RouteGroupBuilder MapTraceEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/traces/{traceId}", GetTrace).WithName("GetTrace").RequireAuthorization(UserAuthentication.ViewerPolicy);
        return api;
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

    public sealed record TraceDto(string TraceId, IReadOnlyList<Span> Spans, bool Truncated);
}
