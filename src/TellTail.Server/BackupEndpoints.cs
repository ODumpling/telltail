using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Migration;

namespace TellTail.Server;

/// <summary>
/// Metadata backups (Admins): <c>POST /api/admin/backup</c> downloads an encrypted backup, <c>POST /api/admin/backup/restore</c>
/// replaces the metadata with one (multipart: <c>archive</c> and <c>passphrase</c>), <c>GET /api/admin/backup</c> shows the
/// scheduled backups. The passphrase is never recorded or logged.
/// </summary>
public static partial class BackupEndpoints
{
    internal static readonly AuditTarget Target = new(AuditTargets.Metadata, null, "Metadata");

    public static RouteGroupBuilder MapBackupEndpoints(this RouteGroupBuilder api)
    {
        var backup = api.MapGroup("/admin/backup").RequireAuthorization(UserAuthentication.AdminPolicy);
        backup.MapGet("", GetStatus).WithName("GetBackupStatus");
        backup.MapPost("", Create).WithName("CreateBackup");
        backup.MapPost("/restore", Restore).WithName("RestoreBackup");
        return api;
    }

    private static IResult GetStatus(MetadataBackups backups, IOptions<BackupOptions> options)
    {
        var settings = options.Value;
        IReadOnlyList<BackupFile> files;
        string? filesError = null;
        try
        {
            files = backups.Files();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            files = [];
            filesError = ex.Message;
        }

        return TypedResults.Ok(new BackupStatusDto(
            new ScheduleDto(settings.Enabled, backups.Directory, (int)settings.Interval.TotalSeconds, settings.Retain, (int)settings.MaxAge.TotalSeconds),
            backups.LastRun,
            backups.LastSuccess?.At,
            settings.Enabled ? backups.NextDue() : null,
            files,
            filesError));
    }

