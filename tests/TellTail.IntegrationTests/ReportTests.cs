using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Data;
using TellTail.Data.Reports;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Reports;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Scheduled reports (<c>/api/reports</c>): saving and checking them, who sees and does what, sending one now (CSV of a
/// query or a search, PDF or PNG of a dashboard), the scheduler's slots (each runs once, missed ones, interrupted runs)
/// and delivery by email.
/// </summary>
public sealed class ReportTests : IAsyncDisposable
{
    private readonly FakeReportMailer _mailer = new();
    private readonly SearchHook _searches = new();
    private readonly ClaimHook _claims = new();
    private readonly TellTailFactory _server;
    private readonly HttpClient _admin;

    public ReportTests()
    {
        _server = Server();
        _admin = _server.CreateAuthenticatedClient();
    }

    private TellTailFactory Server(params (string Key, string Value)[] settings) =>
        TellTailFactory.With(Merge(Settings(), settings.ToDictionary(s => s.Key, s => s.Value)), services =>
        {
            services.AddSingleton<IReportMailer>(_mailer);
            services.ReadEventsWith(sp => new HookedQuery(sp.GetRequiredService<DuckDbEventStore>(), _searches));
            services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(_claims));
        });

    private static readonly ReportReader Everything = new(null, null, AccessScope.Unrestricted);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> Settings() => new()
    {
        ["Alerts:Enabled"] = "false",
        ["Reports:Enabled"] = "false",
        ["Reports:MissedRunWindow"] = "00:10:00",
        ["Alerts:Email:Host"] = "127.0.0.1",
        ["Alerts:Email:From"] = "TellTail <alerts@telltail.test>",
        ["Alerts:PublicUrl"] = "https://telltail.example.com/",
        ["Alerts:Webhook:AllowLoopback"] = "true",
    };

    private static Dictionary<string, string> Merge(Dictionary<string, string> settings, Dictionary<string, string> more)
    {
        foreach (var (key, value) in more)
        {
            settings[key] = value;
        }

        return settings;
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private async Task IngestAsync()
    {
        var events = new[]
        {
            new { level = "Error", service = "api", message = "boom =1+1" },
            new { level = "Information", service = "api", message = "ok" },
            new { level = "Information", service = "web", message = "hello, \"world\"" },
        };
        (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
    }

    private async Task<int> DashboardAsync(string title = "Ops")
    {
        var response = await _admin.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title,
                timeRange = "1h",
                variables = new[] { new { name = "service", kind = "list", options = new[] { "api", "web" }, @default = new[] { "api" } } },
                panels = new object[]
                {
                    new { title = "By level", query = "select count(*) where @Service = {{service}} group by @Level", visualization = "bar", width = 6, height = 2 },
                    new { title = "Over time", query = "select count(*) group by time(1h)", visualization = "chart", width = 6, height = 2 },
                },
            },
            Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private static object DashboardReport(int dashboardId, string format = "pdf", object? variables = null, string? cron = null, int? intervalMinutes = 60, string recipients = "ops@example.com", int[]? channels = null, bool enabled = true, int? version = null) => new
    {
        title = "Daily ops",
        kind = "dashboard",
        dashboardId,
        variables,
        format,
        cron,
        intervalMinutes = cron is null ? intervalMinutes : null,
        timeZone = "Europe/Berlin",
        timeRange = "24h",
        recipients,
        channels,
        enabled,
        version,
    };

    private static object QueryReport(
        string? query, int[]? signals = null, string title = "Levels", string recipients = "ops@example.com", int intervalMinutes = 60, string timeRange = "24h", bool enabled = true) => new
        {
            title,
            kind = "query",
            query,
            signals,
            format = "csv",
            intervalMinutes,
            timeRange,
            recipients,
            enabled,
        };

    private async Task<ReportDto> CreateAsync(object report, HttpClient? client = null)
    {
        var response = await (client ?? _admin).PostAsJsonAsync("/api/reports", report, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ReportDto>(Ct))!;
    }

    private async Task<ReportDto> GetAsync(int id) => (await _admin.GetFromJsonAsync<ReportDto>($"/api/reports/{id}", Ct))!;

    private async Task<ReportSendDto> SendAsync(int id)
    {
        var response = await _admin.PostAsync($"/api/reports/{id}/send", null, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;
    }

    private async Task UpdateAsync(int id, object report)
    {
        var response = await _admin.PutAsJsonAsync($"/api/reports/{id}", report, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private MimeKit.MimeMessage Sent()
    {
        Assert.True(_mailer.Messages.TryDequeue(out var message), "nothing was sent");
        return message;
    }

    [Fact]
    public async Task A_report_is_saved_with_its_schedule_and_owner()
    {
        var dashboardId = await DashboardAsync();
        var report = await CreateAsync(DashboardReport(dashboardId, variables: new Dictionary<string, string[]> { ["SERVICE"] = ["web"] }, cron: "0 8 * * 1-5"));
        Assert.Equal("dashboard", report.Kind);
        Assert.Equal("Ops", report.DashboardTitle);
        Assert.Equal(["web"], report.Variables["service"]);
        Assert.Equal("cron 0 8 * * 1-5 (Europe/Berlin)", report.Schedule);
        Assert.Equal("admin", report.OwnerName);
        Assert.Equal("ops@example.com", report.Recipients);
        Assert.Null(report.LastStatus);
        Assert.NotNull(report.NextRunAt);
        Assert.True(report.NextRunAt > DateTimeOffset.UtcNow);
        Assert.Equal(8, TimeZoneInfo.ConvertTime(report.NextRunAt.Value, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")).Hour);

        // Disabled: no next run.
        var updated = await _admin.PutAsJsonAsync($"/api/reports/{report.Id}", DashboardReport(dashboardId, enabled: false, version: report.Version), Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var disabled = (await updated.Content.ReadFromJsonAsync<ReportDto>(Ct))!;
        Assert.Null(disabled.NextRunAt);
        Assert.Equal("every 1 hour", disabled.Schedule);

        // A save from an older version is refused.
        var stale = await _admin.PutAsJsonAsync($"/api/reports/{report.Id}", DashboardReport(dashboardId, version: report.Version), Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/reports/{report.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/reports/{report.Id}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Invalid_reports_say_what_is_wrong()
    {
        var response = await _admin.PostAsJsonAsync(
            "/api/reports",
            new { title = "", kind = "dashboard", format = "csv", cron = "* * * * *", timeZone = "Mars/Olympus_Mons", timeRange = "1y" },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        foreach (var field in new[] { "title", "format", "dashboardId", "timeZone", "timeRange", "recipients" })
        {
            Assert.True(errors.TryGetProperty(field, out _), $"no error for {field}: {errors}");
        }

        var dashboardId = await DashboardAsync();
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", "http://127.0.0.1:9/hook");
        var checks = new (object Report, string Field, string Message)[]
        {
            (DashboardReport(dashboardId, cron: "*/2 * * * *"), "cron", "at least 5 minutes apart"),
            (DashboardReport(dashboardId, variables: new Dictionary<string, string[]> { ["nope"] = ["x"] }), "variables.nope", "no variable nope"),
            (DashboardReport(dashboardId, variables: new Dictionary<string, string[]> { ["service"] = ["db"] }), "variables.service", "isn't one of service's options"),
            (DashboardReport(dashboardId, variables: new Dictionary<string, string[]> { ["service"] = [] }), "variables.service", "doesn't offer All"),
            (DashboardReport(dashboardId, recipients: "not an address"), "recipients", ""),
            (DashboardReport(dashboardId, recipients: "", channels: [hook]), "channels", "email channels only"),
            (DashboardReport(dashboardId, recipients: "", channels: [99999]), "channels", "doesn't exist"),
            (QueryReport("select count(* group by"), "query", ""),
            (QueryReport("metric rate(http.server.requests)", signals: [99999]), "signals", ""),
            (new { title = "x", kind = "query", query = "select count(*)", format = "pdf", intervalMinutes = 60, timeRange = "1h", recipients = "a@example.com" }, "format", "sent as csv"),
        };
        foreach (var (report, field, message) in checks)
        {
            var invalid = await _admin.PostAsJsonAsync("/api/reports", report, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var body = (await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
            Assert.True(body.TryGetProperty(field, out var error), $"no error for {field}: {body}");
            Assert.Contains(message, error[0].GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Viewers_see_reports_without_recipients_and_cannot_change_them()
    {
        var dashboardId = await DashboardAsync();
        var report = await CreateAsync(DashboardReport(dashboardId));
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var listed = Assert.Single((await viewer.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!);
        Assert.Equal("Daily ops", listed.Title);
        Assert.Null(listed.Recipients);
        Assert.Null(listed.LastError);
        Assert.True((await viewer.GetFromJsonAsync<ReportConfigDto>("/api/reports/config", Ct))!.EmailConfigured);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/reports", DashboardReport(dashboardId), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/reports/{report.Id}/send", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/reports/preview", DashboardReport(dashboardId), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/reports/{report.Id}", Ct)).StatusCode);
        Assert.Empty(_mailer.Messages);
    }

    [Fact]
    public async Task What_a_report_uses_cannot_be_deleted_from_under_it()
    {
        var dashboardId = await DashboardAsync();
        var channel = await AlertTests.CreateChannel(_admin, "Ops mail", "email", recipients: "team@example.com");
        await CreateAsync(DashboardReport(dashboardId, channels: [channel]));
        var signal = await _admin.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'" }, Ct);
        var signalId = (await signal.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await CreateAsync(QueryReport("select count(*) group by @Service", signals: [signalId], title: "Errors by service"));

        foreach (var (path, what) in new[] { ($"/api/dashboards/{dashboardId}", "dashboard"), ($"/api/alerts/channels/{channel}", "channel"), ($"/api/signals/{signalId}", "signal") })
        {
            var response = await _admin.DeleteAsync(path, Ct);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var title = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("title").GetString();
            Assert.StartsWith($"Scheduled reports still use this {what}: ", title, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_query_report_sends_its_result_as_csv()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("select count(*) group by @Service, @Level order by @Service, @Level"));
        var outcome = await SendAsync(report.Id);
        Assert.Equal("sent", outcome.Status);
        Assert.Null(outcome.Error);

        var message = Sent();
        Assert.Equal("ops@example.com", Assert.Single(message.To.Mailboxes).Address);
        Assert.StartsWith("Levels (", message.Subject, StringComparison.Ordinal);
        Assert.Contains("https://telltail.example.com/events?filter=", message.HtmlBody, StringComparison.Ordinal);
        var (name, content) = FakeReportMailer.Attachment(message);
        Assert.Matches(@"^levels-\d{8}T\d{4}\.csv$", name);
        Assert.Equal(
            "\"'@Service\",\"'@Level\",count(*)\r\napi,Error,1\r\napi,Information,1\r\nweb,Information,1\r\n",
            Encoding.UTF8.GetString(content));

        var saved = await GetAsync(report.Id);
        Assert.Equal("sent", saved.LastStatus);
        Assert.NotNull(saved.LastRunAt);
    }

    [Fact]
    public async Task A_search_report_sends_the_events_as_the_export_writes_them()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'", title: "API events"));
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        var lines = Encoding.UTF8.GetString(FakeReportMailer.Attachment(Sent()).Content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(string.Join(',', TellTail.Shipping.EventExportWriter.CsvColumns), lines[0]);
        Assert.Equal(3, lines.Length);

        // A formula is defused, as in the export.
        Assert.Contains(lines, l => l.Contains(",boom =1+1,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_csv_is_cut_to_the_rows_that_fit_and_says_so()
    {
        await using var server = Server(("Reports:MaxRows", "2"));
        var admin = server.CreateAuthenticatedClient();
        var events = Enumerable.Range(0, 5).Select(i => new { level = "Information", service = $"svc{i}", message = "x" });
        (await server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        var created = await admin.PostAsJsonAsync("/api/reports", QueryReport("select count(*) group by @Service"), Ct);
        var report = (await created.Content.ReadFromJsonAsync<ReportDto>(Ct))!;
        var outcome = (await (await admin.PostAsync($"/api/reports/{report.Id}/send", null, Ct)).Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;
        Assert.Equal("sent", outcome.Status);
        Assert.Contains("first 2 rows", outcome.Error, StringComparison.Ordinal);
        Assert.Equal(3, Encoding.UTF8.GetString(FakeReportMailer.Attachment(Sent()).Content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
    }

    // From the store, where an attribute is a JSON column with its characters escaped.
    [Fact]
    public async Task A_panel_grouped_by_an_attribute_is_labelled_with_its_text()
    {
        var events = new object[]
        {
            new { message = "x", region = "Zürich", depth = 12345.678 },
            new { message = "x", region = "Zürich", depth = 12345.678 },
            new { message = "x", region = "R&D", depth = 12345.678 },
        };
        (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        var store = _server.Services.GetRequiredService<StoreReads>().Events;
        async Task<PanelResult> QueryAsync(string tql) =>
            new(await store.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate(tql) }, Ct), null, null, Ordered: false, Partial: false);

        Assert.Equal(["Zürich", "R&D"], PanelData.ToCategories(await QueryAsync("select count(*) group by region"), 10)!.Items.Select(c => c.Label));
        Assert.Equal(["R&D", "Zürich"], PanelData.ToTimeSeries(await QueryAsync("select count(*) group by time(1d), region"))!.Series.Select(s => s.Label).Order(StringComparer.Ordinal));
        Assert.Equal(12345.678, PanelData.ShownNumber((await QueryAsync("select last(depth)")).Result.Rows[0][0]));
    }

    [Fact]
    public async Task A_dashboard_report_sends_a_pdf_or_png_of_its_panels()
    {
        await IngestAsync();
        var dashboardId = await DashboardAsync();
        var pdf = await CreateAsync(DashboardReport(dashboardId, variables: new Dictionary<string, string[]> { ["service"] = ["web"] }));
        var outcome = await SendAsync(pdf.Id);
        Assert.Equal("sent", outcome.Status);
        var message = Sent();
        var (name, content) = FakeReportMailer.Attachment(message);
        Assert.EndsWith(".pdf", name, StringComparison.Ordinal);
        Assert.StartsWith("%PDF-", Encoding.Latin1.GetString(content), StringComparison.Ordinal);
        Assert.Contains($"https://telltail.example.com/dashboards/{dashboardId}?from=", message.TextBody, StringComparison.Ordinal);
        Assert.Contains("&vars=%7B%22service%22%3A%5B%22web%22%5D%7D", message.TextBody, StringComparison.Ordinal);

        var png = await CreateAsync(DashboardReport(dashboardId, format: "png"));
        Assert.Equal("sent", (await SendAsync(png.Id)).Status);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], FakeReportMailer.Attachment(Sent()).Content[..4]);
    }

    [Fact]
    public async Task A_preview_makes_the_report_without_saving_or_sending_it()
    {
        await IngestAsync();
        var response = await _admin.PostAsJsonAsync("/api/reports/preview", QueryReport("select count(*) group by @Service order by @Service"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = (await response.Content.ReadFromJsonAsync<ReportPreviewDto>(Ct))!;
        Assert.Equal("text/csv; charset=utf-8", preview.ContentType);
        Assert.Equal("\"'@Service\",count(*)\r\napi,2\r\nweb,1\r\n", Encoding.UTF8.GetString(preview.Content));
        Assert.Empty((await _admin.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!);
        Assert.Empty(_mailer.Messages);

        // Recipients aren't needed to preview.
        var noRecipients = await _admin.PostAsJsonAsync(
            "/api/reports/preview", new { title = "x", kind = "query", query = "@Level = 'Error'", format = "csv", intervalMinutes = 60, timeRange = "1h" }, Ct);
        Assert.Equal(HttpStatusCode.OK, noRecipients.StatusCode);
    }

    [Fact]
    public async Task One_email_goes_to_each_destination_without_repeating_an_address()
    {
        var dashboardId = await DashboardAsync();
        var first = await AlertTests.CreateChannel(_admin, "A team", "email", recipients: "ops@example.com, dev@example.com");
        var second = await AlertTests.CreateChannel(_admin, "B team", "email", recipients: "boss@example.com");
        var report = await CreateAsync(DashboardReport(dashboardId, recipients: "ops@example.com", channels: [first, second]));
        _mailer.Failing["“B team”"] = "550 mailbox unavailable";
        var outcome = await SendAsync(report.Id);
        Assert.Equal("partial", outcome.Status);
        Assert.Contains("B team", outcome.Error, StringComparison.Ordinal);
        Assert.Contains("550 mailbox unavailable", outcome.Error, StringComparison.Ordinal);
        Assert.Equal(["ops@example.com"], Sent().To.Mailboxes.Select(m => m.Address));
        Assert.Equal(["dev@example.com"], Sent().To.Mailboxes.Select(m => m.Address));
        Assert.Empty(_mailer.Messages);
        Assert.Equal("partial", (await GetAsync(report.Id)).LastStatus);
    }

    [Fact]
    public async Task A_report_reads_as_its_owner_and_fails_once_they_are_disabled()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor, "eddie");
        var dashboardId = await DashboardAsync();
        var report = await CreateAsync(DashboardReport(dashboardId), editor);
        Assert.Equal("eddie", report.OwnerName);

        var users = (await _admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!;
        var eddie = users.Single(u => u.UserName == "eddie");
        (await _admin.PatchAsJsonAsync($"/api/users/{eddie.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();

        var outcome = await SendAsync(report.Id);
        Assert.Equal("failed", outcome.Status);
        Assert.Contains("eddie, who is disabled", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(_mailer.Messages);

        // Saving it makes the admin its owner: it sends again.
        var saved = await _admin.PutAsJsonAsync($"/api/reports/{report.Id}", DashboardReport(dashboardId), Ct);
        Assert.Equal("admin", (await saved.Content.ReadFromJsonAsync<ReportDto>(Ct))!.OwnerName);
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
    }

    [Fact]
    public async Task Each_slot_runs_once_even_with_two_schedulers()
    {
        await IngestAsync();
        var dashboardId = await DashboardAsync();
        var report = await CreateAsync(DashboardReport(dashboardId));
        var scheduler = _server.Services.GetRequiredService<ReportScheduler>();

        // Nothing is due until the next slot: the one before the report was saved doesn't count.
        await scheduler.RunDueAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Empty(_mailer.Messages);

        var next = report.NextRunAt!.Value;
        await scheduler.RunDueAsync(next.AddSeconds(20), Ct);
        var message = Sent();
        Assert.Contains(TellTail.Reports.ReportSchedule.Format(next, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")), message.Subject, StringComparison.Ordinal);
        var ran = await GetAsync(report.Id);
        Assert.Equal("sent", ran.LastStatus);
        Assert.Equal(next.AddHours(1), ran.NextRunAt);
        Assert.False(ran.Running);

        // The same slot again: nothing.
        await scheduler.RunDueAsync(next.AddSeconds(40), Ct);
        Assert.Empty(_mailer.Messages);

        // Two nodes that both think they lead: one sends the next slot.
        await Task.WhenAll(scheduler.RunDueAsync(next.AddHours(1).AddSeconds(5), Ct), scheduler.RunDueAsync(next.AddHours(1).AddSeconds(5), Ct));
        Sent();
        Assert.Empty(_mailer.Messages);
    }

    [Fact]
    public async Task Missed_slots_run_once_late_or_are_skipped_past_the_window()
    {
        var dashboardId = await DashboardAsync();
        var report = await CreateAsync(DashboardReport(dashboardId));
        var scheduler = _server.Services.GetRequiredService<ReportScheduler>();
        var next = report.NextRunAt!.Value;

        // Down for three slots, back 5 minutes after the third: only it runs.
        await scheduler.RunDueAsync(next.AddHours(2).AddMinutes(5), Ct);
        Sent();
        Assert.Empty(_mailer.Messages);
        Assert.Equal(next.AddHours(3), (await GetAsync(report.Id)).NextRunAt);

        // Back 30 minutes after a slot (the window is 10): skipped, and recorded.
        await scheduler.RunDueAsync(next.AddHours(3).AddMinutes(30), Ct);
        Assert.Empty(_mailer.Messages);
        var skipped = await GetAsync(report.Id);
        Assert.Equal("skipped", skipped.LastStatus);
        Assert.Contains("Reports:MissedRunWindow", skipped.LastError, StringComparison.Ordinal);
        Assert.Equal(next.AddHours(4), skipped.NextRunAt);
    }

    [Fact]
    public async Task A_report_edited_while_it_is_made_is_sent_as_edited()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'", title: "API events"));
        _searches.Next = async () => await UpdateAsync(report.Id, QueryReport("@Service = 'web'", title: "Web events", recipients: "new@example.com"));
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(5), Ct);

        var message = Sent();
        Assert.Empty(_mailer.Messages);
        Assert.Equal(["new@example.com"], message.To.Mailboxes.Select(m => m.Address));
        Assert.StartsWith("Web events (", message.Subject, StringComparison.Ordinal);
        var csv = Encoding.UTF8.GetString(FakeReportMailer.Attachment(message).Content);
        Assert.Contains("hello", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", csv, StringComparison.Ordinal);
        var after = await GetAsync(report.Id);
        Assert.Equal("sent", after.LastStatus);
        Assert.False(after.Running);
    }

    [Fact]
    public async Task An_edit_saved_as_the_report_is_read_to_be_sent_is_not_mixed_with_the_one_before()
    {
        await IngestAsync();
        var old = await AlertTests.CreateChannel(_admin, "Old", "email", recipients: "old@example.com");
        var other = await AlertTests.CreateChannel(_admin, "Other", "email", recipients: "other@example.com");
        object Report(string title, int channel) => new
        {
            title,
            kind = "query",
            query = "@Service = 'api'",
            format = "csv",
            intervalMinutes = 60,
            timeRange = "24h",
            channels = new[] { channel },
        };
        var report = await CreateAsync(Report("Before", old));

        // The report is made; the edit is saved just before its channels are read to send it.
        _searches.Next = () =>
        {
            _claims.NextRead = async () => await UpdateAsync(report.Id, Report("After", other));
            return Task.CompletedTask;
        };
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(5), Ct);

        Assert.Null(_claims.NextRead);
        var message = Sent();
        Assert.Empty(_mailer.Messages);
        Assert.Equal(
            ("After", "other@example.com"),
            (message.Subject![..message.Subject!.IndexOf(" (", StringComparison.Ordinal)], Assert.Single(message.To.Mailboxes).Address));
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("reschedule")]
    [InlineData("delete")]
    public async Task A_report_disabled_rescheduled_or_deleted_while_it_is_made_is_not_sent(string change)
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        _searches.Next = async () =>
        {
            switch (change)
            {
                case "disable":
                    await UpdateAsync(report.Id, QueryReport("@Service = 'api'", enabled: false));
                    break;
                case "reschedule":
                    await UpdateAsync(report.Id, QueryReport("@Service = 'api'", intervalMinutes: 90));
                    break;
                default:
                    (await _admin.DeleteAsync($"/api/reports/{report.Id}", Ct)).EnsureSuccessStatusCode();
                    break;
            }
        };
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(5), Ct);

        Assert.Empty(_mailer.Messages);
        if (change != "delete")
        {
            var after = await GetAsync(report.Id);
            Assert.False(after.Running);
            Assert.Null(after.LastStatus);
        }
    }

    [Fact]
    public async Task A_slot_read_before_a_reschedule_is_not_claimed_after_it()
    {
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        var due = report.NextRunAt!.Value;

        // Between the scheduler's read of the report and its claim of the slot it found due, the report becomes a daily one
        // with the same last slot: the one due isn't a slot of it.
        var daily = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0 {due.UtcDateTime.AddHours(-1).Hour} * * *");
        _claims.Next = async () => await UpdateAsync(
            report.Id, new { title = "Levels", kind = "query", query = "@Service = 'api'", format = "csv", cron = daily, timeRange = "24h", recipients = "ops@example.com" });
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(due.AddSeconds(5), Ct);

        Assert.Null(_claims.Next);
        Assert.Empty(_mailer.Messages);
        var after = await GetAsync(report.Id);
        Assert.False(after.Running);
        Assert.Null(after.LastStatus);
        Assert.Equal(due.AddHours(23), after.NextRunAt);
    }

    [Fact]
    public async Task A_reschedule_saved_over_a_claim_ends_the_run()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        var due = report.NextRunAt!.Value;

        // The edit reads the report before the slot is claimed (so it reads as not running) and saves after. The service,
        // as the endpoint's transaction rules this out on SQLite (not on Postgres).
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _claims.NextSave = () => claimed.Task;
        var edit = Task.Run(async () =>
        {
            await using var scope = _server.Services.CreateAsyncScope();
            var (_, updated, _, _) = await scope.ServiceProvider.GetRequiredService<ReportService>().UpdateAsync(
                report.Id,
                new ReportInput("Levels", "query", Query: "@Service = 'api'", Format: "csv", IntervalMinutes: 90, TimeRange: "24h", Recipients: "ops@example.com"),
                ReportOwner.Server,
                Ct);
            Assert.NotNull(updated);
            saved.SetResult();
        }, Ct);
        while (_claims.NextSave is not null)
        {
            await Task.Delay(10, Ct);
        }

        _searches.Next = async () =>
        {
            claimed.SetResult();
            await saved.Task;
        };
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(due.AddSeconds(5), Ct);
        await edit;

        Assert.Empty(_mailer.Messages);
        var after = await GetAsync(report.Id);
        Assert.False(after.Running);
        Assert.Null(after.LastStatus);
        Assert.Equal("every 90 minutes", after.Schedule);
    }

    [Fact]
    public async Task A_reschedule_saved_after_a_slot_was_sent_does_not_send_it_again()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        var due = report.NextRunAt!.Value;
        var scheduler = _server.Services.GetRequiredService<ReportScheduler>();

        // The edit's new schedule starts at a slot before the one sent between its read of the report and its save. The
        // service, as above.
        _claims.NextSave = () => scheduler.RunDueAsync(due.AddSeconds(5), Ct);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var (_, updated, _, _) = await scope.ServiceProvider.GetRequiredService<ReportService>().UpdateAsync(
                report.Id,
                new ReportInput("Levels", "query", Query: "@Service = 'api'", Format: "csv", IntervalMinutes: 30, TimeRange: "24h", Recipients: "ops@example.com"),
                ReportOwner.Server,
                Ct);
            Assert.Equal(due, updated!.LastSlot);
        }

        Sent();
        await scheduler.RunDueAsync(due.AddSeconds(20), Ct);
        Assert.Empty(_mailer.Messages);
        Assert.Equal(due.AddMinutes(30), (await GetAsync(report.Id)).NextRunAt);
    }

    // Both slots are in the past, the older of them later by its zone's clock.
    [Theory]
    [InlineData("Europe/Berlin", "UTC")]
    [InlineData("America/New_York", "America/Chicago")]
    [InlineData("Asia/Tokyo", "Europe/Berlin")]
    [InlineData("America/Chicago", "America/New_York")]
    public async Task A_report_moved_to_another_time_zone_starts_at_the_next_run(string before, string after)
    {
        object Report(string zone) => new
        {
            title = "Levels",
            kind = "query",
            query = "@Service = 'api'",
            format = "csv",
            timeZone = zone,
            timeRange = "24h",
            recipients = "ops@example.com",
            cron = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0 {TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow.AddMinutes(-61), TimeZoneInfo.FindSystemTimeZoneById(after)).Hour} * * *"),
        };
        var report = await CreateAsync(Report(before));
        await UpdateAsync(report.Id, Report(after));

        Assert.True((await GetAsync(report.Id)).NextRunAt > DateTimeOffset.UtcNow);
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Empty(_mailer.Messages);
        Assert.Null((await GetAsync(report.Id)).LastStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_report_whose_owner_loses_access_while_it_is_made_is_not_sent(bool disabled)
    {
        await IngestAsync();
        var editor = _server.CreateAuthenticatedClient(Role.Editor, "eddie");
        var report = await CreateAsync(QueryReport("@Service = 'api'"), editor);
        var eddie = (await _admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "eddie");
        _searches.Next = async () =>
            (await _admin.PatchAsJsonAsync($"/api/users/{eddie.Id}", disabled ? new { disabled = true } : (object)new { role = "Viewer" }, Ct)).EnsureSuccessStatusCode();
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(5), Ct);

        Assert.Null(_searches.Next);
        Assert.Empty(_mailer.Messages);
        var after = await GetAsync(report.Id);
        Assert.Equal("failed", after.LastStatus);
        Assert.Contains(disabled ? "eddie, who is disabled" : "eddie, who is no longer an Editor", after.LastError, StringComparison.Ordinal);
    }

    // Saved as the check just before sending reads the owner, or their role: that check is one read, so it sees it.
    [Theory]
    [InlineData("report", "AspNetUsers")]
    [InlineData("owner", "AspNetUserRoles")]
    public async Task A_change_saved_during_the_last_check_before_sending_stops_it(string disabled, string read)
    {
        await IngestAsync();
        var editor = _server.CreateAuthenticatedClient(Role.Editor, "eddie");
        var report = await CreateAsync(QueryReport("@Service = 'api'"), editor);
        var eddie = (await _admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "eddie");
        _searches.Next = () =>
        {
            _claims.NextReadOf = (read, DisableAsync);
            return Task.CompletedTask;
        };
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(5), Ct);

        Assert.Null(_claims.NextReadOf);
        Assert.Empty(_mailer.Messages);
        Assert.Equal(disabled == "owner" ? "failed" : null, (await GetAsync(report.Id)).LastStatus);

        async Task DisableAsync()
        {
            if (disabled == "owner")
            {
                (await _admin.PatchAsJsonAsync($"/api/users/{eddie.Id}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
            }
            else
            {
                var response = await editor.PutAsJsonAsync($"/api/reports/{report.Id}", QueryReport("@Service = 'api'", enabled: false), Ct);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
            }
        }
    }

    // Another node's restore isn't seen by this one's MetadataRestoreGate: the report in its place, of the same version, was
    // never asked to be sent.
    [Fact]
    public async Task A_report_another_node_restores_over_while_it_is_sent_by_hand_is_not_sent()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        _searches.Next = async () =>
        {
            await using var scope = _server.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.ExecuteUpdateAsync(
                u => u.SetProperty(r => r.Title, "Restored").SetProperty(r => r.Recipients, "restored@example.com").SetProperty(r => r.SendingSince, (DateTimeOffset?)null), Ct);
        };
        var outcome = (await (await _admin.PostAsync($"/api/reports/{report.Id}/send", null, Ct)).Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;

        Assert.Null(_searches.Next);
        Assert.Empty(_mailer.Messages);
        Assert.Equal("failed", outcome.Status);
    }

    [Fact]
    public async Task An_outcome_saved_late_does_not_replace_a_later_runs()
    {
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        var runner = _server.Services.GetRequiredService<ReportRunner>();
        var readIn = _server.Services.GetRequiredService<MetadataRestoreGate>().Generation;
        var now = DateTimeOffset.UtcNow;
        var claim = new ReportClaim(now.AddMinutes(-1), now.AddSeconds(-30));
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.ExecuteUpdateAsync(
                u => u.SetProperty(r => r.LastSlot, claim.Slot).SetProperty(r => r.RunningSince, claim.Since), Ct);
        }

        await runner.SaveAsync(report.Id, new ReportOutcome(ReportRunStatus.Failed, "No mail server.", now), readIn, claim: null);
        Assert.True((await GetAsync(report.Id)).Running);
        await runner.SaveAsync(report.Id, new ReportOutcome(ReportRunStatus.Sent, null, now.AddSeconds(-10)), readIn, claim);

        var after = await GetAsync(report.Id);
        Assert.Equal(("failed", "No mail server.", false), (after.LastStatus, after.LastError, after.Running));
        await runner.SaveAsync(report.Id, new ReportOutcome(ReportRunStatus.Sent, null, now.AddSeconds(10)), readIn, claim: null);
        Assert.Equal("sent", (await GetAsync(report.Id)).LastStatus);
    }

    // A run that isn't on time (here days ahead of the clock) counts what one on time would.
    [Theory]
    [InlineData("@Timestamp < now() - 1d", "ok")]
    [InlineData("@Timestamp > now() - 1d", null)]
    [InlineData("select count(*) where @Timestamp < now() - 1d", "3")]
    [InlineData("select count(*) where @Timestamp > now() - 1d", "0")]
    public async Task A_query_runs_as_of_the_slot(string query, string? holds)
    {
        await IngestAsync();
        var slot = DateTimeOffset.UtcNow.AddDays(3);
        var report = await CreateAsync(new
        {
            title = "Levels",
            kind = "query",
            query,
            format = "csv",
            cron = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0 12 {slot.Day} {slot.Month} *"),
            timeRange = "7d",
            recipients = "ops@example.com",
        });
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(5), Ct);

        var attachment = Assert.IsAssignableFrom<MimeKit.MimePart>(Assert.Single(Sent().Attachments));
        using var content = new MemoryStream();
        attachment.Content!.DecodeTo(content, Ct);
        var lines = System.Text.Encoding.UTF8.GetString(content.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (holds is null)
        {
            Assert.Single(lines);
        }
        else
        {
            Assert.Contains(lines.Skip(1), l => l.Contains(holds, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_report_waits_its_turn_behind_the_one_due_longest_and_is_not_skipped_for_waiting()
    {
        await using var server = Server(("Reports:MaxConcurrency", "1"), ("Reports:MissedRunWindow", "00:00:00"));
        var admin = server.CreateAuthenticatedClient();
        var scheduler = server.Services.GetRequiredService<ReportScheduler>();
        var due = new Dictionary<string, DateTimeOffset>();
        foreach (var (title, minutes) in new[] { ("Often", 5), ("Hourly", 60), ("Hourly too", 60) })
        {
            due[title] = (await CreateAsync(QueryReport("@Service = 'api'", title: title, intervalMinutes: minutes), admin)).NextRunAt!.Value;
        }

        // On the hour all three are due: one at a time, in order.
        var term = new ReportScheduler.Term();
        var hour = due["Hourly"];
        var held = new TaskCompletionSource();
        _mailer.Held = held.Task;
        await scheduler.StartDueAsync(hour.AddSeconds(5), term, Ct);
        await scheduler.StartDueAsync(hour.AddSeconds(20), term, Ct);
        Assert.Single(term.Running);

        // Ten minutes on, the frequent one is due again: the hourly ones were first. They are late for a window of none,
        // but only from waiting.
        _mailer.Held = Task.CompletedTask;
        held.SetResult();
        await Task.WhenAll(term.Running.Values);
        for (var tick = 0; tick < 3; tick++)
        {
            await scheduler.StartDueAsync(hour.AddMinutes(10).AddSeconds(5 + (15 * tick)), term, Ct);
            await Task.WhenAll(term.Running.Values);
        }

        Assert.Equal(["Often", "Hourly", "Hourly too", "Often"], _mailer.Messages.Select(m => m.Subject![..m.Subject!.IndexOf(" (", StringComparison.Ordinal)]));
        Assert.All((await admin.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!, r => Assert.Equal("sent", r.LastStatus));
    }

    [Fact]
    public async Task With_no_window_a_run_a_tick_late_still_goes()
    {
        await using var server = Server(("Reports:MissedRunWindow", "00:00:00"));
        var report = await CreateAsync(QueryReport("@Service = 'api'"), server.CreateAuthenticatedClient());
        await server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(14), Ct);
        Sent();
    }

    [Fact]
    public async Task Send_now_goes_on_and_is_recorded_when_whoever_asked_goes_away()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _searches.Next = gone.CancelAsync;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _admin.PostAsync($"/api/reports/{report.Id}/send", null, gone.Token));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string? audited = null;
        while (audited is null)
        {
            await Task.Delay(20, timeout.Token);
            await using var scope = _server.Services.CreateAsyncScope();
            audited = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries
                .Where(e => e.Action == "report.send").Select(e => e.Details).SingleOrDefaultAsync(timeout.Token);
        }

        Assert.Equal("Send now: sent", audited);
        Sent();
        Assert.Equal("sent", (await GetAsync(report.Id)).LastStatus);
    }

    // Whoever lost the answer to Send now (a proxy that gave up on it, say) and tries again doesn't email it twice.
    [Fact]
    public async Task A_report_being_sent_by_hand_is_not_sent_again_meanwhile()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        HttpStatusCode? again = null;
        var title = "";
        var running = false;
        _searches.Next = async () =>
        {
            var response = await _admin.PostAsync($"/api/reports/{report.Id}/send", null, Ct);
            again = response.StatusCode;
            title = await response.Content.ReadAsStringAsync(Ct);
            running = (await GetAsync(report.Id)).Running;
        };
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        Assert.Equal(HttpStatusCode.Conflict, again);
        Assert.Contains("being sent already", title, StringComparison.Ordinal);
        Assert.True(running);
        Sent();
        Assert.Empty(_mailer.Messages);

        // Over: it can go again.
        Assert.False((await GetAsync(report.Id)).Running);
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        Sent();

        // So it can when the node sending it stopped, once it could no longer be going on.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var since = DateTimeOffset.UtcNow.AddMinutes(-10);
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.ExecuteUpdateAsync(u => u.SetProperty(r => r.SendingSince, since), Ct);
        }

        Assert.False((await GetAsync(report.Id)).Running);
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        Sent();
    }

    // A value no scale fits: that panel says so, and the report still goes with the others.
    [Fact]
    public async Task A_panel_that_cannot_be_drawn_is_noted_and_the_report_still_goes()
    {
        (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", new[] { new { level = "Error", message = "wide", low = -1.7e308, high = 1.7e308 } }, Ct)).EnsureSuccessStatusCode();
        var created = await _admin.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Extremes",
                timeRange = "1h",
                panels = new object[]
                {
                    new { title = "Wide", query = "select min(low), max(high) group by time(1h)", visualization = "chart", width = 6, height = 2 },
                    new { title = "By level", query = "select count(*) group by @Level", visualization = "bar", width = 6, height = 2 },
                },
            },
            Ct);
        var dashboardId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var outcome = await SendAsync((await CreateAsync(DashboardReport(dashboardId))).Id);
        Assert.Equal("sent", outcome.Status);
        Assert.Contains("Couldn't draw “Wide”", outcome.Error, StringComparison.Ordinal);
        Sent();
    }

    [Fact]
    public async Task A_run_whose_node_stopped_is_recorded_as_failed()
    {
        var dashboardId = await DashboardAsync();
        var report = await CreateAsync(DashboardReport(dashboardId));
        var since = DateTimeOffset.UtcNow.AddMinutes(-10);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            await db.Reports.Where(r => r.Id == report.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.RunningSince, since), Ct);
        }

        // It reads so before the scheduler records it, as that may be off.
        var before = await GetAsync(report.Id);
        Assert.Equal(("failed", false), (before.LastStatus, before.Running));
        Assert.Contains("The node running it stopped before it finished", before.LastError, StringComparison.Ordinal);

        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(DateTimeOffset.UtcNow, Ct);
        var after = await GetAsync(report.Id);
        Assert.Equal(("failed", false), (after.LastStatus, after.Running));
        Assert.Contains("The next run goes as usual", after.LastError, StringComparison.Ordinal);
        Assert.Empty(_mailer.Messages);
    }

    [Fact]
    public async Task A_run_whose_node_stopped_does_not_hide_a_send_since()
    {
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        var since = DateTimeOffset.UtcNow.AddMinutes(-4);
        async Task<DateTimeOffset?> MarkAsync(DateTimeOffset? at)
        {
            await using var scope = _server.Services.CreateAsyncScope();
            var reports = scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports;
            if (at is not null)
            {
                await reports.ExecuteUpdateAsync(u => u.SetProperty(r => r.RunningSince, at), Ct);
            }

            return await reports.Select(r => r.RunningSince).SingleAsync(Ct);
        }

        // Cut off, but not for long enough to know; sent by hand meanwhile.
        await MarkAsync(since);
        Assert.True((await GetAsync(report.Id)).Running);
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);

        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(since.AddMinutes(7), Ct);
        Assert.Null(await MarkAsync(null));
        var after = await GetAsync(report.Id);
        Assert.Equal(("sent", false), (after.LastStatus, after.Running));
    }

    [Fact]
    public async Task An_address_is_repeated_only_if_it_did_not_get_the_report_yet()
    {
        var first = await AlertTests.CreateChannel(_admin, "A team", "email", recipients: "Ops on call <OPS@example.com>, dev@example.com");
        var second = await AlertTests.CreateChannel(_admin, "B team", "email", recipients: "dev@example.com, boss@example.com");
        var report = await CreateAsync(new
        {
            title = "Levels",
            kind = "query",
            query = "select count(*) group by @Level",
            format = "csv",
            intervalMinutes = 60,
            timeRange = "24h",
            recipients = "ops@example.com, The same <ops@example.com>",
            channels = new[] { first, second },
        });

        // However the address is written, one email.
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        Assert.Equal(["ops@example.com"], Sent().To.Mailboxes.Select(m => m.Address));
        Assert.Equal(["dev@example.com"], Sent().To.Mailboxes.Select(m => m.Address));
        Assert.Equal(["boss@example.com"], Sent().To.Mailboxes.Select(m => m.Address));

        // Where the first didn't get through, the next has them still.
        _mailer.Failing["recipients"] = "451 try later";
        _mailer.Failing["“A team”"] = "451 try later";
        var outcome = await SendAsync(report.Id);
        Assert.Equal("partial", outcome.Status);
        Assert.Equal(["dev@example.com", "boss@example.com"], Sent().To.Mailboxes.Select(m => m.Address));
        Assert.Empty(_mailer.Messages);
    }

    [Fact]
    public async Task A_report_fails_once_its_owner_is_no_longer_an_editor()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor, "eddie");
        var report = await CreateAsync(QueryReport("@Level = 'Error'"), editor);
        var eddie = (await _admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "eddie");
        (await _admin.PatchAsJsonAsync($"/api/users/{eddie.Id}", new { role = Role.Viewer }, Ct)).EnsureSuccessStatusCode();

        var outcome = await SendAsync(report.Id);
        Assert.Equal("failed", outcome.Status);
        Assert.Contains("eddie, who is no longer an Editor", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(_mailer.Messages);
    }

    [Fact]
    public async Task A_report_saved_while_sign_in_is_off_runs_until_it_is_on()
    {
        await using (var open = Server(("Auth:Enabled", "false")))
        {
            var client = open.CreateClient();
            client.DefaultRequestHeaders.Add("X-TellTail-Csrf", "1");
            var ownerless = await CreateAsync(QueryReport("@Level = 'Error'"), client);
            Assert.Null(ownerless.OwnerName);
            var sent = (await (await client.PostAsync($"/api/reports/{ownerless.Id}/send", null, Ct)).Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;
            Assert.Equal("sent", sent.Status);
            Sent();
        }

        var report = await CreateAsync(QueryReport("@Level = 'Error'"));
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.OwnerId, (string?)null).SetProperty(r => r.OwnerName, (string?)null), Ct);
        }

        var outcome = await SendAsync(report.Id);
        Assert.Equal("failed", outcome.Status);
        Assert.Contains("saved while sign-in was off", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(_mailer.Messages);
    }

    [Fact]
    public async Task A_report_with_no_one_to_go_to_has_failed_not_sent()
    {
        var report = await CreateAsync(QueryReport("@Level = 'Error'"));
        foreach (var (recipients, message) in new[] { (null, "no one to go to"), ("not an address", "not a list of email addresses") })
        {
            await using (var scope = _server.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.ExecuteUpdateAsync(u => u.SetProperty(r => r.Recipients, recipients), Ct);
            }

            var outcome = await SendAsync(report.Id);
            Assert.Equal("failed", outcome.Status);
            Assert.Contains(message, outcome.Error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_empty_query_sends_every_event()
    {
        await IngestAsync();
        var report = await CreateAsync(QueryReport(""));
        Assert.Equal("", report.Query);
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        var message = Sent();
        Assert.Equal(4, Encoding.UTF8.GetString(FakeReportMailer.Attachment(message).Content).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Contains("Query: every event", message.TextBody, StringComparison.Ordinal);
        Assert.Contains("https://telltail.example.com/events?from=", message.TextBody, StringComparison.Ordinal);

        // Left out altogether it is a mistake.
        var none = await _admin.PostAsJsonAsync("/api/reports", QueryReport(null), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("Give a query", await none.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_search_reads_about_as_many_events_as_still_fit()
    {
        await using var server = Server(("Reports:MaxAttachmentBytes", "65536"));
        var admin = server.CreateAuthenticatedClient();
        var events = Enumerable.Range(0, 200).Select(i => new { level = "Information", service = "api", message = $"{i:000} " + new string('x', 500) });
        (await server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        var report = await CreateAsync(QueryReport("@Service = 'api'"), admin);
        _searches.Limits.Clear();
        var outcome = (await (await admin.PostAsync($"/api/reports/{report.Id}/send", null, Ct)).Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;

        Assert.Equal("sent", outcome.Status);
        Assert.Contains("as many as fit", outcome.Error, StringComparison.Ordinal);
        var content = FakeReportMailer.Attachment(Sent()).Content;
        Assert.InRange(content.Length, 64_000, 65_536);
        Assert.Equal(50, _searches.Limits.First());
        Assert.All(_searches.Limits, limit => Assert.InRange(limit, 1, 100));
        Assert.Equal(2, _searches.Limits.Count);
    }

    [Fact]
    public async Task A_time_range_over_the_server_limit_is_refused_but_a_25_hour_day_is_cut()
    {
        await using var server = Server(("Query:MaxRange", "1.00:00:00"));
        var admin = server.CreateAuthenticatedClient();
        foreach (var tooLong in new[] { "25h", "this-week", "previous-month" })
        {
            var refused = await admin.PostAsJsonAsync("/api/reports", QueryReport("@Level = 'Error'", timeRange: tooLong), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("at most 1 day", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        var dto = await CreateAsync(QueryReport("@Level = 'Error'", timeRange: "previous-day"), admin);
        await using var scope = server.Services.CreateAsyncScope();
        var report = (await scope.ServiceProvider.GetRequiredService<ReportService>().GetAsync(dto.Id, Ct))!;
        report.TimeZone = "Europe/Berlin";
        var runner = server.Services.GetRequiredService<ReportRunner>();

        // 25 October 2026, when the clocks went back in Berlin.
        var build = await runner.BuildAsync(report, Everything, new DateTimeOffset(2026, 10, 26, 7, 0, 0, TimeSpan.Zero), Ct);
        Assert.NotNull(build.Attachment);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 23, 0, 0, TimeSpan.Zero), build.To);
        Assert.Equal(TimeSpan.FromDays(1), build.To - build.From);
        Assert.Contains("clocks went back", Assert.Single(build.Notes), StringComparison.Ordinal);

        Assert.Empty((await runner.BuildAsync(report, Everything, new DateTimeOffset(2026, 10, 28, 7, 0, 0, TimeSpan.Zero), Ct)).Notes);
    }

    /// <summary>An Editor under a policy: only the web service's events, without <c>email</c>.</summary>
    private async Task<HttpClient> RestrictedEditorAsync()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var response = await _admin.PostAsJsonAsync(
            "/api/access-policies", new { name = "Web only", filter = "@Service = 'web'", hiddenAttributes = new[] { "email" }, roles = new[] { Role.Editor } }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return editor;
    }

    private static string Csv(MimeKit.MimeMessage message) => Encoding.UTF8.GetString(FakeReportMailer.Attachment(message).Content);

    // Council r1 (Sol), #428: an owner whose policy has only a metric filter gets the series it allows in a query report,
    // never another tenant's, and a dashboard's metric panel reads through it rather than failing.
    [Fact]
    public async Task A_metric_report_holds_only_the_series_its_owners_metric_filter_allows()
    {
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var policy = await _admin.PostAsJsonAsync("/api/access-policies", new { name = "Tenant a", metricFilter = "tenant = 'a'", roles = new[] { Role.Editor } }, Ct);
        Assert.True(policy.StatusCode == HttpStatusCode.Created, await policy.Content.ReadAsStringAsync(Ct));
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        MetricPoint Cpu(string tenant, double value) => new()
        {
            Name = "cpu",
            Type = MetricType.Gauge,
            Timestamp = at,
            Value = value,
            Service = "api",
            Resource = new Dictionary<string, string> { ["service.name"] = "api" },
            Attributes = new Dictionary<string, JsonElement> { ["tenant"] = JsonSerializer.SerializeToElement(tenant) },
            IngestedAt = at,
        };
        await _server.Services.GetRequiredService<IMetricStore>().AppendAsync([Cpu("a", 2), Cpu("b", 100)], Ct);

        var cpu = await CreateAsync(QueryReport("metric sum(cpu) group by tenant", title: "CPU"), editor);
        Assert.Equal("sent", (await SendAsync(cpu.Id)).Status);
        var csv = Csv(Sent());
        Assert.Contains("a,2", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("100", csv, StringComparison.Ordinal);

        var dashboard = await _admin.PostAsJsonAsync(
            "/api/dashboards",
            new { title = "CPU", panels = new[] { new { title = "Tenants", query = "metric sum(cpu) group by tenant", visualization = "table", width = 6, height = 2 } } },
            Ct);
        Assert.Equal(HttpStatusCode.Created, dashboard.StatusCode);
        var shown = await CreateAsync(DashboardReport((await dashboard.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32()), editor);
        var sent = await SendAsync(shown.Id);
        Assert.Equal("sent", sent.Status);
        // Its metric panel reads through the metric filter (the scoped reader the query report used), not refused.
        Assert.Null(sent.Error);
        Sent();
    }

    [Fact]
    public async Task A_report_holds_only_what_its_owner_may_read()
    {
        (await _server.CreateClient().PostAsJsonAsync(
            "/api/ingest/json",
            new[]
            {
                new { level = "Error", service = "api", message = "api boom", email = "a@private.test" },
                new { level = "Information", service = "web", message = "web page", email = "w@private.test" },
            },
            Ct)).EnsureSuccessStatusCode();
        (await _admin.PostAsJsonAsync("/api/computed-fields", new { name = "n", kind = "expression", expression = "to_number(@Level)" }, Ct)).EnsureSuccessStatusCode();
        var editor = await RestrictedEditorAsync();

        // Sent by the Admin, a search, an aggregate and a dashboard read as the editor who saved them.
        var search = await CreateAsync(QueryReport("", title: "Events"), editor);
        Assert.Equal("sent", (await SendAsync(search.Id)).Status);
        var events = Csv(Sent());
        Assert.Contains("web page", events, StringComparison.Ordinal);
        Assert.True(!events.Contains("api", StringComparison.Ordinal), events);
        Assert.DoesNotContain("private", events, StringComparison.Ordinal);

        var counts = await CreateAsync(QueryReport("select count(*) group by @Service"), editor);
        await SendAsync(counts.Id);
        Assert.Equal("\"'@Service\",count(*)\r\nweb,1\r\n", Csv(Sent()));

        // Metrics (their policy filters only on @Service): web's series only, without the one that carries email (#399).
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        MetricPoint Cpu(string service, double value, params (string Key, string Value)[] attributes) => new()
        {
            Name = "cpu",
            Type = MetricType.Gauge,
            Timestamp = at,
            Value = value,
            Service = service,
            Resource = new Dictionary<string, string> { ["service.name"] = service },
            Attributes = attributes.ToDictionary(a => a.Key, a => JsonSerializer.SerializeToElement(a.Value)),
            IngestedAt = at,
        };
        await _server.Services.GetRequiredService<IMetricStore>().AppendAsync([Cpu("web", 2), Cpu("web", 50, ("email", "w@private.test")), Cpu("api", 100)], Ct);
        var cpu = await CreateAsync(QueryReport("metric sum(cpu) group by @Service", title: "CPU"), editor);
        Assert.Equal("sent", (await SendAsync(cpu.Id)).Status);
        Assert.Equal("\"'@Service\",sum(cpu)\r\nweb,2\r\n", Csv(Sent()));

        var dashboard = await _admin.PostAsJsonAsync(
            "/api/dashboards",
            new
            {
                title = "Mixed",
                panels = new[]
                {
                    new { title = "Values", query = "select count(*) group by email", visualization = "table", width = 6, height = 2 },
                    new { title = "Series", query = "metric avg(cpu) group by time(1h)", visualization = "chart", width = 6, height = 2 },
                    new { title = "Fine", query = "select count(*)", visualization = "value", width = 6, height = 2 },
                },
            },
            Ct);
        Assert.Equal(HttpStatusCode.Created, dashboard.StatusCode);
        var dashboardId = (await dashboard.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var shown = await CreateAsync(DashboardReport(dashboardId), editor);
        var sent = await SendAsync(shown.Id);
        Assert.Equal("sent", sent.Status);
        // The metric panel reads web's series (#399); only the one reading email fails.
        Assert.DoesNotContain("“Series”", sent.Error, StringComparison.Ordinal);
        Assert.Contains("email is hidden from you by an access policy", sent.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("“Fine”", sent.Error, StringComparison.Ordinal);
        Sent();

        // What they can't read at all fails, saying so.
        var hidden = await CreateAsync(QueryReport("select count(*) group by email", title: "Hidden"), editor);
        Assert.Contains("hidden from you", (await SendAsync(hidden.Id)).Error, StringComparison.Ordinal);
        Assert.Empty(_mailer.Messages);

        // Saved by the Admin, it reads as them.
        await UpdateAsync(counts.Id, QueryReport("select count(*) group by @Service order by @Service"));
        await SendAsync(counts.Id);
        Assert.Equal("\"'@Service\",count(*)\r\napi,1\r\nweb,1\r\n", Csv(Sent()));

        // Why a run failed can quote what it read: not to those who read through other policies, whoever owns it now.
        var quoting = await _admin.PostAsJsonAsync("/api/dashboards", new
        {
            title = "Quoting",
            variables = new[] { new { name = "svc", kind = "query", query = "select count(*) group by @Service order by @Service" } },
            panels = new[] { new { title = "P", query = "select count(*) where $n = {{svc}}", visualization = "value", width = 6, height = 2 } },
        }, Ct);
        Assert.True(quoting.StatusCode == HttpStatusCode.Created, await quoting.Content.ReadAsStringAsync(Ct));
        var quotingId = (await quoting.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var failing = await CreateAsync(DashboardReport(quotingId));
        Assert.Contains("'api' is text", (await SendAsync(failing.Id)).Error, StringComparison.Ordinal);
        Assert.Contains("'api' is text", (await GetAsync(failing.Id)).LastError, StringComparison.Ordinal);
        var byEditor = (await (await editor.PostAsync($"/api/reports/{failing.Id}/send", null, Ct)).Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;
        Assert.Equal(("sent", ReportOutcome.HiddenError), (byEditor.Status, byEditor.Error));
        async Task<string?> ShownAsync() => (await editor.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!.Single(r => r.Id == failing.Id).LastError;
        Assert.Equal(ReportOutcome.HiddenError, await ShownAsync());
        (await editor.PutAsJsonAsync($"/api/reports/{failing.Id}", DashboardReport(quotingId), Ct)).EnsureSuccessStatusCode();
        Assert.Equal(ReportOutcome.HiddenError, await ShownAsync());
        Assert.Contains("'web' is text", (await SendAsync(failing.Id)).Error, StringComparison.Ordinal);
        Assert.Contains("'web' is text", await ShownAsync(), StringComparison.Ordinal);
        _mailer.Messages.Clear();

        // A preview reads as who asks for it.
        async Task<string> PreviewAsync(HttpClient client)
        {
            var response = await client.PostAsJsonAsync("/api/reports/preview", QueryReport("select count(*)"), Ct);
            response.EnsureSuccessStatusCode();
            return Encoding.UTF8.GetString((await response.Content.ReadFromJsonAsync<ReportPreviewDto>(Ct))!.Content);
        }

        Assert.Equal("count(*)\r\n1\r\n", await PreviewAsync(editor));
        Assert.Equal("count(*)\r\n2\r\n", await PreviewAsync(_admin));
    }

    /// <summary>As a dashboard's panels do, a report's queries read a rollup that matches with its owner's policies in them (#180).</summary>
    [Fact]
    public async Task A_report_reads_rollups_as_its_owner_may()
    {
        var old = DateTimeOffset.UtcNow.AddDays(-3);
        async Task IngestOldAsync() => (await _server.CreateClient().PostAsJsonAsync(
            "/api/ingest/json",
            new[] { "api", "api", "web" }.Select(service => new { timestamp = old.ToString("O", System.Globalization.CultureInfo.InvariantCulture), service, message = "m" }),
            Ct)).EnsureSuccessStatusCode();
        await IngestOldAsync();
        var created = await _admin.PostAsJsonAsync("/api/rollups", new { name = "Services", query = "select count(*) group by @Service", interval = "1h" }, Ct);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        Assert.Null((await _server.Services.GetRequiredService<RollupRunner>().RunAsync(DateTimeOffset.UtcNow, Ct)).Error);
        var editor = await RestrictedEditorAsync();

        // Events that arrived since, not built in yet: only a query that reads the events counts them.
        await IngestOldAsync();
        const string Query = "select count(*) group by @Service order by @Service";
        var all = await CreateAsync(QueryReport(Query, timeRange: "7d"));
        Assert.Equal("sent", (await SendAsync(all.Id)).Status);
        Assert.Equal("\"'@Service\",count(*)\r\napi,2\r\nweb,1\r\n", Csv(Sent()));
        var theirs = await CreateAsync(QueryReport(Query, title: "Theirs", timeRange: "7d"), editor);
        Assert.Equal("sent", (await SendAsync(theirs.Id)).Status);
        Assert.Equal("\"'@Service\",count(*)\r\nweb,1\r\n", Csv(Sent()));

        // The rollup can't apply this filter: the events answer.
        var events = await CreateAsync(QueryReport("select count(*) where @Message = 'm'", title: "Events", timeRange: "7d"), editor);
        Assert.Equal("sent", (await SendAsync(events.Id)).Status);
        Assert.Equal("count(*)\r\n2\r\n", Csv(Sent()));
    }

    [Fact]
    public async Task A_report_whose_owners_access_changes_while_it_is_made_is_made_again()
    {
        await IngestAsync();
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var report = await CreateAsync(QueryReport("", title: "Events"), editor);
        _searches.Next = async () => (await _admin.PostAsJsonAsync(
            "/api/access-policies", new { name = "Web only", filter = "@Service = 'web'", roles = new[] { Role.Editor } }, Ct)).EnsureSuccessStatusCode();

        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        Assert.Null(_searches.Next);
        var csv = Csv(Sent());
        Assert.Contains("hello", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", csv, StringComparison.Ordinal);
        Assert.Empty(_mailer.Messages);
    }

    // Any of these could have what the Admin reads sent to the editor, or read something else as the Admin.
    [Fact]
    public async Task A_restricted_editor_cant_change_what_reports_that_read_more_go_through()
    {
        var editor = await RestrictedEditorAsync();
        async Task<int> PostAsync(HttpClient client, string path, object body)
        {
            var response = await client.PostAsJsonAsync(path, body, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        }

        static object Dashboard(string title, string query) => new { title, panels = new[] { new { title = "P", query, visualization = "table", width = 6, height = 2 } } };
        static object Field(string name, string expression = "@Service") => new { name, kind = "expression", expression };
        static object Channel(string name, string recipients) => new { name, kind = "email", recipients };
        var (inPanel, inQuery, inSignal) = (
            await PostAsync(_admin, "/api/computed-fields", Field("p")), await PostAsync(_admin, "/api/computed-fields", Field("q")), await PostAsync(_admin, "/api/computed-fields", Field("s")));
        var signal = await PostAsync(_admin, "/api/signals", new { title = "Mine", filter = "$s = 'web'" });
        var dashboard = await PostAsync(_admin, "/api/dashboards", Dashboard("Ops", "select count(*) group by $p"));
        var channel = await PostAsync(_admin, "/api/alerts/channels", Channel("Team", "team@example.com"));
        var shows = await CreateAsync(DashboardReport(dashboard, channels: [channel]));
        var reads = await CreateAsync(QueryReport("select count(*) group by $q", [signal]));

        async Task<HttpStatusCode> PutAsync(string path, object body) => (await editor.PutAsJsonAsync(path, body, Ct)).StatusCode;
        async Task<HttpStatusCode[]> ChangeAllAsync() =>
        [
            await PutAsync($"/api/dashboards/{dashboard}", Dashboard("Ops", "select count(*) group by @Message")),
            await PutAsync($"/api/signals/{signal}", new { title = "Mine", filter = "@Service = 'api' or $s = 'web'" }),
            await PutAsync($"/api/computed-fields/{inPanel}", Field("p", "@Message")),
            await PutAsync($"/api/computed-fields/{inQuery}", Field("q", "@Message")),
            await PutAsync($"/api/computed-fields/{inSignal}", Field("s", "@Message")),
            await PutAsync($"/api/alerts/channels/{channel}", Channel("Team", "editor@example.com")),
        ];
        Assert.All(await ChangeAllAsync(), status => Assert.Equal(HttpStatusCode.Forbidden, status));
        foreach (var template in new[]
        {
            """{"kind":"Dashboard","version":1,"spec":{"title":"Ops","panels":[{"title":"P","query":"select count(*) group by @Message","visualization":"table","width":6,"height":2}]}}""",
            """{"kind":"Signal","version":1,"spec":{"title":"Mine","filter":"@Level = 'Error'"}}""",
            """{"kind":"Channel","version":1,"spec":{"name":"Team","kind":"email","recipients":"editor@example.com"}}""",
        })
        {
            var imported = await editor.PostAsync("/api/templates/import", new StringContent(template, Encoding.UTF8, "application/json"), Ct);
            Assert.Contains("eports", await imported.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        var listed = Assert.Single((await _admin.GetFromJsonAsync<List<JsonElement>>("/api/alerts/channels", Ct))!);
        Assert.Equal("team@example.com", listed.GetProperty("recipients").GetString());

        // Read as someone under the same policy, all but the channel are theirs to change; read as them, that too.
        (await _admin.PostAsJsonAsync("/api/users", new { userName = "other", password = TellTailFactory.AdminPassword, role = Role.Editor }, Ct)).EnsureSuccessStatusCode();
        var other = _server.CreateClient();
        other.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        (await other.PostAsJsonAsync("/api/auth/login", new { userName = "other", password = TellTailFactory.AdminPassword }, Ct)).EnsureSuccessStatusCode();
        async Task SaveAsync(HttpClient client)
        {
            foreach (var (id, report) in new[] { (shows.Id, DashboardReport(dashboard, channels: [channel])), (reads.Id, QueryReport("select count(*) group by $q", [signal])) })
            {
                var saved = await client.PutAsJsonAsync($"/api/reports/{id}", report, Ct);
                Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync(Ct));
            }
        }

        await SaveAsync(other);
        Assert.Equal([.. Enumerable.Repeat(HttpStatusCode.OK, 5), HttpStatusCode.Forbidden], await ChangeAllAsync());
        await SaveAsync(editor);
        Assert.All(await ChangeAllAsync(), status => Assert.Equal(HttpStatusCode.OK, status));
    }

    // Imported, a report reads as the importer: taking over one that reads more would let them change what it sends.
    [Fact]
    public async Task A_restricted_editors_template_import_cant_update_a_report_that_reads_more()
    {
        var editor = await RestrictedEditorAsync();
        var everything = await CreateAsync(QueryReport("", title: "Everything"));
        static StringContent Template(string title, string timeRange) => new(
            $$$"""{"kind":"Report","version":1,"spec":{"title":"{{{title}}}","kind":"query","format":"csv","intervalMinutes":60,"timeRange":"{{{timeRange}}}","recipients":"editor@example.com"}}""",
            Encoding.UTF8,
            "application/json");

        var refused = await editor.PostAsync("/api/templates/import", Template("everything", "7d"), Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var item = (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("items")[0];
        Assert.Contains("reads what an access policy keeps from you", item.GetProperty("errors").GetProperty("title")[0].GetString(), StringComparison.Ordinal);
        var kept = await GetAsync(everything.Id);
        Assert.Equal(TellTailFactory.AdminUserName, kept.OwnerName);
        Assert.Equal("24h", kept.TimeRange);

        // A title of their own creates theirs, read as them; theirs, they update.
        Assert.Equal(HttpStatusCode.OK, (await editor.PostAsync("/api/templates/import", Template("Mine", "24h"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await editor.PostAsync("/api/templates/import", Template("Mine", "7d"), Ct)).StatusCode);
        var mine = Assert.Single((await _admin.GetFromJsonAsync<List<ReportDto>>("/api/reports", Ct))!, r => r.Title == "Mine");
        Assert.Equal("editor", mine.OwnerName);
        Assert.Equal("7d", mine.TimeRange);

        // Their export holds only the reports they could import again, so it imports as it is.
        var exported = await editor.GetStringAsync("/api/templates/export?kinds=reports", Ct);
        Assert.Contains("\"Mine\"", exported, StringComparison.Ordinal);
        Assert.DoesNotContain("Everything", exported, StringComparison.Ordinal);
        Assert.Equal(
            HttpStatusCode.OK,
            (await editor.PostAsync("/api/templates/import?dryRun=true", new StringContent(exported, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        // Read as someone no policy restricts, the Admin's import may.
        Assert.Equal(HttpStatusCode.OK, (await _admin.PostAsync("/api/templates/import", Template("Mine", "1h"), Ct)).StatusCode);
        Assert.Equal(TellTailFactory.AdminUserName, (await GetAsync(mine.Id)).OwnerName);

        // A title a report they can't export shares still makes their export ambiguous: refused, as an import would be.
        await CreateAsync(QueryReport("", title: "EVERYTHING"));
        Assert.Equal(HttpStatusCode.Conflict, (await editor.GetAsync("/api/templates/export?kinds=reports", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_computed_field_a_report_uses_cannot_be_deleted()
    {
        var field = await _admin.PostAsJsonAsync("/api/computed-fields", new { name = "kb", kind = "expression", expression = "Bytes / 1024" }, Ct);
        Assert.Equal(HttpStatusCode.Created, field.StatusCode);
        var id = (await field.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await CreateAsync(QueryReport("select sum($kb) group by @Service", title: "Traffic"));
        var response = await _admin.DeleteAsync($"/api/computed-fields/{id}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("report “Traffic”", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reports_need_email_set_up()
    {
        var settings = new Dictionary<string, string>(Settings());
        settings.Remove("Alerts:Email:Host");
        await using var server = TellTailFactory.With(settings);
        var admin = server.CreateAuthenticatedClient();
        Assert.False((await admin.GetFromJsonAsync<ReportConfigDto>("/api/reports/config", Ct))!.EmailConfigured);
        var response = await admin.PostAsJsonAsync("/api/reports", QueryReport("@Level = 'Error'"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Email isn't set up", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_report_can_be_disabled_once_email_is_no_longer_set_up()
    {
        var report = await CreateAsync(QueryReport("@Level = 'Error'"));
        var email = _server.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<TellTail.Alerts.AlertOptions>>().Value.Email;
        email.Host = "";

        var edited = await _admin.PutAsJsonAsync($"/api/reports/{report.Id}", QueryReport("@Level = 'Fatal'"), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, edited.StatusCode);
        Assert.Contains("Email isn't set up", await edited.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        await UpdateAsync(report.Id, QueryReport("@Level = 'Error'", enabled: false));
        Assert.False((await GetAsync(report.Id)).Enabled);
    }

    [Fact]
    public async Task A_report_is_emailed_with_its_attachment_over_smtp()
    {
        await using var smtp = new SmtpReceiver();
        await using var server = TellTailFactory.With(Merge(Settings(), smtp.Settings()));
        var admin = server.CreateAuthenticatedClient();
        (await server.CreateClient().PostAsJsonAsync("/api/ingest/json", new[] { new { level = "Error", service = "api", message = "boom" } }, Ct)).EnsureSuccessStatusCode();
        var created = await admin.PostAsJsonAsync("/api/reports", QueryReport("select count(*) group by @Level"), Ct);
        var report = (await created.Content.ReadFromJsonAsync<ReportDto>(Ct))!;
        var outcome = (await (await admin.PostAsync($"/api/reports/{report.Id}/send", null, Ct)).Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;
        Assert.Equal("sent", outcome.Status);

        var message = Assert.Single(smtp.Messages).Parse();
        Assert.Equal(["ops@example.com"], message.To.Mailboxes.Select(m => m.Address));
        Assert.Contains("Levels", message.Subject, StringComparison.Ordinal);
        var (_, content) = FakeReportMailer.Attachment(message);
        Assert.Equal("\"'@Level\",count(*)\r\nError,1\r\n", Encoding.UTF8.GetString(content));
    }

    // A server slow to answer for a large message (a relay that scans it, say) has taken it: sending it again, or to the
    // same address from a channel, would deliver it twice.
    [Fact]
    public async Task A_report_the_mail_server_took_without_answering_is_not_sent_twice()
    {
        await using var smtp = new SmtpReceiver();
        await using var server = TellTailFactory.With(Merge(Merge(Settings(), smtp.Settings()), new() { ["Alerts:Email:Timeout"] = "00:00:01" }));
        var admin = server.CreateAuthenticatedClient();
        (await server.CreateClient().PostAsJsonAsync("/api/ingest/json", new[] { new { level = "Error", message = "boom" } }, Ct)).EnsureSuccessStatusCode();
        var channel = await AlertTests.CreateChannel(admin, "Ops mail", "email", recipients: "ops@example.com, team@example.com");
        var created = await admin.PostAsJsonAsync(
            "/api/reports",
            new { title = "Levels", kind = "query", query = "select count(*) group by @Level", format = "csv", intervalMinutes = 60, timeRange = "24h", recipients = "ops@example.com", channels = new[] { channel } },
            Ct);
        var report = (await created.Content.ReadFromJsonAsync<ReportDto>(Ct))!;

        smtp.LeaveUnanswered(1);
        var outcome = (await (await admin.PostAsync($"/api/reports/{report.Id}/send", null, Ct)).Content.ReadFromJsonAsync<ReportSendDto>(Ct))!;

        Assert.Equal("partial", outcome.Status);
        Assert.Contains("Recipients: No response within 1s. It may have been sent in full by then, and arrived", outcome.Error, StringComparison.Ordinal);
        Assert.Equal(["ops@example.com", "team@example.com"], smtp.Messages.Select(m => Assert.Single(m.To)));
    }

    // What the server can't have taken is tried again: one refused for now, and one cut off before it was all sent.
    [Fact]
    public async Task A_report_the_mail_server_did_not_take_is_sent_again()
    {
        await using var smtp = new SmtpReceiver();
        var options = new TellTail.Alerts.AlertOptions
        {
            Email = new() { Host = "127.0.0.1", Port = smtp.Port, Security = MailKit.Security.SecureSocketOptions.None, From = "reports@telltail.test", RetryDelay = TimeSpan.FromMilliseconds(10) },
        };
        var email = new TellTail.Alerts.Email.EmailNotifier(
            Microsoft.Extensions.Options.Options.Create(options), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<TellTail.Alerts.Email.EmailNotifier>.Instance);
        var message = new MimeKit.MimeMessage { Subject = "Large" };
        message.From.Add(MimeKit.MailboxAddress.Parse("reports@telltail.test"));
        message.To.Add(MimeKit.MailboxAddress.Parse("ops@example.com"));
        var body = new MimeKit.BodyBuilder { TextBody = "Attached." };
        body.Attachments.Add("large.csv", new byte[10 * 1024 * 1024]);
        message.Body = body.ToMessageBody();

        smtp.CutOff(1);
        smtp.RespondToData("451 try later");
        var result = await email.SendMessageAsync(message, "a report", Ct);

        Assert.True(result.Delivered, result.Error);
        Assert.Equal(3, result.Attempts);
        Assert.Single(smtp.Messages);
    }

    [Fact]
    public async Task A_send_whose_node_stopped_reads_as_failed_until_another_run_ends()
    {
        var report = await CreateAsync(QueryReport("@Service = 'api'"));
        Assert.Equal("sent", (await SendAsync(report.Id)).Status);
        var since = DateTimeOffset.UtcNow.AddMinutes(-10);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Reports.ExecuteUpdateAsync(
                u => u.SetProperty(r => r.SendingSince, since).SetProperty(r => r.LastRunAt, since.AddDays(-1)), Ct);
        }

        var cut = await GetAsync(report.Id);
        Assert.Equal(("failed", false), (cut.LastStatus, cut.Running));
        Assert.Contains("stopped before it finished", cut.LastError, StringComparison.Ordinal);
        Assert.Equal(since.ToUnixTimeMilliseconds(), cut.LastRunAt!.Value.ToUnixTimeMilliseconds());

        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(report.NextRunAt!.Value.AddSeconds(3), Ct);
        Assert.Equal("sent", (await GetAsync(report.Id)).LastStatus);
    }

    // Postgres refuses half a surrogate pair, so the outcome couldn't be saved.
    [Fact]
    public void A_long_error_is_not_cut_inside_a_character()
    {
        Assert.Equal(new string('a', 1998) + "…", ReportRunner.Clip(new string('a', 1998) + "😀" + new string('b', 100)));
        Assert.Equal(new string('a', 1997) + "😀…", ReportRunner.Clip(new string('a', 1997) + "😀" + new string('b', 100)));
    }

    /// <summary>What to do as the next search starts, and the limits of those that ran.</summary>
    private sealed class SearchHook
    {
        public Func<Task>? Next { get; set; }

        public System.Collections.Concurrent.ConcurrentQueue<int> Limits { get; } = new();

        public async Task RunAsync(int limit)
        {
            Limits.Enqueue(limit);
            if (Next is { } next)
            {
                Next = null;
                await next();
            }
        }
    }

    // Reads through the embedded store, after the hook.
    private sealed class HookedQuery(IEventQuery inner, SearchHook hook) : IEventQuery
    {
        public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
        {
            await hook.RunAsync(search.Limit);
            return await inner.SearchAsync(search, cancellationToken);
        }

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            inner.AggregateAsync(aggregation, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            inner.ListPropertiesAsync(sampleSize, cancellationToken);
    }

    /// <summary>
    /// What to do just before the scheduler claims a slot (<see cref="Next"/>), a report's channels are read
    /// (<see cref="NextRead"/>), a table is read (<see cref="NextReadOf"/>), or an edit of a report is saved (<see cref="NextSave"/>).
    /// </summary>
    private sealed class ClaimHook : DbCommandInterceptor, ISaveChangesInterceptor
    {
        public Func<Task>? Next { get; set; }

        public Func<Task>? NextRead { get; set; }

        public (string Table, Func<Task> Run)? NextReadOf { get; set; }

        public Func<Task>? NextSave { get; set; }

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (NextRead is { } next && command.CommandText.Contains("\"ReportChannels\"", StringComparison.Ordinal))
            {
                NextRead = null;
                await next();
            }

            if (NextReadOf is var (table, run) && command.CommandText.Contains($"\"{table}\"", StringComparison.Ordinal))
            {
                NextReadOf = null;
                await run();
            }

            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && command.CommandText.Contains("UPDATE \"Reports\"", StringComparison.Ordinal) && command.CommandText.Contains("\"RunningSince\" IS NULL", StringComparison.Ordinal))
            {
                Next = null;
                await next();
            }

            return result;
        }

        public async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (NextSave is { } next && eventData.Context!.ChangeTracker.Entries<Report>().Any(e => e.State == EntityState.Modified))
            {
                NextSave = null;
                await next();
            }

            return result;
        }
    }
}
