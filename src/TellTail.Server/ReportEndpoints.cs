using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Core.Access;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Reports;
using TellTail.Reports;

namespace TellTail.Server;

/// <summary>
/// Scheduled reports: <c>/api/reports</c>. Viewers list them with their latest run; Editors also see their recipients
/// and errors, create, edit, delete, send them now and preview one before saving it. Saving a report makes the editor
/// its owner: its queries read as them.
/// </summary>
public static class ReportEndpoints
{
    public static RouteGroupBuilder MapReportEndpoints(this RouteGroupBuilder api)
    {
        // A run reads through its owner's scope, a preview through the caller's; the rest returns only settings.
        var reports = api.MapGroup("/reports").RequireAuthorization(UserAuthentication.ViewerPolicy).WithDataAccess(DataAccess.Scoped);
        reports.MapGet("", List).WithName("ListReports");
        reports.MapGet("/config", Config).WithName("GetReportConfig");
        reports.MapGet("/{id:int}", Get).WithName("GetReport");

        var manage = reports.MapGroup("").RequireAuthorization(UserAuthentication.EditorPolicy);
        manage.MapPost("", Create).WithName("CreateReport");
        manage.MapPost("/preview", Preview).WithName("PreviewReport");
        manage.MapPut("/{id:int}", Update).WithName("UpdateReport");
        manage.MapDelete("/{id:int}", Delete).WithName("DeleteReport");
        manage.MapPost("/{id:int}/send", Send).WithName("SendReport");
        return api;
    }

    private static async Task<IResult> List(
        ReportService reports, ReportRunner runner, IAuthorizationService authorization, ClaimsPrincipal user, RequestAccessScope access, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var editor = await EditorAsync(authorization, user, access, cancellationToken);
        var now = time.GetUtcNow();
        return TypedResults.Ok((await reports.ListAsync(cancellationToken)).Select(r => ToDto(r, editor, now, runner)).ToList());
    }

    private static async Task<IResult> Get(
        int id, ReportService reports, ReportRunner runner, IAuthorizationService authorization, ClaimsPrincipal user, RequestAccessScope access,
        TimeProvider time, CancellationToken cancellationToken) =>
        await reports.GetAsync(id, cancellationToken) is { } report
            ? TypedResults.Ok(ToDto(report, await EditorAsync(authorization, user, access, cancellationToken), time.GetUtcNow(), runner))
            : TypedResults.NotFound();

    /// <summary>What reports can do on this server.</summary>
    private static IResult Config(IOptions<ReportOptions> options, IOptions<AlertOptions> alerts) =>
        TypedResults.Ok(new ReportConfigDto(
            alerts.Value.Email.IsConfigured,
            options.Value.Enabled,
            options.Value.MaxReports,
            options.Value.MaxRows,
            options.Value.MaxAttachmentBytes,
            (int)options.Value.MissedRunWindow.TotalMinutes,
            (int)ReportSchedule.MinInterval.TotalMinutes,
            ReportTimeRange.Periods));

