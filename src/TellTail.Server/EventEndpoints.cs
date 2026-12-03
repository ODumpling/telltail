using System.Text.Json;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Query;

namespace TellTail.Server;

public static class EventEndpoints
{
    public static RouteGroupBuilder MapEventEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/ingest/json", IngestJson).WithName("IngestJson").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        api.MapGet("/events", Search).WithName("SearchEvents").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        api.MapGet("/events/{id}", Get).WithName("GetEvent").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
        return api;
    }

    /// <summary>Accepts a JSON array of events; all or none are stored (minus those below the key's minimum level).</summary>
    private static async Task<IResult> IngestJson(JsonElement body, HttpContext http, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Array)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["Expected a JSON array of events."] });
        }

        var ingestedAt = DateTimeOffset.UtcNow;
        var events = new List<LogEvent>(body.GetArrayLength());
        var index = 0;
        foreach (var item in body.EnumerateArray())
        {
            try
            {
                events.Add(EventNormalizer.NormalizeJson(item, ingestedAt));
            }
            catch (InvalidEventException ex)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [$"[{index}]"] = [ex.Message] });
            }

            index++;
        }

        var accepted = http.GetApiKey() is { } key ? ApiKeyIngest.Apply(events, key) : events;
        return await http.StoreAsync(accepted, cancellationToken) ?? TypedResults.Ok(new IngestResult(accepted.Count));
    }

    /// <summary>
    /// Newest-first events; optional <c>from</c> (inclusive) / <c>to</c> (exclusive) time range and TQL <c>filter</c>.
    /// Keyset paging: a full page carries <c>next</c>, an opaque cursor; pass it back as <c>after</c> (with the same
    /// filter and range) for the following page. Events ingested meanwhile never shift later pages.
    /// A malformed cursor is a 400 on <c>errors.after</c>. An invalid filter is a 400 whose <c>errors.filter</c> says what is wrong and whose <c>position</c>/<c>length</c>
    /// (UTF-16 offsets into the filter) say where. <c>signals</c> (ids, <c>1,4</c>) ANDs those saved filters with
    /// <c>filter</c>; unknown ids are ignored. <c>Query:*</c> limits apply (<see cref="QueryLimits"/>).
    /// </summary>
    private static async Task<IResult> Search(
        IEventQuery query, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter, string? after, string? signals,
        SignalService signalService, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        EventCursor? cursor = null;
        if (after is not null && !EventCursor.TryParse(after, out cursor))
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["after"] = ["Invalid cursor; use the next value from a previous page."] });
        }

        if (!SignalService.TryParseIds(signals, out var signalIds))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [SignalService.InvalidIdsMessage] });
        }

        Predicate? predicate = null;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            try
            {
                predicate = TqlParser.Parse(filter);
            }
            catch (TqlException ex)
            {
                return TypedResults.ValidationProblem(
                    new Dictionary<string, string[]> { ["filter"] = [ex.Message] },
                    title: "Invalid filter",
                    extensions: new Dictionary<string, object?> { ["position"] = ex.Span.Start, ["length"] = ex.Span.Length });
            }
        }

        // After the filter: an invalid filter is reported first, whatever the range (live mode relies on it).
        if (limits.Value.CheckRange(from, to, time) is { } tooWide)
        {
            return tooWide;
        }

        var (combined, signalError) = await signalService.CombineAsync(signalIds, predicate, cancellationToken);
        if (signalError is not null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [signalError] });
        }

        var search = new EventSearch
        {
            Limit = limits.Value.CapRows(limit ?? EventSearch.DefaultLimit),
            From = from,
            To = to,
            After = cursor,
            Filter = combined,
        };
        var events = await query.SearchAsync(search, cancellationToken);
        var next = events.Count == search.Limit ? EventCursor.From(events[^1]).ToString() : null;
        return TypedResults.Ok(new EventPage(events, next));
    }

    /// <summary>One event by id, hot or sealed. 400 if the id isn't a UUID, 404 if no such event is stored.</summary>
    private static async Task<IResult> Get(string id, IEventQuery query, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["An event id is a UUID."] });
        }

        // The same search path as the list, so hot rows and every segment are covered (segment stats prune by id).
        var span = new TextSpan(0, 0);
        var search = new EventSearch
        {
            Limit = 1,
            Filter = new Comparison(new BuiltInProperty(BuiltIn.Id, span), ComparisonOperator.Equal, new UuidLiteral(guid, span), span),
        };
        var events = await query.SearchAsync(search, cancellationToken);
        return events.Count == 0 ? TypedResults.NotFound() : TypedResults.Ok(events[0]);
    }

    public sealed record IngestResult(int Ingested);

    /// <summary>A page of events; <c>Next</c> is the cursor for the following page, null when this one wasn't full.</summary>
    public sealed record EventPage(IReadOnlyList<LogEvent> Events, string? Next);
}
