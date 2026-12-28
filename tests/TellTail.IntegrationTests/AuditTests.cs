using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Server;
using static TellTail.Server.AuditEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// The audit log: every state-changing endpoint records an entry (enforced from the route table), entries say who,
/// what, when, from where and the outcome, never hold secrets, are read-only, filterable by Admins, and pruned.
/// </summary>
public sealed class AuditTests : IAsyncDisposable
{
    private const string Password = TellTailFactory.AdminPassword;
    private const string ClientIp = "203.0.113.7";
    private const string UserAgent = "audit-test/1.0";

    /// <summary>State-changing endpoints that are deliberately not audited: high-volume ingest, read-only queries (an alert or report preview too), a pipeline test run (nothing saved or sent), recording a run query in the caller's own history, and asking the assistant for a query or about a query error (only the question or query is sent; explaining stored data is audited).</summary>
    private static readonly HashSet<string> Exempt =
        ["IngestJson", "IngestClef", "IngestClefRaw", "IngestGelf", "OtlpLogs", "OtlpTraces", "OtlpMetrics", "OtlpProfiles", "IngestPprof", "RunQuery", "RecordQuery", "TestPipeline", "PreviewAlert", "PreviewReport", "AskAssistant", "ExplainQueryError"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The HTTP check recipes save a POST check; the plugin recipes use the plugins built with the tests (instances disabled: no process).
    private readonly TellTailFactory _server = TellTailFactory.With(
        new Dictionary<string, string>(AlertTests.Settings())
        {
            ["HttpChecks:AllowedMethods"] = "GET, POST",
            ["Plugins:Path"] = Path.Combine(AppContext.BaseDirectory, "TestPlugins"),
            ["Assistant:AllowLoopback"] = "true",

            // Email set up, so reports can be saved (they are sent through FakeReportMailer).
            ["Alerts:Email:Host"] = "127.0.0.1",
            ["Alerts:Email:From"] = "TellTail <alerts@telltail.test>",

            // A destination, so the snapshot recipe takes one (in the temp data folder).
            ["Snapshots:Destination"] = Path.Combine(Path.GetTempPath(), "telltail-audit-snapshots-" + Guid.NewGuid().ToString("N")),

            // SAML on, so its assertion consumer (mapped only then) is among the endpoints checked.
            ["Auth:Saml:IdpEntityId"] = FakeSamlIdp.EntityId,
            ["Auth:Saml:IdpSsoUrl"] = FakeSamlIdp.SsoUrl,
            ["Auth:Saml:IdpCertificate"] = FakeSamlIdp.CreateCertificate("idp.test").ExportCertificatePem(),
            ["Auth:Saml:BaseUrl"] = FakeSamlIdp.BaseUrl,
        },
        services => services.AddSingleton<IStartupFilter>(new FixedClientIp()).AddSingleton<IReportMailer, FakeReportMailer>());

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Every_state_changing_endpoint_writes_an_entry_without_secrets()
    {
        await using var llm = await FakeLlmServer.StartAsync();
        var anonymous = Browser();
        var admin = Browser();
        var userId = "";
        var keyId = 0;
        var token = "";
        var publicKeyId = 0;
        var publicToken = "";
        var alertId = 0;
        var dashboardId = 0;
        var signalId = 0;
        var computedFieldId = 0;
        var rollupId = 0;
        var workspaceId = 0;
        var channelId = 0;
        var outputId = 0;
        var checkId = 0;
        var reportId = 0;
        var pluginInstanceId = 0;
        var accessTokenId = 0;
        var accessPolicyId = 0;
        var accessToken = "";
        byte[] backup = [];
        var eventId = Guid.Empty;
        const string WebhookUrl = "http://127.0.0.1:9/hook?token=webhook-url-secret";
        const string CheckUrl = "http://localhost:9/health?token=check-url-secret";
        const string ForwardUrl = "http://127.0.0.1:9/ingest/clef?token=forward-url-secret";
        const string NewPassword = "the reset password value";

        // Endpoint name → a request that should succeed, and the action it must record. Runs in this order.
        var recipes = new List<(string Endpoint, string Action, Func<Task<HttpResponseMessage>> Send)>
        {
            ("Setup", AuditActions.Setup, () => admin.PostAsJsonAsync("/api/auth/setup", new { userName = "admin", password = Password }, Ct)),
            ("Login", AuditActions.Login, () => anonymous.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = Password }, Ct)),

            // A refused SAML response (a successful one signs in at /complete, audited there too); lands on the login page.
            ("SamlAssertionConsumer", AuditActions.Login, () => Browser().PostAsync("/api/auth/saml/acs", new FormUrlEncodedContent([new("SAMLResponse", "not a response")]), Ct)),
            ("CreateUser", AuditActions.UserCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/users", new { userName = "bob", password = Password, role = "Viewer" }, Ct);
                userId = (await response.Content.ReadFromJsonAsync<UserEndpoints.UserSummary>(Ct))!.Id;
                return response;
            }),
            ("UpdateUser", AuditActions.UserRoleChange, () => admin.PatchAsJsonAsync($"/api/users/{userId}", new { role = "Editor" }, Ct)),
            ("ResetUserPassword", AuditActions.UserPasswordReset, () => admin.PostAsJsonAsync($"/api/users/{userId}/password", new { password = NewPassword }, Ct)),
            ("DeleteUser", AuditActions.UserDelete, () => admin.DeleteAsync($"/api/users/{userId}", Ct)),
            ("CreateAccessPolicy", AuditActions.AccessPolicyCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync(
                    "/api/access-policies", new { name = "Tenant A", filter = "Tenant = 'secret-ish policy filter'", hiddenAttributes = new[] { "Email" }, roles = new[] { "Viewer" } }, Ct);
                accessPolicyId = (await response.Content.ReadFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateAccessPolicy", AuditActions.AccessPolicyUpdate, () => admin.PutAsJsonAsync(
                $"/api/access-policies/{accessPolicyId}", new { name = "Tenant A", filter = "Tenant = 'secret-ish policy filter 2'", hiddenAttributes = new[] { "Email", "Phone" }, roles = new[] { "Viewer", "Editor" } }, Ct)),
            ("DeleteAccessPolicy", AuditActions.AccessPolicyDelete, () => admin.DeleteAsync($"/api/access-policies/{accessPolicyId}", Ct)),
            ("CreateApiKey", AuditActions.ApiKeyCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync(
                    "/api/apikeys", new { title = "ci", permissions = new[] { "ingest", "read" }, appliedProperties = new { env = "secret-ish value" } }, Ct);
                var created = (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
                (keyId, token) = (created.ApiKey.Id, created.Token);
                return response;
            }),
            ("SaveApiKeyRedaction", AuditActions.ApiKeyRedactionUpdate, () => admin.PutAsJsonAsync(
                $"/api/apikeys/{keyId}/redaction", new { rules = new[] { new { pattern = "password", action = "keep" } } }, Ct)),
            ("SaveRedaction", AuditActions.RedactionUpdate, () => admin.PutAsJsonAsync(
                "/api/redaction", new { rules = new[] { new { pattern = "*secret*", action = "drop" } } }, Ct)),
            ("SaveApiKeyIngestFilters", AuditActions.ApiKeyIngestFilterUpdate, () => admin.PutAsJsonAsync(
                $"/api/apikeys/{keyId}/ingest-filters", new { filters = new[] { new { filter = "UserId = 'secret-ish filter'", mode = "drop" } } }, Ct)),
            ("SaveIngestFilters", AuditActions.IngestFilterUpdate, () => admin.PutAsJsonAsync(
                "/api/ingest-filters", new { filters = new[] { new { filter = "A = 1", mode = "drop" }, new { filter = "B = 2", mode = "drop" } } }, Ct)),
            ("SaveApiKeyPipeline", AuditActions.ApiKeyPipelineUpdate, () => admin.PutAsJsonAsync(
                $"/api/apikeys/{keyId}/pipeline", new { processors = new[] { new { type = "set", field = "x", value = "secret-ish pipeline" } } }, Ct)),
            ("SaveApiKeyBrowserAccess", AuditActions.ApiKeyBrowserUpdate, async () =>
            {
                var created = await admin.PostAsJsonAsync(
                    "/api/apikeys", new { title = "shop", @public = true, allowedOrigins = new[] { "https://shop.example.com" } }, Ct);
                var key = (await created.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
                (publicKeyId, publicToken) = (key.ApiKey.Id, key.Token);
                return await admin.PutAsJsonAsync(
                    $"/api/apikeys/{publicKeyId}/browser",
                    new { allowedOrigins = new[] { "https://shop.example.com", "https://*.shop.example.com" }, clientRequestsPerMinute = 30 },
                    Ct);
            }),
            ("SavePipeline", AuditActions.PipelineUpdate, () => admin.PutAsJsonAsync(
                "/api/pipelines", new { processors = new object[] { new { type = "kv" }, new { type = "extract", pattern = "user=%{word:secret_ish_user}" } } }, Ct)),
            ("SaveLookupTable", AuditActions.LookupTableCreate, () => admin.PutAsync(
                "/api/lookup-tables/teams", new StringContent("service,team\nbilling,lookup-cell-value\n", Encoding.UTF8, "text/csv"), Ct)),
            ("DeleteLookupTable", AuditActions.LookupTableDelete, () => admin.DeleteAsync("/api/lookup-tables/teams", Ct)),
            ("RevokeApiKey", AuditActions.ApiKeyRevoke, () => admin.DeleteAsync($"/api/apikeys/{keyId}", Ct)),
            ("SaveRetention", AuditActions.RetentionUpdate, () => admin.PutAsJsonAsync("/api/retention", new { eventsDays = 30, auditDays = 90 }, Ct)),
            ("RunRetention", AuditActions.RetentionRun, () => admin.PostAsync("/api/retention/run", null, Ct)),
            ("CreateAlertChannel", AuditActions.ChannelCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/alerts/channels", Channel(WebhookUrl, "first-webhook-secret"), Ct);
                channelId = (await response.Content.ReadFromJsonAsync<AlertChannelEndpoints.ChannelDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateAlertChannel", AuditActions.ChannelUpdate, () => admin.PutAsJsonAsync($"/api/alerts/channels/{channelId}", Channel(WebhookUrl + "2", "second-webhook-secret"), Ct)),
            ("TestAlertChannel", AuditActions.ChannelTest, () => admin.PostAsync($"/api/alerts/channels/{channelId}/test", null, Ct)),
            ("CreateAlert", AuditActions.AlertCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/alerts", Alert(), Ct);
                alertId = (await response.Content.ReadFromJsonAsync<AlertEndpoints.AlertRuleDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateAlert", AuditActions.AlertUpdate, () => admin.PutAsJsonAsync($"/api/alerts/{alertId}", Alert(channelId), Ct)),
            ("MuteAlert", AuditActions.AlertMute, () => admin.PutAsJsonAsync($"/api/alerts/{alertId}/muted", new { muted = true }, Ct)),
            ("MuteAlertGroup", AuditActions.AlertGroupMute, async () =>
            {
                // A grouped rule with one group: an event in its window, evaluated.
                var created = await admin.PostAsJsonAsync(
                    "/api/alerts",
                    new { title = "Per service", query = "select count(*) group by @Service", @operator = ">", threshold = 100, window = "1h", interval = "1m", suppressFor = "0s" },
                    Ct);
                var id = (await created.Content.ReadFromJsonAsync<AlertEndpoints.AlertRuleDto>(Ct))!.Id;
                (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", new[] { new { level = "Error", service = "api", message = "boom" } }, Ct)).EnsureSuccessStatusCode();
                await _server.Services.GetRequiredService<TellTail.Alerts.AlertRunner>().EvaluateAsync(id, DateTimeOffset.UtcNow.AddSeconds(1), Ct);
                var group = Assert.Single((await admin.GetFromJsonAsync<List<AlertEndpoints.AlertGroupDto>>($"/api/alerts/{id}/groups", Ct))!);
                return await admin.PutAsJsonAsync($"/api/alerts/{id}/groups/{group.Id}/muted", new { muted = true }, Ct);
            }),
            ("DeleteAlertGroup", AuditActions.AlertGroupDelete, async () =>
            {
                // The group the previous recipe muted.
                var id = (await admin.GetFromJsonAsync<List<AlertEndpoints.AlertRuleDto>>("/api/alerts", Ct))!.Single(r => r.Title == "Per service").Id;
                var group = Assert.Single((await admin.GetFromJsonAsync<List<AlertEndpoints.AlertGroupDto>>($"/api/alerts/{id}/groups", Ct))!);
                return await admin.DeleteAsync($"/api/alerts/{id}/groups/{group.Id}", Ct);
            }),
            ("TestAlert", AuditActions.AlertTest, () => admin.PostAsync($"/api/alerts/{alertId}/test", null, Ct)),
            ("DeleteAlert", AuditActions.AlertDelete, () => admin.DeleteAsync($"/api/alerts/{alertId}", Ct)),
            ("CreateDashboard", AuditActions.DashboardCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/dashboards", Dashboard("Ops"), Ct);
                dashboardId = (await response.Content.ReadFromJsonAsync<DashboardEndpoints.DashboardDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateDashboard", AuditActions.DashboardUpdate, () => admin.PutAsJsonAsync($"/api/dashboards/{dashboardId}", Dashboard("Ops v2"), Ct)),
            ("CreateReport", AuditActions.ReportCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/reports", Report(dashboardId, "report-recipient-secret@example.com"), Ct);
                reportId = (await response.Content.ReadFromJsonAsync<ReportDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateReport", AuditActions.ReportUpdate, () => admin.PutAsJsonAsync($"/api/reports/{reportId}", Report(dashboardId, "report-recipient-secret-2@example.com"), Ct)),
            ("SendReport", AuditActions.ReportSend, () => admin.PostAsync($"/api/reports/{reportId}/send", null, Ct)),
            ("DeleteReport", AuditActions.ReportDelete, () => admin.DeleteAsync($"/api/reports/{reportId}", Ct)),
            ("DeleteDashboard", AuditActions.DashboardDelete, () => admin.DeleteAsync($"/api/dashboards/{dashboardId}", Ct)),
            ("ImportTemplates", AuditActions.TemplateImport, () => admin.PostAsync(
                "/api/templates/import",
                new StringContent(
                    """{"kind":"Channel","version":1,"spec":{"name":"Imported pager","kind":"pagerduty","secrets":["token"]}}""",
                    System.Text.Encoding.UTF8,
                    "application/json"),
                Ct)),
            // Nothing listens on port 9: refusals are audited as failures, without the password.
            ("TestStorageMigration", AuditActions.StorageMigrationTest, () => Expect(HttpStatusCode.OK, admin.PostAsJsonAsync("/api/admin/storage/migration/test", ClickHouse(), Ct))),
            ("StartStorageMigration", AuditActions.StorageMigrationStart, () => Expect(HttpStatusCode.BadRequest, admin.PostAsJsonAsync("/api/admin/storage/migration", ClickHouse(), Ct))),
            ("PauseStorageMigration", AuditActions.StorageMigrationPause, () => Expect(HttpStatusCode.Conflict, admin.PostAsync("/api/admin/storage/migration/pause", null, Ct))),
            ("ResumeStorageMigration", AuditActions.StorageMigrationResume, () => Expect(HttpStatusCode.Conflict, admin.PostAsync("/api/admin/storage/migration/resume", null, Ct))),
            ("CutOverStorage", AuditActions.StorageCutOver, () => Expect(HttpStatusCode.Conflict, admin.PostAsync("/api/admin/storage/migration/cutover", null, Ct))),
            ("CreateSignal", AuditActions.SignalCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/signals", new { title = "Errors", filter = "@Level = 'Error'" }, Ct);
                signalId = (await response.Content.ReadFromJsonAsync<SignalEndpoints.SignalDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateSignal", AuditActions.SignalUpdate, () => admin.PutAsJsonAsync($"/api/signals/{signalId}", new { title = "Errors", filter = "@Level >= 'Error'", group = "Level" }, Ct)),
            ("CreateWorkspace", AuditActions.WorkspaceCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/workspaces", new { title = "Team", shared = true, signalIds = new[] { signalId } }, Ct);
                workspaceId = (await response.Content.ReadFromJsonAsync<WorkspaceEndpoints.WorkspaceDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateWorkspace", AuditActions.WorkspaceUpdate, () => admin.PutAsJsonAsync(
                $"/api/workspaces/{workspaceId}",
                new { title = "Team", signalIds = new[] { signalId }, queries = new[] { new { title = "q", kind = "events", query = "'secret-ish saved'" } } },
                Ct)),
            ("AddToWorkspace", AuditActions.WorkspaceUpdate, () => admin.PostAsJsonAsync(
                $"/api/workspaces/{workspaceId}/items",
                new { queries = new[] { new { title = "Errors", kind = "events", query = "@Level = 'Error'", signalIds = new[] { signalId } } } },
                Ct)),
            ("SetDefaultWorkspace", AuditActions.WorkspaceSetDefault, () => admin.PutAsJsonAsync("/api/workspaces/default", new { workspaceId }, Ct)),
            ("DeleteWorkspace", AuditActions.WorkspaceDelete, () => admin.DeleteAsync($"/api/workspaces/{workspaceId}", Ct)),
            ("DeleteSignal", AuditActions.SignalDelete, () => admin.DeleteAsync($"/api/signals/{signalId}", Ct)),
            ("CreateComputedField", AuditActions.ComputedFieldCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/computed-fields", new { name = "kb", kind = "expression", expression = "Bytes / 1024" }, Ct);
                computedFieldId = (await response.Content.ReadFromJsonAsync<ComputedFieldEndpoints.ComputedFieldDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateComputedField", AuditActions.ComputedFieldUpdate, () => admin.PutAsJsonAsync(
                $"/api/computed-fields/{computedFieldId}", new { name = "kib", kind = "expression", expression = "Bytes / 1000" }, Ct)),
            ("DeleteComputedField", AuditActions.ComputedFieldDelete, () => admin.DeleteAsync($"/api/computed-fields/{computedFieldId}", Ct)),
            ("CreateRollup", AuditActions.RollupCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/rollups", new { name = "levels", query = "select count(*) group by @Level", interval = "1h" }, Ct);
                rollupId = (await response.Content.ReadFromJsonAsync<RollupEndpoints.RollupDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateRollup", AuditActions.RollupUpdate, () => admin.PutAsJsonAsync(
                $"/api/rollups/{rollupId}", new { name = "by level", query = "select count(*) group by @Level", interval = "5m", retainDays = 400 }, Ct)),
            ("RebuildRollup", AuditActions.RollupRebuild, () => admin.PostAsync($"/api/rollups/{rollupId}/rebuild", null, Ct)),
            ("DeleteRollup", AuditActions.RollupDelete, () => admin.DeleteAsync($"/api/rollups/{rollupId}", Ct)),
            ("PinEvent", AuditActions.EventPin, async () =>
            {
                (await admin.PostAsJsonAsync("/api/ingest/json", new[] { new { message = "pin me" } }, Ct)).EnsureSuccessStatusCode();
                eventId = (await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events[0].Id;
                return await admin.PostAsJsonAsync("/api/pins", new { eventId = eventId.ToString(), note = "evidence" }, Ct);
            }),
            ("UnpinEvent", AuditActions.EventUnpin, () => admin.DeleteAsync($"/api/pins/{eventId}", Ct)),
            ("SaveAssistantSettings", AuditActions.AssistantUpdate, () => admin.PutAsJsonAsync(
                "/api/assistant/settings", new { enabled = true, baseUrl = llm.Url + "/v1", model = "local", apiKey = "assistant-api-key-secret", dataSharing = true }, Ct)),
            ("ExplainWithAssistant", AuditActions.AssistantExplain, () => admin.PostAsJsonAsync("/api/assistant/explain", new { eventId = eventId.ToString() }, Ct)),
            ("SetErrorGroupStatus", AuditActions.ErrorGroupStatus, async () =>
            {
                // Ingest acknowledges before the tracker sees the event: wait until it has (not only until it is idle).
                var tracker = _server.Services.GetRequiredService<ErrorGroupTracker>();
                var observed = tracker.Observed;
                (await admin.PostAsJsonAsync("/api/ingest/json", new[] { new { message = "failed", exception = "System.Exception: secret-ish error text" } }, Ct)).EnsureSuccessStatusCode();
                await tracker.WhenObservedAsync(observed + 1, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
                var group = (await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events[0].ErrorGroup;
                return await admin.PutAsJsonAsync($"/api/errors/{group}/status", new { status = "resolved" }, Ct);
            }),
            ("ClearQueryHistory", AuditActions.QueryHistoryClear, async () =>
            {
                (await admin.PostAsJsonAsync("/api/query-history", new { kind = "events", query = "'secret-ish search'" }, Ct)).EnsureSuccessStatusCode();
                return await admin.DeleteAsync("/api/query-history?kind=events", Ct);
            }),
            ("DeleteAlertChannel", AuditActions.ChannelDelete, () => admin.DeleteAsync($"/api/alerts/channels/{channelId}", Ct)),
            ("CreateForwardingOutput", AuditActions.ForwardingCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync(
                    "/api/forwarding/outputs",
                    new { name = "DR copy", kind = "clef", url = ForwardUrl, apiKey = "forward-api-key-secret", filter = "UserId = 'secret-ish forward filter'", enabled = false },
                    Ct);
                outputId = (await response.Content.ReadFromJsonAsync<ForwardingEndpoints.OutputDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateForwardingOutput", AuditActions.ForwardingUpdate, () => admin.PutAsJsonAsync(
                $"/api/forwarding/outputs/{outputId}", new { name = "DR copy", kind = "otlp", url = ForwardUrl, apiKey = "forward-api-key-secret-2", enabled = true }, Ct)),
            ("TestForwardingOutput", AuditActions.ForwardingTest, () => admin.PostAsync($"/api/forwarding/outputs/{outputId}/test", null, Ct)),
            ("DeleteForwardingOutput", AuditActions.ForwardingDelete, () => admin.DeleteAsync($"/api/forwarding/outputs/{outputId}", Ct)),
            ("CreateHttpCheck", AuditActions.HttpCheckCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync(
                    "/api/http-checks",
                    new { name = "Login", url = CheckUrl, method = "POST", body = "check-body-secret", headers = new[] { new { name = "Authorization", value = "check-header-secret" } }, intervalSeconds = 120 },
                    Ct);
                checkId = (await response.Content.ReadFromJsonAsync<HttpCheckEndpoints.HttpCheckDto>(Ct))!.Id;
                return response;
            }),
            ("UpdateHttpCheck", AuditActions.HttpCheckUpdate, () => admin.PutAsJsonAsync(
                $"/api/http-checks/{checkId}",
                new { name = "Login", url = CheckUrl, method = "POST", body = "check-body-secret-2", headers = new[] { new { name = "Authorization", value = "check-header-secret-2" } }, intervalSeconds = 120, enabled = false },
                Ct)),
            // localhost is loopback, which checks can't reach here: the run fails, and is audited as a failure.
            ("RunHttpCheck", AuditActions.HttpCheckRun, () => admin.PostAsync($"/api/http-checks/{checkId}/run", null, Ct)),
            ("DeleteHttpCheck", AuditActions.HttpCheckDelete, () => admin.DeleteAsync($"/api/http-checks/{checkId}", Ct)),
            ("CreatePluginInstance", AuditActions.PluginInstanceCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync(
                    "/api/plugins/instances",
                    new { name = "Hook plugin", pluginId = "webhook", enabled = false, settings = new { url = "http://127.0.0.1:9/hook", secret = "plugin-secret-value" } },
                    Ct);
                pluginInstanceId = (await response.Content.ReadFromJsonAsync<PluginEndpoints.InstanceDto>(Ct))!.Id;
                return response;
            }),
            ("UpdatePluginInstance", AuditActions.PluginInstanceUpdate, () => admin.PutAsJsonAsync(
                $"/api/plugins/instances/{pluginInstanceId}",
                new { name = "Hook plugin", settings = new { url = "http://127.0.0.1:9/hook", secret = "plugin-secret-value-2", timeoutSeconds = 5 } },
                Ct)),
            ("RestartPluginInstance", AuditActions.PluginInstanceRestart, () => admin.PostAsync($"/api/plugins/instances/{pluginInstanceId}/restart", null, Ct)),
            ("DeletePluginInstance", AuditActions.PluginInstanceDelete, () => admin.DeleteAsync($"/api/plugins/instances/{pluginInstanceId}", Ct)),
            ("CreateAccessToken", AuditActions.AccessTokenCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/auth/tokens", new { name = "laptop" }, Ct);
                var created = (await response.Content.ReadFromJsonAsync<AccessTokenEndpoints.CreatedToken>(Ct))!;
                (accessTokenId, accessToken) = (created.AccessToken.Id, created.Token);
                return response;
            }),
            ("RevokeAccessToken", AuditActions.AccessTokenRevoke, () => admin.DeleteAsync($"/api/auth/tokens/{accessTokenId}", Ct)),
            ("RevokeUserAccessToken", AuditActions.AccessTokenRevoke, async () =>
            {
                var created = await admin.PostAsJsonAsync("/api/auth/tokens", new { name = "build box", expiresInDays = 7 }, Ct);
                var id = (await created.Content.ReadFromJsonAsync<AccessTokenEndpoints.CreatedToken>(Ct))!.AccessToken.Id;
                var adminId = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "admin").Id;
                return await admin.DeleteAsync($"/api/users/{adminId}/tokens/{id}", Ct);
            }),
            ("CreateBackup", AuditActions.BackupCreate, async () =>
            {
                var response = await admin.PostAsJsonAsync("/api/admin/backup", new { passphrase = BackupTests.Passphrase }, Ct);
                backup = await response.Content.ReadAsByteArrayAsync(Ct);
                return response;
            }),
            // The backup just taken: the same users and stamps, so both clients stay signed in.
            ("RestoreBackup", AuditActions.BackupRestore, () => BackupTests.RestoreAsync(admin, backup)),

            // Taken in the background (to the default folder in the data folder); the request records who asked.
            ("CreateSnapshot", AuditActions.SnapshotCreate, () => admin.PostAsync("/api/admin/snapshots", null, Ct)),
            ("Logout", AuditActions.Logout, () => anonymous.PostAsync("/api/auth/logout", null, Ct)),
        };

        Assert.Equal(StateChangingEndpoints().Except(Exempt).Order(), recipes.Select(r => r.Endpoint).Order());

        foreach (var (endpoint, action, send) in recipes)
        {
            var before = await CountAsync(action);
            var response = await send();
            Assert.True(response.IsSuccessStatusCode, $"{endpoint}: {response.StatusCode}");
            Assert.True(await CountAsync(action) > before, $"{endpoint} recorded no {action} entry");
        }

        // A paging channel's token (write-only) is never audited either: a change is named, not shown.
        var pager = await admin.PostAsJsonAsync("/api/alerts/channels", new { name = "Pager", kind = "pagerduty", url = "http://127.0.0.1:9/v2/enqueue", token = "pager-routing-key-secret" }, Ct);
        var pagerId = (await pager.Content.ReadFromJsonAsync<AlertChannelEndpoints.ChannelDto>(Ct))!.Id;
        (await admin.PutAsJsonAsync($"/api/alerts/channels/{pagerId}", new { name = "Pager", kind = "pagerduty", url = "http://127.0.0.1:9/v2/enqueue", token = "pager-routing-key-secret-2", severity = "critical" }, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsync($"/api/alerts/channels/{pagerId}/test", null, Ct)).EnsureSuccessStatusCode();

        // A failed sign-in too; then nothing secret anywhere in the log.
        await anonymous.PostAsJsonAsync("/api/auth/login", new { userName = "admin", password = "a wrong password guess" }, Ct);
        var entries = await EntriesAsync();
        Assert.Contains(entries, e => e is { Action: AuditActions.Login, Outcome: AuditOutcome.Failure });

        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var adminUser = await db.Users.AsNoTracking().SingleAsync(Ct);
        var key = await db.ApiKeys.AsNoTracking().SingleAsync(k => k.Title == "ci", Ct);
        var publicKey = await db.ApiKeys.AsNoTracking().SingleAsync(k => k.Id == publicKeyId, Ct);
        Assert.Contains(entries, e => e is { Action: AuditActions.AccessPolicyCreate, TargetType: AuditTargets.AccessPolicy, TargetName: "Tenant A", Details: "Filtered; metric filter: none; hidden: Email; roles: Viewer; groups: 0; users: 0; API keys: 0" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AccessPolicyUpdate, TargetName: "Tenant A", Details: "Changed filter; Hid: Phone; Added roles: Editor" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AccessPolicyDelete, TargetName: "Tenant A" });
        Assert.Contains(entries, e => e is { Action: AuditActions.DashboardUpdate, TargetType: AuditTargets.Dashboard, TargetName: "Ops v2", Details: "Changed title; 1 panel" });
        Assert.Contains(entries, e => e is { Action: AuditActions.DashboardDelete, TargetName: "Ops v2" });
        Assert.Contains(entries, e => e is { Action: AuditActions.SignalUpdate, TargetType: AuditTargets.Signal, TargetName: "Errors", Details: "Changed filter, group" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ComputedFieldCreate, TargetType: AuditTargets.ComputedField, TargetName: "$kb", Details: "Definition: Bytes / 1024" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ComputedFieldUpdate, TargetName: "$kib", Details: "Changed name. Definition: Bytes / 1024 → Bytes / 1000" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ComputedFieldDelete, TargetName: "$kib" });
        Assert.Contains(entries, e => e is { Action: AuditActions.WorkspaceCreate, TargetType: AuditTargets.Workspace, TargetName: "Team", Details: "Shared; 1 signal, 0 dashboards, 0 queries" });
        Assert.Contains(entries, e => e is { Action: AuditActions.WorkspaceUpdate, Details: "Changed queries; 1 signal, 0 dashboards, 1 query" });
        Assert.Contains(entries, e => e is { Action: AuditActions.WorkspaceUpdate, Details: "Changed queries; 1 signal, 0 dashboards, 2 queries" });
        Assert.Contains(entries, e => e is { Action: AuditActions.WorkspaceSetDefault, TargetType: AuditTargets.Workspace, TargetName: "Team" });
        Assert.Contains(entries, e => e is { Action: AuditActions.EventPin, TargetType: AuditTargets.Event, Details: null } && e.TargetName!.StartsWith("Information event at ", StringComparison.Ordinal));
        Assert.Contains(entries, e => e is { Action: AuditActions.QueryHistoryClear, TargetType: AuditTargets.User, Details: "1 query (events)" } && e.TargetId == adminUser.Id);
        Assert.Contains(entries, e => e is { Action: AuditActions.ChannelUpdate, Details: "Changed URL, secret" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ChannelUpdate, TargetName: "Pager", Details: "Changed token, severity" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ForwardingCreate, TargetType: AuditTargets.ForwardingOutput, TargetName: "DR copy", Details: "Kind: clef, filtered, API key set, disabled" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ForwardingUpdate, Details: "Changed kind, API key, filter; Enabled" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ForwardingTest, Outcome: AuditOutcome.Failure, Details: "Test event: failed" });
        Assert.Contains(entries, e => e is { Action: AuditActions.HttpCheckCreate, TargetType: AuditTargets.HttpCheck, TargetName: "Login", Details: "POST every 2m, 1 header, body" });
        Assert.Contains(entries, e => e is { Action: AuditActions.HttpCheckUpdate, Details: "Changed headers, body; Disabled" });
        Assert.Contains(entries, e => e is { Action: AuditActions.HttpCheckRun, Outcome: AuditOutcome.Failure, Details: "Run: blocked" });
        Assert.Contains(entries, e => e is { Action: AuditActions.PluginInstanceCreate, TargetType: AuditTargets.PluginInstance, TargetName: "Hook plugin", Details: "Plugin: webhook, 1 secret set, disabled" });
        Assert.Contains(entries, e => e is { Action: AuditActions.PluginInstanceUpdate, Details: "Changed settings (secret, timeoutSeconds)" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AlertUpdate, Details: "Added channels: Ops hook" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AlertGroupMute, TargetName: "Per service", Details: "Group: @Service = api" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AlertGroupDelete, TargetName: "Per service", Details: "Group: @Service = api" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ApiKeyRedactionUpdate, TargetName: "ci", Details: "Added: password (keep)" });
        Assert.Contains(entries, e => e is { Action: AuditActions.RedactionUpdate } && e.Details!.StartsWith("Changed: *secret* (drop); Removed: *password*", StringComparison.Ordinal));
        Assert.Contains(entries, e => e is { Action: AuditActions.ApiKeyIngestFilterUpdate, TargetName: "ci", Details: "1 filter (1 drop, 0 keep); was 0 filters" });
        Assert.Contains(entries, e => e is { Action: AuditActions.IngestFilterUpdate, TargetName: "Ingest filters", Details: "2 filters (2 drop, 0 keep); was 0 filters" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ApiKeyPipelineUpdate, TargetName: "ci", Details: "1 processor (set); was 0 processors" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ApiKeyCreate, TargetName: "shop", Details: "Permissions: ingest; public; origins: https://shop.example.com; requests per minute: default, per client: default" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ApiKeyBrowserUpdate, TargetName: "shop", Details: "Added origins: https://*.shop.example.com; per client: default → 30" });
        Assert.Contains(entries, e => e is { Action: AuditActions.PipelineUpdate, TargetName: "Parsing pipeline", Details: "2 processors (kv, extract); was 0 processors" });
        Assert.Contains(entries, e => e is { Action: AuditActions.LookupTableCreate, TargetType: AuditTargets.LookupTable, TargetName: "teams", Details: "2 columns, 1 row, 1 KiB" });
        Assert.Contains(entries, e => e is { Action: AuditActions.LookupTableDelete, TargetName: "teams", Details: "2 columns, 1 row, 1 KiB" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AssistantUpdate, TargetName: "Assistant", Details: "Turned on; URL: 127.0.0.1; Model: local; API key set; Data sharing on" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AssistantExplain, TargetType: AuditTargets.Event } && e.Details!.StartsWith("Sent ", StringComparison.Ordinal));
        Assert.Contains(entries, e => e is { Action: AuditActions.ReportCreate, TargetType: AuditTargets.Report, TargetName: "Daily ops", Details: "dashboard “Ops v2” as pdf, cron 0 8 * * * (Europe/Berlin), over 24h, 1 recipient" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ReportUpdate, TargetName: "Daily ops", Details: "Changed recipients" });
        Assert.Contains(entries, e => e is { Action: AuditActions.ReportSend, TargetName: "Daily ops", Outcome: AuditOutcome.Success, Details: "Send now: sent" });
        Assert.Contains(entries, e => e is { Action: AuditActions.StorageMigrationStart, Outcome: AuditOutcome.Failure, TargetName: "127.0.0.1:9/telltail" });
        string[] secrets = [Password, NewPassword, MigrationPassword, "a wrong password guess", "webhook-url-secret", "webhook-secret", token, key.TokenHash, key.TokenPrefix, publicToken, publicKey.TokenHash, publicKey.TokenPrefix, "secret-ish value", "secret-ish search", "secret-ish saved", "secret-ish filter", "secret-ish policy filter", "secret-ish pipeline", "secret_ish_user", "lookup-cell-value", "forward-url-secret", "forward-api-key-secret", "secret-ish forward filter", "check-url-secret", "check-header-secret", "check-body-secret", "plugin-secret-value", "pager-routing-key-secret", "assistant-api-key-secret", "report-recipient-secret", accessToken, adminUser.PasswordHash!, adminUser.SecurityStamp!, BackupTests.Passphrase];
        var text = string.Join("\n", entries.Select(e => string.Join("|", e.ActorId, e.ActorName, e.Action, e.TargetId, e.TargetName, e.Details, e.UserAgent)));
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Entries_say_who_what_when_where_and_how_it_went()
    {
        var admin = _server.CreateAuthenticatedClient();
        admin.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        var started = DateTimeOffset.UtcNow;
        var bob = await CreateUserAsync(admin, "bob");
        await admin.PatchAsJsonAsync($"/api/users/{bob}", new { role = "Admin", disabled = true }, Ct);

        var page = await SearchAsync(admin, "action=user");
        var adminId = page.Entries.First(e => e.Action == AuditActions.UserCreate).Actor.Id;
        Assert.Equal(
            [
                (AuditActions.UserDisable, (string?)null),
                (AuditActions.UserRoleChange, "Role: Viewer → Admin"),
                (AuditActions.UserCreate, "Role: Viewer"),
            ],
            page.Entries.Select(e => (e.Action, e.Details)));
        Assert.All(page.Entries, e =>
        {
            Assert.Equal(new AuditActorDto("user", adminId, "admin"), e.Actor);
            Assert.Equal(new AuditTargetDto("user", bob, "bob"), e.Target);
            Assert.Equal("success", e.Outcome);
            Assert.Equal(ClientIp, e.IpAddress);
            Assert.Equal(UserAgent, e.UserAgent);
            Assert.InRange(e.Timestamp, started, DateTimeOffset.UtcNow);
        });
        Assert.NotNull(adminId);
    }

    [Fact]
    public async Task Failed_sign_ins_and_lockouts_are_recorded()
    {
        var admin = _server.CreateAuthenticatedClient();
        var bob = await CreateUserAsync(admin, "bob");
        for (var i = 0; i < 5; i++)
        {
            await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "bob", password = $"wrong {i}" }, Ct);
        }

        await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "nobody", password = "whatever it is" }, Ct);
        await CreateUserAsync(admin, "carol");
        var carol = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "carol").Id;
        await admin.PatchAsJsonAsync($"/api/users/{carol}", new { disabled = true }, Ct);
        await Browser().PostAsJsonAsync("/api/auth/login", new { userName = "carol", password = Password }, Ct);

        var failures = (await SearchAsync(admin, "action=auth.login&outcome=failure")).Entries;
        Assert.Equal(
            [
                ("user", "carol", "The user is disabled"),
                ("anonymous", "nobody", "Unknown user name"),
                ("user", "bob", "Locked out after too many failed attempts"),
                ("user", "bob", "Wrong password"),
                ("user", "bob", "Wrong password"),
                ("user", "bob", "Wrong password"),
                ("user", "bob", "Wrong password"),
            ],
            failures.Select(e => (e.Actor.Type, e.Actor.Name!, e.Details!)));
        Assert.Equal(bob, failures[^1].Actor.Id);
        Assert.All(failures, e => Assert.Equal(ClientIp, e.IpAddress));
        Assert.All((await SearchAsync(admin, "action=auth.login&outcome=success")).Entries, e => Assert.Equal("Password", e.Details));
    }

    [Fact]
    public async Task Admins_filter_and_page_newest_first()
    {
        var admin = _server.CreateAuthenticatedClient();
        foreach (var name in new[] { "u1", "u2", "u3", "u4", "u5" })
        {
            await CreateUserAsync(admin, name);
        }

        var first = await SearchAsync(admin, "action=user.create&limit=2");
        Assert.Equal(["u5", "u4"], first.Entries.Select(e => e.Target!.Name));
        var second = await SearchAsync(admin, $"action=user.create&limit=2&before={first.Next}");
        Assert.Equal(["u3", "u2"], second.Entries.Select(e => e.Target!.Name));
        var last = await SearchAsync(admin, $"action=user.create&limit=2&before={second.Next}");
        Assert.Equal(["u1"], last.Entries.Select(e => e.Target!.Name));
        Assert.Null(last.Next);

        Assert.Equal(["u3"], (await SearchAsync(admin, "target=U3")).Entries.Select(e => e.Target!.Name));
        Assert.Equal(5, (await SearchAsync(admin, "actor=ADM&action=user")).Entries.Count);
        Assert.Empty((await SearchAsync(admin, "actor=someone-else")).Entries);
        Assert.Empty((await SearchAsync(admin, "action=user.cr")).Entries);
        Assert.Empty((await SearchAsync(admin, "outcome=failure")).Entries);

        var now = DateTimeOffset.UtcNow;
        Assert.Empty((await SearchAsync(admin, $"from={Uri.EscapeDataString(now.AddMinutes(1).ToString("O"))}")).Entries);
        Assert.Empty((await SearchAsync(admin, $"to={Uri.EscapeDataString(now.AddMinutes(-5).ToString("O"))}")).Entries);

        // A non-UTC offset means the same instant.
        var inUtcPlus2 = now.AddMinutes(-5).ToOffset(TimeSpan.FromHours(2)).ToString("O");
        Assert.Equal(6, (await SearchAsync(admin, $"from={Uri.EscapeDataString(inUtcPlus2)}")).Entries.Count);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/audit?outcome=maybe", Ct)).StatusCode);

        // The largest page still says whether more exist.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<AuditLogStore>();
            for (var i = 0; i < AuditLogStore.MaxLimit; i++)
            {
                await store.AppendAsync(new AuditEntry { Action = "test.bulk", Timestamp = now }, Ct);
            }
        }

        var full = await SearchAsync(admin, $"limit={AuditLogStore.MaxLimit + 50}");
        Assert.Equal(AuditLogStore.MaxLimit, full.Entries.Count);
        Assert.NotNull(full.Next);
    }

    [Fact]
    public async Task Alert_rule_signals_are_audited_by_title_and_a_refused_signal_delete_is_not()
    {
        var admin = _server.CreateAuthenticatedClient();
        var errors = await SignalTests.CreateAsync(admin, "Errors", "@Level = 'Error'", "Level");
        var api = await SignalTests.CreateAsync(admin, "Api", "@Service = 'api'");
        var rule = new { title = "Narrow", query = "'boom'", @operator = ">", threshold = 3, window = "1m", interval = "10s", suppressFor = "5m", signalIds = new[] { errors.Id, api.Id } };
        var created = await admin.PostAsJsonAsync("/api/alerts", rule, Ct);
        var id = (await created.Content.ReadFromJsonAsync<AlertEndpoints.AlertRuleDto>(Ct))!.Id;
        (await admin.PutAsJsonAsync($"/api/alerts/{id}", rule with { signalIds = new[] { api.Id } }, Ct)).EnsureSuccessStatusCode();
        var deletes = (await EntriesAsync()).Count(e => e.Action == AuditActions.SignalDelete);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/signals/{api.Id}", Ct)).StatusCode);

        var entries = await EntriesAsync();
        Assert.Contains(entries, e => e is { Action: AuditActions.AlertCreate, TargetName: "Narrow", Details: "Query: 'boom'; signals: Api, Errors" });
        Assert.Contains(entries, e => e is { Action: AuditActions.AlertUpdate, TargetName: "Narrow", Details: "Removed signals: Errors" });
        Assert.Equal(deletes, entries.Count(e => e.Action == AuditActions.SignalDelete));
    }

    [Theory]
    [InlineData("POST", "/api/audit")]
    [InlineData("PUT", "/api/audit")]
    [InlineData("PATCH", "/api/audit")]
    [InlineData("DELETE", "/api/audit")]
    [InlineData("PUT", "/api/audit/1")]
    [InlineData("PATCH", "/api/audit/1")]
    [InlineData("DELETE", "/api/audit/1")]
    public async Task Entries_cannot_be_changed_through_the_api(string method, string path)
    {
        var admin = _server.CreateAuthenticatedClient();
        var before = await EntriesAsync();

        var response = await admin.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { action = "x" }) }, Ct);

        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        Assert.Equal(before.Select(e => (e.Id, e.Action, e.Details)), (await EntriesAsync()).Select(e => (e.Id, e.Action, e.Details)));
    }

    [Fact]
    public async Task Retention_prunes_old_entries_keeping_a_year_by_default()
    {
        var admin = _server.CreateAuthenticatedClient();
        Assert.Equal(365, (await admin.GetFromJsonAsync<RetentionEndpoints.RetentionDto>("/api/retention", Ct))!.AuditDays);

        var now = DateTimeOffset.UtcNow;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<AuditLogStore>();
            await store.AppendAsync(new AuditEntry { Action = "test.ancient", Timestamp = now.AddDays(-400) }, Ct);
            await store.AppendAsync(new AuditEntry { Action = "test.old", Timestamp = now.AddDays(-40) }, Ct);
        }

        var run = await (await admin.PostAsync("/api/retention/run", null, Ct)).Content.ReadFromJsonAsync<RetentionRun>(Ct);
        Assert.Equal(1, run!.AuditEntriesDeleted);
        Assert.Equal(["test.old"], (await EntriesAsync()).Where(e => e.Action.StartsWith("test.", StringComparison.Ordinal)).Select(e => e.Action));

        (await admin.PutAsJsonAsync("/api/retention", new { auditDays = 30 }, Ct)).EnsureSuccessStatusCode();
        await admin.PostAsync("/api/retention/run", null, Ct);
        Assert.DoesNotContain(await EntriesAsync(), e => e.Action.StartsWith("test.", StringComparison.Ordinal));

        var update = (await SearchAsync(admin, "action=retention.update")).Entries.Single();
        Assert.Equal("Audit log: 365 days → 30 days", update.Details);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/retention", new { auditDays = 0 }, Ct)).StatusCode);
    }

    /// <summary>Names of every endpoint that isn't GET/HEAD, from the live route table (new endpoints show up here).</summary>
    private IEnumerable<string> StateChangingEndpoints() =>
        _server.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Any(m => m is not ("GET" or "HEAD")) == true)
            .Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? e.RoutePattern.RawText!)
            .Distinct();

    private static object Channel(string url, string secret) => new { name = "Ops hook", kind = "webhook", url, secret };

    private static object Alert(params int[] channelIds) => new
    {
        title = "Errors",
        query = "@Level = 'Error'",
        @operator = ">",
        threshold = 3,
        window = "1m",
        interval = "10s",
        suppressFor = "5m",
        channelIds,
    };

    private static object Report(int dashboardId, string recipients) => new
    {
        title = "Daily ops",
        kind = "dashboard",
        dashboardId,
        format = "pdf",
        cron = "0 8 * * *",
        timeZone = "Europe/Berlin",
        timeRange = "24h",
        recipients,
    };

    private static object Dashboard(string title) => new
    {
        title,
        timeRange = "1h",
        panels = new[] { new { title = "Errors", query = "select count(*) group by time(5m)", visualization = "chart", width = 12, height = 2 } },
    };

    private const string MigrationPassword = "clickhouse-password-secret";

    private static object ClickHouse() =>
        new { host = "127.0.0.1", port = 9, secure = false, database = "telltail", username = "default", password = MigrationPassword };

    /// <summary>Checks a request that is refused on purpose, then reports success to the recipe loop.</summary>
    private static async Task<HttpResponseMessage> Expect(HttpStatusCode status, Task<HttpResponseMessage> send)
    {
        var response = await send;
        Assert.Equal(status, response.StatusCode);
        Assert.DoesNotContain(MigrationPassword, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private HttpClient Browser()
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return client;
    }

    private static async Task<string> CreateUserAsync(HttpClient admin, string userName)
    {
        var response = await admin.PostAsJsonAsync("/api/users", new { userName, password = Password, role = "Viewer" }, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<UserEndpoints.UserSummary>(Ct))!.Id;
    }

    private static async Task<AuditPage> SearchAsync(HttpClient admin, string query) =>
        (await admin.GetFromJsonAsync<AuditPage>($"/api/audit?{query}", Ct))!;

    private async Task<List<AuditEntry>> EntriesAsync()
    {
        await using var scope = _server.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries.AsNoTracking().OrderBy(e => e.Id).ToListAsync(Ct);
    }

    private async Task<int> CountAsync(string action) => (await EntriesAsync()).Count(e => e.Action == action);

    /// <summary>The in-memory test server has no client address; give every request one.</summary>
    private sealed class FixedClientIp : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                http.Connection.RemoteIpAddress = IPAddress.Parse(ClientIp);
                return nextMiddleware(http);
            });
            next(app);
        };
    }
}
