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
    /// Stores every valid line (minus those below the key's minimum level). 201, or 400 when lines were sent but none was
    /// valid; 413 when the body is over the request body limit (a public key's cap, or the server's), or has more events
    /// than the ingest queue holds (refused at the first one past it, without reading the rest).
    /// </summary>
    private static async Task<IResult> Ingest(HttpContext http, CancellationToken cancellationToken)
    {
        ClefBatch batch;
        try
        {
            batch = await ClefReader.ReadAsync(http.Request.Body, DateTimeOffset.UtcNow, http.MaxIngestRows(), cancellationToken);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // Answered here, not by the server, so a page's request keeps its CORS headers.
            return TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Request body is too large.");
        }
        catch (TooManyRowsException ex)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: http.TooManyRows(ex.Message).Title);
        }

        var key = http.GetApiKey();
        var accepted = key is null ? batch.Events : ApiKeyIngest.Apply(batch.Events, key);
        if (await http.StoreAsync(accepted, cancellationToken) is { } error)
        {
            return error;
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
