using TellTail.Data.Retention;

namespace TellTail.Server;

/// <summary>
/// Default retention policy: <c>/api/retention</c> (get, save) and <c>/api/retention/run</c> (apply now).
/// Admins only (a setting).
/// </summary>
public static class RetentionEndpoints
{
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
        RetentionRequest request, RetentionSettingsService settings, RetentionRunner runner, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        Validate(request.EventsDays, "eventsDays", errors);
        Validate(request.SpansDays, "spansDays", errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var saved = await settings.SaveAsync(request.EventsDays, request.SpansDays, cancellationToken);
        return TypedResults.Ok(ToDto(saved, runner.LastRun));
    }

    private static async Task<IResult> Run(RetentionRunner runner, CancellationToken cancellationToken) =>
        TypedResults.Ok(await runner.RunAsync(cancellationToken));

    private static void Validate(int? days, string field, Dictionary<string, string[]> errors)
    {
        if (days is < 1 or > RetentionSettings.MaxDays)
        {
            errors[field] = [$"Enter a number of days from 1 to {RetentionSettings.MaxDays}, or leave it empty to keep everything."];
        }
    }

    private static RetentionDto ToDto(RetentionSettings settings, RetentionRun? lastRun) =>
        new(settings.EventsDays, settings.SpansDays, lastRun);

    /// <summary>Days to keep each signal; <c>null</c> keeps it forever.</summary>
    public sealed record RetentionRequest(int? EventsDays, int? SpansDays);

    public sealed record RetentionDto(int? EventsDays, int? SpansDays, RetentionRun? LastRun);
}
