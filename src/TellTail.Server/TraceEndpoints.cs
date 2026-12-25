using System.Buffers;
using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Traces;
using TellTail.Query;

namespace TellTail.Server;

public static class TraceEndpoints
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    /// <summary>Whether <paramref name="id"/> is a trace id: 32 hexadecimal digits (either case).</summary>
    internal static bool IsTraceId(string id) => id.Length == 32 && !id.AsSpan().ContainsAnyExcept(HexDigits);

    public static RouteGroupBuilder MapTraceEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/traces", List).WithName("ListTraces").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/traces/service-map", GetServiceMap).WithName("GetServiceMap").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped, ScopedTraceQuery.ServiceMapAttributes);
        api.MapGet("/traces/{traceId}", GetTrace).WithName("GetTrace").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        return api;
    }

    /// <summary>
    /// Traces with a span that starts in the optional <c>from</c> (inclusive) / <c>to</c> (exclusive) range and matches
    /// the TQL <c>filter</c> (span built-ins: <c>@Name</c>, <c>@Kind</c>, <c>@Status</c>, <c>@Duration</c> in ms, ...),
    /// newest first or, with <c>sort=duration</c>, longest first. <c>truncated</c> when more than <c>limit</c> match.
    /// An invalid filter is a 400 like <c>GET /api/events</c>.
    /// </summary>
    private static async Task<IResult> List(
        ITraceQuery query, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter, string? sort,
        RequestAccessScope access, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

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
                (await access.GetAsync(cancellationToken)).CheckReads(predicate);
            }
            catch (TqlException ex)
            {
                return TypedResults.ValidationProblem(
                    new Dictionary<string, string[]> { ["filter"] = [ex.Message] },
                    title: "Invalid filter",
                    extensions: new Dictionary<string, object?> { ["position"] = ex.Span.Start, ["length"] = ex.Span.Length });
            }
        }

        var search = new TraceSearch { Limit = limits.Value.CapRows(Math.Clamp(limit ?? TraceSearch.DefaultLimit, 1, TraceSearch.MaxLimit)), From = from, To = to, Filter = predicate, Sort = order, Now = time.GetUtcNow() };
        // One extra trace tells whether there are more.
        var traces = await query.ListTracesAsync(search with { Limit = search.Limit + 1 }, cancellationToken);
        var truncated = traces.Count > search.Limit;
        return TypedResults.Ok(new TraceListDto(truncated ? traces.Take(search.Limit).ToList() : traces, truncated));
    }

    /// <summary>
    /// One trace's spans (hot and sealed), ordered by start time. <c>truncated</c> is true when the trace has more
    /// than <see cref="ITraceQuery.MaxSpans"/> (and <c>Query:MaxRows</c>) spans (the earliest are returned). 400 if the
    /// id isn't 32 hex digits, 404 if no span of the trace is stored.
    /// </summary>
    private static async Task<IResult> GetTrace(string traceId, ITraceQuery query, IOptions<QueryLimitOptions> limits, CancellationToken cancellationToken)
    {
        if (!IsTraceId(traceId))
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["traceId"] = ["A trace id is 32 hexadecimal digits."] });
        }

        traceId = traceId.ToLowerInvariant();
        var max = limits.Value.CapRows(ITraceQuery.MaxSpans);
        // One extra span tells whether there are more.
        var spans = await query.GetTraceAsync(traceId, max + 1, cancellationToken);
        var truncated = spans.Count > max;
        return spans.Count == 0
            ? TypedResults.NotFound()
            : TypedResults.Ok(new TraceDto(traceId, truncated ? spans.Take(max).ToList() : spans, truncated));
    }

    /// <summary>
    /// The services with spans starting in <c>from</c> (inclusive) to <c>to</c> (exclusive) and the calls between them
    /// (<see cref="ServiceMapQuery"/>). <c>to</c> defaults to now and <c>from</c> to <see cref="ServiceMapQuery.DefaultRange"/>
    /// (or <c>Query:MaxRange</c> when shorter) before it; 400 unless <c>from</c> is before <c>to</c>, or (<c>range_too_large</c>) past <c>Query:MaxRange</c>. At most
    /// <see cref="ServiceMapQuery.DefaultLimit"/> (and <c>Query:MaxRows</c>) nodes and edges, <c>truncated</c> when there are more.
    /// A caller whose access policies filter rows maps only the spans they may read.
    /// </summary>
    private static async Task<IResult> GetServiceMap(
        ITraceQuery query, DateTimeOffset? from, DateTimeOffset? to,
        IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var end = to ?? time.GetUtcNow();
        var span = limits.Value.MaxRange is { } max && max < ServiceMapQuery.DefaultRange ? max : ServiceMapQuery.DefaultRange;
        var start = from ?? (end - DateTimeOffset.MinValue > span ? end - span : DateTimeOffset.MinValue);
        if (start >= end)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["from"] = ["From must be before to."] });
        }

        if (limits.Value.CheckRange(start, end, time) is { } tooWide)
        {
            return tooWide;
        }

        var map = await query.GetServiceMapAsync(
            new ServiceMapQuery { From = start, To = end, Limit = limits.Value.CapRows(ServiceMapQuery.DefaultLimit) }, cancellationToken);
        return TypedResults.Ok(new ServiceMapDto(start, end, map.Nodes, map.Edges, map.Truncated));
    }

    /// <summary>A service map over [<paramref name="From"/>, <paramref name="To"/>).</summary>
    public sealed record ServiceMapDto(
        DateTimeOffset From, DateTimeOffset To, IReadOnlyList<ServiceMapNode> Nodes, IReadOnlyList<ServiceMapEdge> Edges, bool Truncated);

    public sealed record TraceListDto(IReadOnlyList<TraceSummary> Traces, bool Truncated);

    public sealed record TraceDto(string TraceId, IReadOnlyList<Span> Spans, bool Truncated);
}
