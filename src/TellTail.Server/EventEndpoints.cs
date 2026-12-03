using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest;

namespace TellTail.Server;

public static class EventEndpoints
{
    public static RouteGroupBuilder MapEventEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/ingest/json", IngestJson).WithName("IngestJson");
        api.MapGet("/events", Search).WithName("SearchEvents");
        return api;
    }

    /// <summary>Accepts a JSON array of events; all or none are stored.</summary>
    private static async Task<IResult> IngestJson(JsonElement body, IEventStore store, CancellationToken cancellationToken)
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
                events.Add(JsonEventNormalizer.Normalize(item, ingestedAt));
            }
            catch (InvalidEventException ex)
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [$"[{index}]"] = [ex.Message] });
            }

            index++;
        }

        await store.AppendAsync(events, cancellationToken);
        return TypedResults.Ok(new IngestResult(events.Count));
    }

    private static async Task<IResult> Search(IEventQuery query, int? limit, CancellationToken cancellationToken)
    {
        var events = await query.SearchAsync(new EventSearch { Limit = limit ?? EventSearch.DefaultLimit }, cancellationToken);
        return TypedResults.Ok(new EventPage(events));
    }

    public sealed record IngestResult(int Ingested);

    public sealed record EventPage(IReadOnlyList<LogEvent> Events);
}
