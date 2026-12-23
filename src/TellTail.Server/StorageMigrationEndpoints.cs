using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using TellTail.Core.Storage;
using TellTail.Data.Audit;
using TellTail.Migration.Events;

namespace TellTail.Server;

/// <summary>
/// Settings › Storage migration wizard: <c>/api/admin/storage/migration</c> (status), <c>/test</c> (check a
/// connection), <c>POST</c> (start), <c>/pause</c>, <c>/resume</c>, <c>/cutover</c>. Admins only, every change audited
/// (never the password). Only an embedded server migrates; on ClickHouse (and so in scaled mode), and in a tenant, the
/// status says unavailable and changes are refused.
/// </summary>
public static partial class StorageMigrationEndpoints
{
    public static RouteGroupBuilder MapStorageMigrationEndpoints(this RouteGroupBuilder api)
    {
        var migration = api.MapGroup("/admin/storage/migration").RequireAuthorization(UserAuthentication.AdminPolicy);
        migration.MapGet("", Get).WithName("GetStorageMigration");
        migration.MapPost("/test", Test).WithName("TestStorageMigration");
        migration.MapPost("", Start).WithName("StartStorageMigration");
        migration.MapPost("/pause", Pause).WithName("PauseStorageMigration");
        migration.MapPost("/resume", Resume).WithName("ResumeStorageMigration");
        migration.MapPost("/cutover", CutOver).WithName("CutOverStorage");
        return api;
    }

