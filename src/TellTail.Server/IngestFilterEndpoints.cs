using System.Globalization;
using TellTail.Core.Events;
using TellTail.Core.Filters;
using TellTail.Data.Audit;
using TellTail.Data.IngestFilters;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Ingest filters (Admins): the global filters at <c>/api/ingest-filters</c> (get, replace) and one API key's own filters at
/// <c>PUT /api/apikeys/{id}/ingest-filters</c> (returned with the key by <c>GET /api/apikeys</c>). See <see cref="IngestFilters"/>.
/// </summary>
public static class IngestFilterEndpoints
{
    private const string DropMode = "drop";
    private const string KeepMode = "keep";

    private static readonly AuditTarget FiltersTarget = new(AuditTargets.Settings, "ingest-filters", "Ingest filters");

    public static RouteGroupBuilder MapIngestFilterEndpoints(this RouteGroupBuilder api)
    {
        var filters = api.MapGroup("/ingest-filters").RequireAuthorization(UserAuthentication.AdminPolicy);
        filters.MapGet("", Get).WithName("GetIngestFilters");
        filters.MapPut("", Save).WithName("SaveIngestFilters");
        api.MapPut("/apikeys/{id:int}/ingest-filters", SaveKeyFilters).WithName("SaveApiKeyIngestFilters")
            .RequireAuthorization(UserAuthentication.AdminPolicy);
        return api;
    }

    private static async Task<IResult> Get(IngestFilterService service, CancellationToken cancellationToken) =>
        TypedResults.Ok(new IngestFiltersDto(ToDto(await service.GetGlobalAsync(cancellationToken))));

    private static async Task<IResult> Save(
        IngestFiltersRequest request, IngestFilterService service, IngestFilters ingestFilters, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Parse(request.Filters, IngestFilter.MaxGlobalFilters, out var filters) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var before = await service.SaveGlobalAsync(filters, cancellationToken);
        ingestFilters.Invalidate();
        await audit.RecordAsync(AuditActions.IngestFilterUpdate, FiltersTarget, Changes(before, filters), cancellationToken: cancellationToken);
        return TypedResults.Ok(new IngestFiltersDto(ToDto(filters)));
    }

    private static async Task<IResult> SaveKeyFilters(
        int id, IngestFiltersRequest request, IngestFilterService service, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (Parse(request.Filters, IngestFilter.MaxKeyFilters, out var filters) is { } errors)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (await service.SaveKeyFiltersAsync(id, filters, cancellationToken) is not var (key, before))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(
            AuditActions.ApiKeyIngestFilterUpdate,
            new AuditTarget(AuditTargets.ApiKey, key.Id.ToString(CultureInfo.InvariantCulture), key.Title),
            Changes(before, filters),
            cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(filters));
    }

    /// <summary>Validates the filters; returns the field errors (keyed <c>filters</c> or <c>filters[i]</c>), or null.</summary>
    private static Dictionary<string, string[]>? Parse(IReadOnlyList<FilterDto?>? input, int max, out List<IngestFilter> filters)
    {
        filters = [];
        var errors = new Dictionary<string, string[]>();
        if (input is null || input.Count > max)
        {
            errors["filters"] = [$"Send a list of at most {max} filters."];
            return errors;
        }

        var seen = new HashSet<IngestFilter>();
        for (var i = 0; i < input.Count; i++)
        {
            var text = input[i]?.Filter?.Trim() ?? "";
            IngestFilterMode? mode = input[i]?.Mode?.ToLowerInvariant() switch
            {
                DropMode => IngestFilterMode.Drop,
                KeepMode => IngestFilterMode.Keep,
                _ => null,
            };
            if (text.Length == 0 || text.Length > IngestFilter.MaxFilterLength || text.Contains('\0'))
            {
                errors[$"filters[{i}]"] = [$"A filter of 1–{IngestFilter.MaxFilterLength} characters is required."];
            }
            else if (mode is null)
            {
                errors[$"filters[{i}]"] = ["Mode must be drop or keep."];
            }
            else if (Check(text) is { } error)
            {
                errors[$"filters[{i}]"] = [error];
            }
            else if (!seen.Add(new IngestFilter(text, mode.Value)))
            {
                errors[$"filters[{i}]"] = ["This filter is already in the list."];
            }
            else
            {
                filters.Add(new IngestFilter(text, mode.Value));
            }
        }

        return errors.Count > 0 ? errors : null;
    }

    /// <summary>Why the text can't be an ingest filter (it must parse, and be testable in memory), or null.</summary>
    private static string? Check(string text)
    {
        try
        {
            _ = EventPredicate.Compile(IngestFilters.Parse(text));
            return null;
        }
        catch (TqlException ex)
        {
            return ex.Message;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            return "This filter can't be tested as events arrive.";
        }
    }

    // Counts only: filters hold values (user ids, paths) that don't belong in the audit log.
    private static string Changes(IReadOnlyList<IngestFilter> before, IReadOnlyList<IngestFilter> after)
    {
        if (before.SequenceEqual(after))
        {
            return "No change";
        }

        var drop = after.Count(f => f.Mode == IngestFilterMode.Drop);
        var keep = after.Count - drop;
        return $"{Count(after.Count)} ({drop} drop, {keep} keep); was {Count(before.Count)}";

        static string Count(int n) => n == 1 ? "1 filter" : $"{n} filters";
    }

    internal static IReadOnlyList<FilterDto> ToDto(IEnumerable<IngestFilter> filters) =>
        [.. filters.Select(f => new FilterDto(f.Filter, f.Mode == IngestFilterMode.Keep ? KeepMode : DropMode))];

    /// <param name="Filter">A TQL filter, as on the Events page.</param>
    /// <param name="Mode"><c>drop</c> (matching events are dropped) or <c>keep</c> (only events matching a keep filter are kept).</param>
    public sealed record FilterDto(string? Filter, string? Mode);

    public sealed record IngestFiltersRequest(IReadOnlyList<FilterDto?>? Filters);

    public sealed record IngestFiltersDto(IReadOnlyList<FilterDto> Filters);
}
