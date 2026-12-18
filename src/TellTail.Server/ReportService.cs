using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Alerts.Email;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Computed;
using TellTail.Data.Dashboards;
using TellTail.Data.LookupTables;
using TellTail.Data.Reports;
using TellTail.Data.Signals;
using TellTail.Query;
using TellTail.Reports;

namespace TellTail.Server;

/// <summary>A report as submitted for create or update (see <see cref="Report"/>); every field is checked as a whole.</summary>
/// <param name="Kind"><c>dashboard</c> or <c>query</c>.</param>
/// <param name="Variables">A dashboard report's variable values by name (an empty list: All); left out: the dashboard's starting values.</param>
/// <param name="Query">A query report's TQL; empty: every event.</param>
/// <param name="Signals">A query report's signal ids.</param>
/// <param name="Format"><c>pdf</c> or <c>png</c> (dashboard), <c>csv</c> (query).</param>
/// <param name="Cron">A five-field cron expression; or <paramref name="IntervalMinutes"/>.</param>
/// <param name="TimeZone">An IANA time zone; default <c>UTC</c>.</param>
/// <param name="TimeRange">See <see cref="ReportTimeRange"/>.</param>
/// <param name="Recipients">Email addresses (commas, semicolons or new lines between them).</param>
/// <param name="Channels">Email channel ids.</param>
/// <param name="Version">On update, the version the edit started from: a save over a newer one is refused (409). Null skips the check.</param>
public sealed record ReportInput(
    string? Title,
    string? Kind,
    int? DashboardId = null,
    IReadOnlyDictionary<string, IReadOnlyList<string?>?>? Variables = null,
    string? Query = null,
    IReadOnlyList<int>? Signals = null,
    string? Format = null,
    string? Cron = null,
    int? IntervalMinutes = null,
    string? TimeZone = null,
    string? TimeRange = null,
    string? Recipients = null,
    IReadOnlyList<int>? Channels = null,
    bool? Enabled = null,
    int? Version = null);

/// <summary>Who saves a report: it then reads as them. Null id: the server itself (sign-in is off).</summary>
public sealed record ReportOwner(string? Id, string? Name)
{
    public static readonly ReportOwner Server = new(null, null);
}

