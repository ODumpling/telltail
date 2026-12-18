using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MimeKit;
using TellTail.Alerts;
using TellTail.Alerts.Email;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data;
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
/// Who a report's queries read as: its owner (<see cref="Report.OwnerId"/>) for a run, the editor for a preview. Null
/// <see cref="UserId"/>: the server itself (a report saved while sign-in is off).
/// </summary>
/// <remarks>
/// The seam for row and field access control: every query a report runs goes through
/// <see cref="ReportRunner"/>'s one query path with this reader, so scoping what a user may read applies to reports by
/// scoping that path by <see cref="Principal"/>. Today every user reads every event, so it only decides whether the
/// report runs at all (its owner must still exist and be enabled).
/// </remarks>
public sealed record ReportReader(string? UserId, string? UserName, ClaimsPrincipal Principal)
{
    public static readonly ReportReader Server = new(null, null, new ClaimsPrincipal(new ClaimsIdentity()));
}

/// <summary>A report's attachment.</summary>
public sealed record ReportAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>
/// A report made for one run: the attachment, or why it couldn't be made (<see cref="Error"/>); <see cref="Notes"/> say
/// what it left out (panels that failed, rows cut).
/// </summary>
public sealed record ReportBuild(ReportAttachment? Attachment, string? Error, IReadOnlyList<string> Notes, DateTimeOffset From, DateTimeOffset To, DateTimeOffset At);

/// <summary>How sending a report ended (<see cref="Report.LastStatus"/>, <see cref="Report.LastError"/>).</summary>
public sealed record ReportOutcome(ReportRunStatus Status, string? Error, DateTimeOffset At, long Bytes = 0);

/// <summary>Sends report email: through <c>Alerts:Email:*</c> (<see cref="EmailNotifier"/>); tests swap it.</summary>
public interface IReportMailer
{
    /// <summary>The sender, or why this server can't send email.</summary>
    (MailboxAddress? From, string? Error) Sender();

    /// <summary>Sends one message (with retries); <paramref name="destination"/> names it in the log.</summary>
    Task<DeliveryResult> SendAsync(MimeMessage message, string destination, CancellationToken cancellationToken);
}

/// <summary>The <see cref="IReportMailer"/> that sends through the alert email settings.</summary>
public sealed class EmailReportMailer(IEnumerable<IAlertNotifier> notifiers) : IReportMailer
{
    private readonly EmailNotifier _email = notifiers.OfType<EmailNotifier>().Single();

    public (MailboxAddress? From, string? Error) Sender() => _email.Sender();