    private static async Task<IResult> Get(
        [FromServices] StorageMigration? migration, [FromServices] TenantContext? tenant, IConfiguration configuration, CancellationToken cancellationToken)
    {
        var provider = configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.Provider)}"];
        if (migration is null)
        {
            var reason = tenant is not null ? "tenant" : configuration.GetValue<bool>("Cluster:Enabled") ? "scaled" : "clickHouse";
            return TypedResults.Ok(new MigrationStatusDto(false, reason, provider, new MigrationStatus(MigrationPhases.None, null, null, null, null, [], null, null, false)));
        }

        return TypedResults.Ok(new MigrationStatusDto(true, null, provider, await migration.GetStatusAsync(cancellationToken)));
    }

    // The message (shown to the admin) is worded by StorageMigration.ProbeAsync, never quoted from the target; the audit log gets the outcome only.
    private static async Task<IResult> Test(
        ConnectionRequest request, [FromServices] StorageMigration? migration, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (!TryValidate(request, out var target, out var errors))
        {
            return TypedResults.ValidationProblem(errors, title: "Check the connection details");
        }

        if (migration is null)
        {
            return await RunAsync(AuditActions.StorageMigrationTest, target.Name, migration, audit, "", _ => Task.FromResult<MigrationRefusal?>(null));
        }

        var (ok, message) = await StorageMigration.ProbeAsync(target.ConnectionString, requireEmpty: true, cancellationToken);
        await audit.RecordAsync(
            AuditActions.StorageMigrationTest, Target(target.Name), ok ? "Connected" : "Couldn't connect, or the database isn't empty",
            ok ? AuditOutcome.Success : AuditOutcome.Failure, cancellationToken: cancellationToken);
        return TypedResults.Ok(new ConnectionTestResult(ok, message));
    }

    private static async Task<IResult> Start(
        ConnectionRequest request, [FromServices] StorageMigration? migration, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (!TryValidate(request, out var target, out var errors))
        {
            return TypedResults.ValidationProblem(errors, title: "Check the connection details");
        }

        return await RunAsync(
            AuditActions.StorageMigrationStart, target.Name, migration, audit, "Started copying sealed segments",
            m => m.BeginAsync(target, cancellationToken));
    }

    private static Task<IResult> Pause([FromServices] StorageMigration? migration, IAuditLog audit) =>
        RunAsync(AuditActions.StorageMigrationPause, null, migration, audit, "Paused copying", m => m.PauseAsync());

    // unknownFrames=placeholder: for this run, profile frame names lost with a frames file are copied as <unknown frame …>.
    private static async Task<IResult> Resume(
        [FromQuery] string? unknownFrames, [FromServices] StorageMigration? migration, IAuditLog audit, CancellationToken cancellationToken)
    {
        UnknownFrameNames frames;
        if (unknownFrames is null || string.Equals(unknownFrames, "fail", StringComparison.OrdinalIgnoreCase))
        {
            frames = UnknownFrameNames.Fail;
        }
        else if (string.Equals(unknownFrames, "placeholder", StringComparison.OrdinalIgnoreCase))
        {
            frames = UnknownFrameNames.Placeholder;
        }
        else
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["unknownFrames"] = ["Use fail (the default) or placeholder."] }, title: "Check the options");
        }

        return await RunAsync(
            AuditActions.StorageMigrationResume, null, migration, audit,
            frames == UnknownFrameNames.Placeholder ? "Resumed copying, lost profile frame names as placeholders" : "Resumed copying",
            m => m.ResumeAsync(frames, cancellationToken));
    }

    // Runs to the end even if the admin closes the page; the outcome is audited either way.
    private static Task<IResult> CutOver([FromServices] StorageMigration? migration, IAuditLog audit) =>
        RunAsync(AuditActions.StorageCutOver, null, migration, audit, "Verified and switched to ClickHouse; reads move at the next restart", m => m.CutOverAsync());

    // Shutdown waits for the change and its audit entry.
    private static Task<IResult> RunAsync(
        string action, string? targetName, StorageMigration? migration, IAuditLog audit, string success, Func<StorageMigration, Task<MigrationRefusal?>> operation) =>
        migration is null
            ? ReportAsync(action, targetName, migration, audit, success, operation)
            : migration.RequestAsync(() => ReportAsync(action, targetName, migration, audit, success, operation));

    private static async Task<IResult> ReportAsync(
        string action, string? targetName, StorageMigration? migration, IAuditLog audit, string success, Func<StorageMigration, Task<MigrationRefusal?>> operation)
    {
        targetName ??= migration?.TargetName;
        MigrationRefusal? refusal;
        try
        {
            refusal = migration is null
                ? new MigrationRefusal(StatusCodes.Status409Conflict, "Events are already stored in ClickHouse; there is nothing to migrate.")
                : await operation(migration);
        }
        catch (Exception e)
        {
            // Unexpected, or the admin went away: audited, then the usual 500 (logged by the host).
            await audit.RecordAsync(
                action, Target(targetName), e is OperationCanceledException ? "Interrupted: the request was cancelled" : "Failed unexpectedly; see the server log",
                AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            throw;
        }

        // Conflicts and shutdown are the migration's own refusals; other messages describe connection and copy errors, kept out of the audit log.
        var details = refusal is null ? success
            : refusal.Status is StatusCodes.Status409Conflict or StatusCodes.Status503ServiceUnavailable ? refusal.Message
            : "Couldn't reach ClickHouse, or the copy failed; see the server log";
        await audit.RecordAsync(
            action, Target(targetName), details, refusal is null ? AuditOutcome.Success : AuditOutcome.Failure, cancellationToken: CancellationToken.None);
        return refusal is null
            ? TypedResults.NoContent()
            : TypedResults.Problem(
                title: refusal.Message, statusCode: refusal.Status,
                extensions: refusal.Retryable ? new Dictionary<string, object?> { ["retryable"] = true } : null);
    }

    private static AuditTarget Target(string? name) => new(AuditTargets.Storage, "clickhouse-migration", name ?? "ClickHouse migration");

    private static bool TryValidate(ConnectionRequest request, out ClickHouseTarget target, out Dictionary<string, string[]> errors)
    {
        errors = [];
        var host = request.Host?.Trim() ?? "";
        if (host.Length is 0 or > 253 || !HostPattern().IsMatch(host))
        {
            errors["host"] = ["Enter a host name or IP address, without http:// or a path."];
        }

        if (request.Port is not (>= 1 and <= 65535))
        {
            errors["port"] = ["Enter a port from 1 to 65535 (8123 for HTTP, 8443 for HTTPS by default)."];
        }

        var database = request.Database?.Trim() ?? "";
        if (!DatabasePattern().IsMatch(database))
        {
            errors["database"] = ["Use letters, digits and underscores, starting with a letter or underscore."];
        }

        var username = request.Username?.Trim() ?? "";
        if (username.Length == 0)
        {
            errors["username"] = ["Enter the user name."];
        }

        target = new ClickHouseTarget(host, request.Port ?? 0, request.Secure, database, username, request.Password);
        return errors.Count == 0;
    }

    [GeneratedRegex(@"^(\[[0-9A-Fa-f:.]+\]|[A-Za-z0-9]([A-Za-z0-9.\-]*[A-Za-z0-9])?)$")]
    private static partial Regex HostPattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,99}$")]
    private static partial Regex DatabasePattern();

    /// <summary>Connection details for a ClickHouse server's HTTP interface.</summary>
    public sealed record ConnectionRequest(string? Host, int? Port, bool Secure, string? Database, string? Username, string? Password);

    public sealed record ConnectionTestResult(bool Ok, string Message);

    /// <param name="Unavailable"><c>clickHouse</c> (already on ClickHouse) or <c>scaled</c>; <c>null</c> when available.</param>
    /// <param name="ProviderOverride"><c>Storage:Provider</c> as configured: when set, it wins over a cutover at startup.</param>
    public sealed record MigrationStatusDto(bool Available, string? Unavailable, string? ProviderOverride, MigrationStatus Status);
}
