using TellTail.Data.Audit;
using TellTail.Data.Retention;

namespace TellTail.Server;

/// <summary>
/// Default retention policy (signals and the audit log): <c>/api/retention</c> (get, save) and <c>/api/retention/run</c> (apply now).
/// Admins only (a setting).
/// </summary>
public static class RetentionEndpoints
{
    private static readonly AuditTarget RetentionTarget = new(AuditTargets.Settings, "retention", "Retention");

    public static RouteGroupBuilder MapRetentionEndpoints(this RouteGroupBuilder api)
    {
        var retention = api.MapGroup("/retention").RequireAuthorization(UserAuthentication.AdminPolicy);
        retention.MapGet("", Get).WithName("GetRetention");
        retention.MapPut("", Save).WithName("SaveRetention");
        retention.MapPost("/run", Run).WithName("RunRetention");
        return api;
    }

    private static async Task<IResult> Get(RetentionSettingsService settings, RetentionRunner runner, CancellationToken cancellationToken) =>
        TypedResults.Ok(ToDto(await settings.GetAsync(cancellationToken), runner.LastRun));

    private static async Task<IResult> Save(
        RetentionRequest request, RetentionSettingsService settings, RetentionRunner runner, IAuditLog audit, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        Validate(request.EventsDays, "eventsDays", errors);
        Validate(request.SpansDays, "spansDays", errors);
        Validate(request.AuditDays, "auditDays", errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var before = await settings.GetAsync(cancellationToken);
        var saved = await settings.SaveAsync(request.EventsDays, request.SpansDays, request.AuditDays, cancellationToken);
        await audit.RecordAsync(
            AuditActions.RetentionUpdate,
            RetentionTarget,
            Changes(("Events", before.EventsDays, saved.EventsDays), ("Spans", before.SpansDays, saved.SpansDays), ("Audit log", before.AuditDays, saved.AuditDays)),
            cancellationToken: cancellationToken);
        return TypedResults.Ok(ToDto(saved, runner.LastRun));
    }

    private static async Task<IResult> Run(RetentionRunner runner, IAuditLog audit, CancellationToken cancellationToken)
    {
        var run = await runner.RunAsync(cancellationToken);
        await audit.RecordAsync(
            AuditActions.RetentionRun,
            RetentionTarget,
            run.Error is null ? $"Deleted {run.SegmentsDeleted} segments, {run.AuditEntriesDeleted} audit entries" : "The run failed; see the server log.",
            run.Error is null ? AuditOutcome.Success : AuditOutcome.Failure,
            cancellationToken: cancellationToken);
        return TypedResults.Ok(run);
    }

    private static string Changes(params (string Name, int? Before, int? After)[] limits)
    {
        var changed = limits.Where(l => l.Before != l.After).Select(l => $"{l.Name}: {Days(l.Before)} → {Days(l.After)}").ToList();
        return changed.Count == 0 ? "No change" : string.Join("; ", changed);

        static string Days(int? days) => days is { } d ? $"{d} days" : "forever";
    }

    private static void Validate(int? days, string field, Dictionary<string, string[]> errors)
    {
        if (days is < 1 or > RetentionSettings.MaxDays)
        {
            errors[field] = [$"Enter a number of days from 1 to {RetentionSettings.MaxDays}, or leave it empty to keep everything."];
        }
    }

    private static RetentionDto ToDto(RetentionSettings settings, RetentionRun? lastRun) =>
        new(settings.EventsDays, settings.SpansDays, settings.AuditDays, lastRun);

    /// <summary>Days to keep each signal and the audit log; <c>null</c> (or omitted) keeps it forever.</summary>
    public sealed record RetentionRequest(int? EventsDays, int? SpansDays, int? AuditDays);

    public sealed record RetentionDto(int? EventsDays, int? SpansDays, int? AuditDays, RetentionRun? LastRun);
}