    private static async Task<IResult> Create(
        ReportInput request, ReportService reports, ReportRunner runner, ClaimsPrincipal user, IOptions<ReportOptions> options, IAuditLog audit,
        MetadataDbContext db, RequestAccessScope access, TimeProvider time, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (report, errors, full) = await reports.CreateAsync(request, Owner(user), cancellationToken);
        if (full)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: $"There can be at most {options.Value.MaxReports} reports.");
        }

        if (errors is not null)
        {
            return Invalid(errors);
        }

        await audit.RecordAsync(AuditActions.ReportCreate, Target(report!), ReportService.Summary(report!), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Created($"/api/reports/{report!.Id}", ToDto(report, await access.GetAsync(cancellationToken), time.GetUtcNow(), runner));
    }

    private static async Task<IResult> Update(
        int id, ReportInput request, ReportService reports, ReportRunner runner, ClaimsPrincipal user, IAuditLog audit, MetadataDbContext db,
        RequestAccessScope access, TimeProvider time, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (before, report, errors, conflict) = await reports.UpdateAsync(id, request, Owner(user), cancellationToken);
        if (conflict)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Someone else saved this report since this edit started. Load their version, then edit again.");
        }

        if (errors is not null)
        {
            return Invalid(errors);
        }

        if (report is null || before is null)
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.ReportUpdate, Target(report), Changes(before, report), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.Ok(ToDto(report, await access.GetAsync(cancellationToken), time.GetUtcNow(), runner));
    }

    private static async Task<IResult> Delete(int id, ReportService reports, IAuditLog audit, MetadataDbContext db, CancellationToken cancellationToken)
    {
        // The change and its audit entry commit together.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var report = await reports.GetAsync(id, cancellationToken);
        if (report is null || !await reports.DeleteAsync(id, cancellationToken))
        {
            return TypedResults.NotFound();
        }

        await audit.RecordAsync(AuditActions.ReportDelete, Target(report), cancellationToken: cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Makes and sends the saved report now (enabled or not) on this node, reading as its owner, over its range ending
    /// now; its schedule is unaffected. Returns how it went (also saved as its latest run); 409 while it is being sent by
    /// hand already.
    /// </summary>
    private static async Task<IResult> Send(
        int id, ReportService reports, ReportRunner runner, MetadataRestoreGate restores, IAuditLog audit, RequestAccessScope access,
        CancellationToken cancellationToken)
    {
        var caller = await access.GetAsync(cancellationToken);
        var readIn = restores.Generation;
        if (await reports.GetAsync(id, cancellationToken) is not { } report)
        {
            return TypedResults.NotFound();
        }

        // Not tied to the request from here: whoever asked going away mustn't leave an email sent but not recorded.
        if (await runner.SendNowAsync(id, readIn) is not { } outcome)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict, title: "This report is being sent already. Its latest run says how it went once it ends.");
        }

        // The outcome only: the error can name addresses.
        await audit.RecordAsync(
            AuditActions.ReportSend,
            Target(report),
            $"Send now: {ReportService.StatusName(outcome.Status)}",
            outcome.Status == ReportRunStatus.Sent ? AuditOutcome.Success : AuditOutcome.Failure,
            cancellationToken: CancellationToken.None);
        return TypedResults.Ok(new ReportSendDto(ReportService.StatusName(outcome.Status)!, outcome.ErrorFor(caller), outcome.At));
    }

    /// <summary>
    /// Makes a report as given (not saved, nothing sent) over its range ending now, reading as the editor: the
    /// attachment (base64) and what it left out, or a 400 with why it couldn't be made.
    /// </summary>
    private static async Task<IResult> Preview(
        ReportInput request, ReportService reports, ReportRunner runner, ClaimsPrincipal user, RequestAccessScope access, IOptions<ReportOptions> options,
        TimeProvider time, CancellationToken cancellationToken)
    {
        var (report, errors) = await reports.PreviewAsync(request, cancellationToken);
        if (errors is not null)
        {
            return Invalid(errors);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Value.RunTimeout);
        ReportBuild build;
        try
        {
            build = await runner.BuildAsync(report!, await ReaderAsync(), time.GetUtcNow(), timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: runner.TookTooLong());
        }

        return build.Attachment is { } attachment
            ? TypedResults.Ok(new ReportPreviewDto(attachment.FileName, attachment.ContentType, attachment.Content, build.Notes, build.From, build.To))
            : TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: build.Error ?? "The report couldn't be made.");

        async Task<ReportReader> ReaderAsync()
        {
            var owner = Owner(user);
            return new ReportReader(owner.Id, owner.Name, await access.GetAsync(cancellationToken));
        }
    }

    /// <summary>The signed-in user, who the report then reads as; the server while sign-in is off (everyone reads everything then).</summary>
    private static ReportOwner Owner(ClaimsPrincipal user) =>
        user.GetRole() is not null && user.FindFirstValue(ClaimTypes.NameIdentifier) is { } id ? new ReportOwner(id, user.Identity?.Name) : ReportOwner.Server;

    /// <summary>What an Editor may read, for the reports' errors; null for others, who see neither those nor the recipients.</summary>
    private static async Task<AccessScope?> EditorAsync(
        IAuthorizationService authorization, ClaimsPrincipal user, RequestAccessScope access, CancellationToken cancellationToken) =>
        (await authorization.AuthorizeAsync(user, UserAuthentication.EditorPolicy)).Succeeded ? await access.GetAsync(cancellationToken) : null;

    private static IResult Invalid(Dictionary<string, string[]> errors) => TypedResults.ValidationProblem(errors, title: "Invalid report");

    private static AuditTarget Target(Report report) =>
        new(AuditTargets.Report, report.Id.ToString(CultureInfo.InvariantCulture), report.Title);

    /// <summary>Names of the changed settings (never the recipients' addresses), then whether it was enabled or disabled.</summary>
    private static string Changes(Report before, Report after)
    {
        var changed = new (string Name, bool Changed)[]
        {
            ("title", before.Title != after.Title),
            ("kind", before.Kind != after.Kind),
            ("dashboard", before.DashboardId != after.DashboardId),
            ("variables", JsonSerializer.Serialize(before.Variables) != JsonSerializer.Serialize(after.Variables)),
            ("query", before.Query != after.Query),
            ("signals", !before.Signals.Select(s => s.Id).Order().SequenceEqual(after.Signals.Select(s => s.Id).Order())),
            ("format", before.Format != after.Format),
            ("schedule", before.Cron != after.Cron || before.IntervalMinutes != after.IntervalMinutes || before.TimeZone != after.TimeZone),
            ("time range", before.TimeRange != after.TimeRange),
            ("recipients", before.Recipients != after.Recipients),
            ("channels", !before.Channels.Select(c => c.Id).Order().SequenceEqual(after.Channels.Select(c => c.Id).Order())),
        }.Where(c => c.Changed).Select(c => c.Name).ToList();
        var parts = new List<string>();
        if (changed.Count > 0)
        {
            parts.Add($"Changed {string.Join(", ", changed)}");
        }

        if (before.Enabled != after.Enabled)
        {
            parts.Add(after.Enabled ? "Enabled" : "Disabled");
        }

        if (before.OwnerId != after.OwnerId)
        {
            parts.Add($"Now reads as {after.OwnerName ?? "the server"}");
        }

        return parts.Count == 0 ? "No change" : string.Join("; ", parts);
    }

    private static ReportDto ToDto(Report report, AccessScope? editor, DateTimeOffset now, ReportRunner runner) => ToDto(report, editor, now, runner, runner.LatestRun(report, now));

    private static ReportDto ToDto(Report report, AccessScope? editor, DateTimeOffset now, ReportRunner runner, ReportOutcome? latest) => new(
        report.Id,
        report.Title,
        ReportService.KindName(report.Kind),
        report.DashboardId,
        report.Dashboard?.Title,
        report.Variables,
        report.Query,
        [.. report.Signals.Select(s => s.Id).Order()],
        ReportService.FormatName(report.Format),
        report.Cron,
        report.IntervalMinutes,
        report.TimeZone,
        report.TimeRange,
        ReportSchedule.Describe(report.Cron, report.IntervalMinutes, report.TimeZone),
        editor is null ? null : report.Recipients,
        [.. report.Channels.Select(c => c.Id).Order()],
        report.Enabled,
        report.OwnerName,
        report.CreatedAt,
        report.UpdatedAt,
        report.Version,
        latest?.At,
        ReportService.StatusName(latest?.Status),
        editor is null ? null : latest?.ErrorFor(editor),
        ReportService.NextRun(report, now),
        runner.IsGoing(report.RunningSince, now) || runner.IsGoing(report.SendingSince, now),
        runner.IsGoing(report.SendingSince, now));
}

