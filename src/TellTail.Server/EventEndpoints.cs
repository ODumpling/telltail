using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Query;

namespace TellTail.Server;

public static class EventEndpoints
{
    public static RouteGroupBuilder MapEventEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/ingest/json", IngestJson).WithName("IngestJson").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        api.MapGet("/events", Search).WithName("SearchEvents");
        return api;
    }

    /// <summary>Accepts a JSON array of events; all or none are stored (minus those below the key's minimum level).</summary>
    private static async Task<IResult> IngestJson(JsonElement body, HttpContext http, IEventStore store, CancellationToken cancellationToken)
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
        if (accepted.Count > 0)
        {
            await store.AppendAsync(accepted, cancellationToken);
        }

        return TypedResults.Ok(new IngestResult(accepted.Count));
    }

    /// <summary>
    /// Newest-first events; optional <c>from</c> (inclusive) / <c>to</c> (exclusive) time range and TQL <c>filter</c>.
    /// An invalid filter is a 400 whose <c>errors.filter</c> says what is wrong and whose <c>position</c>/<c>length</c>
    /// (UTF-16 offsets into the filter) say where.
    /// </summary>
    private static async Task<IResult> Search(
        IEventQuery query, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter, CancellationToken cancellationToken)
    {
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

        var search = new EventSearch { Limit = limit ?? EventSearch.DefaultLimit, From = from, To = to, Filter = predicate };
        var events = await query.SearchAsync(search, cancellationToken);
        return TypedResults.Ok(new EventPage(events));
    }

    public sealed record IngestResult(int Ingested);

    public sealed record EventPage(IReadOnlyList<LogEvent> Events);
}
