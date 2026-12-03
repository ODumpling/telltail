using System.Text.Json.Serialization;
using TellTail.Core.Events;
using TellTail.Ingest;

namespace TellTail.Server;

/// <summary>
/// CLEF ingest (compat): newline-delimited CLEF at <c>/ingest/clef</c> and <c>/api/events/raw</c>, as posted by existing
/// structured-logging sinks. The body is read as CLEF whatever its content type or <c>?clef</c> query.
/// </summary>
public static class ClefEndpoints
{
    public static IEndpointRouteBuilder MapClefIngest(this IEndpointRouteBuilder app)
    {
        app.MapPost("/ingest/clef", Ingest).WithName("IngestClef").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        app.MapPost($"{ApiEndpoints.Prefix}/events/raw", Ingest).WithName("IngestClefRaw").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        return app;
    }

    /// <summary>
    /// Stores every valid line (minus those below the key's minimum level). 201, or 400 when lines were sent but none was valid.
    /// </summary>
    private static async Task<IResult> Ingest(HttpContext http, IEventStore store, CancellationToken cancellationToken)
    {
        var batch = await ClefReader.ReadAsync(http.Request.Body, DateTimeOffset.UtcNow, cancellationToken);

        var key = http.GetApiKey();
        var accepted = key is null ? batch.Events : ApiKeyIngest.Apply(batch.Events, key);
        if (accepted.Count > 0)
        {
            await store.AppendAsync(accepted, cancellationToken);
        }

        var result = new ClefIngestResult(key?.MinimumLevel, accepted.Count, batch.Rejected, batch.Errors);
        return batch.Rejected > 0 && batch.Events.Count == 0
            ? TypedResults.BadRequest(result)
            : TypedResults.Json(result, statusCode: StatusCodes.Status201Created);
    }

    /// <param name="MinimumLevelAccepted">
    /// The key's minimum level; clients that support it raise their own level to match (exact name expected by them).
    /// </param>
    public sealed record ClefIngestResult(
        [property: JsonPropertyName("MinimumLevelAccepted")] string? MinimumLevelAccepted,
        int Ingested,
        int Rejected,
        IReadOnlyList<ClefLineError> Errors);
}
