using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Webhooks;
using TellTail.Core.Cluster;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Server;
using static TellTail.Server.PluginEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Plugins (<c>/api/plugins</c>, <see cref="PluginSupervisor"/>): discovery and manifest errors, instances and their
/// write-only secrets, inputs whose events are stored, outputs fed by forwarding, notifiers behind alert channels,
/// crashes, misbehaving processes and shutdown. The plugins are real processes: <c>TellTail.Plugins.TestPlugin</c> (its
/// <c>mode</c> setting picks the behavior) and the webhook plugin under <c>plugins/webhook</c>, copied next to the tests.
/// </summary>
public sealed class PluginTests
{
    private const string TestPlugin = "test-plugin";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Installed_plugins_are_listed_and_folders_that_cant_load_say_why()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        plugins.Write("broken-json", "{ \"id\": ");
        plugins.Write("escapes", Manifest("escapes", command: "../../outside"));
        plugins.Write("old-protocol", Manifest("old-protocol").Replace("\"protocol\": 1", "\"protocol\": 2", StringComparison.Ordinal));
        plugins.Write("zz-duplicate", Manifest(TestPlugin));
        plugins.Write("protocol-text", Manifest("protocol-text").Replace("\"protocol\": 1", "\"protocol\": \"1\"", StringComparison.Ordinal));
        plugins.Write("args-text", Manifest("args-text").Replace("[\"TellTail.Plugins.TestPlugin.dll\"]", "true", StringComparison.Ordinal));
        Directory.CreateDirectory(Path.Combine(plugins.Path, "not-a-plugin"));
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();

        var list = (await admin.GetFromJsonAsync<PluginsDto>("/api/plugins", Ct))!;
        var plugin = Assert.Single(list.Plugins);
        Assert.Equal((TestPlugin, "Test plugin", "1.0.0", "testplugin"), (plugin.Id, plugin.Name, plugin.Version, plugin.Folder));
        Assert.Equal(["input", "output", "notifier"], plugin.Capabilities);
        var mode = plugin.Settings.Single(s => s.Name == "mode");
        Assert.Equal(("select", true, "output"), (mode.Type, mode.Required, mode.Default!.GetValue<string>()));
        Assert.Contains(plugin.Settings, s => s is { Name: "token", Type: "secret" });

        var errors = list.Errors.ToDictionary(e => e.Folder, e => e.Error);
        Assert.Equal(["args-text", "broken-json", "escapes", "old-protocol", "protocol-text", "zz-duplicate"], errors.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("protocol: required, the number 1.", errors["protocol-text"]);
        Assert.StartsWith("args:", errors["args-text"], StringComparison.Ordinal);
        Assert.StartsWith("Not valid JSON", errors["broken-json"], StringComparison.Ordinal);
        Assert.Contains("outside the plugin's folder", errors["escapes"], StringComparison.Ordinal);
        Assert.Contains("protocol 1, the plugin 2", errors["old-protocol"], StringComparison.Ordinal);
        Assert.Contains("already has the plugin id test-plugin", errors["zz-duplicate"], StringComparison.Ordinal);
        Assert.True(list.Enabled);
    }

