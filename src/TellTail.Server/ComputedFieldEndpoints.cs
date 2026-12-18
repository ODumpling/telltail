using System.Globalization;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Computed;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>
/// Computed fields (<c>$name</c> in queries): <c>/api/computed-fields</c>. Viewers read them (the query editor suggests
/// them, and event details show their values); Editors create, edit and delete them, as they do the signals, alert rules
/// and dashboards that use them. A field in use can't be deleted or renamed, nor redefined so that what uses it stops
/// parsing (409 naming them). One that a rule the caller's access policies keep from them uses (in its query or a signal)
/// can't be changed or deleted by them (403, <see cref="AlertAccess.MayChangeComputedFieldAsync"/>).
/// </summary>
public static class ComputedFieldEndpoints
{
    public static RouteGroupBuilder MapComputedFieldEndpoints(this RouteGroupBuilder api)
    {
        var fields = api.MapGroup("/computed-fields").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.None);
        fields.MapGet("", List).WithName("ListComputedFields");
        fields.MapGet("/{id:int}", Get).WithName("GetComputedField");

        var manage = fields.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateComputedField");
        manage.MapPut("/{id:int}", Update).WithName("UpdateComputedField");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteComputedField");
        return api;
    }

    private static async Task<IResult> List(ComputedFieldService fields, CancellationToken cancellationToken) =>
        TypedResults.Ok((await fields.ListAsync(cancellationToken)).Select(ToDto));

    private static async Task<IResult> Get(int id, ComputedFieldService fields, CancellationToken cancellationToken) =>
        await fields.GetAsync(id, cancellationToken) is { } field ? TypedResults.Ok(ToDto(field)) : TypedResults.NotFound();

    private static async Task<IResult> Create(
        ComputedFieldInput request, ComputedFieldService fields, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var change = await fields.CreateAsync(request, cancellationToken);
        if (Refused(change) is { } refused)
        {
            return refused;
        }

        var field = change.Field!;
        await audit.RecordAsync(AuditActions.ComputedFieldCreate, Target(field), $"Definition: {field.Definition}", cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/computed-fields/{field.Id}", ToDto(field));
    }

    private static async Task<IResult> Update(
        int id, ComputedFieldInput request, ComputedFieldService fields, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await access.MayChangeComputedFieldAsync(id, cancellationToken))
        {
            return AccessControl.Denied(AlertAccess.DefinitionDenied);
        }

        var change = await fields.UpdateAsync(id, request, cancellationToken);
        if (Refused(change) is { } refused)
        {
            return refused;
        }

        if (change.Field is not { } field || change.Before is not { } before)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.ComputedFieldUpdate, Target(field), Changes(before, field), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(field));
    }

    private static async Task<IResult> Delete(int id, ComputedFieldService fields, AlertAccess access, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await access.MayChangeComputedFieldAsync(id, cancellationToken))
        {
            return AccessControl.Denied(AlertAccess.DefinitionDenied);
        }

        var change = await fields.DeleteAsync(id, cancellationToken);
        if (Refused(change) is { } refused)
        {
            return refused;
        }

        if (change.Field is not { } field)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.ComputedFieldDelete, Target(field), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    // 400 with the field errors (and, per input, where: spans.{input}.position/length), or 409 for a field in use.
    private static IResult? Refused(ComputedFieldChange change)
    {
        if (change.Errors is { } errors)
        {
            return TypedResults.ValidationProblem(
                errors,
                title: "Invalid computed field",
                extensions: change.Spans is { } spans
                    ? new Dictionary<string, object?>
                    {
                        ["spans"] = spans.ToDictionary(s => s.Key, s => new SpanDto(s.Value.Start, s.Value.Length)),
                    }
                    : null);
        }

        return change.Conflict is { } conflict ? TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: conflict) : null;
    }

    private static AuditTarget Target(ComputedField field) =>
        new(AuditTargets.ComputedField, field.Id.ToString(CultureInfo.InvariantCulture), "$" + field.Name);

    private static string Changes(ComputedField before, ComputedField after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("name", before.Name != after.Name),
            ("kind", before.Kind != after.Kind),
            ("description", before.Description != after.Description),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        var definition = before.Definition != after.Definition ? $"Definition: {before.Definition} → {after.Definition}" : null;
        var parts = new List<string>();
        if (changed.Count > 0)
        {
            parts.Add($"Changed {string.Join(", ", changed)}");
        }

        if (definition is not null)
        {
            parts.Add(definition);
        }

        return parts.Count == 0 ? "No change" : string.Join(". ", parts);
    }

    private static ComputedFieldDto ToDto(ComputedField field)
    {
        string? type = null, error = null;
        try
        {
            var value = TqlParser.ParseComputedField(field.Definition);
            type = value switch
            {
                Property => "property",
                _ when value.Types() == ValueTypes.Number => "number",
                _ => "text",
            };
        }
        catch (TqlException ex)
        {
            error = ex.Message;
        }

        return new(
            field.Id,
            field.Name,
            field.Kind == ComputedFieldKind.Regex ? "regex" : "expression",
            field.Source,
            field.Pattern,
            field.Expression,
            field.Description,
            field.Definition,
            type,
            error,
            field.CreatedAt,
            field.UpdatedAt);
    }

    public sealed record SpanDto(int Position, int Length);

    /// <param name="Definition">The field as TQL (a regex field's is <c>extract(source, 'pattern')</c>).</param>
    /// <param name="Type">
    /// What it holds: <c>text</c>, <c>number</c>, or <c>property</c> (it stands for a property, which holds any value);
    /// null with <c>Error</c> if the definition no longer parses.
    /// </param>
    public sealed record ComputedFieldDto(
        int Id,
        string Name,
        string Kind,
        string? Source,
        string? Pattern,
        string? Expression,
        string? Description,
        string Definition,
        string? Type,
        string? Error,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);
}
