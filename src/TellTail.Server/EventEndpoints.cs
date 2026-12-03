using System.Globalization;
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
        api.MapGet("/events/export", Export).WithName("ExportEvents").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits();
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

        var (combined, invalid) = await ResolveFilterAsync(filter, signals, from, to, signalService, limits.Value, time, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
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

    /// <summary>Export output is flushed once this much is buffered, so large events don't pile up in memory.</summary>
    private const int FlushBytes = 64 * 1024;

    /// <summary>
    /// Streams every event matching the filter, signals and range (as <see cref="Search"/> takes them), newest first, as a
    /// download in <c>format</c> (<see cref="EventExportWriter"/>): at most <c>limit</c> events, default and cap
    /// <c>Query:MaxRows</c>. Pages through the store by keyset, flushing each page, so the server never holds the whole
    /// export. The first page is read before the response starts, so its errors (timeout, bad filter) are plain problem
    /// responses; a timeout later aborts the connection (<see cref="QueryLimits"/>), so a cut-off file never looks complete.
    /// </summary>
    private static async Task<IResult> Export(
        HttpContext http, IEventQuery query, string? format, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter,
        string? signals, SignalService signalService, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!EventExportWriter.TryParseFormat(format, out var exportFormat))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["format"] = ["Use csv, json or clef."] });
        }

        if (limit is < 1)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["The limit must be at least 1."] });
        }

        var (combined, invalid) = await ResolveFilterAsync(filter, signals, from, to, signalService, limits.Value, time, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        var remaining = limits.Value.CapRows(limit ?? int.MaxValue);
        var search = new EventSearch { Limit = remaining, From = from, To = to, Filter = combined };
        var page = await query.SearchAsync(search, cancellationToken);

        // A timeout so far is still a plain 503. Once started, the response is never replaced by an error body: a later
        // timeout aborts the connection (QueryLimits) rather than appending a problem to the file.
        cancellationToken.ThrowIfCancellationRequested();
        var response = http.Response;
        response.ContentType = EventExportWriter.ContentType(exportFormat);
        var stamp = time.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var name = $"telltail-events-{stamp}.{EventExportWriter.Extension(exportFormat)}";
        response.Headers.ContentDisposition = $"attachment; filename=\"{name}\"";
        response.Headers.CacheControl = "no-store";
        await response.StartAsync(CancellationToken.None);

        using var writer = new EventExportWriter(exportFormat, response.BodyWriter);
        writer.Start();
        while (true)
        {
            foreach (var e in page)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.Write(e);
                if (!response.BodyWriter.CanGetUnflushedBytes || response.BodyWriter.UnflushedBytes >= FlushBytes)
                {
                    await response.BodyWriter.FlushAsync(cancellationToken);
                }
            }

            remaining -= page.Count;
            var full = page.Count == search.Limit;
            if (!full || remaining == 0)
            {
                break;
            }

            await response.BodyWriter.FlushAsync(cancellationToken);
            search = search with { Limit = remaining, After = EventCursor.From(page[^1]) };
            page = await query.SearchAsync(search, cancellationToken);
        }

        writer.End();
        await response.BodyWriter.FlushAsync(cancellationToken);
        return TypedResults.Empty;
    }

    /// <summary>
    /// The TQL <c>filter</c> ANDed with the saved <c>signals</c> (ids, <c>1,4</c>), or the 400 to return: malformed
    /// signal ids, then an invalid filter (with <c>position</c>/<c>length</c>) whatever the range (live mode relies on
    /// it), then a range wider than <c>Query:MaxRange</c>, then signals that can't be combined.
    /// </summary>
    private static async Task<(Predicate? Filter, IResult? Error)> ResolveFilterAsync(
        string? filter, string? signals, DateTimeOffset? from, DateTimeOffset? to, SignalService signalService,
        QueryLimitOptions limits, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!SignalService.TryParseIds(signals, out var signalIds))
        {
            return (null, TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [SignalService.InvalidIdsMessage] }));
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
                return (null, TypedResults.ValidationProblem(
                    new Dictionary<string, string[]> { ["filter"] = [ex.Message] },
                    title: "Invalid filter",
                    extensions: new Dictionary<string, object?> { ["position"] = ex.Span.Start, ["length"] = ex.Span.Length }));
            }
        }

        if (limits.CheckRange(from, to, time) is { } tooWide)
        {
            return (null, tooWide);
        }

        var (combined, signalError) = await signalService.CombineAsync(signalIds, predicate, cancellationToken);
        return signalError is null
            ? (combined, null)
            : (null, TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [signalError] }));
    }

    /// <summary>
    /// One event by id: its pinned copy (<see cref="PinService"/>) if pinned, so a pinned event's link outlives retention
    /// and never waits on a storage scan; else the stored event, hot or sealed. 400 if the id isn't a UUID, 404 if the
    /// event is neither pinned nor stored.
    /// </summary>
    private static async Task<IResult> Get(string id, IEventQuery query, PinService pins, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["An event id is a UUID."] });
        }

        // A pin is an exact copy of the stored event (stored events never change), and a key lookup.
        var found = await pins.GetEventAsync(guid, cancellationToken) ?? await FindAsync(query, guid, cancellationToken);
        return found is null ? TypedResults.NotFound() : TypedResults.Ok(found);
    }

    /// <summary>The stored event with this id (hot or sealed), or null.</summary>
    public static async Task<LogEvent?> FindAsync(IEventQuery query, Guid id, CancellationToken cancellationToken)
    {
        // The same search path as the list, so hot rows and every segment are covered (segment stats prune by id).
        var span = new TextSpan(0, 0);
        var search = new EventSearch
        {
            Limit = 1,
            Filter = new Comparison(new BuiltInProperty(BuiltIn.Id, span), ComparisonOperator.Equal, new UuidLiteral(id, span), span),
        };
        var events = await query.SearchAsync(search, cancellationToken);
        return events.Count == 0 ? null : events[0];
    }

    public sealed record IngestResult(int Ingested);

    /// <summary>A page of events; <c>Next</c> is the cursor for the following page, null when this one wasn't full.</summary>
    public sealed record EventPage(IReadOnlyList<LogEvent> Events, string? Next);
}
