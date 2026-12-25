using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using TellTail.Core.Templates;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Rollups;

namespace TellTail.Server;

/// <summary>
/// <c>Templates:*</c>: applying a template directory (the layout <c>telltail templates export --dir</c> writes, bundles,
/// or both) when the server starts, so an environment's signals, dashboards, channels, alert rules, rollups and reports
/// come from files. Unless <see cref="CreateOnly"/>, the directory manages the rollups it declares: those it no longer
/// declares are deleted (<see cref="TemplateImportOptions.Manage"/>).
/// </summary>
public sealed class TemplateOptions
{
    public const string SectionName = "Templates";

    /// <summary>The directory of template files (<c>*.json</c>, any depth); relative paths are from the install folder.</summary>
    public string? Directory { get; set; }

    /// <summary>Import <see cref="Directory"/> at startup (every node; imports run one at a time and are idempotent).</summary>
    public bool ApplyOnStartup { get; set; }

    /// <summary>Only create what is missing: objects that exist (by name) are left as they are, edits in the UI kept.</summary>
    public bool CreateOnly { get; set; }

    /// <summary>A startup apply that fails (unreadable files, invalid objects) stops the server; off: it is logged and skipped.</summary>
    public bool Strict { get; set; }
}

/// <summary>
/// Runs template imports one at a time: in this process, and in scaled mode across nodes (a Postgres advisory lock held
/// with the import's transaction), so two imports can't both create the same object.
/// </summary>
public sealed class TemplateGate
{
    internal const long LockKey = 0x5454_4C45_4144_0005;

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Holds the gate and the import's transaction until disposed (rolled back if not committed).</summary>
    public async Task<Held> EnterAsync(MetadataDbContext db, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        IDbContextTransaction? transaction = null;
        try
        {
            transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            // Waits as long as another node's import takes (as Cluster's startup lock does), not the command timeout.
            await db.Database.WaitForTransactionLockAsync(LockKey, cancellationToken);

            return new Held(this, transaction);
        }
        catch
        {
            try
            {
                if (transaction is not null)
                {
                    await transaction.DisposeAsync();
                }
            }
            finally
            {
                _lock.Release();
            }

            throw;
        }
    }

    public sealed class Held(TemplateGate gate, IDbContextTransaction transaction) : IAsyncDisposable
    {
        public IDbContextTransaction Transaction { get; } = transaction;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Transaction.DisposeAsync();
            }
            finally
            {
                gate._lock.Release();
            }
        }
    }
}