/// <summary>
/// Validates and stores scheduled reports. Saving one makes the saving user its owner (its queries read as them), and
/// a new or changed schedule (or one enabled again) starts from the next slot: slots before the save never run.
/// </summary>
public sealed class ReportService(
    MetadataDbContext db, IOptions<AlertOptions> alerts, IOptions<ReportOptions> options, IOptions<QueryLimitOptions> limits, TimeProvider time)
{
    public static string KindName(ReportKind kind) => kind.ToString().ToLowerInvariant();

    public static string FormatName(ReportFormat format) => format.ToString().ToLowerInvariant();

    public static string? StatusName(ReportRunStatus? status) => status?.ToString().ToLowerInvariant();

    /// <summary>With the dashboard's title, the channels and signals; by title, ignoring case.</summary>
    public async Task<IReadOnlyList<Report>> ListAsync(CancellationToken cancellationToken = default) =>
        [.. (await Reports().AsNoTracking().ToListAsync(cancellationToken)).OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Id)];

    public Task<Report?> GetAsync(int id, CancellationToken cancellationToken = default) =>
        Reports().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    private IQueryable<Report> Reports() =>
        db.Reports.Include(r => r.Dashboard).Include(r => r.Channels).Include(r => r.Signals).AsSplitQuery();

    /// <summary>The new report, or the field errors; <c>Full</c> when the server has <see cref="ReportOptions.MaxReports"/> already.</summary>
    public async Task<(Report? Report, Dictionary<string, string[]>? Errors, bool Full)> CreateAsync(
        ReportInput input, ReportOwner owner, CancellationToken cancellationToken = default)
    {
        await using var locked = ComputedFieldStore.UseComputedFields(input.Query) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        if (await db.Reports.CountAsync(cancellationToken) >= options.Value.MaxReports)
        {
            return (null, null, true);
        }

        var now = time.GetUtcNow();
        var report = new Report { Title = "", TimeRange = "", CreatedAt = now, Version = 1 };
        if (await ApplyAsync(input, report, now, cancellationToken) is { } errors)
        {
            return (null, errors, false);
        }

        (report.OwnerId, report.OwnerName) = (owner.Id, owner.Name);
        report.UpdatedAt = now;
        db.Reports.Add(report);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // What it uses was deleted since it was checked (its foreign key no longer holds): checked again, that is an error.
            db.ChangeTracker.Clear();
            if (await ApplyAsync(input, new Report { Title = "", TimeRange = "" }, now, cancellationToken) is { } gone)
            {
                return (null, gone, false);
            }

            throw;
        }

        if (locked is not null)
        {
            await locked.CommitAsync(cancellationToken);
        }

        return (report, null, false);
    }

    /// <summary>
    /// The report as read for this update (for the audit entry) and as saved, or the field errors; <c>Conflict</c> if it
    /// was saved meanwhile; all null (and no conflict) if it doesn't exist. In the caller's transaction: a new schedule
    /// takes two updates.
    /// </summary>
    public async Task<(Report? Before, Report? Report, Dictionary<string, string[]>? Errors, bool Conflict)> UpdateAsync(
        int id, ReportInput input, ReportOwner owner, CancellationToken cancellationToken = default)
    {
        await using var locked = ComputedFieldStore.UseComputedFields(input.Query) ? await db.LockComputedFieldsAsync(cancellationToken) : null;
        var report = await Reports().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (report is null)
        {
            return (null, null, null, false);
        }

        if (input.Version is { } version && version != report.Version)
        {
            return (null, null, null, true);
        }

        var before = Copy(report);
        var now = time.GetUtcNow();
        if (await ApplyAsync(input, report, now, cancellationToken) is { } errors)
        {
            return (null, null, errors, false);
        }

        (report.OwnerId, report.OwnerName) = (owner.Id, owner.Name);
        report.UpdatedAt = now;
        report.Version++;

        // Where a new schedule starts, unless the scheduler has claimed a later slot since the report was read: moved back
        // from that one, it would be sent again. Compared as it is written, once saving the rest has locked the row.
        var (lastSlot, runningSince) = (db.Entry(report).Property(r => r.LastSlot), db.Entry(report).Property(r => r.RunningSince));
        var start = lastSlot.IsModified ? report.LastSlot : (DateTimeOffset?)null;
        lastSlot.IsModified = runningSince.IsModified = false;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            if (start is { } from)
            {
                await db.Reports.Where(r => r.Id == id).ExecuteUpdateAsync(
                    u => u.SetProperty(r => r.LastSlot, r => r.LastSlot > from ? r.LastSlot : from).SetProperty(r => r.RunningSince, (DateTimeOffset?)null),
                    cancellationToken);
                await db.Entry(report).ReloadAsync(cancellationToken);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return (null, null, null, true);
        }
        catch (DbUpdateException)
        {
            // As when creating one.
            db.ChangeTracker.Clear();
            if (await ApplyAsync(input, new Report { Title = "", TimeRange = "" }, now, cancellationToken) is { } gone)
            {
                return (null, null, gone, false);
            }

            throw;
        }

        if (locked is not null)
        {
            await locked.CommitAsync(cancellationToken);
        }

        return (before, report, null, false);
    }

    /// <summary>False if it doesn't exist.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default) =>
        await db.Reports.Where(r => r.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;

    /// <summary>
    /// A report as it would be saved, not saved (for a preview: recipients and channels aren't needed), or the field
    /// errors.
    /// </summary>
    public async Task<(Report? Report, Dictionary<string, string[]>? Errors)> PreviewAsync(ReportInput input, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var report = new Report { Title = "", TimeRange = "", CreatedAt = now, UpdatedAt = now };
        return await ApplyAsync(input, report, now, cancellationToken, preview: true) is { } errors ? (null, errors) : (report, null);
    }

    /// <summary>A detached copy of what an edit can change, for the audit entry.</summary>
    public static Report Copy(Report report) => new()
    {
        Id = report.Id,
        Title = report.Title,
        Kind = report.Kind,
        DashboardId = report.DashboardId,
        Dashboard = report.Dashboard,
        Variables = report.Variables.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value)),
        Query = report.Query,
        Signals = [.. report.Signals],
        Format = report.Format,
        Cron = report.Cron,
        IntervalMinutes = report.IntervalMinutes,
        TimeZone = report.TimeZone,
        TimeRange = report.TimeRange,
        Recipients = report.Recipients,
        Channels = [.. report.Channels],
        Enabled = report.Enabled,
        OwnerId = report.OwnerId,
        OwnerName = report.OwnerName,
        CreatedAt = report.CreatedAt,
        UpdatedAt = report.UpdatedAt,
        Version = report.Version,
        LastSlot = report.LastSlot,
    };

    /// <summary>
    /// When an enabled report runs next: its next slot after the last one (one already due runs at once); null if this node
    /// can't read its schedule (a time zone it doesn't have).
    /// </summary>
    public static DateTimeOffset? NextRun(Report report, DateTimeOffset now) =>
        report.Enabled && ReportSchedule.Parse(report.Cron, report.IntervalMinutes, report.TimeZone).Schedule is { } schedule ? schedule.Next(report.LastSlot ?? now) : null;

    /// <summary>Copies valid input onto <paramref name="report"/>; returns the errors instead if any field is invalid.</summary>
    private async Task<Dictionary<string, string[]>?> ApplyAsync(
        ReportInput input, Report report, DateTimeOffset now, CancellationToken cancellationToken, bool preview = false)
    {
        var errors = new Dictionary<string, string[]>();
        var title = input.Title?.Trim() ?? "";
        if (title.Length == 0 || title.Length > Report.MaxTitleLength || title.Contains('\0'))
        {
            errors["title"] = [$"Enter a title of 1–{Report.MaxTitleLength} characters."];
        }

        ReportKind? kind = input.Kind?.Trim().ToLowerInvariant() switch
        {
            "dashboard" => ReportKind.Dashboard,
            "query" => ReportKind.Query,
            _ => null,
        };
        if (kind is null)
        {
            errors["kind"] = ["Choose dashboard or query."];
        }

        ReportFormat? format = input.Format?.Trim().ToLowerInvariant() switch
        {
            "pdf" => ReportFormat.Pdf,
            "png" => ReportFormat.Png,
            "csv" => ReportFormat.Csv,
            _ => null,
        };
        if (kind == ReportKind.Dashboard && format is not (ReportFormat.Pdf or ReportFormat.Png))
        {
            errors["format"] = ["A dashboard is sent as pdf or png."];
        }
        else if (kind == ReportKind.Query && format != ReportFormat.Csv)
        {
            errors["format"] = ["A query is sent as csv."];
        }

        Dashboard? dashboard = null;
        var variables = new Dictionary<string, List<string>>();
        if (kind == ReportKind.Dashboard)
        {
            dashboard = input.DashboardId is { } dashboardId ? await db.Dashboards.SingleOrDefaultAsync(d => d.Id == dashboardId, cancellationToken) : null;
            if (dashboard is null)
            {
                errors["dashboardId"] = ["Choose a dashboard."];
            }
            else
            {
                variables = Variables(input.Variables, dashboard, errors);
            }
        }

        string? query = null;
        var signals = new List<Signal>();
        if (kind == ReportKind.Query)
        {
            query = input.Query?.Trim();
            if (query is null)
            {
                errors["query"] = ["Give a query (an empty one: every event)."];
            }
            else if (query.Length > 0 && await QueryErrorAsync(query, cancellationToken) is { } queryError)
            {
                errors["query"] = [queryError];
            }

            var ids = input.Signals?.Distinct().ToList() ?? [];
            if (ids.Count > Signal.MaxSelected)
            {
                errors["signals"] = [$"Choose at most {Signal.MaxSelected} signals."];
            }
            else if (ids.Count > 0)
            {
                signals = await db.Signals.Where(s => ids.Contains(s.Id)).ToListAsync(cancellationToken);
                if (signals.Count != ids.Count)
                {
                    errors["signals"] = ["A signal doesn't exist (deleted meanwhile?)."];
                }
                else if (query is not null && TqlParser.IsMetric(query))
                {
                    errors["signals"] = ["Signals filter events; a metric query can't use them."];
                }
            }
        }

        var (schedule, scheduleErrors) = ReportSchedule.ParseNew(input.Cron, input.IntervalMinutes, input.TimeZone ?? "UTC", now);
        foreach (var (key, value) in scheduleErrors)
        {
            errors[key] = value;
        }

        ReportSchedule.FindZone(input.TimeZone ?? "UTC", out var zone);

        var (range, rangeError) = ReportTimeRange.Parse(input.TimeRange);
        if (rangeError is not null)
        {
            errors["timeRange"] = [rangeError];
        }
        else if (limits.Value.MaxRange is { } maxRange && range!.Longest > maxRange)
        {
            errors["timeRange"] = [$"Queries can cover at most {QueryLimitOptions.Describe(maxRange)} on this server."];
        }

        string? recipients = null;
        if (!string.IsNullOrWhiteSpace(input.Recipients))
        {
            var (addresses, recipientsError) = EmailNotifier.ParseRecipients(input.Recipients);
            recipients = string.Join(", ", addresses);
            if (recipientsError is not null || recipients.Length > Report.MaxRecipientsLength)
            {
                errors["recipients"] = [recipientsError ?? $"Use at most {Report.MaxRecipientsLength} characters."];
            }
        }

        var channelIds = input.Channels?.Distinct().ToList() ?? [];
        var channels = new List<NotificationChannel>();
        if (channelIds.Count > Report.MaxChannels)
        {
            errors["channels"] = [$"Choose at most {Report.MaxChannels} channels."];
        }
        else if (channelIds.Count > 0)
        {
            channels = await db.NotificationChannels.Where(c => channelIds.Contains(c.Id)).ToListAsync(cancellationToken);
            if (channels.Count != channelIds.Count)
            {
                errors["channels"] = ["A channel doesn't exist (deleted meanwhile?)."];
            }
            else if (channels.FirstOrDefault(c => c.Kind != ChannelKind.Email) is { } notEmail)
            {
                errors["channels"] = [$"“{notEmail.Name}” is a {NotificationChannelService.KindName(notEmail.Kind)} channel: reports carry an attachment, so they go to email channels only."];
            }
        }

        if (!preview && recipients is null && channelIds.Count == 0 && !errors.ContainsKey("recipients") && !errors.ContainsKey("channels"))
        {
            errors["recipients"] = ["Enter at least one email address, or choose an email channel."];
        }

        // A disabled one is fine: turning a report off must work once email no longer does.
        if (!preview && (input.Enabled ?? true) && !alerts.Value.Email.IsConfigured)
        {
            errors["recipients"] = ["Email isn't set up on this server: set Alerts:Email:Host and Alerts:Email:From."];
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        // A new schedule (or one enabled again) starts at the next slot: earlier ones don't count.
        var enabled = input.Enabled ?? true;
        var rescheduled = report.Id == 0 || report.Cron != (string.IsNullOrWhiteSpace(input.Cron) ? null : input.Cron.Trim())
            || report.IntervalMinutes != input.IntervalMinutes || report.TimeZone != zone || (enabled && !report.Enabled);

        report.Title = title;
        report.Kind = kind!.Value;
        report.Format = format!.Value;
        report.DashboardId = dashboard?.Id;
        report.Dashboard = dashboard;
        report.Variables = variables;
        report.Query = query;
        report.Signals = signals;
        report.Cron = string.IsNullOrWhiteSpace(input.Cron) ? null : input.Cron.Trim();
        report.IntervalMinutes = input.IntervalMinutes;
        report.TimeZone = zone;
        report.TimeRange = range!.Text;
        report.Recipients = recipients;
        report.Channels = channels;
        report.Enabled = enabled;
        if (rescheduled)
        {
            report.LastSlot = schedule!.Previous(now) ?? now;
            report.RunningSince = null;
            if (report.Id != 0)
            {
                // Written even if they read the same: the scheduler may have claimed a slot of the old schedule since.
                db.Entry(report).Property(r => r.LastSlot).IsModified = true;
                db.Entry(report).Property(r => r.RunningSince).IsModified = true;
            }
        }

        return null;
    }

    /// <summary>Why <paramref name="query"/> can't run (as a search filter, an aggregate or a metric query), or null.</summary>
    private async Task<string?> QueryErrorAsync(string query, CancellationToken cancellationToken)
    {
        if (query.Length > TqlParser.MaxLength)
        {
            return $"Use at most {TqlParser.MaxLength} characters.";
        }

        try
        {
            ParseQuery(query, await db.LoadComputedFieldsAsync(cancellationToken), await db.LoadLookupColumnsAsync([query], cancellationToken));
            return null;
        }
        catch (TqlException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Parses a query report's query as it runs: a metric query, an aggregate (with the lookup tables' columns) or a search filter.</summary>
    /// <exception cref="TqlException">It doesn't parse.</exception>
    public static void ParseQuery(string query, ComputedFields computed, QueryLookups lookups)
    {
        if (TqlParser.IsMetric(query))
        {
            TqlParser.ParseMetric(query);
        }
        else if (TqlParser.IsAggregate(query))
        {
            TqlParser.ParseAggregate(query, computed, lookups: lookups);
        }
        else
        {
            TqlParser.Parse(query, computed: computed);
        }
    }

    /// <summary>The titles of the reports matching <paramref name="where"/> (those that use a dashboard, channel or signal), in order.</summary>
    public static async Task<IReadOnlyList<string>> TitlesAsync(
        MetadataDbContext db, System.Linq.Expressions.Expression<Func<Report, bool>> where, CancellationToken cancellationToken) =>
        [.. (await db.Reports.Where(where).Select(r => r.Title).ToListAsync(cancellationToken)).Order(StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>
    /// Deletes something reports can use (<paramref name="uses"/>) with <paramref name="delete"/>, or returns the 409
    /// naming those that do: also one saved since they were looked for, whose foreign key then refuses the delete
    /// (<paramref name="transaction"/> is then rolled back).
    /// </summary>
    public static async Task<(T? Result, IResult? InUse)> DeleteUnusedAsync<T>(
        MetadataDbContext db, IDbContextTransaction transaction, string what, System.Linq.Expressions.Expression<Func<Report, bool>> uses, Func<Task<T>> delete,
        CancellationToken cancellationToken)
    {
        if (await TitlesAsync(db, uses, cancellationToken) is { Count: > 0 } reports)
        {
            return (default, InUse(what, reports));
        }

        try
        {
            return (await delete(), null);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            await transaction.RollbackAsync(cancellationToken);
            if (await TitlesAsync(db, uses, cancellationToken) is { Count: > 0 } since)
            {
                return (default, InUse(what, since));
            }

            throw;
        }
    }

    /// <summary>The 409 for deleting something reports still use.</summary>
    public static IResult InUse(string what, IReadOnlyList<string> reports) => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: $"Scheduled reports still use this {what}: {string.Join(", ", reports)}. Remove it from them first.");

    /// <summary>
    /// A dashboard report's variable values, keyed by the dashboard's spelling of each name: names it has, values it
    /// takes (a list's own options; one unless multi; an empty list, All, only where offered or for text).
    /// </summary>
    private static Dictionary<string, List<string>> Variables(
        IReadOnlyDictionary<string, IReadOnlyList<string?>?>? input, Dashboard dashboard, Dictionary<string, string[]> errors)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, given) in input ?? new Dictionary<string, IReadOnlyList<string?>?>())
        {
            var key = $"variables.{name}";
            var variable = dashboard.Variables.FirstOrDefault(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (variable is null)
            {
                errors[key] = [$"The dashboard has no variable {name}."];
                continue;
            }

            if (values.ContainsKey(variable.Name))
            {
                errors[key] = [$"{variable.Name} is given twice."];
                continue;
            }

            var list = (given ?? []).Select(v => v ?? "").ToList();
            if (list.Count > QueryVariables.MaxValues || list.Any(v => v.Length > QueryVariables.MaxValueLength || v.Contains('\0')))
            {
                errors[key] = [$"Give at most {QueryVariables.MaxValues} values of at most {QueryVariables.MaxValueLength} characters."];
                continue;
            }

            if (list.Distinct(StringComparer.Ordinal).Count() != list.Count)
            {
                errors[key] = ["Give each value once."];
                continue;
            }

            switch (variable.Kind)
            {
                case VariableKind.Text when list.Count > 1:
                    errors[key] = ["A text variable takes one value."];
                    continue;
                case VariableKind.List or VariableKind.Query when list.Count == 0 && !variable.IncludeAll:
                    errors[key] = [$"{variable.Name} doesn't offer All: choose a value."];
                    continue;
                case VariableKind.List or VariableKind.Query when list.Count > 1 && !variable.Multi:
                    errors[key] = [$"{variable.Name} takes one value."];
                    continue;
                case VariableKind.List when list.FirstOrDefault(v => !variable.Options.Contains(v)) is { } unknown:
                    errors[key] = [$"“{unknown}” isn't one of {variable.Name}'s options."];
                    continue;
            }

            values[variable.Name] = list;
        }

        return values;
    }

    /// <summary>The report's settings in a line, for the audit log: <c>dashboard “Ops” as pdf, cron 0 8 * * * (Europe/Berlin), over 24h, 2 recipients, 1 channel</c>.</summary>
    public static string Summary(Report report)
    {
        var what = report.Kind == ReportKind.Dashboard
            ? $"dashboard “{report.Dashboard?.Title ?? report.DashboardId?.ToString(CultureInfo.InvariantCulture)}”"
            : "query";
        var recipients = report.Recipients is null ? 0 : EmailNotifier.ParseRecipients(report.Recipients).Addresses.Length;
        var parts = new List<string>
        {
            $"{what} as {FormatName(report.Format)}",
            ReportSchedule.Describe(report.Cron, report.IntervalMinutes, report.TimeZone),
            $"over {report.TimeRange}",
        };
        if (recipients > 0)
        {
            parts.Add(recipients == 1 ? "1 recipient" : string.Create(CultureInfo.InvariantCulture, $"{recipients} recipients"));
        }

        if (report.Channels.Count > 0)
        {
            parts.Add(report.Channels.Count == 1 ? "1 channel" : string.Create(CultureInfo.InvariantCulture, $"{report.Channels.Count} channels"));
        }

        if (!report.Enabled)
        {
            parts.Add("disabled");
        }

        return string.Join(", ", parts);
    }
}