    [Fact]
    public async Task Only_admins_manage_plugins()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        await using var factory = Factory(plugins);
        var viewer = factory.CreateAuthenticatedClient(Role.Viewer);
        var editor = factory.CreateAuthenticatedClient(Role.Editor);
        foreach (var client in new[] { viewer, editor })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/plugins", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/plugins/instances", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/plugins/instances", new { name = "x", pluginId = TestPlugin }, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/plugins/instances/1/restart", null, Ct)).StatusCode);
        }

        // Editors set up alert channels, so they see the notifier instances (names only); Viewers don't.
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Pager", pluginId = TestPlugin, enabled = false });
        var notifiers = await editor.GetFromJsonAsync<List<PluginEndpoints.NotifierDto>>("/api/plugins/notifiers", Ct);
        var pager = Assert.Single(notifiers!);
        Assert.Equal(("Pager", "Test plugin", false), (pager.Name, pager.PluginName, pager.Enabled));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/plugins/notifiers", Ct)).StatusCode);
    }

    [Fact]
    public async Task Instances_are_validated_against_the_manifest_and_secrets_are_write_only()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();

        var invalid = await admin.PostAsJsonAsync(
            "/api/plugins/instances",
            new { name = "Recorder", pluginId = TestPlugin, settings = new { mode = "sideways", count = "many", bogus = 1 } },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var errors = (await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("settings.mode", out _));
        Assert.True(errors.TryGetProperty("settings.count", out _));
        Assert.True(errors.TryGetProperty("settings.bogus", out _));
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync("/api/plugins/instances", new { name = "Ghost", pluginId = "not-installed" }, Ct)).StatusCode);

        var created = await CreateAsync(admin, new { name = "Recorder", pluginId = TestPlugin, settings = new { mode = "output", recordPath = record, token = "plugin-token-secret" } });
        Assert.Equal(["token"], created.SecretsSet);
        Assert.False(created.Settings.ContainsKey("token"));
        Assert.Equal("output", created.Settings["mode"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/plugins/instances", new { name = "recorder", pluginId = TestPlugin }, Ct)).StatusCode);

        // The process got the secret.
        await WaitUntilAsync(() => Records(record).Any(r => r["token"]?.GetValue<string>() == "plugin-token-secret"));
        var instance = await WaitForStateAsync(admin, created.Id, "running");
        Assert.Equal(["input", "notifier", "output"], instance.Status!.Capabilities.Order());

        // Left out: kept (the restarted process gets it again); empty: removed.
        File.Delete(record);
        var kept = await UpdateAsync(admin, created.Id, new { name = "Recorder 2", settings = new { mode = "output", recordPath = record } });
        Assert.Equal(["token"], kept.SecretsSet);
        await WaitUntilAsync(() => Records(record).Any(r => r["started"] is not null && r["token"]?.GetValue<string>() == "plugin-token-secret"));
        var removed = await UpdateAsync(admin, created.Id, new { name = "Recorder 2", settings = new { mode = "output", recordPath = record, token = "" }, enabled = false });
        Assert.Empty(removed.SecretsSet);
        Assert.False(removed.Enabled);
        await WaitForStateAsync(admin, created.Id, "stopped");
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"/api/plugins/instances/{created.Id}", new { name = "Recorder 2", pluginId = "other" }, Ct)).StatusCode);

        var text = await admin.GetStringAsync("/api/plugins/instances", Ct);
        Assert.DoesNotContain("plugin-token-secret", text, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/plugins/instances/{created.Id}/restart", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/plugins/instances/{created.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/plugins/instances/{created.Id}", Ct)).StatusCode);

        await using var scope = factory.Services.CreateAsyncScope();
        var entries = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AuditEntries
            .Where(e => e.TargetType == AuditTargets.PluginInstance).OrderBy(e => e.Id).ToListAsync(Ct);
        Assert.Equal(
            [AuditActions.PluginInstanceCreate, AuditActions.PluginInstanceUpdate, AuditActions.PluginInstanceUpdate, AuditActions.PluginInstanceRestart, AuditActions.PluginInstanceDelete],
            entries.Select(e => e.Action));
        Assert.Equal("Plugin: test-plugin, 1 secret set", entries[0].Details);
        Assert.Equal("Changed name", entries[1].Details);
        Assert.Equal("Changed settings (token); Disabled", entries[2].Details);
        Assert.DoesNotContain(entries, e => (e.Details ?? "").Contains("plugin-token-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Input_events_go_through_ingest_filters_and_are_searchable_by_instance()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        (await admin.PutAsJsonAsync("/api/ingest-filters", new { filters = new[] { new { filter = "N = 2", mode = "drop" } } }, Ct)).EnsureSuccessStatusCode();

        await CreateAsync(admin, new { name = "Feeder", pluginId = TestPlugin, settings = new { mode = "input", count = 3, recordPath = record } });

        // Answered once stored: 3 accepted (one then dropped by the filter), 1 not an event.
        await WaitUntilAsync(() => Records(record).Any(r => r["sent"] is not null));
        var sent = Records(record).Single(r => r["sent"] is not null);
        Assert.Equal((3, 1), (sent["sent"]!.GetValue<int>(), sent["rejected"]!.GetValue<int>()));

        var events = await EventsAsync(admin, "@Resource.telltail.plugin.instance = 'Feeder'");
        Assert.Equal(["Test event 1 from Feeder", "Test event 3 from Feeder"], events.Select(e => e.Message).Order());
        Assert.All(events, e => Assert.Equal(TestPlugin, e.Resource["telltail.plugin"]));
        Assert.Equal("Warning", events.Single(e => e.Attributes["N"].GetInt32() == 1).Level);

        // The default redaction rules apply ("*secret*" masks Secretish).
        Assert.All(events, e => Assert.DoesNotContain("hunter2", e.Attributes["Secretish"].GetString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Inputs_run_only_on_the_leader()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        var election = new GatedLeaderElection();
        await using var factory = Factory(plugins, services: s => s.AddSingleton<ILeaderElection>(election));
        var admin = factory.CreateAuthenticatedClient();
        var created = await CreateAsync(admin, new { name = "Feeder", pluginId = TestPlugin, settings = new { mode = "input", count = 1, recordPath = record } });

        // Not leading: output and notifier only, nothing ingested.
        var follower = await WaitForStateAsync(admin, created.Id, "running");
        Assert.Equal(["notifier", "output"], follower.Status!.Capabilities.Order());
        Assert.False((await admin.GetFromJsonAsync<InstancesDto>("/api/plugins/instances", Ct))!.Leader);

        election.Lead();
        await WaitUntilAsync(() => Records(record).Any(r => r["sent"] is not null));
        Assert.Single(await EventsAsync(admin, "@Resource.telltail.plugin = 'test-plugin'"));
        var leader = (await admin.GetFromJsonAsync<InstancesDto>("/api/plugins/instances", Ct))!;
        Assert.True(leader.Leader);
        Assert.Equal(["input", "notifier", "output"], leader.Instances.Single().Status!.Capabilities.Order());
    }

    [Fact]
    public async Task Output_plugins_get_forwarded_events_through_the_outputs_filter_and_failures_are_retried()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var instance = await CreateAsync(admin, new { name = "Sink", pluginId = TestPlugin, settings = new { mode = "output", failTimes = 2, recordPath = record } });
        var output = await admin.PostAsJsonAsync(
            "/api/forwarding/outputs", new { name = "To plugin", kind = "plugin", pluginInstanceId = instance.Id, filter = "@Level = 'Error'" }, Ct);
        Assert.Equal(HttpStatusCode.Created, output.StatusCode);
        var dto = (await output.Content.ReadFromJsonAsync<ForwardingEndpoints.OutputDto>(Ct))!;
        Assert.Equal(("plugin", instance.Id, "", false), (dto.Kind, dto.PluginInstanceId, dto.Url, dto.HasApiKey));
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name = "Nowhere", kind = "plugin", pluginInstanceId = 999 }, Ct)).StatusCode);

        await IngestAsync(factory, new { message = "kept", level = "Error", OrderId = 7 }, new { message = "filtered out", level = "Information" });

        await WaitUntilAsync(() => Records(record).Any(r => r["events"] is not null));
        var batch = Records(record).Single(r => r["events"] is not null)["events"]!.AsArray();
        var e = Assert.Single(batch)!;
        Assert.Equal(("kept", "Error", 7), (e["@m"]?.GetValue<string>() ?? e["@mt"]!.GetValue<string>(), e["@l"]!.GetValue<string>(), e["OrderId"]!.GetValue<int>()));
        await WaitUntilAsync(async () => (await admin.GetFromJsonAsync<ForwardingEndpoints.ForwardingDto>("/api/forwarding/outputs", Ct))!.Outputs.Single().Status!.Sent == 1);
        var status = (await admin.GetFromJsonAsync<ForwardingEndpoints.ForwardingDto>("/api/forwarding/outputs", Ct))!.Outputs.Single().Status!;
        Assert.Contains("Failing as asked", status.LastError, StringComparison.Ordinal);

        // In use: the instance can't be deleted.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/plugins/instances/{instance.Id}", Ct)).StatusCode);
        Assert.Equal(["To plugin"], (await admin.GetFromJsonAsync<InstancesDto>("/api/plugins/instances", Ct))!.Instances.Single().UsedBy.Outputs);
    }

    [Fact]
    public async Task Notifier_plugins_deliver_through_alert_channels_with_retries()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var instance = await CreateAsync(admin, new { name = "Pager", pluginId = TestPlugin, settings = new { mode = "notifier", failTimes = 1, recordPath = record } });
        await WaitForStateAsync(admin, instance.Id, "running");

        var editor = factory.CreateAuthenticatedClient(Role.Editor);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await editor.PostAsJsonAsync("/api/alerts/channels", new { name = "Nobody", kind = "plugin", pluginInstanceId = 999 }, Ct)).StatusCode);
        var created = await editor.PostAsJsonAsync("/api/alerts/channels", new { name = "Pager channel", kind = "plugin", pluginInstanceId = instance.Id }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var channel = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(("plugin", instance.Id), (channel.GetProperty("kind").GetString(), channel.GetProperty("pluginInstanceId").GetInt32()));
        var asViewer = await factory.CreateAuthenticatedClient(Role.Viewer).GetFromJsonAsync<JsonElement>("/api/alerts/channels", Ct);
        Assert.Equal(JsonValueKind.Null, asViewer.EnumerateArray().Single().GetProperty("pluginInstanceId").ValueKind);

        var test = await (await editor.PostAsync($"/api/alerts/channels/{channel.GetProperty("id").GetInt32()}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(test.GetProperty("delivered").GetBoolean(), test.ToString());
        var notify = Records(record).Single(r => r["notify"] is not null)["notify"]!;
        Assert.Equal(("test", "Pager channel"), (notify["kind"]!.GetValue<string>(), notify["channel"]!.GetValue<string>()));
        Assert.Equal("test", notify["message"]!["status"]!.GetValue<string>());
        Assert.Equal("Test from TellTail", notify["message"]!["rule"]!["title"]!.GetValue<string>());

        // A grouped rule's notification names its group, as the webhook payload does.
        var at = DateTimeOffset.UtcNow;
        await IngestAsync(factory, new { timestamp = at.AddSeconds(-5), level = "Error", message = "boom", service = "api" });
        var rule = await editor.PostAsJsonAsync("/api/alerts", new
        {
            title = "Errors",
            query = "select count(*) where @Level = 'Error' group by @Service",
            @operator = ">",
            threshold = 0,
            window = "1m",
            interval = "10s",
            suppressFor = "5m",
            channelIds = new[] { channel.GetProperty("id").GetInt32() },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, rule.StatusCode);
        var ruleId = (await rule.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await EventsAsync(admin, "@Service = 'api'");
        await factory.Services.GetRequiredService<AlertRunner>().EvaluateAsync(ruleId, at, Ct);
        var firing = Records(record).Select(r => r["notify"]).Single(n => n?["kind"]?.GetValue<string>() == "firing")!;
        var group = firing["message"]!["group"]!;
        Assert.Equal(("@Service = api", "api"), (group["name"]!.GetValue<string>(), group["values"]!["@Service"]!.GetValue<string>()));
        Assert.Equal(32, group["id"]!.GetValue<string>().Length);
        Assert.Empty(group["shortened"]!.AsArray());
    }

    [Fact]
    public async Task A_notifier_error_saying_too_large_is_retried_as_its_retry_says_and_refuses_only_that_notification()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();

        // Both say the notification is too large, leaving retry true: one twice (then delivers), one every time.
        var twice = await CreateAsync(admin, new { name = "Twice", pluginId = TestPlugin, settings = new { mode = "too-large", failTimes = 2, recordPath = plugins.File("twice.jsonl") } });
        var always = await CreateAsync(admin, new { name = "Always", pluginId = TestPlugin, settings = new { mode = "too-large", failTimes = 100, recordPath = plugins.File("always.jsonl") } });
        await WaitForStateAsync(admin, twice.Id, "running");
        await WaitForStateAsync(admin, always.Id, "running");
        NotificationChannel first, second;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var channels = scope.ServiceProvider.GetRequiredService<NotificationChannelService>();
            first = (await channels.CreateAsync(new NotificationChannelInput("Twice", "plugin", null, null, null, twice.Id), Ct)).Channel!;
            second = (await channels.CreateAsync(new NotificationChannelInput("Always", "plugin", null, null, null, always.Id), Ct)).Channel!;
        }

        var rule = new AlertRule
        {
            Id = 7,
            Title = "Errors",
            Query = "select count(*) where @Level = 'Error'",
            Operator = AlertOperator.GreaterThan,
            Threshold = 3,
            Window = TimeSpan.FromMinutes(5),
        };
        var at = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var results = (await factory.Services.GetRequiredService<AlertNotifications>()
            .SendAsync(new AlertNotification(AlertNotificationKind.Firing, rule, 4, at, at), [first, second], Ct)).ToDictionary(r => r.Channel.Name, r => r.Result);

        // Retried (Alerts:Webhook:MaxAttempts, 3): delivered at the third attempt, or refused after it (Rejected: this
        // notification, not the channel).
        Assert.True(results["Twice"].Delivered, results["Twice"].Error);
        Assert.Equal(3, results["Twice"].Attempts);
        Assert.Equal((false, 3, true), (results["Always"].Delivered, results["Always"].Attempts, results["Always"].Rejected));
    }

    [Fact]
    public async Task Crashing_plugins_restart_with_backoff_then_fail_while_the_server_keeps_serving()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var crashing = await CreateAsync(admin, new { name = "Crashes later", pluginId = TestPlugin, settings = new { mode = "crash-after", delayMs = 1000 } });
        var dead = await CreateAsync(admin, new { name = "Crashes at once", pluginId = TestPlugin, settings = new { mode = "crash-on-start" } });
        var mute = await CreateAsync(admin, new { name = "Closes its output", pluginId = TestPlugin, settings = new { mode = "close-stdout" } });

        var failed = await WaitForStateAsync(admin, crashing.Id, "failed");
        Assert.Equal("Exited with code 4", failed.Status!.LastError);
        Assert.Equal(2, failed.Status.Restarts);
        var neverStarted = await WaitForStateAsync(admin, dead.Id, "failed");
        Assert.Equal("Exited with code 3 while starting.", neverStarted.Status!.LastError);

        // Its output ended before it exited, while starting: its exit is still reported, and it goes through back-off.
        var closed = await WaitForStateAsync(admin, mute.Id, "failed");
        Assert.Equal("Exited with code 5 while starting.", closed.Status!.LastError);
        Assert.Equal(2, closed.Status.Restarts);

        // The server is fine, and a restart tries again.
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/api/version", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/plugins/instances/{crashing.Id}/restart", null, Ct)).StatusCode);
        await WaitUntilAsync(async () => (await GetAsync(admin, crashing.Id)).Status!.State != "failed");
        await WaitForStateAsync(admin, crashing.Id, "failed");
    }

    [Fact]
    public async Task Garbage_and_over_long_lines_are_skipped_and_a_plugin_that_hangs_times_out()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var garbageRecord = plugins.File("garbage.jsonl");
        var hugeRecord = plugins.File("huge.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var garbage = await CreateAsync(admin, new { name = "Garbage", pluginId = TestPlugin, settings = new { mode = "garbage", recordPath = garbageRecord } });
        var huge = await CreateAsync(admin, new { name = "Huge", pluginId = TestPlugin, settings = new { mode = "huge-line", recordPath = hugeRecord } });
        var hang = await CreateAsync(admin, new { name = "Hangs", pluginId = TestPlugin, settings = new { mode = "hang" } });
        foreach (var (id, name) in new[] { (garbage.Id, "garbage"), (huge.Id, "huge"), (hang.Id, "hang") })
        {
            await WaitForStateAsync(admin, id, "running");
            (await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name, kind = "plugin", pluginInstanceId = id }, Ct)).EnsureSuccessStatusCode();
        }

        await IngestAsync(factory, new { message = "through", level = "Error" });

        await WaitUntilAsync(() => Records(garbageRecord).Any(r => r["events"] is not null) && Records(hugeRecord).Any(r => r["events"] is not null));
        await WaitUntilAsync(async () => (await admin.GetFromJsonAsync<ForwardingEndpoints.ForwardingDto>("/api/forwarding/outputs", Ct))!
            .Outputs.Single(o => o.Name == "hang").Status!.LastError?.Contains("didn't answer within 2 s", StringComparison.Ordinal) == true);
        var instances = (await admin.GetFromJsonAsync<InstancesDto>("/api/plugins/instances", Ct))!.Instances;
        Assert.All(instances, i => Assert.Equal("running", i.Status!.State));
    }

    [Fact]
    public async Task Plugin_processes_get_a_scrubbed_environment_and_stop_with_the_instance_and_the_server()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        var deletedPid = plugins.File("deleted.pid");
        var lastPid = plugins.File("last.pid");
        Environment.SetEnvironmentVariable("PluginTests__SecretSetting", "server-only");
        var factory = Factory(plugins);
        try
        {
            var admin = factory.CreateAuthenticatedClient();
            var deleted = await CreateAsync(admin, new { name = "Deleted", pluginId = TestPlugin, settings = new { mode = "env", recordPath = record, pidPath = deletedPid } });
            await CreateAsync(admin, new { name = "Last", pluginId = TestPlugin, settings = new { mode = "output", pidPath = lastPid } });
            await WaitUntilAsync(() => File.Exists(deletedPid) && File.Exists(lastPid) && Records(record).Any(r => r["env"] is not null));

            var env = Records(record).Single(r => r["env"] is not null)["env"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Contains("TELLTAIL_PLUGIN_INSTANCE", env);
            Assert.DoesNotContain(env, name => name.Contains("__", StringComparison.Ordinal));

            var first = Pid(deletedPid);
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/plugins/instances/{deleted.Id}", Ct)).StatusCode);
            Assert.True(HasExited(first));
        }
        finally
        {
            await factory.DisposeAsync();
            Environment.SetEnvironmentVariable("PluginTests__SecretSetting", null);
        }

        Assert.True(HasExited(Pid(lastPid)));
    }

    [Fact]
    public async Task The_webhook_plugin_sends_the_built_in_webhook_body_and_signature()
    {
        const string Secret = "shared-webhook-secret";
        using var plugins = PluginsFolder.Create("webhook");
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var factory = Factory(plugins, new() { ["Alerts:Webhook:AllowLoopback"] = "true" });
        var admin = factory.CreateAuthenticatedClient();
        var instance = await CreateAsync(admin, new { name = "Webhook plugin", pluginId = "webhook", settings = new { url = $"{receiver.Url}/plugin", secret = Secret } });
        await WaitForStateAsync(admin, instance.Id, "running");

        NotificationChannel builtIn, plugin;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var channels = scope.ServiceProvider.GetRequiredService<NotificationChannelService>();
            builtIn = (await channels.CreateAsync(new NotificationChannelInput("Built-in", "webhook", $"{receiver.Url}/builtin", Secret, null), Ct)).Channel!;
            plugin = (await channels.CreateAsync(new NotificationChannelInput("Plugin", "plugin", null, null, null, instance.Id), Ct)).Channel!;
        }

        var rule = new AlertRule
        {
            Id = 7,
            Title = "Checkout <errors> & timeouts — ünïcode",
            Query = "select count(*) where @Level = 'Error'",
            Operator = AlertOperator.GreaterThan,
            Threshold = 3,
            Window = TimeSpan.FromMinutes(5),
        };
        var at = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var results = await factory.Services.GetRequiredService<AlertNotifications>()
            .SendAsync(new AlertNotification(AlertNotificationKind.Firing, rule, 4, at, at), [builtIn, plugin], Ct);
        Assert.All(results, r => Assert.True(r.Result.Delivered, r.Result.Error));

        var a = receiver.Deliveries.Single(d => d.Path == "/builtin");
        var b = receiver.Deliveries.Single(d => d.Path == "/plugin");
        Assert.Equal(a.Body, b.Body);
        Assert.Equal(Encoding.UTF8.GetString(WebhookNotifier.Body(AlertMessage.From(new AlertNotification(AlertNotificationKind.Firing, rule, 4, at, at), null))), b.Body);
        foreach (var header in new[] { "Content-Type", WebhookNotifier.EventHeader, "User-Agent" })
        {
            Assert.Equal(a.Headers[header], b.Headers[header]);
        }

        Assert.NotEqual(a.Headers[WebhookNotifier.DeliveryHeader], b.Headers[WebhookNotifier.DeliveryHeader]);
        var body = Encoding.UTF8.GetBytes(b.Body);
        Assert.Equal(WebhookNotifier.Sign(Secret, a.Headers[WebhookNotifier.TimestampHeader], body), a.Headers[WebhookNotifier.SignatureHeader]);
        Assert.Equal(WebhookNotifier.Sign(Secret, b.Headers[WebhookNotifier.TimestampHeader], body), b.Headers[WebhookNotifier.SignatureHeader]);
        if (a.Headers[WebhookNotifier.TimestampHeader] == b.Headers[WebhookNotifier.TimestampHeader])
        {
            Assert.Equal(a.Headers[WebhookNotifier.SignatureHeader], b.Headers[WebhookNotifier.SignatureHeader]);
        }

        // A notification the receiver refuses (400, 413, 422) is refused as the built-in channel takes it: not retried,
        // and Rejected (that notification, not the channel).
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.RequestEntityTooLarge, HttpStatusCode.UnprocessableEntity })
        {
            receiver.OnDelivery = _ => Task.FromResult<HttpStatusCode?>(status);
            var refused = await factory.Services.GetRequiredService<AlertNotifications>()
                .SendAsync(new AlertNotification(AlertNotificationKind.Firing, rule, 4, at, at), [builtIn, plugin], Ct);
            Assert.All(refused, r => Assert.Equal((false, 1, true), (r.Result.Delivered, r.Result.Attempts, r.Result.Rejected)));
        }

        receiver.OnDelivery = null;

        // As an output: newline-delimited CLEF, signed the same way.
        (await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name = "Hooked", kind = "plugin", pluginInstanceId = instance.Id }, Ct)).EnsureSuccessStatusCode();
        await IngestAsync(factory, new { message = "forwarded", level = "Error" });
        await WaitUntilAsync(() => receiver.Deliveries.Any(d => d.Headers[WebhookNotifier.EventHeader] == "events"));
        var events = receiver.Deliveries.Single(d => d.Headers[WebhookNotifier.EventHeader] == "events");
        Assert.Equal("application/vnd.serilog.clef", events.Headers["Content-Type"]);
        Assert.Equal(WebhookNotifier.Sign(Secret, events.Headers[WebhookNotifier.TimestampHeader], Encoding.UTF8.GetBytes(events.Body)), events.Headers[WebhookNotifier.SignatureHeader]);
        Assert.Equal("forwarded", JsonDocument.Parse(events.Body.Split('\n')[0]).RootElement.GetProperty("@m").GetString());
    }

    [Fact]
    public async Task A_manifest_of_the_wrong_shape_doesnt_stop_a_server_with_plugins_turned_off()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        plugins.Write("protocol-text", Manifest("protocol-text").Replace("\"protocol\": 1", "\"protocol\": true", StringComparison.Ordinal));
        await using var factory = Factory(plugins, new() { ["Plugins:Enabled"] = "false" });
        var admin = factory.CreateAuthenticatedClient();

        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().GetAsync("/api/version", Ct)).StatusCode);
        var list = (await admin.GetFromJsonAsync<PluginsDto>("/api/plugins", Ct))!;
        Assert.False(list.Enabled);
        Assert.Equal(TestPlugin, Assert.Single(list.Plugins).Id);
        Assert.Equal("protocol-text", Assert.Single(list.Errors).Folder);
        await CreateAsync(admin, new { name = "Off", pluginId = TestPlugin });
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/plugins/instances", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_plugin_that_stops_reading_its_input_fails_the_request_in_time_and_is_restarted()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var instance = await CreateAsync(admin, new { name = "Deaf", pluginId = TestPlugin, settings = new { mode = "no-read", recordPath = record } });
        await WaitForStateAsync(admin, instance.Id, "running");
        (await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name = "Deaf", kind = "plugin", pluginInstanceId = instance.Id }, Ct)).EnsureSuccessStatusCode();

        // Far more than any pipe holds: the write to the plugin can't finish.
        var padding = new string('x', 8 * 1024);
        await IngestAsync(factory, [.. Enumerable.Range(0, 300).Select(n => (object)new { message = "big", level = "Error", N = n, Padding = padding })]);

        var watch = Stopwatch.StartNew();
        await WaitUntilAsync(async () => (await admin.GetFromJsonAsync<ForwardingEndpoints.ForwardingDto>("/api/forwarding/outputs", Ct))!
            .Outputs.Single().Status!.LastError?.Contains("isn't reading its input", StringComparison.Ordinal) == true);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Took {watch.Elapsed}.");

        // Killed and started again.
        await WaitUntilAsync(() => Records(record).Count(r => r["started"] is not null) >= 2);
        var status = (await GetAsync(admin, instance.Id)).Status!;
        Assert.True(status.Restarts >= 1);
        Assert.StartsWith("Killed: it didn't read its input", status.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Output_batches_the_plugin_refuses_for_good_are_dropped_not_retried()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var instance = await CreateAsync(admin, new { name = "Picky", pluginId = TestPlugin, settings = new { mode = "reject", failTimes = 1, recordPath = record } });
        await WaitForStateAsync(admin, instance.Id, "running");
        (await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name = "Picky", kind = "plugin", pluginInstanceId = instance.Id }, Ct)).EnsureSuccessStatusCode();

        await IngestAsync(factory, new { message = "refused", level = "Error" });
        await WaitUntilAsync(async () => (await admin.GetFromJsonAsync<ForwardingEndpoints.ForwardingDto>("/api/forwarding/outputs", Ct))!
            .Outputs.Single().Status!.Dropped == 1);
        var status = (await admin.GetFromJsonAsync<ForwardingEndpoints.ForwardingDto>("/api/forwarding/outputs", Ct))!.Outputs.Single().Status!;
        Assert.Contains("refused for good", status.LastError, StringComparison.Ordinal);

        // The queue moved on.
        await IngestAsync(factory, new { message = "taken", level = "Error" });
        await WaitUntilAsync(() => Records(record).Any(r => r["events"] is not null));
        var e = Assert.Single(Records(record).Single(r => r["events"] is not null)["events"]!.AsArray())!;
        Assert.Equal("taken", e["@m"]?.GetValue<string>() ?? e["@mt"]!.GetValue<string>());
    }

    [Fact]
    public async Task Processes_a_plugin_started_are_killed_when_it_exits()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var childPid = plugins.File("child.pid");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        await CreateAsync(admin, new { name = "Parent", pluginId = TestPlugin, settings = new { mode = "spawn-child", childPidPath = childPid, delayMs = 2000 } });

        await WaitUntilAsync(() => File.Exists(childPid) && File.ReadAllText(childPid).Trim().Length > 0);
        var child = Pid(childPid);

        // The plugin exits by itself (code 6); its child goes with it.
        Assert.True(HasExited(child, TimeSpan.FromSeconds(30)), $"The child process {child} is still running.");
    }

    [Fact]
    public async Task Instances_of_a_plugin_no_longer_installed_can_be_renamed_and_disabled_with_their_settings_kept()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var created = await CreateAsync(admin, new { name = "Orphan", pluginId = TestPlugin, settings = new { mode = "output", token = "kept-secret" } });
        await WaitForStateAsync(admin, created.Id, "running");

        // Uninstalled (its manifest gone): the instance can't run.
        var manifest = Path.Combine(plugins.Path, "testplugin", "telltail-plugin.json");
        File.Move(manifest, manifest + ".removed");
        try
        {
            Assert.Equal(
                HttpStatusCode.BadRequest,
                (await admin.PutAsJsonAsync($"/api/plugins/instances/{created.Id}", new { name = "Orphan", settings = new { mode = "input" } }, Ct)).StatusCode);
            var renamed = await UpdateAsync(admin, created.Id, new { name = "Orphan (old)", enabled = false });
            Assert.Equal(("Orphan (old)", false), (renamed.Name, renamed.Enabled));
            Assert.Null(renamed.PluginName);
            Assert.Empty(renamed.Settings);
            Assert.Empty(renamed.SecretsSet);
            await WaitForStateAsync(admin, created.Id, "failed");

            await using var scope = factory.Services.CreateAsyncScope();
            var saved = await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().PluginInstances.AsNoTracking().SingleAsync(i => i.Id == created.Id, Ct);
            Assert.Contains("kept-secret", saved.Settings, StringComparison.Ordinal);
        }
        finally
        {
            File.Move(manifest + ".removed", manifest);
        }
    }

    [Fact]
    public async Task Input_batches_larger_than_a_line_are_split_and_an_event_too_large_alone_is_dropped()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins, new() { ["Plugins:MaxLineBytes"] = "65536" });
        var admin = factory.CreateAuthenticatedClient();

        // 40 events of about 8 KB: far more than one 64 KiB line, well under MaxBatchEvents.
        await CreateAsync(admin, new { name = "Bulky", pluginId = TestPlugin, settings = new { mode = "input", count = 40, padBytes = 8000, hugeEvent = true, recordPath = record } });

        await WaitUntilAsync(() => Records(record).Any(r => r["sent"] is not null));
        var sent = Records(record).Single(r => r["sent"] is not null);
        Assert.Equal((40, 2), (sent["sent"]!.GetValue<int>(), sent["rejected"]!.GetValue<int>()));
        await WaitUntilAsync(async () =>
            (await admin.GetFromJsonAsync<EventPageDto>($"/api/events?limit=100&filter={Uri.EscapeDataString("@Resource.telltail.plugin.instance = 'Bulky'")}", Ct))!.Events.Count == 40);
    }

    [Fact]
    public async Task Saving_an_instance_without_settings_keeps_them_and_checks_them_against_the_manifest()
    {
        using var plugins = PluginsFolder.Create("testplugin");
        var record = plugins.File("record.jsonl");
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var created = await CreateAsync(admin, new { name = "Keeper", pluginId = TestPlugin, settings = new { mode = "output", recordPath = record, count = 9, token = "kept-token" } });

        // Left out, or null: every setting is kept (as a node without the plugin sends it).
        foreach (var body in new object[] { new { name = "Keeper 2", enabled = false }, new { name = "Keeper 3", settings = (object?)null } })
        {
            var kept = await UpdateAsync(admin, created.Id, body);
            Assert.Equal(("output", record, 9), (kept.Settings["mode"]!.GetValue<string>(), kept.Settings["recordPath"]!.GetValue<string>(), kept.Settings["count"]!.GetValue<int>()));
            Assert.Equal(["token"], kept.SecretsSet);
        }

        // Saved settings that no longer suit the manifest (as after an upgrade) must be fixed first.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var instance = await db.PluginInstances.SingleAsync(i => i.Id == created.Id, Ct);
            instance.Settings = instance.Settings.Replace("\"output\"", "\"sideways\"", StringComparison.Ordinal);
            await db.SaveChangesAsync(Ct);
        }

        var invalid = await admin.PutAsJsonAsync($"/api/plugins/instances/{created.Id}", new { name = "Keeper 4" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.True((await invalid.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("settings.mode", out _));
    }

    [Fact]
    public async Task Output_batches_a_plugin_finds_too_large_are_split_like_an_http_outputs_413()
    {
        using var plugins = PluginsFolder.Create("webhook");
        await using var receiver = await WebhookReceiver.StartAsync();

        // Takes one event per request, refuses more with 413.
        receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(
            d.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length > 1 ? HttpStatusCode.RequestEntityTooLarge : null);
        await using var factory = Factory(plugins);
        var admin = factory.CreateAuthenticatedClient();
        var instance = await CreateAsync(admin, new { name = "Small bites", pluginId = "webhook", settings = new { url = $"{receiver.Url}/events" } });
        await WaitForStateAsync(admin, instance.Id, "running");
        (await admin.PostAsJsonAsync("/api/forwarding/outputs", new { name = "Small bites", kind = "plugin", pluginInstanceId = instance.Id }, Ct)).EnsureSuccessStatusCode();

        await IngestAsync(factory, [.. Enumerable.Range(1, 4).Select(n => (object)new { message = $"bite {n}", level = "Error" })]);

        static IEnumerable<string> Taken(WebhookReceiver receiver) => receiver.Deliveries
            .Select(d => d.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .Where(lines => lines.Length == 1)
            .Select(lines => JsonDocument.Parse(lines[0]).RootElement.GetProperty("@m").GetString()!);
        await WaitUntilAsync(() => Taken(receiver).Distinct().Count() == 4);
        Assert.Equal(["bite 1", "bite 2", "bite 3", "bite 4"], Taken(receiver).Distinct().Order());
        Assert.Contains(receiver.Deliveries, d => d.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length > 1);
        var status = (await admin.GetFromJsonAsync<ForwardingEndpoints.ForwardingDto>("/api/forwarding/outputs", Ct))!.Outputs.Single().Status!;
        Assert.Equal(0L, status.Dropped);
        Assert.Contains("sending fewer events per request", status.LastError, StringComparison.Ordinal);
    }

    private static string Manifest(string id, string command = "dotnet") =>
        $$"""{ "id": "{{id}}", "name": "{{id}}", "version": "1", "protocol": 1, "capabilities": ["output"], "command": "{{command}}", "args": ["TellTail.Plugins.TestPlugin.dll"] }""";

    private static TellTailFactory Factory(PluginsFolder plugins, Dictionary<string, string>? settings = null, Action<IServiceCollection>? services = null)
    {
        var all = new Dictionary<string, string>
        {
            ["Plugins:Path"] = plugins.Path,
            ["Plugins:RefreshInterval"] = "00:00:01",
            ["Plugins:RestartDelay"] = "00:00:00.100",
            ["Plugins:MaxRestartDelay"] = "00:00:00.200",
            ["Plugins:MaxCrashes"] = "3",
            ["Plugins:RequestTimeout"] = "00:00:02",
            ["Plugins:StartTimeout"] = "00:00:30",
            ["Forwarding:RetryDelay"] = "00:00:00.050",
            ["Forwarding:MaxRetryDelay"] = "00:00:00.500",
            ["Alerts:Enabled"] = "false",
            ["Alerts:Webhook:RetryDelay"] = "00:00:00.050",
        };
        foreach (var (key, value) in settings ?? [])
        {
            all[key] = value;
        }

        return TellTailFactory.With(all, services);
    }

    private static async Task<InstanceDto> CreateAsync(HttpClient admin, object instance)
    {
        var response = await admin.PostAsJsonAsync("/api/plugins/instances", instance, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<InstanceDto>(Ct))!;
    }

    private static async Task<InstanceDto> UpdateAsync(HttpClient admin, int id, object instance)
    {
        var response = await admin.PutAsJsonAsync($"/api/plugins/instances/{id}", instance, Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<InstanceDto>(Ct))!;
    }

    private static async Task<InstanceDto> GetAsync(HttpClient admin, int id) =>
        (await admin.GetFromJsonAsync<InstancesDto>("/api/plugins/instances", Ct))!.Instances.Single(i => i.Id == id);

    private static async Task<InstanceDto> WaitForStateAsync(HttpClient admin, int id, string state)
    {
        InstanceDto? instance = null;
        await WaitUntilAsync(async () => (instance = await GetAsync(admin, id)).Status?.State == state);
        return instance!;
    }

    private static async Task IngestAsync(TellTailFactory factory, params object[] events)
    {
        var response = await factory.CreateClient().PostAsJsonAsync("/api/ingest/json", events, new JsonSerializerOptions(), Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<List<EventDto>> EventsAsync(HttpClient client, string filter)
    {
        List<EventDto> events = [];
        await WaitUntilAsync(async () =>
            (events = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct))!.Events).Count > 0);
        return events;
    }

    /// <summary>What the test plugin recorded (one JSON object per line).</summary>
    private static List<JsonObject> Records(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
            {
                try
                {
                    return JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    return null; // Being written.
                }
            }).OfType<JsonObject>()];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static int Pid(string path) => int.Parse(File.ReadAllText(path).Trim(), System.Globalization.CultureInfo.InvariantCulture);

    private static bool HasExited(int pid, TimeSpan? wait = null)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited || process.WaitForExit(wait ?? TimeSpan.FromSeconds(10));
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the condition.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>Leads only once <see cref="Lead"/> is called.</summary>
    private sealed class GatedLeaderElection : ILeaderElection
    {
        private readonly TaskCompletionSource _leading = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Lead() => _leading.TrySetResult();

        public async ValueTask<CancellationToken> WaitForLeadershipAsync(CancellationToken cancellationToken)
        {
            await _leading.Task.WaitAsync(cancellationToken);
            return CancellationToken.None;
        }
    }

    /// <summary>A temporary plugins folder with copies of the built plugins (<c>TestPlugins/&lt;name&gt;</c>).</summary>
    private sealed class PluginsFolder : IDisposable
    {
        private PluginsFolder(string path) => Path = path;

        public string Path { get; }

        public static PluginsFolder Create(params string[] plugins)
        {
            var folder = new PluginsFolder(Directory.CreateTempSubdirectory("telltail-plugins-").FullName);
            foreach (var plugin in plugins)
            {
                Copy(System.IO.Path.Combine(AppContext.BaseDirectory, "TestPlugins", plugin), System.IO.Path.Combine(folder.Path, plugin));
            }

            return folder;
        }

        /// <summary>A file path for the plugin to write to (outside the plugin folders).</summary>
        public string File(string name) => System.IO.Path.Combine(Path, name);

        public void Write(string folder, string manifest)
        {
            var directory = Directory.CreateDirectory(System.IO.Path.Combine(Path, folder));
            System.IO.File.WriteAllText(System.IO.Path.Combine(directory.FullName, "telltail-plugin.json"), manifest);
        }

        public void Dispose()
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                    return;
                }
                catch (Exception) when (attempt < 20)
                {
                    // A process that just exited may still hold a file (Windows).
                    Thread.Sleep(100);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        private static void Copy(string from, string to)
        {
            Assert.True(Directory.Exists(from), $"{from} is missing: the plugins are copied there by the test project's build.");
            Directory.CreateDirectory(to);
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = System.IO.Path.Combine(to, System.IO.Path.GetRelativePath(from, file));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                System.IO.File.Copy(file, target);
            }
        }
    }
}