/// <param name="Kind"><c>dashboard</c> or <c>query</c>.</param>
/// <param name="Schedule">The schedule in words: <c>every 6 hours</c>, <c>cron 0 8 * * 1-5 (Europe/Berlin)</c>.</param>
/// <param name="Recipients">Editors only (null for viewers).</param>
/// <param name="Channels">The ids of the email channels it also goes to.</param>
/// <param name="LastStatus"><c>sent</c>, <c>partial</c>, <c>failed</c> or <c>skipped</c>; null before the first run.</param>
/// <param name="LastError">Editors only: why the latest run failed, or what it left out (not to one whose access policies aren't those it read through).</param>
/// <param name="NextRunAt">When it runs next (null when disabled); a slot already due runs at the next tick.</param>
/// <param name="Running">It is being made or sent now, on its schedule or by hand.</param>
/// <param name="Sending">It is being made or sent now by hand (Send now), so can't be again until that ends.</param>
public sealed record ReportDto(
    int Id,
    string Title,
    string Kind,
    int? DashboardId,
    string? DashboardTitle,
    IReadOnlyDictionary<string, List<string>> Variables,
    string? Query,
    IReadOnlyList<int> Signals,
    string Format,
    string? Cron,
    int? IntervalMinutes,
    string TimeZone,
    string TimeRange,
    string Schedule,
    string? Recipients,
    IReadOnlyList<int> Channels,
    bool Enabled,
    string? OwnerName,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int Version,
    DateTimeOffset? LastRunAt,
    string? LastStatus,
    string? LastError,
    DateTimeOffset? NextRunAt,
    bool Running,
    bool Sending);

/// <param name="EmailConfigured">Whether <c>Alerts:Email:*</c> is set up (an enabled report can't be saved without it).</param>
/// <param name="SchedulerEnabled"><c>Reports:Enabled</c>: whether reports run on their schedules.</param>
/// <param name="MissedRunWindowMinutes">A missed run still goes if it is at most this late.</param>
/// <param name="MinIntervalMinutes">The shortest time between two runs.</param>
/// <param name="Periods">The calendar time ranges (besides durations such as <c>24h</c>).</param>
public sealed record ReportConfigDto(
    bool EmailConfigured,
    bool SchedulerEnabled,
    int MaxReports,
    int MaxRows,
    long MaxAttachmentBytes,
    int MissedRunWindowMinutes,
    int MinIntervalMinutes,
    IReadOnlyList<string> Periods);

/// <param name="Status"><c>sent</c>, <c>partial</c> or <c>failed</c>.</param>
public sealed record ReportSendDto(string Status, string? Error, DateTimeOffset At);

/// <param name="Content">The attachment (base64 in JSON).</param>
/// <param name="Notes">What it left out: panels that failed, rows cut.</param>
public sealed record ReportPreviewDto(
    string FileName, string ContentType, byte[] Content, IReadOnlyList<string> Notes, DateTimeOffset From, DateTimeOffset To);