    public Task<DeliveryResult> SendAsync(MimeMessage message, string destination, CancellationToken cancellationToken) =>
        _email.SendMessageAsync(message, destination, cancellationToken);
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
    IReportMailer mailer,
    MetadataRestoreGate restores,
    IOptions<ReportOptions> options,
    IOptions<AlertOptions> alerts,
    IOptions<QueryLimitOptions> limits,
    TimeProvider time,
    ILogger<ReportRunner> logger)
{
    /// <summary>Most values a query variable offers (the dashboard's <c>DashboardVariable.MaxOptions</c>).</summary>
    private const int MaxVariableOptions = DashboardVariable.MaxOptions;

    /// <summary>Rows a dashboard panel reads (the web app's aggregate row limit).</summary>
    private const int PanelRows = 10_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Who <paramref name="report"/> reads as, or why it can't run: its owner must still exist and be enabled (an editor
    /// saving it becomes its owner).
    /// </summary>
    public async Task<(ReportReader? Reader, string? Error)> ReaderAsync(Report report, CancellationToken cancellationToken)
    {
        if (report.OwnerId is null)
        {
            return (ReportReader.Server, null);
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

        var principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<TellTailUser>>().CreateAsync(user);
        return (new ReportReader(user.Id, user.UserName, principal), null);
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
    /// Emails a report that was made: one message to its recipients, one to each email channel (in name order), each
    /// without the addresses an earlier one went to. Delivery failures are in the outcome, never thrown (but
    /// cancellation is).
    /// </summary>
    public async Task<ReportOutcome> DeliverAsync(Report report, ReportBuild build, CancellationToken cancellationToken)
    {
        if (build.Attachment is not { } attachment)
        {
            return new ReportOutcome(ReportRunStatus.Failed, Clip(build.Error ?? "The report couldn't be made."), time.GetUtcNow());
        }

        var (from, senderError) = mailer.Sender();
        if (from is null)
        {
            return new ReportOutcome(ReportRunStatus.Failed, Clip(senderError), time.GetUtcNow(), attachment.Content.Length);
        }

        var destinations = new List<(string Name, string[] Addresses)>();
        var sent = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        if (!string.IsNullOrWhiteSpace(report.Recipients))
        {
            destinations.Add(("recipients", Fresh(EmailNotifier.ParseRecipients(report.Recipients).Addresses)));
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

            destinations.Add(($"channel “{channel.Name}”", Fresh(addresses)));
        }

        var delivered = 0;
        foreach (var (name, addresses) in destinations.Where(d => d.Addresses.Length > 0))
        {
            var message = Compose(report, build, attachment, from, addresses);
            var result = await mailer.SendAsync(message, $"report “{report.Title}” to {name}", cancellationToken);
            if (result.Delivered)
            {
                delivered++;
            }
            else
            {
                problems.Add($"{char.ToUpperInvariant(name[0])}{name[1..]}: {result.Error}");
            }
        }

        var status = problems.Count == 0 ? ReportRunStatus.Sent : delivered > 0 ? ReportRunStatus.Partial : ReportRunStatus.Failed;
        if (status != ReportRunStatus.Sent)
        {
            LogNotDelivered(report.Title, string.Join(" ", problems));
        }

        var error = problems.Concat(build.Notes).ToList();
        return new ReportOutcome(status, error.Count == 0 ? null : Clip(string.Join(" ", error)), time.GetUtcNow(), attachment.Content.Length);

        // Addresses not yet sent to.
        string[] Fresh(IEnumerable<string> addresses) => [.. addresses.Where(sent.Add)];
    }

    /// <summary>
    /// Records how a run ended on the report: when it ran, its status and error, and for a scheduled run of
    /// <paramref name="slot"/> that it no longer runs. Not saved if the metadata was restored since
    /// <paramref name="readIn"/>; failures are logged, not thrown.
    /// </summary>
    public async Task SaveAsync(int id, ReportOutcome outcome, long readIn, DateTimeOffset? slot, CancellationToken cancellationToken)
    {
        try
        {
            using var hold = await restores.TryEnterAsync(readIn, cancellationToken);
            if (hold is null)
            {
                return;
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var error = outcome.Error is null ? null : Clip(outcome.Error);
            if (slot is { } ran)
            {
                await db.Reports.Where(r => r.Id == id).ExecuteUpdateAsync(
                    u => u.SetProperty(r => r.LastRunAt, outcome.At)
                        .SetProperty(r => r.LastStatus, outcome.Status)
                        .SetProperty(r => r.LastError, error)
                        .SetProperty(r => r.RunningSince, r => r.LastSlot == ran ? null : r.RunningSince),
                    cancellationToken);
            }
            else
            {
                await db.Reports.Where(r => r.Id == id).ExecuteUpdateAsync(
                    u => u.SetProperty(r => r.LastRunAt, outcome.At)
                        .SetProperty(r => r.LastStatus, outcome.Status)
                        .SetProperty(r => r.LastError, error),
                    cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogSaveFailed(ex, id);
        }
    }

    /// <summary>Makes and sends a report now, reading as its owner (Send now); the outcome is saved.</summary>
    public async Task<ReportOutcome> SendNowAsync(Report report, long readIn, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Value.RunTimeout);
        ReportOutcome outcome;
        try
        {
            var (reader, readerError) = await ReaderAsync(report, timeout.Token);
            if (reader is null)
            {
                outcome = new ReportOutcome(ReportRunStatus.Failed, readerError, time.GetUtcNow());
            }
            else
            {
                var build = await BuildAsync(report, reader, time.GetUtcNow(), timeout.Token);
                outcome = await DeliverAsync(report, build, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            outcome = new ReportOutcome(ReportRunStatus.Failed, TookTooLong(), time.GetUtcNow());
        }

        await SaveAsync(report.Id, outcome, readIn, slot: null, CancellationToken.None);
        return outcome;
    }

    /// <summary>The error of a run stopped at <see cref="ReportOptions.RunTimeout"/>.</summary>
    public string TookTooLong() =>
        $"It took longer than {QueryLimitOptions.Describe(options.Value.RunTimeout)} (Reports:RunTimeout) and was stopped.";

    private static string Clip(string? text)
    {
        text ??= "";
        return text.Length <= Report.MaxErrorLength ? text : string.Concat(text.AsSpan(0, Report.MaxErrorLength - 1), "…");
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
                var (options, error) = await VariableOptionsAsync(variable, values, reader, from, to, cancellationToken);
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
                    reader, new QueryEndpoints.QueryRequest(panel.Query, from, to, PanelRows, Variables: ValuesFor(panel.Query, values)), token);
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
        if (report.Format == ReportFormat.Png)
        {
            var png = DashboardRenderer.RenderPng(document);
            return png.Length > max
                ? throw new ReportFailedException($"The PNG is {QueryTooLargeException.DescribeBytes(png.Length)}, over the {QueryTooLargeException.DescribeBytes(max)} an attachment can be (Reports:MaxAttachmentBytes): send it as a PDF.")
                : new ReportAttachment($"{Slug(report.Title)}-{stamp}.png", "image/png", png);
        }

        var pdf = DashboardRenderer.RenderPdf(document, time.GetUtcNow());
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
        DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(variable.Query))
        {
            return ([], null);
        }

        var (result, error) = await AggregateAsync(
            reader, new QueryEndpoints.QueryRequest(variable.Query, from, to, MaxVariableOptions, Variables: ValuesFor(variable.Query, before)), cancellationToken);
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
                JsonElement { ValueKind: JsonValueKind.String } json => json.GetString() ?? "",
                JsonElement json => json.GetRawText(),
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
    /// <paramref name="reader"/> (see <see cref="ReportReader"/>): the result, or why it failed.
    /// </summary>
    private async Task<(AggregateResult? Result, string? Error)> AggregateAsync(
        ReportReader reader, QueryEndpoints.QueryRequest request, CancellationToken cancellationToken)
    {
        _ = reader; // Row and field access control scopes the query here (see ReportReader).
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            var result = await QueryTimeout.RunAsync(
                limits.Value.Timeout,
                token => QueryEndpoints.Run(
                    request,
                    services.GetRequiredService<IEventQuery>(),
                    services.GetRequiredService<IMetricQuery>(),
                    services.GetRequiredService<SignalService>(),
                    limits,
                    time,
                    services.GetRequiredService<LookupTableService>(),
                    services.GetRequiredService<LookupTableCache>(),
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
        catch (Exception ex) when (ex is QueryTimeoutException or QueryTooLargeException)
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
                reader, new QueryEndpoints.QueryRequest(query, from, to, rows, Signals: [.. report.Signals.Select(s => s.Id)]), cancellationToken);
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
            csv = await EventsCsvAsync(report, reader, query, from, to, rows, notes, cancellationToken);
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
                EventExportWriter.AppendCsvCell(line, Cell(i < row.Length ? row[i] : null), first: i == 0);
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
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            JsonElement json => json.GetRawText(),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
    }

    /// <summary>A search's events as CSV, newest first, as <c>GET /api/events/export</c> writes them: as many as fit.</summary>
    private async Task<byte[]> EventsCsvAsync(
        Report report, ReportReader reader, string filter, DateTimeOffset from, DateTimeOffset to, int rows, List<string> notes, CancellationToken cancellationToken)
    {
        _ = reader; // Row and field access control scopes the search here (see ReportReader).
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var query = services.GetRequiredService<IEventQuery>();
        var max = options.Value.MaxAttachmentBytes;
        try
        {
            return await QueryTimeout.RunAsync(limits.Value.Timeout, async token =>
            {
                var signals = string.Join(',', report.Signals.Select(s => s.Id));
                var (combined, invalid) = await EventEndpoints.ResolveFilterAsync(
                    filter, signals, from, to, services.GetRequiredService<SignalService>(), limits.Value, time, token);
                if (invalid is not null)
                {
                    throw new ReportFailedException(invalid switch
                    {
                        ValidationProblem v => string.Join(" ", v.ProblemDetails.Errors.SelectMany(e => e.Value)),
                        ProblemHttpResult p => p.ProblemDetails.Detail ?? p.ProblemDetails.Title ?? "The filter is invalid.",
                        _ => "The filter is invalid.",
                    });
                }

                var output = new ArrayBufferWriter<byte>();
                using var writer = new EventExportWriter(ExportFormat.Csv, output);
                writer.Start();
                var kept = output.WrittenCount;
                var count = 0;
                var remaining = rows;
                var search = new EventSearch { Limit = remaining, From = from, To = to, Filter = combined, Now = time.GetUtcNow() };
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

                    search = search with { Limit = remaining, After = EventCursor.From(page[^1]) };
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
        catch (Exception ex) when (ex is QueryTimeoutException or QueryTooLargeException)
        {
            throw new ReportFailedException(ex.Message);
        }
    }

    // ---- Email ----

    private MimeMessage Compose(Report report, ReportBuild build, ReportAttachment attachment, MailboxAddress from, IEnumerable<string> to)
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
            facts.Add(("Query", report.Query ?? ""));
            if (report.Signals.Count > 0)
            {
                facts.Add(("Signals", string.Join(", ", report.Signals.Select(s => s.Title))));
            }
        }

        facts.Add(("Schedule", ReportSchedule.Describe(report.Cron, report.IntervalMinutes, report.TimeZone)));
        var link = Link(report, build);
        var mime = new MimeMessage();
        mime.From.Add(from);
        mime.To.AddRange(to.Select(MailboxAddress.Parse));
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

    /// <summary>The report's data in TellTail over its range: the dashboard, or the query on Events (Metrics for a metric query); null without <c>Alerts:PublicUrl</c>.</summary>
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
            return string.Create(CultureInfo.InvariantCulture, $"{start}/dashboards/{report.DashboardId}?{range}");
        }

        var query = report.Query ?? "";
        if (TqlParser.IsMetric(query))
        {
            return $"{start}/metrics?query={Uri.EscapeDataString(query)}&{range}";
        }

        var signals = report.Signals.Count > 0 ? $"signals={string.Join(',', report.Signals.Select(s => s.Id).Order())}&" : "";
        return $"{start}/events?filter={Uri.EscapeDataString(query)}&{signals}{range}";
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

    [LoggerMessage(LogLevel.Warning, "Couldn't save the outcome of report {Id}")]
    private partial void LogSaveFailed(Exception ex, int id);

    [LoggerMessage(LogLevel.Warning, "A report query failed: {Query}")]
    private partial void LogQueryFailed(Exception ex, string? query);
}

/// <summary>Why a report couldn't be made (its message is the report's error).</summary>
public sealed class ReportFailedException(string message) : Exception(message);
