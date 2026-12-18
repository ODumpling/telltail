using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// Scheduled reports (<c>/api/reports</c>): saving and checking them, who sees and does what, sending one now (CSV of a
/// query or a search, PDF or PNG of a dashboard), the scheduler's slots (each runs once, missed ones, interrupted runs)
/// and delivery by email.
/// </summary>
public sealed class ReportTests : IAsyncDisposable
{
    private readonly FakeReportMailer _mailer = new();
    private readonly TellTailFactory _server;
    private readonly HttpClient _admin;

    public ReportTests()
    {
        _server = TellTailFactory.With(Settings(), services => services.AddSingleton<IReportMailer>(_mailer));
        _admin = _server.CreateAuthenticatedClient();
    }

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

    private static object QueryReport(string query, int[]? signals = null, string title = "Levels") => new
    {
        title,
        kind = "query",
        query,
        signals,
        format = "csv",
        intervalMinutes = 60,
        timeRange = "24h",
        recipients = "ops@example.com",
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
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>(Settings()) { ["Reports:MaxRows"] = "2" }, services => services.AddSingleton<IReportMailer>(_mailer));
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

        Assert.True((await GetAsync(report.Id)).Running);
        await _server.Services.GetRequiredService<ReportScheduler>().RunDueAsync(DateTimeOffset.UtcNow, Ct);
        var after = await GetAsync(report.Id);
        Assert.False(after.Running);
        Assert.Equal("failed", after.LastStatus);
        Assert.Contains("stopped before it finished", after.LastError, StringComparison.Ordinal);
        Assert.Empty(_mailer.Messages);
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
}
