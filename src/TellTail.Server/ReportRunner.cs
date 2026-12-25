using System.Buffers;
using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using TellTail.Alerts;
using TellTail.Alerts.Email;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Alerts;
using TellTail.Data.Dashboards;
using TellTail.Data.LookupTables;
using TellTail.Data.Reports;
using TellTail.Data.Signals;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Reports;
using TellTail.Shipping;

namespace TellTail.Server;

/// <summary>
/// Who a report's queries read as, and through which access policies (#181): its owner (<see cref="Report.OwnerId"/>),
/// through theirs as they are when the run is made, or for a preview the editor. Null <see cref="UserId"/>: the server
/// itself (sign-in is off, so nobody is restricted).
/// </summary>
/// <remarks>
/// Every query a report runs reads through <see cref="Scope"/> (<see cref="StoreReads.EventsFor"/>,
/// <see cref="StoreReads.MetricsFor"/>). What it reads through can be changed without saving the report, by any Editor:
/// <see cref="ReportAccess"/> says who may.
/// </remarks>
public sealed record ReportReader(string? UserId, string? UserName, AccessScope Scope);

/// <summary>A report's attachment.</summary>
public sealed record ReportAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>
/// A report made for one run: the attachment, or why it couldn't be made (<see cref="Error"/>); <see cref="Notes"/> say
/// what it left out (panels that failed, rows cut).
/// </summary>
public sealed record ReportBuild(ReportAttachment? Attachment, string? Error, IReadOnlyList<string> Notes, DateTimeOffset From, DateTimeOffset To, DateTimeOffset At);

/// <summary>How sending a report ended (<see cref="Report.LastStatus"/>, <see cref="Report.LastError"/>).</summary>
/// <param name="ScopeKey">What it read through (<see cref="Report.LastScopeKey"/>); null when the error holds nothing it read.</param>
public sealed record ReportOutcome(ReportRunStatus Status, string? Error, DateTimeOffset At, string? ScopeKey = null)
{
    /// <summary>What a caller is told instead of an error that may hold what an access policy keeps from them.</summary>
    public const string HiddenError = "What went wrong or was left out isn't shown: this run read through other access policies than yours. Ask someone no policy restricts.";

    /// <summary>The error as <paramref name="caller"/> may see it: whole when the run read all they may, and nothing else.</summary>
    public string? ErrorFor(AccessScope caller) =>
        Error is null || ScopeKey is null || !caller.IsRestricted || ScopeKey == AlertScopes.KeyOf(caller) ? Error : HiddenError;
}

/// <summary>
/// The scheduler's claim on a slot: the run holds it while the report still has this <see cref="Report.LastSlot"/> and
/// <see cref="Report.RunningSince"/>. Rescheduling the report ends it.
/// </summary>
public sealed record ReportClaim(DateTimeOffset Slot, DateTimeOffset Since);

/// <summary>Sends report email: through <c>Alerts:Email:*</c> (<see cref="EmailNotifier"/>); tests swap it.</summary>
public interface IReportMailer
{
    /// <summary>The sender, or why this server can't send email.</summary>
    (MailboxAddress? From, string? Error) Sender();

    /// <summary>Sends one message (with retries); <paramref name="destination"/> names it in the log.</summary>
    Task<DeliveryResult> SendAsync(MimeMessage message, string destination, CancellationToken cancellationToken);
}

/// <summary>The <see cref="IReportMailer"/> that sends through the alert email settings.</summary>
public sealed class EmailReportMailer(EmailNotifier email) : IReportMailer
{
    public (MailboxAddress? From, string? Error) Sender() => email.Sender();

    public Task<DeliveryResult> SendAsync(MimeMessage message, string destination, CancellationToken cancellationToken) =>
        email.SendMessageAsync(message, destination, cancellationToken);
}