/// <summary>
/// Applies <see cref="TemplateOptions.Directory"/> once as the server starts (<see cref="TemplateOptions.ApplyOnStartup"/>),
/// as the system (audit actor <c>templates</c>), before the server takes requests. All or nothing, like any import; the
/// outcome is logged. A failure stops the server only with <see cref="TemplateOptions.Strict"/>.
/// </summary>
public sealed partial class TemplateStartup(
    IServiceScopeFactory scopes, IOptions<TemplateOptions> options, IHostEnvironment environment, ILogger<TemplateStartup> logger) : IHostedService
{
    /// <summary>The audit actor of a startup apply.</summary>
    public static readonly AuditActor Actor = AuditActor.System("templates");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.ApplyOnStartup)
        {
            return;
        }

        string? failure;
        try
        {
            failure = await ApplyAsync(settings, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogFailed(logger, ex);
            failure = $"Failed: {ex.GetType().Name}";
        }

        if (failure is null)
        {
            return;
        }

        await RecordFailureAsync(settings, failure, cancellationToken);
        if (settings.Strict)
        {
            throw new InvalidOperationException($"Templates: applying {settings.Directory} failed ({failure}), and Templates:Strict is on. See the log for why.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Null if it applied (or nothing changed), else what failed.</summary>
    private async Task<string?> ApplyAsync(TemplateOptions settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Directory))
        {
            LogNoDirectory(logger);
            return "Templates:Directory isn't set";
        }

        var directory = Path.GetFullPath(settings.Directory, environment.ContentRootPath);
        var errors = new List<TemplateError>();
        var bundle = TemplateDocuments.ReadDirectory(directory, errors);
        if (bundle is null)
        {
            foreach (var error in errors)
            {
                LogInvalidFile(logger, error.ToString());
            }

            return $"{errors.Count} problem(s) in the template files";
        }

        await using var scope = scopes.CreateAsyncScope();

        // A directory with no templates at all is more likely a mount gone missing than every rollup undeclared on purpose:
        // the rollups it manages are kept (said only when there are some).
        var manage = bundle.Count > 0;
        if (!manage && !settings.CreateOnly && await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Rollups
                .AnyAsync(r => r.ManagedBy == RollupDefinition.ManagedByTemplates, cancellationToken))
        {
            LogEmpty(logger, directory);
        }

        var service = scope.ServiceProvider.GetRequiredService<TemplateService>();
        var result = await service.ImportAsync(
            bundle,
            new TemplateImportOptions(CreateOnly: settings.CreateOnly, Actor: Actor, Source: directory, Manage: manage, OwnersFromTemplate: true),
            cancellationToken);
        if (!result.Valid)
        {
            foreach (var item in result.Items.Where(i => i.Errors.Count > 0))
            {
                LogInvalidObject(logger, item.Kind, item.Name, string.Join(" ", item.Errors.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}")));
            }

            // Nothing was deleted: the counts are what it would have done.
            return TemplateService.Describe(result.Summary with { Delete = 0 });
        }

        foreach (var item in result.Items.Where(i => i.Warnings.Count > 0 && i.Action != "skip"))
        {
            LogWarning(logger, item.Kind, item.Name, string.Join(" ", item.Warnings));
        }

        foreach (var item in result.Items.Where(i => i.Action == "delete"))
        {
            LogDeleted(logger, item.Kind, item.Name);
        }

        LogApplied(logger, directory, TemplateService.Describe(result.Summary));
        return null;
    }

    private async Task RecordFailureAsync(TemplateOptions settings, string failure, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IAuditLog>().RecordAsync(
                AuditActions.TemplateImport,
                new AuditTarget(AuditTargets.Templates, null, settings.Directory),
                $"Not applied at startup: {failure}",
                AuditOutcome.Failure,
                Actor,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(logger, ex);
        }
    }

    [LoggerMessage(LogLevel.Information, "Templates applied from {Directory}: {Summary}")]
    private static partial void LogApplied(ILogger logger, string directory, string summary);

    [LoggerMessage(LogLevel.Warning, "Templates: {Directory} holds no templates; the rollups it managed are kept (to delete them, delete them in the UI or API)")]
    private static partial void LogEmpty(ILogger logger, string directory);

    [LoggerMessage(LogLevel.Information, "Template {Kind} \"{Name}\" deleted: the directory no longer declares it")]
    private static partial void LogDeleted(ILogger logger, string kind, string name);

    [LoggerMessage(LogLevel.Warning, "Template {Kind} \"{Name}\": {Warning}")]
    private static partial void LogWarning(ILogger logger, string kind, string name, string warning);

    [LoggerMessage(LogLevel.Error, "Templates not applied: {Error}")]
    private static partial void LogInvalidFile(ILogger logger, string error);

    [LoggerMessage(LogLevel.Error, "Templates not applied: {Kind} \"{Name}\" is invalid: {Errors}")]
    private static partial void LogInvalidObject(ILogger logger, string kind, string name, string errors);

    [LoggerMessage(LogLevel.Error, "Templates not applied: Templates:ApplyOnStartup is on but Templates:Directory isn't set")]
    private static partial void LogNoDirectory(ILogger logger);

    [LoggerMessage(LogLevel.Error, "Templates not applied: the import failed")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