    private static async Task<IResult> Create(
        CreateBackupRequest request,
        MetadataBackups backups,
        IAuditLog audit,
        MetadataDbContext db,
        ILoggerFactory loggers,
        HttpContext http,
        CancellationToken cancellationToken)
    {
        if (MetadataBackups.CheckPassphrase(request.Passphrase) is { } problem)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["passphrase"] = [problem] });
        }

        byte[] archive;
        BackupSummary summary;
        try
        {
            (archive, summary) = await backups.CreateAsync(request.Passphrase!, cancellationToken);
        }
        catch (BackupException ex)
        {
            return await RefuseAsync(AuditActions.BackupCreate, ex, audit, db, backups, loggers, cancellationToken);
        }

        try
        {
            await audit.RecordAsync(
                AuditActions.BackupCreate,
                Target,
                $"{MetadataBackups.Rows(summary.Rows)} in {summary.Tables.Count} tables; schema {summary.Schema}",
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (MetadataBackup.IsBusy(ex))
        {
            // A writer held the store past the command timeout: a backup isn't handed out unrecorded.
            db.ChangeTracker.Clear();
            var busy = new BackupException(BackupError.Busy, "The metadata store is busy (the backup couldn't be recorded); no backup was handed out. Try again.", ex);
            return await RefuseAsync(AuditActions.BackupCreate, busy, audit, db, backups, loggers, cancellationToken);
        }

        http.Response.Headers.CacheControl = "no-store";
        return TypedResults.File(archive, "application/octet-stream", MetadataBackups.FileName(summary.CreatedAt));
    }

    private static async Task<IResult> Restore(
        HttpRequest request, MetadataBackups backups, IAuditLog audit, MetadataDbContext db, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        // The same refusal as an archive whose contents are too large (a request well over it gets 413 from the body size limit).
        var tooLarge = new BackupException(BackupError.TooLarge, $"A backup can be at most {MetadataBackups.MaxArchiveBytes / (1024 * 1024)} MiB.");
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = MetadataBackups.MaxArchiveBytes + (1024 * 1024);
        }

        if (!request.HasFormContentType)
        {
            return Invalid("archive", "Send multipart/form-data with the backup file as 'archive' and its 'passphrase'.");
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(new FormOptions { MultipartBodyLengthLimit = MetadataBackups.MaxArchiveBytes }, cancellationToken);
        }
        catch (InvalidDataException ex) when (ex.Message.Contains("body length limit", StringComparison.Ordinal))
        {
            return await RefuseAsync(AuditActions.BackupRestore, tooLarge, audit, db, backups, loggers, cancellationToken);
        }
        catch (InvalidDataException)
        {
            // Not a size refusal: a multipart type without a boundary, too many values, or a key or header over its limit.
            return Invalid("archive", "The form couldn't be read. Send multipart/form-data with the backup file as 'archive' and its 'passphrase'.");
        }

        var passphrase = form["passphrase"].ToString();
        if (form.Files.GetFile("archive") is not { Length: > 0 } file)
        {
            return Invalid("archive", "Choose a backup file.");
        }

        if (passphrase.Length == 0)
        {
            return Invalid("passphrase", "Enter the backup's passphrase.");
        }

        // Defence in depth: MultipartBodyLengthLimit above already refuses a larger file.
        if (file.Length > MetadataBackups.MaxArchiveBytes)
        {
            return await RefuseAsync(AuditActions.BackupRestore, tooLarge, audit, db, backups, loggers, cancellationToken);
        }

        // Recorded with the restore, in its transaction; a refusal or failure is recorded here.
        BackupSummary summary;
        try
        {
            await using var stream = file.OpenReadStream();
            summary = await backups.RestoreAsync(stream, passphrase, cancellationToken);
        }
        catch (BackupException ex)
        {
            return await RefuseAsync(AuditActions.BackupRestore, ex, audit, db, backups, loggers, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await audit.RecordAsync(AuditActions.BackupRestore, Target, "Failed: unexpected error (see the server log); nothing was restored", AuditOutcome.Failure, cancellationToken: CancellationToken.None);
            }
            catch (Exception auditError) when (auditError is not OperationCanceledException)
            {
                // The metadata store may be what failed: the error itself is logged as the request fails.
            }

            throw;
        }

        return TypedResults.Ok(new RestoredDto(summary.CreatedAt, summary.Schema, summary.ServerVersion, summary.Provider, summary.Rows, summary.Tables));
    }

    /// <summary>
    /// Records the refusal and returns its problem. A busy store's refusal is recorded best effort: recording needs the
    /// lock that was busy, so it waits only <see cref="MetadataBackups.RefusalAuditTimeout"/>, then is logged instead.
    /// </summary>
    private static async Task<IResult> RefuseAsync(
        string action,
        BackupException ex,
        IAuditLog audit,
        MetadataDbContext db,
        MetadataBackups backups,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var details = $"Refused: {Reason(ex.Error)}";
        if (ex.Error is not BackupError.Busy)
        {
            await audit.RecordAsync(action, Target, details, AuditOutcome.Failure, cancellationToken: cancellationToken);
            return Problem(ex);
        }

        var timeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(Math.Max(1, (int)Math.Ceiling(backups.RefusalAuditTimeout.TotalSeconds)));
        try
        {
            await audit.RecordAsync(action, Target, details, AuditOutcome.Failure, cancellationToken: cancellationToken);
        }
        catch (Exception auditError) when (MetadataBackup.IsBusy(auditError) || IsTimeout(auditError))
        {
            db.ChangeTracker.Clear();
            LogRefusalNotAudited(loggers.CreateLogger(typeof(BackupEndpoints)), action, auditError);
        }
        finally
        {
            db.Database.SetCommandTimeout(timeout);
        }

        return Problem(ex);
    }

    /// <summary>
    /// The capped wait ran out without a busy error (PostgreSQL's command timeout: a provider exception around a
    /// <see cref="TimeoutException"/>).
    /// </summary>
    private static bool IsTimeout(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(LogLevel.Warning, "Couldn't audit a {Action} refused as busy: the metadata store is still busy")]
    private static partial void LogRefusalNotAudited(ILogger logger, string action, Exception exception);

    private static IResult Problem(BackupException ex) => TypedResults.Problem(
        statusCode: ex.Error is BackupError.NewerSchema or BackupError.NewerFormat or BackupError.OlderSchema or BackupError.Busy or BackupError.TooLarge
            ? StatusCodes.Status409Conflict
            : StatusCodes.Status400BadRequest,
        title: ex.Message,
        extensions: new Dictionary<string, object?> { ["code"] = Code(ex.Error) });

    private static IResult Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private static string Code(BackupError error) => error switch
    {
        BackupError.NotAnArchive => "not_a_backup",
        BackupError.WrongPassphrase => "wrong_passphrase",
        BackupError.Damaged => "damaged",
        BackupError.NewerFormat => "newer_format",
        BackupError.NewerSchema => "newer_schema",
        BackupError.OlderSchema => "older_schema",
        BackupError.Invalid => "invalid",
        BackupError.NoAdmin => "no_admin",
        BackupError.TooLarge => "too_large",
        BackupError.Busy => "busy",
        _ => "invalid",
    };

    private static string Reason(BackupError error) => error switch
    {
        BackupError.NotAnArchive => "not a backup",
        BackupError.WrongPassphrase => "wrong passphrase or changed backup",
        BackupError.Damaged => "damaged backup",
        BackupError.NewerFormat => "newer backup format",
        BackupError.NewerSchema => "newer metadata schema",
        BackupError.OlderSchema => "metadata schema too old to restore",
        BackupError.Invalid => "rows don't fit the metadata store",
        BackupError.NoAdmin => "no enabled Admin",
        BackupError.TooLarge => "too large",
        BackupError.Busy => "busy (another restore, or a database lock)",
        _ => "invalid",
    };

    public sealed record CreateBackupRequest(string? Passphrase);

    /// <param name="IntervalSeconds">Time between scheduled backups.</param>
    /// <param name="MaxAgeSeconds">0: kept by count only.</param>
    public sealed record ScheduleDto(bool Enabled, string Directory, int IntervalSeconds, int Retain, int MaxAgeSeconds);

    /// <param name="LastRun">This node's last scheduled backup since it started (in scaled mode the leader writes them).</param>
    /// <param name="NextRunAt">When the next scheduled backup is due (null when off).</param>
    /// <param name="Files">Scheduled backups in the folder, newest first.</param>
    /// <param name="FilesError">Why the folder couldn't be read.</param>
    public sealed record BackupStatusDto(
        ScheduleDto Schedule, BackupRun? LastRun, DateTimeOffset? LastSuccessAt, DateTimeOffset? NextRunAt, IReadOnlyList<BackupFile> Files, string? FilesError);

    public sealed record RestoredDto(
        DateTimeOffset CreatedAt, string Schema, string? ServerVersion, string Provider, int Rows, IReadOnlyList<TableCopy> Tables);
}