/// <summary>
/// Makes and sends scheduled reports. A dashboard report runs the dashboard's panels (at most
/// <see cref="ReportOptions.PanelConcurrency"/> at once, each under <c>Query:Timeout</c>, with its variables resolved as
/// the dashboard resolves them) over the report's range and draws them (<see cref="DashboardRenderer"/>); a panel that
/// fails shows why and is noted. A query report runs its query (an aggregate or metric query as <c>POST /api/query</c>
/// runs it, a search as the CSV export does) into CSV, at most <see cref="ReportOptions.MaxRows"/> rows. Attachments are
/// at most <see cref="ReportOptions.MaxAttachmentBytes"/>: a CSV is cut to the rows that fit, a PDF or PNG over it
/// fails. One email goes to the report's own recipients and one to each channel (an address already sent to isn't sent
/// to again).
/// </summary>
public sealed partial class ReportRunner(
    IServiceScopeFactory scopes,
    StoreReads reads,
    IReportMailer mailer,
    MetadataRestoreGate restores,
    IOptions<ReportOptions> options,
    IOptions<AlertOptions> alerts,
    IOptions<QueryLimitOptions> limits,
    IOptions<AuthOptions> auth,
    TimeProvider time,
    ILogger<ReportRunner> logger)
{
    /// <summary>Most values a query variable offers (the dashboard's <c>DashboardVariable.MaxOptions</c>).</summary>
    private const int MaxVariableOptions = DashboardVariable.MaxOptions;

    /// <summary>Rows a dashboard panel reads (the web app's aggregate row limit).</summary>
    private const int PanelRows = 10_000;

    /// <summary>Events a search's CSV reads at first, and then at most, at once (see <see cref="EventsCsvAsync"/>).</summary>
    private const int FirstEventsPage = 50;

    private const int EventsPage = 1000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Who <paramref name="report"/> reads as (through <paramref name="access"/>, its owner's scope as read with it), or why
    /// it can't run: its owner must still exist, be enabled and be allowed to send reports, an Editor (whoever saves it
    /// becomes its owner).
    /// </summary>
    private async Task<(ReportReader? Reader, string? Error)> ReaderAsync(Report report, AccessScope? access, CancellationToken cancellationToken)
    {
        if (report.OwnerId is null)
        {
            return auth.Value.Enabled
                ? (null, "It has no owner to read as (it was saved while sign-in was off, or applied from a template without one): save it to make yourself its owner.")
                : (new ReportReader(null, null, AccessScope.Unrestricted), null);
        }

        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<TellTailUser>>();
        var user = await users.FindByIdAsync(report.OwnerId);
        cancellationToken.ThrowIfCancellationRequested();
        var name = report.OwnerName ?? "its owner";
        if (user is null)
        {
            return (null, $"It reads as {name}, who no longer exists: save it to make yourself its owner.");
        }

        if (user.Disabled)
        {
            return (null, $"It reads as {user.UserName}, who is disabled: save it to make yourself its owner.");
        }

        if (!(await users.GetRolesAsync(user)).Intersect(Role.AtLeast(Role.Editor)).Any())
        {
            return (null, $"It reads as {user.UserName}, who is no longer an Editor: save it to make yourself its owner.");
        }

        return access is null
            ? (null, $"It reads as {user.UserName}, whose access changed while it was being made: send it again.")
            : (new ReportReader(user.Id, user.UserName, access), null);
    }

    /// <summary>
    /// Makes the report for a run at <paramref name="at"/> (its slot; now when sent by hand or previewed): its range ends
    /// there. Errors (an invalid query, a dashboard too large to draw) are in the result; cancellation is thrown.
    /// </summary>
    public async Task<ReportBuild> BuildAsync(Report report, ReportReader reader, DateTimeOffset at, CancellationToken cancellationToken)
    {
        var zone = ReportSchedule.FindZone(report.TimeZone, out _) ?? TimeZoneInfo.Utc;
        var (range, rangeError) = ReportTimeRange.Parse(report.TimeRange);
        if (range is null)
        {
            return new ReportBuild(null, rangeError, [], at, at, at);
        }

        var (from, to) = range.Resolve(at, zone);
        var notes = new List<string>();
        if (limits.Value.MaxRange is { } max && range.Longest <= max && to - from > max)
        {
            // The day the clocks go back is 25 hours long.
            from = to - max;
            notes.Add($"The time range is an hour longer than usual (the clocks went back) and is cut to its last {QueryLimitOptions.Describe(max)} (Query:MaxRange).");
        }

        try
        {
            var attachment = report.Kind == ReportKind.Dashboard
                ? await DashboardAsync(report, reader, zone, from, to, at, notes, cancellationToken)
                : await QueryAsync(report, reader, zone, from, to, at, notes, cancellationToken);
            return new ReportBuild(attachment, null, notes, from, to, at);
        }
        catch (ReportFailedException ex)
        {
            return new ReportBuild(null, ex.Message, notes, from, to, at);
        }
        catch (ReportTooLargeException ex)
        {
            return new ReportBuild(null, ex.Message, notes, from, to, at);
        }
    }

    /// <summary>
    /// One run of the saved report <paramref name="id"/> at <paramref name="at"/> (its slot, or for one sent by hand its
    /// <see cref="Report.SendingSince"/>), within
    /// <see cref="ReportOptions.RunTimeout"/>: made as its owner, then sent as it is saved when sending starts. One saved
    /// meanwhile is made again as it now is, so an edit never sends what it replaced (nor to whom); one deleted meanwhile,
    /// or restored over, isn't sent, nor (for a scheduled run, <paramref name="claim"/>) one disabled or rescheduled: the
    /// result is then null. <paramref name="stopping"/> stops making it (thrown), not sending it; any other failure is in
    /// the outcome, which isn't saved yet (<see cref="SaveAsync"/>).
    /// </summary>
    public async Task<ReportOutcome?> RunAsync(int id, DateTimeOffset at, ReportClaim? claim, long readIn, CancellationToken stopping)
    {
        using var timeout = new CancellationTokenSource(options.Value.RunTimeout, time);
        using var making = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeout.Token);
        try
        {
            while (true)
            {
                if (await LoadAsync(id, at, claim, readIn, making.Token) is not { Report: var report, Access: var access })
                {
                    return null;
                }

                var (reader, readerError) = await ReaderAsync(report, access, making.Token);
                var build = reader is null ? new ReportBuild(null, readerError, [], at, at, at) : await BuildAsync(report, reader, at, making.Token);

                // The last read before it is sent, of everything that can stop it: making it takes a while, and it may have
                // been changed, or its owner disabled, demoted or put under other access policies, meanwhile.
                if (await LoadAsync(id, at, claim, readIn, making.Token) is not var (current, ownerMay, accessNow))
                {
                    return null;
                }

                // Other policies: it is made again, as what they let its owner read now.
                var sameAccess = reader is null || !ownerMay || (accessNow is not null && AlertScopes.KeyOf(accessNow) == AlertScopes.KeyOf(reader.Scope));
                if (current.Version == report.Version && sameAccess)
                {
                    if (reader is not null && !ownerMay)
                    {
                        var (_, error) = await ReaderAsync(current, accessNow, making.Token);
                        build = new ReportBuild(null, error ?? "Its owner lost access while it was being made.", [], at, at, at);
                    }

                    making.Token.ThrowIfCancellationRequested();
                    return await DeliverAsync(current, build, timeout.Token) with { ScopeKey = reader is null ? null : AlertScopes.KeyOf(reader.Scope) ?? Report.Everything };
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return new ReportOutcome(ReportRunStatus.Failed, TookTooLong(), time.GetUtcNow());
        }
        catch (Exception ex)
        {
            LogRunFailed(ex, id);
            return new ReportOutcome(ReportRunStatus.Failed, "It failed on the server (see its log).", time.GetUtcNow());
        }
    }

    /// <summary>
    /// The report as it is saved now; null if it was deleted, the metadata was restored since <paramref name="readIn"/>, or
    /// <paramref name="claim"/> no longer holds (it was disabled or rescheduled); for one sent by hand, if it isn't marked
    /// as being sent since <paramref name="at"/> any more: another node restored the metadata, where the same id and
    /// version can be another report (<paramref name="readIn"/> tells of restores on this node only). <c>OwnerMay</c>: whether its owner (if it
    /// has one) is there, enabled and an Editor, as <see cref="ReaderAsync"/> asks. <c>Access</c>: what its owner may read
    /// (<see cref="AccessScope"/>); null when they are gone, disabled or without a role, or it has none while sign-in is on.
    /// </summary>
    private async Task<(Report Report, bool OwnerMay, AccessScope? Access)?> LoadAsync(int id, DateTimeOffset at, ReportClaim? claim, long readIn, CancellationToken cancellationToken)
    {
        using var hold = await restores.TryEnterAsync(readIn, cancellationToken);
        if (hold is null)
        {
            return null;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var reports = db.Reports.AsNoTracking().Where(r => r.Id == id);
        reports = claim is var (slot, since)
            ? reports.Where(r => r.Enabled && r.LastSlot == slot && r.RunningSince == since)
            : reports.Where(r => r.SendingSince == at);

        // One query, not split ones: an edit saved between those would mix its recipients with the version before it, and one
        // between the report and its owner would go unseen.
        // The owner's access policies take queries of their own, as of the same moment: a snapshot (on SQLite a deferred
        // transaction, which only reads: the default one would wait for, and hold back, every writer).
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        await using var snapshot = connection is SqliteConnection sqlite
            ? sqlite.BeginTransaction(deferred: true)
            : await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await db.Database.UseTransactionAsync(snapshot, cancellationToken);
        var editors = Role.AtLeast(Role.Editor).Select(Role.Id).ToArray();
        var found = await reports.Include(r => r.Dashboard).Include(r => r.Channels).Include(r => r.Signals).AsSingleQuery()
            .Select(r => new
            {
                Report = r,
                OwnerMay = r.OwnerId == null
                    || db.Users.Any(u => u.Id == r.OwnerId && !u.Disabled && db.UserRoles.Any(ur => ur.UserId == u.Id && editors.Contains(ur.RoleId))),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (found is null)
        {
            return null;
        }

        var access = !auth.Value.Enabled ? AccessScope.Unrestricted
            : found.Report.OwnerId is { } owner
                ? await scope.ServiceProvider.GetRequiredService<AccessPolicyService>().ScopeForStoredUserAsync(owner, cancellationToken: cancellationToken)
                : null;
        return (found.Report, found.OwnerMay, access);
    }

    /// <summary>
    /// Emails a report that was made: one message to its recipients, one to each email channel (in name order), each
    /// without the addresses an earlier one was, or may have been, delivered to (whatever the name written with them).
    /// Failures, and running out of time, are in the outcome, never thrown.
    /// </summary>
    private async Task<ReportOutcome> DeliverAsync(Report report, ReportBuild build, CancellationToken cancellationToken)
    {
        if (build.Attachment is not { } attachment)
        {
            return new ReportOutcome(ReportRunStatus.Failed, Clip(build.Error ?? "The report couldn't be made."), time.GetUtcNow());
        }

        var (from, senderError) = mailer.Sender();
        if (from is null)
        {
            return new ReportOutcome(ReportRunStatus.Failed, Clip(senderError), time.GetUtcNow());
        }

        var destinations = new List<(string Name, string[] Addresses)>();
        var problems = new List<string>();
        if (!string.IsNullOrWhiteSpace(report.Recipients))
        {
            var (addresses, invalid) = EmailNotifier.ParseRecipients(report.Recipients);
            if (invalid is null)
            {
                destinations.Add(("recipients", addresses));
            }
            else
            {
                problems.Add($"Recipients: {invalid}");
            }
        }

        foreach (var channel in report.Channels.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id))
        {
            if (channel.Kind != ChannelKind.Email)
            {
                problems.Add($"Channel “{channel.Name}” isn't an email channel any more.");
                continue;
            }

            var (addresses, invalid) = EmailNotifier.ParseRecipients(channel.Recipients);
            if (invalid is not null)
            {
                problems.Add($"Channel “{channel.Name}”: {invalid}");
                continue;
            }

            destinations.Add(($"channel “{channel.Name}”", addresses));
        }

        if (destinations.Count == 0 && problems.Count == 0)
        {
            problems.Add("It has no one to go to: add a recipient or an email channel.");
        }

        var delivered = 0;
        var reached = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, addresses) in destinations)
        {
            var to = addresses.Select(MailboxAddress.Parse).DistinctBy(a => a.Address, StringComparer.OrdinalIgnoreCase).Where(a => !reached.Contains(a.Address)).ToList();
            if (to.Count == 0)
            {
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                problems.Add($"{Capitalized(name)}: not sent. {TookTooLong()}");
                continue;
            }

            string? error;
            try
            {
                var result = await mailer.SendAsync(Compose(report, build, attachment, from, to), $"report “{report.Title}” to {name}", cancellationToken);
                error = result.Delivered ? null : result.Error;
                if (result.Unanswered)
                {
                    // It may have arrived: a later destination doesn't send it to them again either.
                    reached.UnionWith(to.Select(a => a.Address));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                problems.Add($"{Capitalized(name)}: {TookTooLong()} It may have reached them.");
                continue;
            }
            catch (Exception ex)
            {
                LogRunFailed(ex, report.Id);
                error = "sending it failed on the server (see its log).";
            }

            if (error is null)
            {
                delivered++;
                reached.UnionWith(to.Select(a => a.Address));
            }
            else
            {
                problems.Add($"{Capitalized(name)}: {error}");
            }
        }

        var status = problems.Count == 0 ? ReportRunStatus.Sent : delivered > 0 ? ReportRunStatus.Partial : ReportRunStatus.Failed;
        if (status != ReportRunStatus.Sent)
        {
            LogNotDelivered(report.Title, string.Join(" ", problems));
        }

        var errors = problems.Concat(build.Notes).ToList();
        return new ReportOutcome(status, errors.Count == 0 ? null : Clip(string.Join(" ", errors)), time.GetUtcNow());

        static string Capitalized(string text) => char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>
    /// Records how a run ended on the report: when it ran, its status and error, and that it no longer runs (for a
    /// scheduled run if <paramref name="claim"/>, for one sent by hand if <paramref name="sending"/>, is still the one it
    /// has). An outcome saved after a later run's doesn't replace it. Not saved if the metadata was restored since
    /// <paramref name="readIn"/>; failures are logged, not thrown.
    /// </summary>
    public async Task SaveAsync(int id, ReportOutcome outcome, long readIn, ReportClaim? claim, DateTimeOffset? sending = null)
    {
        try
        {
            using var hold = await restores.TryEnterAsync(readIn, CancellationToken.None);
            if (hold is null)
            {
                return;
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var error = outcome.Error is null ? null : Clip(outcome.Error);
            var since = claim?.Since;
            while (await db.Reports.Where(r => r.Id == id).Select(r => new { r.LastRunAt }).SingleOrDefaultAsync(CancellationToken.None) is { } read)
            {
                var last = read.LastRunAt;
                var latest = !(last > outcome.At);
                if (await db.Reports.Where(r => r.Id == id && r.LastRunAt == last).ExecuteUpdateAsync(
                    u =>
                    {
                        u.SetProperty(r => r.RunningSince, r => r.RunningSince == since ? null : r.RunningSince)
                            .SetProperty(r => r.SendingSince, r => r.SendingSince == sending ? null : r.SendingSince);
                        if (latest)
                        {
                            u.SetProperty(r => r.LastRunAt, outcome.At).SetProperty(r => r.LastStatus, outcome.Status)
                                .SetProperty(r => r.LastError, error).SetProperty(r => r.LastScopeKey, outcome.ScopeKey);
                        }
                    },
                    CancellationToken.None) == 1)
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            LogSaveFailed(ex, id);
        }
    }

    /// <summary>
    /// Makes and sends a report now, reading as its owner (Send now); the outcome is saved. Whoever asked going away
    /// doesn't stop it: only <see cref="ReportOptions.RunTimeout"/> does, so what was sent is always recorded. Null if it
    /// is being sent by hand already (on any node): whoever lost the answer to their first try and tries again doesn't
    /// send it twice.
    /// </summary>
    public async Task<ReportOutcome?> SendNowAsync(int id, long readIn)
    {
        var at = time.GetUtcNow();
        if (!await StartSendingAsync(id, at, readIn))
        {
            return null;
        }

        var outcome = await RunAsync(id, at, claim: null, readIn, CancellationToken.None)
            ?? new ReportOutcome(ReportRunStatus.Failed, "It was deleted (or the metadata restored) while it was being made, so it wasn't sent.", time.GetUtcNow());
        await SaveAsync(id, outcome, readIn, claim: null, sending: at);
        return outcome;
    }

    /// <summary>
    /// Whether a run that started at <paramref name="since"/> (<see cref="Report.RunningSince"/>,
    /// <see cref="Report.SendingSince"/>) can still be going on at <paramref name="now"/>; one that can't was cut off, as
    /// its node stopped.
    /// </summary>
    public bool IsGoing(DateTimeOffset? since, DateTimeOffset now) => since is { } at && now - at <= options.Value.RunTimeout + ReportScheduler.InterruptedAfter;

    /// <summary>
    /// How the report's latest run ended; null before the first. One whose node stopped mid-way never said: its mark
    /// (<see cref="Report.RunningSince"/>, <see cref="Report.SendingSince"/>) outlived it, so it failed, unless another
    /// run ended since. The scheduler records that for a scheduled one (<see cref="ReportScheduler"/>), but may be off.
    /// </summary>
    public ReportOutcome? LatestRun(Report report, DateTimeOffset now)
    {
        var sending = report.SendingSince is { } s && !IsGoing(s, now) ? s : (DateTimeOffset?)null;
        var running = report.RunningSince is { } r && !IsGoing(r, now) ? r : (DateTimeOffset?)null;
        var (cutOff, what) = running is null || sending > running ? (sending, "sending it (Send now)") : (running, "running it");
        return cutOff is { } since && !(report.LastRunAt > since)
            ? new ReportOutcome(ReportRunStatus.Failed, $"The node {what} stopped before it finished, so it may not have been sent.", since)
            : report is { LastStatus: { } status, LastRunAt: { } at } ? new ReportOutcome(status, report.LastError, at, report.LastScopeKey) : null;
    }

    /// <summary>
    /// Marks the report as being sent by hand, in one conditional update; false if it already is. A report that is gone
    /// (or metadata restored) counts as marked: the run then finds that out.
    /// </summary>
    private async Task<bool> StartSendingAsync(int id, DateTimeOffset at, long readIn)
    {
        using var hold = await restores.TryEnterAsync(readIn, CancellationToken.None);
        if (hold is null)
        {
            return true;
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var read = await db.Reports.Where(r => r.Id == id).Select(r => new { r.SendingSince }).SingleOrDefaultAsync(CancellationToken.None);
        if (read is null)
        {
            return true;
        }

        var last = read.SendingSince;
        return !IsGoing(last, at)
            && await db.Reports.Where(r => r.Id == id && r.SendingSince == last).ExecuteUpdateAsync(u => u.SetProperty(r => r.SendingSince, at), CancellationToken.None) == 1;
    }

    /// <summary>The error of a run stopped at <see cref="ReportOptions.RunTimeout"/>.</summary>
    public string TookTooLong() =>
        $"It took longer than {QueryLimitOptions.Describe(options.Value.RunTimeout)} (Reports:RunTimeout) and was stopped.";

    /// <summary>The text as <see cref="Report.LastError"/> holds it. A cut never splits a surrogate pair: half of one can't be saved to Postgres.</summary>
    internal static string Clip(string? text)
    {
        const int Kept = Report.MaxErrorLength - 1;
        text ??= "";
        return text.Length <= Report.MaxErrorLength ? text : string.Concat(text.AsSpan(0, char.IsHighSurrogate(text[Kept - 1]) ? Kept - 1 : Kept), "…");
    }

    // ---- Dashboards ----

    private async Task<ReportAttachment> DashboardAsync(
        Report report, ReportReader reader, TimeZoneInfo zone, DateTimeOffset from, DateTimeOffset to, DateTimeOffset at, List<string> notes,
        CancellationToken cancellationToken)
    {
        Dashboard? dashboard;
        await using (var scope = scopes.CreateAsyncScope())
        {
            dashboard = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Dashboards.AsNoTracking()
                .SingleOrDefaultAsync(d => d.Id == report.DashboardId, cancellationToken);
        }

        if (dashboard is null)
        {
            throw new ReportFailedException("Its dashboard no longer exists.");
        }

        // Each variable's value, in order: a query variable's values come from its query run with those before it.
        var values = new List<(DashboardVariable Variable, IReadOnlyList<string>? Value)>();
        foreach (var variable in dashboard.Variables)
        {
            var value = Resolve(variable, report.Variables, null, out var needsOptions);
            if (needsOptions)
            {
                var (options, error) = await VariableOptionsAsync(variable, values, reader, from, to, at, cancellationToken);
                if (error is not null)
                {
                    notes.Add($"The values of {Label(variable)} didn't load ({error}), so it is All.");
                }

                value = Resolve(variable, report.Variables, options, out _);
            }

            values.Add((variable, value));
        }

        var panels = new ReportPanel[dashboard.Panels.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, dashboard.Panels.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Value.PanelConcurrency), CancellationToken = cancellationToken },
            async (i, token) =>
            {
                var panel = dashboard.Panels[i];
                var (result, error) = await AggregateAsync(
                    reader, new QueryEndpoints.QueryRequest(panel.Query, from, to, PanelRows, Variables: ValuesFor(panel.Query, values)), at, token);
                panels[i] = result is null
                    ? new ReportPanel(panel, null, error)
                    : new ReportPanel(panel, new PanelResult(result, from, to, PanelData.HasOrderBy(panel.Query), PanelData.DropsGroups(panel.Query)), null);
            });

        var failed = panels.Where(p => p.Error is not null).ToList();
        if (failed.Count > 0)
        {
            notes.Add(failed.Count == 1
                ? $"Panel “{failed[0].Panel.Title}” failed: {failed[0].Error}"
                : string.Create(CultureInfo.InvariantCulture, $"{failed.Count} panels failed: ") + string.Join("; ", failed.Select(p => $"“{p.Panel.Title}”: {p.Error}")));
        }

        var lines = new List<string> { $"{ReportSchedule.Format(from, zone)} – {ReportSchedule.Format(to, zone)}" };
        if (values.Count > 0)
        {
            lines.Add(string.Join("   ", values.Select(v => $"{Label(v.Variable)}: {Describe(v.Value)}")));
        }

        var document = new ReportDocument(
            dashboard.Title, lines, $"Scheduled report “{report.Title}” · made {ReportSchedule.Format(time.GetUtcNow(), zone)} · TellTail", zone, panels);
        var stamp = Stamp(at, zone);
        var max = options.Value.MaxAttachmentBytes;
        var undrawn = new List<string>();
        void Undrawn(ReportPanel panel, Exception ex)
        {
            LogPanelFailed(ex, panel.Panel.Title, dashboard.Title);
            undrawn.Add(panel.Panel.Title);
        }

        void NoteUndrawn()
        {
            if (undrawn.Count > 0)
            {
                notes.Add($"Couldn't draw {string.Join(", ", undrawn.Select(t => $"“{t}”"))} (see the server's log).");
            }
        }

        if (report.Format == ReportFormat.Png)
        {
            var png = DashboardRenderer.RenderPng(document, Undrawn);
            NoteUndrawn();
            return png.Length > max
                ? throw new ReportFailedException($"The PNG is {QueryTooLargeException.DescribeBytes(png.Length)}, over the {QueryTooLargeException.DescribeBytes(max)} an attachment can be (Reports:MaxAttachmentBytes): send it as a PDF.")
                : new ReportAttachment($"{Slug(report.Title)}-{stamp}.png", "image/png", png);
        }

        var pdf = DashboardRenderer.RenderPdf(document, time.GetUtcNow(), Undrawn);
        NoteUndrawn();
        return pdf.Length > max
            ? throw new ReportFailedException($"The PDF is {QueryTooLargeException.DescribeBytes(pdf.Length)}, over the {QueryTooLargeException.DescribeBytes(max)} an attachment can be (Reports:MaxAttachmentBytes).")
            : new ReportAttachment($"{Slug(report.Title)}-{stamp}.pdf", "application/pdf", pdf);
    }

    private static string Label(DashboardVariable variable) => string.IsNullOrWhiteSpace(variable.Label) ? variable.Name : variable.Label.Trim();

    private static string Describe(IReadOnlyList<string>? value) => value switch
    {
        null => "All",
        { Count: 0 } => "None",
        _ => string.Join(", ", value),
    };

    /// <summary>
    /// What a variable stands for, as the dashboard resolves it (the web app's <c>resolveVariable</c>): the report's
    /// values for it (a list's only among its options; one unless multi; an empty list is All where offered), else its
    /// default, else All where offered (and for text), else its first option. A query variable that needs its first value
    /// sets <paramref name="needsOptions"/> until given <paramref name="options"/> (its query's values).
    /// </summary>
    internal static IReadOnlyList<string>? Resolve(
        DashboardVariable variable, IReadOnlyDictionary<string, List<string>> saved, IReadOnlyList<string>? options, out bool needsOptions)
    {
        needsOptions = false;
        var chosen = saved.TryGetValue(variable.Name, out var exact) ? exact
            : saved.FirstOrDefault(kv => kv.Key.Equals(variable.Name, StringComparison.OrdinalIgnoreCase)).Value;
        if (variable.Kind == VariableKind.Text)
        {
            var text = chosen is not null ? chosen.FirstOrDefault() ?? "" : variable.Default.FirstOrDefault() ?? "";
            return text.Length == 0 ? null : [text];
        }

        List<string> Keep(IEnumerable<string> values)
        {
            var kept = (variable.Kind == VariableKind.List ? values.Where(variable.Options.Contains) : values).Distinct(StringComparer.Ordinal);
            return variable.Multi ? [.. kept] : [.. kept.Take(1)];
        }

        if (chosen is not null)
        {
            if (chosen.Count == 0 && variable.IncludeAll)
            {
                return null;
            }

            if (Keep(chosen) is { Count: > 0 } kept)
            {
                return kept;
            }
        }

        if (Keep(variable.Default) is { Count: > 0 } defaults)
        {
            return defaults;
        }

        if (variable.IncludeAll)
        {
            return null;
        }

        var values = variable.Kind == VariableKind.List ? variable.Options : options;
        if (values is null)
        {
            needsOptions = true;
            return null;
        }

        // A query that returns nothing: nothing to pick, so All rather than no match.
        return values.Count > 0 ? [values[0]] : null;
    }

    /// <summary>The variables <paramref name="query"/> names, with their values (null when it names none).</summary>
    private static Dictionary<string, IReadOnlyList<string>?>? ValuesFor(string query, List<(DashboardVariable Variable, IReadOnlyList<string>? Value)> values)
    {
        var names = TqlParser.VariableReferences(query);
        if (names.Count == 0)
        {
            return null;
        }

        var given = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var match = values.FindIndex(v => v.Variable.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (match >= 0)
            {
                given.TryAdd(values[match].Variable.Name, values[match].Value);
            }
        }

        return given;
    }

    /// <summary>
    /// The values a query variable offers, as the web app's <c>variableOptionsQuery</c> reads them: its query's first
    /// column (text as is, other values as JSON), in row order, without repeats, nulls or values a query can't be given.
    /// </summary>
    private async Task<(IReadOnlyList<string> Options, string? Error)> VariableOptionsAsync(
        DashboardVariable variable, List<(DashboardVariable Variable, IReadOnlyList<string>? Value)> before, ReportReader reader,
        DateTimeOffset from, DateTimeOffset to, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(variable.Query))
        {
            return ([], null);
        }

        var (result, error) = await AggregateAsync(
            reader, new QueryEndpoints.QueryRequest(variable.Query, from, to, MaxVariableOptions, Variables: ValuesFor(variable.Query, before)), at, cancellationToken);
        if (result is null)
        {
            return ([], error);
        }

        var options = new List<string>();
        foreach (var row in result.Rows)
        {
            if (row.Length == 0 || row[0] is not { } value)
            {
                continue;
            }

            var text = value switch
            {
                string s => s,
                double d => PanelData.Number(d),
                DateTimeOffset t => JsonSerializer.Serialize(t, Json).Trim('"'),
                JsonElement json => PanelData.FormatValue(json),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
            };
            if (text.Length <= QueryVariables.MaxValueLength && !text.Contains('\0') && !options.Contains(text))
            {
                options.Add(text);
            }
        }

        return ([.. options.Take(MaxVariableOptions)], null);
    }

    // ---- Queries ----

    /// <summary>
    /// Runs an aggregate or metric query as <c>POST /api/query</c> does, under <c>Query:Timeout</c>, reading as
    /// <paramref name="reader"/>, its <c>now()</c> being <paramref name="at"/> (so a
    /// late run counts what one on time would): the result, or why it failed.
    /// </summary>
    private async Task<(AggregateResult? Result, string? Error)> AggregateAsync(
        ReportReader reader, QueryEndpoints.QueryRequest request, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            var result = await QueryTimeout.RunAsync(
                limits.Value.Timeout,
                token => QueryEndpoints.RunAsync(
                    request,
                    reads.EventsFor(reader.Scope),
                    reads.MetricsFor(reader.Scope),
                    services.GetRequiredService<SignalService>(),
                    limits,
                    time,
                    services.GetRequiredService<LookupTableService>(),
                    services.GetRequiredService<LookupTableCache>(),
                    services.GetRequiredService<RollupPlanner>(),
                    new FixedAccessScope(reader.Scope),
                    at,
                    token),
                cancellationToken);
            return result switch
            {
                Ok<AggregateResult> ok => (ok.Value, null),
                ValidationProblem invalid => (null, string.Join(" ", invalid.ProblemDetails.Errors.SelectMany(e => e.Value))),
                ProblemHttpResult problem => (null, problem.ProblemDetails.Detail ?? problem.ProblemDetails.Title),
                _ => (null, "The query failed."),
            };
        }
        catch (Exception ex) when (ex is QueryTimeoutException or QueryTooLargeException or AccessDeniedException or TqlException)
        {
            return (null, ex.Message);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogQueryFailed(ex, request.Query);
            return (null, "The query failed on the server (see its log).");
        }
    }

    private async Task<ReportAttachment> QueryAsync(
        Report report, ReportReader reader, TimeZoneInfo zone, DateTimeOffset from, DateTimeOffset to, DateTimeOffset at, List<string> notes,
        CancellationToken cancellationToken)
    {
        var query = report.Query ?? "";
        var rows = Math.Max(1, Math.Min(options.Value.MaxRows, limits.Value.MaxRows));
        var name = $"{Slug(report.Title)}-{Stamp(at, zone)}.csv";
        byte[] csv;
        if (TqlParser.IsMetric(query) || TqlParser.IsAggregate(query))
        {
            var (result, error) = await AggregateAsync(
                reader, new QueryEndpoints.QueryRequest(query, from, to, rows, Signals: [.. report.Signals.Select(s => s.Id)]), at, cancellationToken);
            if (result is null)
            {
                throw new ReportFailedException(error ?? "The query failed.");
            }

            csv = AggregateCsv(result, options.Value.MaxAttachmentBytes, out var written);
            if (written < result.Rows.Count)
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture, $"The CSV holds the first {written} of {result.Rows.Count} rows, as much as fits in an attachment (Reports:MaxAttachmentBytes)."));
            }
            else if (result.Truncated)
            {
                notes.Add(string.Create(CultureInfo.InvariantCulture, $"The CSV holds the first {result.Rows.Count} rows (Reports:MaxRows, Query:MaxRows): more matched."));
            }
        }
        else
        {
            csv = await EventsCsvAsync(report, reader, query, from, to, at, rows, notes, cancellationToken);
        }

        return new ReportAttachment(name, "text/csv; charset=utf-8", csv);
    }

    /// <summary>An aggregate result as CSV (as the web app exports one): a header of column names, then a line per row, as many as fit in <paramref name="maxBytes"/>.</summary>
    internal static byte[] AggregateCsv(AggregateResult result, long maxBytes, out int written)
    {
        var output = new ArrayBufferWriter<byte>();
        var line = new StringBuilder();
        for (var i = 0; i < result.Columns.Count; i++)
        {
            EventExportWriter.AppendCsvCell(line, result.Columns[i].Name, first: i == 0);
        }

        Append();
        written = 0;
        foreach (var row in result.Rows)
        {
            line.Clear();
            for (var i = 0; i < result.Columns.Count; i++)
            {
                var value = i < row.Length ? row[i] : null;
                var number = value is JsonElement { ValueKind: JsonValueKind.Number } || (value is double d && double.IsFinite(d));
                EventExportWriter.AppendCsvCell(line, Cell(value), first: i == 0, number);
            }

            if (output.WrittenCount + Encoding.UTF8.GetByteCount(line.ToString()) + 2 > maxBytes)
            {
                break;
            }

            Append();
            written++;
        }

        return output.WrittenSpan.ToArray();

        void Append()
        {
            line.Append("\r\n");
            Encoding.UTF8.GetBytes(line.ToString(), output);
        }

        static string? Cell(object? value) => value switch
        {
            null => null,
            string text => text,
            double number => PanelData.Number(number),
            DateTimeOffset at => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            JsonElement { ValueKind: JsonValueKind.Null } => null,
            JsonElement json => PanelData.FormatValue(json),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>A search's events as CSV, newest first, as <c>GET /api/events/export</c> writes them: as many as fit.</summary>
    private async Task<byte[]> EventsCsvAsync(
        Report report, ReportReader reader, string filter, DateTimeOffset from, DateTimeOffset to, DateTimeOffset at, int rows, List<string> notes,
        CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var query = reads.EventsFor(reader.Scope);
        var max = options.Value.MaxAttachmentBytes;
        try
        {
            return await QueryTimeout.RunAsync(limits.Value.Timeout, async token =>
            {
                var signals = string.Join(',', report.Signals.Select(s => s.Id));
                var (combined, invalid) = await EventEndpoints.ResolveFilterAsync(
                    filter, signals, from, to, services.GetRequiredService<SignalService>(), limits.Value, time, new FixedAccessScope(reader.Scope), token);
                if (invalid is not null)
                {
                    throw new ReportFailedException(invalid switch
                    {
                        ValidationProblem v => string.Join(" ", v.ProblemDetails.Errors.SelectMany(e => e.Value)),
                        ProblemHttpResult p => p.ProblemDetails.Detail ?? p.ProblemDetails.Title ?? "The filter is invalid.",
                        _ => "The filter is invalid.",
                    });
                }

                // Events can be large (a whole request's body), so a page asks for about as many as still fit, going by the
                // average so far: a few large pages of small events, small ones of large events.
                var output = new ArrayBufferWriter<byte>();
                using var writer = new EventExportWriter(ExportFormat.Csv, output);
                writer.Start();
                var kept = output.WrittenCount;
                var count = 0;
                var remaining = rows;
                var header = kept;
                var search = new EventSearch { Limit = Math.Min(remaining, FirstEventsPage), From = from, To = to, Filter = combined, Now = at };
                var full = false;
                var more = false;
                while (true)
                {
                    var page = await query.SearchAsync(search, token);
                    foreach (var e in page)
                    {
                        writer.Write(e);
                        if (output.WrittenCount > max)
                        {
                            full = true;
                            break;
                        }

                        kept = output.WrittenCount;
                        count++;
                    }

                    remaining -= page.Count;
                    if (full || page.Count < search.Limit)
                    {
                        break;
                    }

                    if (remaining <= 0)
                    {
                        more = (await query.SearchAsync(search with { Limit = 1, After = EventCursor.From(page[^1]) }, token)).Count > 0;
                        break;
                    }

                    var average = Math.Max(1, (kept - header) / count);
                    var fit = Math.Clamp(((max - kept) / average) + 1, 1, EventsPage);
                    search = search with { Limit = (int)Math.Min(remaining, fit), After = EventCursor.From(page[^1]) };
                }

                if (full)
                {
                    notes.Add(string.Create(CultureInfo.InvariantCulture, $"The CSV holds the newest {count} events, as many as fit in an attachment (Reports:MaxAttachmentBytes)."));
                }
                else if (more)
                {
                    notes.Add(string.Create(CultureInfo.InvariantCulture, $"The CSV holds the newest {count} events (Reports:MaxRows, Query:MaxRows): more matched."));
                }

                return output.WrittenSpan[..kept].ToArray();
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is QueryTimeoutException or QueryTooLargeException or AccessDeniedException or TqlException)
        {
            throw new ReportFailedException(ex.Message);
        }
    }

    // ---- Email ----

    private MimeMessage Compose(Report report, ReportBuild build, ReportAttachment attachment, MailboxAddress from, IEnumerable<MailboxAddress> to)
    {
        var zone = ReportSchedule.FindZone(report.TimeZone, out _) ?? TimeZoneInfo.Utc;
        var facts = new List<(string Name, string Value)>
        {
            ("Time range", $"{ReportSchedule.Format(build.From, zone)} – {ReportSchedule.Format(build.To, zone)}"),
        };
        if (report.Kind == ReportKind.Dashboard)
        {
            facts.Add(("Dashboard", report.Dashboard?.Title ?? ""));
        }
        else
        {
            facts.Add(("Query", string.IsNullOrEmpty(report.Query) ? "every event" : report.Query));
            if (report.Signals.Count > 0)
            {
                facts.Add(("Signals", string.Join(", ", report.Signals.Select(s => s.Title))));
            }
        }

        facts.Add(("Schedule", ReportSchedule.Describe(report.Cron, report.IntervalMinutes, report.TimeZone)));
        var link = Link(report, build);
        var mime = new MimeMessage();
        mime.From.Add(from);
        mime.To.AddRange(to);
        mime.Subject = $"{report.Title} ({ReportSchedule.Format(build.To, zone)})";
        var body = new BodyBuilder { TextBody = Text(report, facts, build.Notes, link), HtmlBody = Html(report, facts, build.Notes, link) };
        body.Attachments.Add(attachment.FileName, attachment.Content, ContentType.Parse(attachment.ContentType));
        mime.Body = body.ToMessageBody();
        return mime;
    }

    private static string Text(Report report, List<(string Name, string Value)> facts, IReadOnlyList<string> notes, string? link)
    {
        var text = new StringBuilder().Append(report.Title).Append("\n\n");
        foreach (var (name, value) in facts)
        {
            text.Append(name).Append(": ").Append(value).Append('\n');
        }

        foreach (var note in notes)
        {
            text.Append('\n').Append(note).Append('\n');
        }

        if (link is not null)
        {
            text.Append('\n').Append(link).Append('\n');
        }

        return text.Append("\n-- \nA scheduled report from TellTail\n").ToString();
    }

    private static string Html(Report report, List<(string Name, string Value)> facts, IReadOnlyList<string> notes, string? link)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var html = new StringBuilder()
            .Append("<!DOCTYPE html>\n<html><body style=\"font-family: system-ui, sans-serif; font-size: 14px; color: #111;\">\n")
            .Append($"<h2 style=\"margin: 0 0 12px;\">{E(report.Title)}</h2>\n")
            .Append("<table style=\"border-collapse: collapse;\">\n");
        foreach (var (name, value) in facts)
        {
            var style = name == "Query" ? " style=\"font-family: ui-monospace, monospace;\"" : "";
            html.Append($"<tr><th style=\"text-align: left; padding: 2px 16px 2px 0; color: #555;\">{E(name)}</th><td{style}>{E(value)}</td></tr>\n");
        }

        html.Append("</table>\n");
        foreach (var note in notes)
        {
            html.Append($"<p style=\"color: #92400e;\">{E(note)}</p>\n");
        }

        if (link is not null)
        {
            html.Append($"<p><a href=\"{E(link)}\">Open in TellTail</a></p>\n");
        }

        return html.Append("<p style=\"color: #777; font-size: 12px;\">A scheduled report from TellTail</p>\n</body></html>\n").ToString();
    }

    /// <summary>The report's data in TellTail over its range: the dashboard (with its variables), or the query on Events (Metrics for a metric query); null without <c>Alerts:PublicUrl</c>.</summary>
    private string? Link(Report report, ReportBuild build)
    {
        var url = alerts.Value.PublicUrl;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var root)
            || (root.Scheme != Uri.UriSchemeHttp && root.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        var range = $"from={Instant(build.From)}&to={Instant(build.To)}";
        var start = root.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (report.Kind == ReportKind.Dashboard)
        {
            var variables = report.Variables.Count > 0 ? $"&vars={Uri.EscapeDataString(JsonSerializer.Serialize(report.Variables))}" : "";
            return string.Create(CultureInfo.InvariantCulture, $"{start}/dashboards/{report.DashboardId}?{range}{variables}");
        }

        var query = report.Query ?? "";
        if (TqlParser.IsMetric(query))
        {
            return $"{start}/metrics?query={Uri.EscapeDataString(query)}&{range}";
        }

        var signals = report.Signals.Count > 0 ? $"signals={string.Join(',', report.Signals.Select(s => s.Id).Order())}&" : "";
        var filter = query.Length > 0 ? $"filter={Uri.EscapeDataString(query)}&" : "";
        return $"{start}/events?{filter}{signals}{range}";
    }

    private static string Instant(DateTimeOffset at) =>
        Uri.EscapeDataString(at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));

    /// <summary>The run's time in the report's zone, for file names: <c>20261218T0800</c>.</summary>
    private static string Stamp(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyyMMdd'T'HHmm", CultureInfo.InvariantCulture);

    /// <summary>A title as a file name: lower-case letters, digits and dashes (as the web app's export names).</summary>
    internal static string Slug(string title)
    {
        var slug = NotWord().Replace(title.ToLowerInvariant(), "-").Trim('-');
        slug = slug.Length > 60 ? slug[..60].TrimEnd('-') : slug;
        return slug.Length == 0 ? "report" : slug;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NotWord();

    [LoggerMessage(LogLevel.Warning, "Report {Title} wasn't delivered everywhere: {Problems}")]
    private partial void LogNotDelivered(string title, string problems);

    [LoggerMessage(LogLevel.Error, "Report {Id} failed")]
    private partial void LogRunFailed(Exception ex, int id);

    [LoggerMessage(LogLevel.Warning, "Couldn't draw panel {Panel} of dashboard {Dashboard} in a report")]
    private partial void LogPanelFailed(Exception ex, string panel, string dashboard);

    [LoggerMessage(LogLevel.Warning, "Couldn't save the outcome of report {Id}")]
    private partial void LogSaveFailed(Exception ex, int id);

    [LoggerMessage(LogLevel.Warning, "A report query failed: {Query}")]
    private partial void LogQueryFailed(Exception ex, string? query);
}

/// <summary>Why a report couldn't be made (its message is the report's error).</summary>
public sealed class ReportFailedException(string message) : Exception(message);
