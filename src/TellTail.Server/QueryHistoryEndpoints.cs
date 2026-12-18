using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.LookupTables;
using TellTail.Data.QueryHistory;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// The signed-in user's recent queries: <c>/api/query-history</c>. The query editor records each query it runs and
/// recalls them. Every user (Viewer and up) has their own history; while sign-in is off there is one shared history.
/// </summary>
public static class QueryHistoryEndpoints
{
    public static RouteGroupBuilder MapQueryHistoryEndpoints(this RouteGroupBuilder api)
    {
        var history = api.MapGroup("/query-history").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
        history.MapGet("", List).WithName("ListQueryHistory");
        history.MapPost("", Record).WithName("RecordQuery");
        history.MapDelete("", Clear).WithName("ClearQueryHistory");
        return api;
    }

    /// <summary>The caller's recent queries, most recently run first; <c>kind</c> (repeatable) narrows them.</summary>
    private static async Task<IResult> List(
        [FromQuery(Name = "kind")] string[]? kinds, HttpContext http, IOptions<AuthOptions> auth, QueryHistoryService history, CancellationToken cancellationToken)
    {
        if (ParseKinds(kinds) is not { } parsed)
        {
            return InvalidKind();
        }

        var entries = await history.ListAsync(UserId(http.User, auth), parsed, cancellationToken);
        return TypedResults.Ok(entries.Select(ToDto));
    }

    /// <summary>
    /// Records a query the caller ran. Only valid TQL of its kind is kept (400 otherwise), so mistyped queries don't
    /// crowd out good ones. Not audited: like running the query itself, it changes nothing but the caller's own list.
    /// </summary>
    private static async Task<IResult> Record(
        QueryInput request, HttpContext http, IOptions<AuthOptions> auth, QueryHistoryService history, SignalService signals,
        MetadataDbContext db, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var kind = ParseKind(request.Kind);
        if (kind is null)
        {
            errors["kind"] = [KindMessage];
        }

        var query = request.Query?.Trim() ?? "";
        if (query.Length == 0)
        {
            errors["query"] = ["Enter a query."];
        }
        else if (kind is { } k
            && Validate(
                k,
                query,
                await signals.ComputedFieldsAsync(cancellationToken),
                k == QueryKind.Aggregates ? await db.LoadLookupColumnsAsync([query], cancellationToken) : QueryLookups.ForChecking()) is { } queryError)
        {
            errors["query"] = [queryError];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors, title: "Invalid query");
        }

        var entry = await history.RecordAsync(UserId(http.User, auth), kind!.Value, query, cancellationToken);
        return TypedResults.Ok(ToDto(entry));
    }

    /// <summary>Deletes the caller's recent queries; <c>kind</c> (repeatable) narrows what is deleted.</summary>
    private static async Task<IResult> Clear(
        [FromQuery(Name = "kind")] string[]? kinds,
        HttpContext http,
        IOptions<AuthOptions> auth,
        QueryHistoryService history,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        if (ParseKinds(kinds) is not { } parsed)
        {
            return InvalidKind();
        }

        var userId = UserId(http.User, auth);
        var count = await history.ClearAsync(userId, parsed, cancellationToken);

        // The queries themselves stay out of the audit log: they can hold sensitive search terms.
        var scope = parsed.Count == 0 ? "all kinds" : string.Join(", ", parsed.Order().Select(Name));
        await audit.RecordAsync(
            AuditActions.QueryHistoryClear,
            userId is null ? null : new AuditTarget(AuditTargets.User, userId, http.User.Identity?.Name),
            $"{count} {(count == 1 ? "query" : "queries")} ({scope})",
            cancellationToken: CancellationToken.None);
        return TypedResults.NoContent();
    }

    /// <summary>The signed-in user's id; null while sign-in is off, even for a browser still holding a sign-in cookie.</summary>
    internal static string? UserId(ClaimsPrincipal user, IOptions<AuthOptions> auth) =>
        auth.Value.Enabled && user.GetRole() is not null ? user.FindFirstValue(ClaimTypes.NameIdentifier) : null;

    /// <summary>
    /// Why <paramref name="query"/> isn't valid TQL of <paramref name="kind"/> (with the <paramref name="computed"/> fields), or
    /// null if it is.
    /// </summary>
    private static string? Validate(QueryKind kind, string query, ComputedFields computed, QueryLookups lookups)
    {
        try
        {
            switch (kind)
            {
                case QueryKind.Aggregates when TqlParser.IsMetric(query):
                    TqlParser.ParseMetric(query);
                    break;
                case QueryKind.Aggregates:
                    TqlParser.ParseAggregate(query, computed, lookups: lookups);
                    break;
                case QueryKind.Traces:
                    TqlParser.Parse(query, TqlTarget.Spans);
                    break;
                default:
                    TqlParser.Parse(query, computed: computed);
                    break;
            }

            return null;
        }
        catch (TqlException e)
        {
            return e.Message;
        }
    }

    private const string KindMessage = "A kind is events, aggregates or traces.";

    private static IResult InvalidKind() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["kind"] = [KindMessage] }, title: "Invalid kind");

    private static QueryKind? ParseKind(string? value) => value switch
    {
        "events" => QueryKind.Events,
        "aggregates" => QueryKind.Aggregates,
        "traces" => QueryKind.Traces,
        _ => null,
    };

    /// <summary>The distinct kinds asked for (empty means all), or null if one isn't a kind.</summary>
    private static List<QueryKind>? ParseKinds(string[]? values)
    {
        var kinds = new List<QueryKind>();
        foreach (var value in values ?? [])
        {
            if (ParseKind(value) is not { } kind)
            {
                return null;
            }

            if (!kinds.Contains(kind))
            {
                kinds.Add(kind);
            }
        }

        return kinds;
    }

    private static string Name(QueryKind kind) => kind switch
    {
        QueryKind.Aggregates => "aggregates",
        QueryKind.Traces => "traces",
        _ => "events",
    };

    private static QueryHistoryDto ToDto(QueryHistoryEntry entry) => new(Name(entry.Kind), entry.Query, entry.RanAt);

    /// <param name="Kind"><c>events</c> (a filter), <c>aggregates</c> (a <c>select</c> query) or <c>traces</c> (a span filter).</param>
    /// <param name="Query">The TQL query, up to 4096 characters.</param>
    public sealed record QueryInput(string? Kind, string? Query);

    /// <param name="Kind"><c>events</c>, <c>aggregates</c> or <c>traces</c>.</param>
    /// <param name="RanAt">When it was last run.</param>
    public sealed record QueryHistoryDto(string Kind, string Query, DateTimeOffset RanAt);
}
