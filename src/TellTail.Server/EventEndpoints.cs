using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Computed;
using TellTail.Data.Signals;
using TellTail.Ingest;
using TellTail.Query;

namespace TellTail.Server;

public static class EventEndpoints
{
    public static RouteGroupBuilder MapEventEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/ingest/json", IngestJson).WithName("IngestJson").RequireAuthorization(ApiKeyAuthentication.IngestPolicy);
        api.MapGet("/events", Search).WithName("SearchEvents").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/events/export", Export).WithName("ExportEvents").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/events/{id}", Get).WithName("GetEvent").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/events/{id}/computed", Computed).WithName("GetEventComputedFields").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        api.MapGet("/events/{id}/context", Context).WithName("GetEventContext").RequireAuthorization(UserAuthentication.ReadPolicy).WithQueryLimits().WithDataAccess(DataAccess.Scoped);
        return api;
    }

    /// <summary>
    /// Accepts a JSON array of events; all or none are stored (minus those below the key's minimum level). 415 for a body
    /// that isn't JSON or whose charset isn't a known encoding, 400 for an empty or malformed one, 413 over the request body limit (a public key's cap, or the
    /// server's) or with more events than the ingest queue holds (counted on the body, before any is built).
    /// </summary>
    private static async Task<IResult> IngestJson(HttpContext http, CancellationToken cancellationToken)
    {
        // Read here rather than bound, so its errors (400, 413) are answered by this endpoint, keeping a page's CORS
        // headers, in every environment: bound, a malformed body is thrown past the endpoint in Development.
        if (!http.Request.HasJsonContentType())
        {
            return TypedResults.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        if (!TryGetEncoding(http.Request, out var encoding, out var charset))
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status415UnsupportedMediaType, title: $"The request's charset '{charset}' is not a known encoding.");
        }

        var maxRows = http.MaxIngestRows();
        JsonElement body;
        byte[]? buffer = null;
        try
        {
            // The body's items are counted on its bytes before its document is built: a document takes up to 13 times
            // what it reads, so a body of many tiny items over the limit is refused without building one.
            var options = JsonSerializerOptionsFor(http);
            int length;
            (buffer, length) = await ReadBodyAsync(http.Request, encoding, cancellationToken);
            var json = buffer.AsMemory(0, length);
            json = json.Span.StartsWith(Utf8Bom) ? json[Utf8Bom.Length..] : json; // as the serializer reads a stream
            switch (JsonItems.Count(json.Span, JsonItems.ReaderOptions(options)))
            {
                case null:
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["Expected a JSON array of events."] });
                case var items when items > maxRows:
                    // Every item is an event or the request is refused, so its length is the events it would build.
                    return TypedResults.Problem(
                        statusCode: StatusCodes.Status413PayloadTooLarge, title: http.TooManyRows(TooManyRowsException.Describe("events", maxRows)).Title);
            }

            body = JsonSerializer.Deserialize<JsonElement>(json.Span, options);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Request body is too large.");
        }
        catch (BadHttpRequestException ex)
        {
            // As a bound body answers: a malformed request (a bad chunk, ...) with its status.
            return TypedResults.StatusCode(ex.StatusCode);
        }
        catch (JsonException)
        {
            return TypedResults.BadRequest();
        }
        finally
        {
            if (buffer is not null)
            {
                ReturnBody(buffer);
            }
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

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    // The serializer options request bodies are read with (ReadFromJsonAsync's).
    private static JsonSerializerOptions JsonSerializerOptionsFor(HttpContext http) =>
        http.RequestServices.GetService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()?.Value.SerializerOptions
            ?? JsonSerializerOptions.Web;

    /// <summary>
    /// The encoding of the request's <c>charset</c>, as <c>ReadFromJsonAsync</c> reads it (null: UTF-8, or none given);
    /// false, with the charset, when it isn't a known encoding (an empty one included).
    /// </summary>
    private static bool TryGetEncoding(HttpRequest request, out System.Text.Encoding? encoding, out string? charset)
    {
        // A quoted charset (charset="utf-8") is the same charset.
        var value = Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            ? Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(mediaType.Charset)
            : default;
        (encoding, charset) = (null, value.Value);
        if (!value.HasValue || value.Equals("utf-8", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            encoding = System.Text.Encoding.GetEncoding(value.Value!);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// The body, whole, in a buffer for the caller to return (<see cref="ReturnBody"/>), as UTF-8: another
    /// <paramref name="encoding"/> is transcoded, as <c>ReadFromJsonAsync</c> reads it. The request body limit (a public
    /// key's cap, or the server's) bounds it.
    /// </summary>
    private static async Task<(byte[] Buffer, int Length)> ReadBodyAsync(HttpRequest request, System.Text.Encoding? encoding, CancellationToken cancellationToken)
    {
        var body = encoding is null || encoding.CodePage == System.Text.Encoding.UTF8.CodePage
            ? request.Body
            : System.Text.Encoding.CreateTranscodingStream(request.Body, encoding, System.Text.Encoding.UTF8, leaveOpen: true);
        // Sized by Content-Length up to 1 MiB, then doubling: the limit applies as the body is read, not to what it claims.
        var buffer = RentBody((int)Math.Clamp((request.ContentLength ?? 0) + 1, 16 * 1024, MaxPooledBody));
        var length = 0;
        try
        {
            int read;
            while ((read = await body.ReadAsync(buffer.AsMemory(length), cancellationToken)) > 0)
            {
                length += read;
                if (length == buffer.Length)
                {
                    if (buffer.Length == Array.MaxLength)
                    {
                        throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
                    }

                    var larger = RentBody((int)Math.Min(Array.MaxLength, 2L * buffer.Length));
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ReturnBody(buffer);
                    buffer = larger;
                }
            }

            return (buffer, length);
        }
        catch
        {
            ReturnBody(buffer);
            throw;
        }
        finally
        {
            if (!ReferenceEquals(body, request.Body))
            {
                await body.DisposeAsync();
            }
        }
    }

    // Body buffers up to this size are pooled; larger ones are allocated, and left to the collector, rather than kept.
    private const int MaxPooledBody = 1024 * 1024;

    private static byte[] RentBody(int size) =>
        size <= MaxPooledBody ? System.Buffers.ArrayPool<byte>.Shared.Rent(size) : GC.AllocateUninitializedArray<byte>(size);

    private static void ReturnBody(byte[] buffer)
    {
        if (buffer.Length <= MaxPooledBody)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Newest-first events; optional <c>from</c> (inclusive) / <c>to</c> (exclusive) time range and TQL <c>filter</c>.
    /// Keyset paging: a full page carries <c>next</c>, an opaque cursor; pass it back as <c>after</c> (with the same
    /// filter and range) for the following page. Events ingested meanwhile never shift later pages.
    /// A malformed cursor is a 400 on <c>errors.after</c>. An invalid filter is a 400 whose <c>errors.filter</c> says what is wrong and whose <c>position</c>/<c>length</c>
    /// (UTF-16 offsets into the filter) say where. <c>signals</c> (ids, <c>1,4</c>) narrows by those saved filters (OR within a
    /// group, AND across groups; <see cref="SignalFilter.Combine"/>), ANDed with
    /// <c>filter</c>; unknown ids are ignored. <c>Query:*</c> limits apply (<see cref="QueryLimits"/>).
    /// </summary>
    /// <summary>
    /// Most events a search ordered by relevance ranks: the newest that match (and that <c>Query:MaxRows</c> allows).
    /// </summary>
    public const int RelevanceCandidates = 10_000;

    private static async Task<IResult> Search(
        IEventQuery query, int? limit, DateTimeOffset? from, DateTimeOffset? to, string? filter, string? after, string? signals, string? order,
        SignalService signalService, RequestAccessScope access, IOptions<QueryLimitOptions> limits, TimeProvider time, CancellationToken cancellationToken)
    {
        var byRelevance = order?.ToLowerInvariant() switch
        {
            null or "time" => false,
            "relevance" => true,
            _ => (bool?)null,
        };
        if (byRelevance is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["order"] = ["Use time or relevance."] });
        }

        if (byRelevance == true && after is not null)
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["after"] = ["Events ordered by relevance come in one page; leave out after."] });
        }

        EventCursor? cursor = null;
        if (after is not null && !EventCursor.TryParse(after, out cursor))
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["after"] = ["Invalid cursor; use the next value from a previous page."] });
        }

        var (combined, invalid) = await ResolveFilterAsync(filter, signals, from, to, signalService, limits.Value, time, access, cancellationToken);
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
            Now = time.GetUtcNow(),
        };
        if (byRelevance == true)
        {
            return TypedResults.Ok(await RankAsync(query, search, limits.Value, cancellationToken));
        }

        var events = await query.SearchAsync(search, cancellationToken);
        var next = events.Count == search.Limit ? EventCursor.From(events[^1]).ToString() : null;
        return TypedResults.Ok(new EventPage(events, next));
    }

    /// <summary>
    /// The page of <paramref name="search"/> ordered by relevance (<see cref="EventPredicate.CompileRelevance"/>): the
    /// newest <see cref="RelevanceCandidates"/> matching events (fewer past <c>Query:MaxRows</c>), read a page at a time,
    /// ranked best first (newest first among equals), then the first <c>limit</c>. No next page.
    /// </summary>
    private static async Task<EventPage> RankAsync(IEventQuery query, EventSearch search, QueryLimitOptions limits, CancellationToken cancellationToken)
    {
        var take = search.Limit;
        // One past the cap, to tell a cut-off ranking from one that holds every match.
        var cap = limits.CapRows(RelevanceCandidates);
        var remaining = cap + 1;
        var candidates = new List<LogEvent>();
        var page = search with { Limit = Math.Min(remaining, EventSearch.MaxLimit) };
        while (remaining > 0)
        {
            var events = await query.SearchAsync(page, cancellationToken);
            candidates.AddRange(events);
            remaining -= events.Count;
            if (events.Count < page.Limit || remaining <= 0)
            {
                break;
            }

            page = page with { Limit = Math.Min(remaining, EventSearch.MaxLimit), After = EventCursor.From(events[^1]) };
        }

        var more = candidates.Count > cap;
        if (more)
        {
            candidates.RemoveRange(cap, candidates.Count - cap);
        }

        IReadOnlyList<LogEvent> ranked = candidates;
        if (search.Filter is { } filter && candidates.Count > 1)
        {
            var mapping = EventPredicate.ChangesCase(filter) ? await query.CaseMappingAsync(cancellationToken) : null;
            var scores = EventPredicate.CompileRelevance(filter, mapping)(candidates);
            ranked = [.. candidates.Select((e, i) => (Event: e, Score: scores[i])).OrderByDescending(c => c.Score).Select(c => c.Event)];
        }

        return new EventPage([.. ranked.Take(take)], null) { Ranked = candidates.Count, Truncated = more ? true : null };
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
        string? signals, SignalService signalService, RequestAccessScope access, IOptions<QueryLimitOptions> limits, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!EventExportWriter.TryParseFormat(format, out var exportFormat))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["format"] = ["Use csv, json or clef."] });
        }

        if (limit is < 1)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["The limit must be at least 1."] });
        }

        var (combined, invalid) = await ResolveFilterAsync(filter, signals, from, to, signalService, limits.Value, time, access, cancellationToken);
        if (invalid is not null)
        {
            return invalid;
        }

        var remaining = limits.Value.CapRows(limit ?? int.MaxValue);
        var search = new EventSearch { Limit = remaining, From = from, To = to, Filter = combined, Now = time.GetUtcNow() };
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
    /// The TQL <c>filter</c> ANDed with the combined saved <c>signals</c> (ids, <c>1,4</c>), or the 400 to return: malformed
    /// signal ids, then an invalid filter (with <c>position</c>/<c>length</c>) whatever the range (live mode relies on
    /// it), then a range wider than <c>Query:MaxRange</c>, then signals that can't be combined, or are too large to run
    /// with the filter (<see cref="QueryLimits.SignalsTooLarge"/>). A filter or signal reading what the caller's access
    /// policies hide (<paramref name="access"/>) is invalid too (the read would refuse it).
    /// </summary>
    internal static async Task<(Predicate? Filter, IResult? Error)> ResolveFilterAsync(
        string? filter, string? signals, DateTimeOffset? from, DateTimeOffset? to, SignalService signalService,
        QueryLimitOptions limits, TimeProvider time, IAccessScopeSource access, CancellationToken cancellationToken)
    {
        var scope = await access.GetAsync(cancellationToken);
        var computed = await signalService.ComputedFieldsAsync(cancellationToken);
        if (!SignalService.TryParseIds(signals, out var signalIds))
        {
            return (null, TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["signals"] = [SignalService.InvalidIdsMessage] }));
        }

        Predicate? predicate = null;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            try
            {
                predicate = TqlParser.Parse(filter, computed: computed);
                scope.CheckReads(predicate);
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

        var (combined, signalError, tooLarge) = await signalService.CombineAsync(signalIds, predicate, computed, cancellationToken: cancellationToken);
        if (signalError is null && signalIds.Length > 0)
        {
            try
            {
                scope.CheckReads(combined);
            }
            catch (TqlException ex)
            {
                signalError = $"A chosen signal can't be used: {ex.Message}";
            }
        }

        return signalError is null ? (combined, null)
            : tooLarge ? (null, QueryLimits.SignalsTooLarge(signalError))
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

    /// <summary>
    /// Every computed field's value for one event (found like <see cref="Get"/>), by name: computed here, as live tail
    /// computes them, from the event as stored. A value is the property's JSON value, a number or text, or null when it
    /// has none (a pattern that doesn't match, a missing property); <c>error</c> instead when the field's definition no
    /// longer parses. Empty when there are no computed fields.
    /// </summary>
    private static async Task<IResult> Computed(
        string id, IEventQuery query, PinService pins, MetadataDbContext db, RequestAccessScope access, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["An event id is a UUID."] });
        }

        var computed = await db.LoadComputedFieldsAsync(cancellationToken);
        if (computed.Names.Count == 0)
        {
            return TypedResults.Ok(Array.Empty<ComputedValueDto>());
        }

        var found = await pins.GetEventAsync(guid, cancellationToken) ?? await FindAsync(query, guid, cancellationToken);
        if (found is null)
        {
            return TypedResults.NotFound();
        }

        CaseMapping? caseMapping = null;
        var scope = await access.GetAsync(cancellationToken);
        var values = new List<ComputedValueDto>();
        foreach (var name in computed.Names.Order(StringComparer.OrdinalIgnoreCase))
        {
            Operand definition;
            try
            {
                definition = computed.Definition(name)!;
            }
            catch (TqlException ex)
            {
                values.Add(new ComputedValueDto(name, null, $"The definition doesn't parse: {ex.Message}"));
                continue;
            }

            try
            {
                // Its value from the event without what the caller's access policies hide would mislead: said instead.
                scope.CheckReads(definition);
            }
            catch (TqlException ex)
            {
                values.Add(new ComputedValueDto(name, null, ex.Message));
                continue;
            }

            // lower() and upper() change case as the store does.
            if (caseMapping is null && EventPredicate.ChangesCase(definition))
            {
                caseMapping = await query.CaseMappingAsync(cancellationToken);
            }

            values.Add(new ComputedValueDto(name, EventPredicate.CompileValue(definition, caseMapping, time)(found), null));
        }

        return TypedResults.Ok(values);
    }

    /// <param name="Name">The field's name, without the <c>$</c>.</param>
    /// <param name="Value">The property's JSON value, a number or text; null when it has none.</param>
    /// <param name="Error">Why there's no value: the definition no longer parses.</param>
    public sealed record ComputedValueDto(string Name, object? Value, string? Error);

    /// <summary>Events per side <see cref="Context"/> returns by default.</summary>
    public const int DefaultContextLimit = 25;

    /// <summary>How far each side of <see cref="Context"/> reaches from the event (less when <c>Query:MaxRange</c> is smaller).</summary>
    public static readonly TimeSpan ContextWindow = TimeSpan.FromDays(1);

    /// <summary>
    /// The events around one event, by timestamp: up to <c>limit</c> (default 25, capped like a search) on each side,
    /// nearest first: <c>older</c> newest first, <c>newer</c> oldest first, each a page with its own <c>next</c> cursor.
    /// Ignores any search filter; <c>same</c> (<c>service</c>, <c>resource</c>, <c>trace</c>, comma-separated) narrows both
    /// sides to events sharing the event's service, all its resource attributes, or its trace id. <c>direction</c>
    /// (<c>older</c> or <c>newer</c>) with <c>after</c> (that side's <c>next</c>) loads more on one side only.
    /// <c>from</c> and <c>to</c> in the response are the window the sides stay within.
    /// The event is found like <see cref="Get"/>, so a pinned event has context while its neighbours are stored.
    /// Each side reaches at most <see cref="ContextWindow"/> from the event, or <c>Query:MaxRange</c> if smaller.
    /// </summary>
    private static async Task<IResult> Context(
        string id, int? limit, string? same, string? direction, string? after, IEventQuery query, PinService pins,
        IOptions<QueryLimitOptions> limits, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["An event id is a UUID."] });
        }

        var (older, newer) = (direction ?? "both").ToLowerInvariant() switch
        {
            "both" => (true, true),
            "older" => (true, false),
            "newer" => (false, true),
            _ => (false, false),
        };
        if (!older && !newer)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["direction"] = ["Use both, older or newer."] });
        }

        EventCursor? cursor = null;
        if (after is not null && (older == newer || !EventCursor.TryParse(after, out cursor)))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["after"] = [older == newer
                    ? "A cursor pages one side: set direction to older or newer."
                    : "Invalid cursor; use the next value from a previous page."],
            });
        }

        if (!TryParseSame(same, out var narrow))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["same"] = ["Use service, resource or trace, comma-separated."] });
        }

        if (limit is < 1)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["limit"] = ["The limit must be at least 1."] });
        }

        var target = await pins.GetEventAsync(guid, cancellationToken) ?? await FindAsync(query, guid, cancellationToken);
        if (target is null)
        {
            return TypedResults.NotFound();
        }

        var (filter, narrowError) = SameAs(target, narrow);
        if (narrowError is not null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["same"] = [narrowError] });
        }

        var search = new EventSearch
        {
            Limit = limits.Value.CapRows(limit ?? DefaultContextLimit),
            After = cursor ?? EventCursor.From(target),
            Filter = filter,
        };
        // A side that never fills (a narrow trace) stops at the window instead of reading all history.
        var window = limits.Value.MaxRange is { } max && max < ContextWindow ? max : ContextWindow;
        // In whole microseconds, as the stores keep (and bind) timestamps, so the query uses exactly the advertised
        // bounds; and at least one either side, so events tied with this one stay in reach.
        var ticks = Math.Max(window.Ticks - (window.Ticks % TimeSpan.TicksPerMicrosecond), TimeSpan.TicksPerMicrosecond);
        var fromTicks = Math.Max(target.Timestamp.UtcTicks - ticks, DateTimeOffset.MinValue.UtcTicks);
        var toTicks = Math.Min(target.Timestamp.UtcTicks + ticks, DateTimeOffset.MaxValue.UtcTicks);
        var from = new DateTimeOffset(fromTicks - (fromTicks % TimeSpan.TicksPerMicrosecond), TimeSpan.Zero);
        var to = new DateTimeOffset(Math.Min(toTicks + ((TimeSpan.TicksPerMicrosecond - (toTicks % TimeSpan.TicksPerMicrosecond)) % TimeSpan.TicksPerMicrosecond), DateTimeOffset.MaxValue.UtcTicks), TimeSpan.Zero);

        // A cursor only ever moves a side away from the event, within its window: one from the other side (or another
        // event) can't cross the event or reach outside the window.
        if (cursor is { } position && (Math.Sign(Compare(position, EventCursor.From(target))) != (older ? -1 : 1)
            || (older ? position.Timestamp < from : position.Timestamp >= to)))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["after"] = [$"The cursor isn't {(older ? "older" : "newer")} than this event within its window; use that side's next value."],
            });
        }

        var olderTask = older ? query.SearchAsync(search with { From = from }, cancellationToken) : null;
        var newerTask = newer ? query.SearchAsync(search with { Order = EventOrder.OldestFirst, To = to }, cancellationToken) : null;
        // Both observed, so a failure on one side never leaves the other's exception unobserved.
        await Task.WhenAll(new[] { olderTask, newerTask }.OfType<Task>());
        return TypedResults.Ok(new EventContext(target, Page(olderTask?.Result, search.Limit), Page(newerTask?.Result, search.Limit), from, to));
    }

    /// <summary>Keyset order of two positions, oldest first; ids compare as the stores order them (by their text).</summary>
    private static int Compare(EventCursor x, EventCursor y)
    {
        var byTime = x.Timestamp.CompareTo(y.Timestamp);
        return byTime != 0 ? byTime : x.Id.CompareTo(y.Id);
    }

    private static EventPage? Page(IReadOnlyList<LogEvent>? events, int limit) =>
        events is null ? null : new EventPage(events, events.Count == limit ? EventCursor.From(events[^1]).ToString() : null);

    /// <summary>What the context's <c>same</c> narrows on.</summary>
    [Flags]
    private enum Same
    {
        None = 0,
        Service = 1,
        Resource = 2,
        Trace = 4,
    }

    private static bool TryParseSame(string? text, out Same same)
    {
        same = Same.None;
        foreach (var part in (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "service": same |= Same.Service; break;
                case "resource": same |= Same.Resource; break;
                case "trace": same |= Same.Trace; break;
                default: return false;
            }
        }

        return true;
    }

    /// <summary>Most resource attributes <c>same=resource</c> matches on (one comparison each).</summary>
    public const int MaxContextResourceAttributes = 64;

    /// <summary>
    /// The filter matching events that share <paramref name="target"/>'s <paramref name="same"/> fields (null for none), or
    /// why it can't be built. Values are literals, so they're bound as parameters like any TQL value.
    /// </summary>
    private static (Predicate? Filter, string? Error) SameAs(LogEvent target, Same same)
    {
        var span = new TextSpan(0, 0);
        Predicate? filter = null;
        void And(Predicate p) => filter = filter is null ? p : new AndPredicate(filter, p, span);
        Comparison Equal(Property property, string value) => new(property, ComparisonOperator.Equal, new StringLiteral(value, span), span);

        if (same.HasFlag(Same.Service))
        {
            if (string.IsNullOrEmpty(target.Service))
            {
                return (null, "This event has no service.");
            }

            And(Equal(new BuiltInProperty(BuiltIn.Service, span), target.Service));
        }

        if (same.HasFlag(Same.Resource))
        {
            if (target.Resource.Count == 0)
            {
                return (null, "This event has no resource attributes.");
            }

            if (target.Resource.Count > MaxContextResourceAttributes)
            {
                return (null, $"This event has more than {MaxContextResourceAttributes} resource attributes, too many to match on.");
            }

            foreach (var (key, value) in target.Resource.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                And(Equal(new ResourceProperty(key, span), value));
            }
        }

        if (same.HasFlag(Same.Trace))
        {
            if (string.IsNullOrEmpty(target.TraceId))
            {
                return (null, "This event has no trace id.");
            }

            And(Equal(new BuiltInProperty(BuiltIn.TraceId, span), target.TraceId));
        }

        return (filter, null);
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

    /// <summary>
    /// An event and its neighbours, nearest first: <c>Older</c> newest first, <c>Newer</c> oldest first. A side is null
    /// when the request didn't ask for it. <c>From</c> (inclusive) and <c>To</c> (exclusive) bound the sides, so a side
    /// that ends without a <c>next</c> has no more events within them.
    /// </summary>
    public sealed record EventContext(LogEvent Event, EventPage? Older, EventPage? Newer, DateTimeOffset From, DateTimeOffset To);

    /// <summary>A page of events; <c>Next</c> is the cursor for the following page, null when this one wasn't full.</summary>
    /// <summary>
    /// A page of events, and the cursor of the next (null on the last). Ordered by relevance: how many events were ranked
    /// (<see cref="Ranked"/>), and <see cref="Truncated"/> when ranking stopped at its cap, so more events may match.
    /// </summary>
    public sealed record EventPage(IReadOnlyList<LogEvent> Events, string? Next)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? Ranked { get; init; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? Truncated { get; init; }
    }
}
