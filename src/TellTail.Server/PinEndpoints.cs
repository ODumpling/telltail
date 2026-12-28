using System.Globalization;
using System.Security.Claims;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data.Audit;
using TellTail.Data.Pins;

namespace TellTail.Server;

/// <summary>
/// Pinned events (permalinks): <c>/api/pins</c>. Viewers list and read; Editors pin and unpin. A pin copies the event
/// into the metadata store, so <c>GET /api/events/{id}</c> keeps returning it after retention deletes the original.
/// </summary>
public static class PinEndpoints
{
    public static RouteGroupBuilder MapPinEndpoints(this RouteGroupBuilder api)
    {
        var pins = api.MapGroup("/pins").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.Scoped);
        pins.MapGet("", List).WithName("ListPins");
        pins.MapGet("/{eventId:guid}", Get).WithName("GetPin");

        var manage = pins.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Pin).WithName("PinEvent").WithQueryLimits();
        manage.MapDelete("/{eventId:guid}", Unpin).WithName("UnpinEvent");
        return api;
    }

    /// <summary>The pins the caller may read (their copies match the caller's access policies).</summary>
    private static async Task<IResult> List(PinService pins, CancellationToken cancellationToken) =>
        TypedResults.Ok((await pins.ListAsync(cancellationToken)).Select(ToDto));

    /// <summary>The pin without its copy of the event, which <c>GET /api/events/{id}</c> serves.</summary>
    private static async Task<IResult> Get(Guid eventId, PinService pins, CancellationToken cancellationToken) =>
        await pins.GetSummaryAsync(eventId, cancellationToken) is { } pin ? TypedResults.Ok(ToDto(pin)) : TypedResults.NotFound();

    /// <summary>
    /// Copies a stored event into the pin store. 400 on a bad id or note, 404 if the event isn't stored, 409 if it's
    /// already pinned.
    /// </summary>
    private static async Task<IResult> Pin(
        PinInput request, HttpContext http, IEventQuery query, StoreReads reads, RequestAccessScope access, PinService pins, IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (!Guid.TryParse(request.EventId, out var eventId))
        {
            errors["eventId"] = ["An event id is a UUID."];
        }

        var note = PinService.NormalizeNote(request.Note, out var noteError);
        if (noteError is not null)
        {
            errors["note"] = [noteError];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors, title: "Invalid pin");
        }

        // Before the storage lookup, which can be slow.
        if (await pins.IsPinnedAsync(eventId, cancellationToken))
        {
            // One the caller may not read is, to them, not stored.
            return await pins.GetSummaryAsync(eventId, cancellationToken) is null ? NotStored() : AlreadyPinned();
        }

        // Through the caller's access: an event they may not read isn't stored, to them.
        var stored = await EventEndpoints.FindAsync(query, eventId, cancellationToken);
        if (stored is not null && (await access.GetAsync(cancellationToken)).IsRestricted)
        {
            // Pinned whole, as anyone's pin is: every reader gets the copy through their own scope (PinService).
            // Read as for them (RestrictedReads): what is archived is read as their own lookup read it.
            using var restricted = RestrictedReads.Enter();
            stored = await EventEndpoints.FindAsync(reads.Events, eventId, cancellationToken);
        }

        if (stored is null)
        {
            return NotStored();
        }

        // Only the lookup runs under Query:Timeout (and stops if the client leaves): the pin and its audit entry are quick
        // writes that must not be cut apart, so a timeout can't leave a pin unaudited or report a stored pin as failed.
        var pin = await pins.PinAsync(stored, note, Author(http.User), CancellationToken.None);
        if (pin is null)
        {
            return AlreadyPinned();
        }

        // The note stays out of the audit log: it is free text, and the log outlives the pin.
        await audit.RecordAsync(AuditActions.EventPin, Target(pin), cancellationToken: CancellationToken.None);
        return TypedResults.Created($"/api/pins/{pin.EventId}", ToDto(pin));
    }

    private static async Task<IResult> Unpin(Guid eventId, PinService pins, IAuditLog audit, CancellationToken cancellationToken)
    {
        var pin = await pins.GetSummaryAsync(eventId, cancellationToken);
        if (pin is null || !await pins.UnpinAsync(eventId, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.EventUnpin, Target(pin), cancellationToken: cancellationToken);
        return TypedResults.NoContent();
    }

    private static IResult NotStored() => TypedResults.Problem(
        statusCode: StatusCodes.Status404NotFound, title: "This event isn’t stored, so it can’t be pinned. Retention may have removed it.");

    private static IResult AlreadyPinned() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "This event is already pinned.");

    /// <summary>The signed-in user (as the audit log names them); nobody when sign-in is off.</summary>
    private static PinAuthor Author(ClaimsPrincipal user) =>
        user.GetRole() is not null && user.GetUserId() is { } id
            ? new PinAuthor(id, user.GetUserName())
            : new PinAuthor(null, null);

    /// <summary>Named by level and time, not message: the audit log outlives the pin and retention, the message mustn't.</summary>
    private static AuditTarget Target(PinnedEvent pin) => new(
        AuditTargets.Event,
        pin.EventId.ToString(),
        $"{pin.Level} event at {pin.Timestamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture)}");

    private static PinDto ToDto(PinnedEvent pin) =>
        new(pin.EventId, pin.Timestamp, pin.Level, pin.Summary, pin.Service, pin.Note, pin.PinnedAt, pin.PinnedByName);

    /// <param name="EventId">The event's id (a UUID).</param>
    /// <param name="Note">Optional, up to 2000 characters.</param>
    public sealed record PinInput(string? EventId, string? Note);

    /// <summary>A pin without its event copy.</summary>
    /// <param name="Message">The event's message, cut to 500 characters.</param>
    /// <param name="PinnedBy">The user name at the time; null when sign-in was off.</param>
    public sealed record PinDto(
        Guid EventId,
        DateTimeOffset Timestamp,
        string Level,
        string Message,
        string? Service,
        string? Note,
        DateTimeOffset PinnedAt,
        string? PinnedBy);
}
