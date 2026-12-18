using System.Globalization;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Signals;

namespace TellTail.Server;

/// <summary>
/// Signals (saved, shared filters): <c>/api/signals</c>. Viewers read; Editors create, edit and delete. A signal an alert
/// rule uses can't be deleted (409 naming the rules); one that a rule the caller's access policies keep from them uses
/// can't be changed or deleted by them (403, <see cref="AlertAccess.MayChangeSignalAsync"/>).
/// </summary>
public static class SignalEndpoints
{
    public static RouteGroupBuilder MapSignalEndpoints(this RouteGroupBuilder api)
    {
        var signals = api.MapGroup("/signals").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
        signals.MapGet("", List).WithName("ListSignals");
        signals.MapGet("/{id:int}", Get).WithName("GetSignal");

        var manage = signals.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateSignal");
        manage.MapPut("/{id:int}", Update).WithName("UpdateSignal");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteSignal");
        return api;
    }

    private static async Task<IResult> List(SignalService signals, CancellationToken cancellationToken) =>
        TypedResults.Ok((await signals.ListAsync(cancellationToken)).Select(ToDto));

    private static async Task<IResult> Get(int id, SignalService signals, CancellationToken cancellationToken) =>
        await signals.GetAsync(id, cancellationToken) is { } signal ? TypedResults.Ok(ToDto(signal)) : TypedResults.NotFound();

    private static async Task<IResult> Create(
        SignalInput request, SignalService signals, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (signal, errors) = await signals.CreateAsync(request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        await audit.RecordAsync(AuditActions.SignalCreate, Target(signal!), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/signals/{signal!.Id}", ToDto(signal));
    }

    private static async Task<IResult> Update(
        int id, SignalInput request, SignalService signals, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await access.MayChangeSignalAsync(id, cancellationToken))
        {
            return AccessControl.Denied(AlertAccess.DefinitionDenied);
        }

        var (before, signal, errors, renamed) = await signals.UpdateAsync(id, request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (signal is null || before is null)
        {
            return TypedResults.NotFound();
        }

        var details = Changes(before, signal);
        if (renamed is not null && renamed.From != renamed.To)
        {
            details += $". Renamed group {renamed.From} → {renamed.To} ({renamed.Count} signals)";
        }

        await audit.RecordAsync(AuditActions.SignalUpdate, Target(signal), details, cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(signal));
    }

    /// <summary>
    /// 409 with the alert rules that use it if any do: deleting it would silently broaden them. 404 if it doesn't exist,
    /// also when another request deleted it meanwhile.
    /// </summary>
    private static async Task<IResult> Delete(int id, SignalService signals, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await access.MayChangeSignalAsync(id, cancellationToken))
        {
            return AccessControl.Denied(AlertAccess.DefinitionDenied);
        }

        var signal = await signals.GetAsync(id, cancellationToken);
        if (signal is null)
        {
            return TypedResults.NotFound();
        }

        var (deleted, inUse) = await ReportService.DeleteUnusedAsync(
            db, transaction, "signal", r => r.Signals.Any(s => s.Id == id), () => signals.DeleteAsync(id, cancellationToken), cancellationToken);
        if (inUse is not null)
        {
            return inUse;
        }

        if (deleted is not { } result)
        {
            return TypedResults.NotFound();
        }

        if (!result.Deleted)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: $"Alert rules still use this signal: {string.Join(", ", result.UsedBy)}. Remove it from them first.");
        }

        await audit.RecordAsync(AuditActions.SignalDelete, Target(signal), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    private static IResult Invalid(Dictionary<string, string[]> errors) => TypedResults.ValidationProblem(errors, title: "Invalid signal");

    private static AuditTarget Target(Signal signal) =>
        new(AuditTargets.Signal, signal.Id.ToString(CultureInfo.InvariantCulture), signal.Title);

    private static string Changes(Signal before, Signal after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("title", before.Title != after.Title),
            ("filter", before.Filter != after.Filter),
            ("group", before.Group != after.Group),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        return changed.Count == 0 ? "No change" : $"Changed {string.Join(", ", changed)}";
    }

    private static SignalDto ToDto(Signal signal) => new(signal.Id, signal.Title, signal.Filter, signal.Group, signal.CreatedAt, signal.UpdatedAt);

    /// <param name="Group">Selected signals in one group are ORed, the groups ANDed; null: none (ANDed on its own).</param>
    public sealed record SignalDto(int Id, string Title, string Filter, string? Group, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
}
