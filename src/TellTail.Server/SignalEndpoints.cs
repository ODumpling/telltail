using System.Globalization;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Signals;

namespace TellTail.Server;

/// <summary>Signals (saved, shared filters): <c>/api/signals</c>. Viewers read; Editors create, edit and delete.</summary>
public static class SignalEndpoints
{
    public static RouteGroupBuilder MapSignalEndpoints(this RouteGroupBuilder api)
    {
        var signals = api.MapGroup("/signals").RequireAuthorization(UserAuthentication.ViewerPolicy);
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
        int id, SignalInput request, SignalService signals, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var before = await signals.GetAsync(id, cancellationToken);
        var (signal, errors) = await signals.UpdateAsync(id, request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (signal is null || before is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.SignalUpdate, Target(signal), Changes(before, signal), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(signal));
    }

    private static async Task<IResult> Delete(int id, SignalService signals, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var signal = await signals.GetAsync(id, cancellationToken);
        if (signal is null || !await signals.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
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
        var changed = new (string Name, bool Changed)[] { ("title", before.Title != after.Title), ("filter", before.Filter != after.Filter) }
            .Where(c => c.Changed).Select(c => c.Name).ToList();
        return changed.Count == 0 ? "No change" : $"Changed {string.Join(", ", changed)}";
    }

    private static SignalDto ToDto(Signal signal) => new(signal.Id, signal.Title, signal.Filter, signal.CreatedAt, signal.UpdatedAt);

    public sealed record SignalDto(int Id, string Title, string Filter, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
}
