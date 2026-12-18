using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

// Alert rules under access policies: what a rule reads once its user's access changes, they are disabled or deleted or
// sign-in is turned off, who sees which of its state, and where its notifications go.
public sealed partial class AccessControlTests
{
    private AlertRunner Runner => _server.Services.GetRequiredService<AlertRunner>();

    private sealed record Rule(string Title, string Query, params int[] ChannelIds)
    {
        public string Operator { get; init; } = ">";

        public double Threshold { get; init; }

        public string Window => "1m";

        public string Interval => "10s";

        public string SuppressFor { get; init; } = "0s";
    }

    [Fact]
    public async Task A_firing_the_rules_user_no_longer_reads_resolves_with_the_reason_and_mutes_stay()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var onlyB = await CreateAlertAsync(ed, new Rule("Only b", "Tenant = 'b'", hook));
        var both = await CreateAlertAsync(ed, new Rule("Both", "Tenant = 'a' or Tenant = 'b'", hook));
        var grouped = await CreateAlertAsync(ed, new Rule("Grouped", "select count(*) group by Tenant, @Service", hook));
        foreach (var id in new[] { onlyB, both, grouped })
        {
            await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        }

        Assert.Equal(6, Statuses(receiver).Count(s => s == "firing"));
        receiver.Deliveries.Clear();
        var bWeb = (await GroupsAsync(_admin, grouped)).Single(g => Name(g).Contains("b, @Service = web", StringComparison.Ordinal)).GetProperty("id").GetString();
        (await _admin.PutAsJsonAsync($"/api/alerts/{grouped}/groups/{bWeb}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();

        // Ed comes under a policy. Until the rules run through it, ed sees them, but nothing they read before.
        await PolicyAsync(TenantA(users: [edId], roles: []));
        foreach (var id in new[] { onlyB, both, grouped })
        {
            var state = await AlertStateAsync(ed, id);
            Assert.Equal(("ok", JsonValueKind.Null), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").ValueKind));
            Assert.Equal("firing", (await AlertStateAsync(_admin, id)).GetProperty("status").GetString());
            Assert.Empty(await HistoryAsync(ed, id));
        }

        // A test they send holds nothing read: it shows.
        (await ed.PostAsync($"/api/alerts/{both}/test", null, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("test", Assert.Single(await HistoryAsync(ed, both)).Kind);
        receiver.Deliveries.Clear();

        Assert.Empty(await GroupsAsync(ed, grouped));
        Assert.Equal(0, (await AlertStateAsync(ed, grouped)).GetProperty("groups").GetProperty("count").GetInt32());
        Assert.Equal(4, (await AlertStateAsync(_admin, grouped)).GetProperty("groups").GetProperty("count").GetInt32());
        // Nor can ed tell a group of the wider scope is there.
        Assert.Equal(HttpStatusCode.NotFound, (await ed.PutAsJsonAsync($"/api/alerts/{grouped}/groups/{bWeb}/muted", new { muted = false }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ed.DeleteAsync($"/api/alerts/{grouped}/groups/{bWeb}", Ct)).StatusCode);

        foreach (var id in new[] { onlyB, both, grouped })
        {
            await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        }

        // Not met in what ed reads: resolved, saying it may be no recovery (the muted group quietly). Still met: goes on.
        var resolved = receiver.Deliveries.Select(d => d.Json).ToList();
        Assert.All(resolved, d => Assert.Equal("resolved", d.GetProperty("status").GetString()));
        Assert.Equal(2, resolved.Count);
        Assert.All(resolved, d => Assert.Contains(AlertScopes.ScopeChangedReason, d.GetRawText().Replace("\\u0027", "'", StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.Contains(resolved, d => d.GetRawText().Contains("Only b", StringComparison.Ordinal));
        Assert.Equal("ok", (await AlertStateAsync(_admin, onlyB)).GetProperty("status").GetString());
        var goesOn = await AlertStateAsync(_admin, both);
        Assert.Equal(("firing", 2d, T0.AddSeconds(30)), (goesOn.GetProperty("status").GetString(), goesOn.GetProperty("lastValue").GetDouble(), goesOn.GetProperty("firingSince").GetDateTimeOffset()));
        Assert.True((await GroupsAsync(_admin, grouped)).Single(g => g.GetProperty("id").GetString() == bWeb).GetProperty("muted").GetBoolean());

        // Ed sees what was read through the policy only: firing since it has been, its own groups, and no entry of before
        // (the resolves are of what was read more widely).
        var eds = await AlertStateAsync(ed, both);
        Assert.Equal(("firing", 2d, T0.AddSeconds(40)), (eds.GetProperty("status").GetString(), eds.GetProperty("lastValue").GetDouble(), eds.GetProperty("firingSince").GetDateTimeOffset()));
        Assert.Equal(["Tenant = a, @Service = api", "Tenant = a, @Service = web"], (await GroupsAsync(ed, grouped)).Select(Name).Order(StringComparer.Ordinal));
        Assert.Empty(await HistoryAsync(ed, onlyB));
        Assert.DoesNotContain(await HistoryAsync(ed, grouped), e => e.GroupName?.Contains('b') == true);
        Assert.Contains(await HistoryAsync(_admin, onlyB), e => e.Kind == "resolved" && e.Detail?.Contains(AlertScopes.ScopeChangedReason, StringComparison.Ordinal) == true);

        // A group of their own: theirs to mute.
        var aWeb = (await GroupsAsync(ed, grouped)).Single(g => Name(g).Contains("web", StringComparison.Ordinal)).GetProperty("id").GetString();
        (await ed.PutAsJsonAsync($"/api/alerts/{grouped}/groups/{aWeb}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Rules_go_on_when_their_user_is_disabled_or_an_unrestricted_one_deleted_and_stop_when_a_restricted_one_is()
    {
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var openId = await CreateUserAsync("open", Role.Editor);
        await PolicyAsync(TenantA(users: [edId], roles: []));
        var eds = await CreateAlertAsync(await SignInAsync("ed"), new Rule("Ed's", "@Service = 'api'"));
        var opens = await CreateAlertAsync(await SignInAsync("open"), new Rule("Open's", "@Service = 'api'"));

        // Disabled: as they could read.
        (await _admin.PatchAsJsonAsync($"/api/users/{edId}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
        (await _admin.PatchAsJsonAsync($"/api/users/{openId}", new { disabled = true }, Ct)).EnsureSuccessStatusCode();
        await AssertEvaluatesAsync(eds, T0.AddSeconds(30), value: 1);
        await AssertEvaluatesAsync(opens, T0.AddSeconds(30), value: 2);

        // Deleted: one no policy applied to read everything, so their rules go on doing so; of one a policy applied to,
        // nothing says any more what they may read.
        (await _admin.DeleteAsync($"/api/users/{openId}", Ct)).EnsureSuccessStatusCode();
        (await _admin.DeleteAsync($"/api/users/{edId}", Ct)).EnsureSuccessStatusCode();
        await AssertEvaluatesAsync(opens, T0.AddSeconds(40), value: 2);
        Assert.Equal(JsonValueKind.Null, (await _admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{opens}", Ct)).GetProperty("runAs").ValueKind);
        await Runner.EvaluateAsync(eds, T0.AddSeconds(40), Ct);
        Assert.Equal(AlertReads.RunnerGone, (await AlertStateAsync(_admin, eds)).GetProperty("lastError").GetString());
        var deletes = (await _admin.GetFromJsonAsync<JsonElement>($"/api/audit?action={AuditActions.UserDelete}", Ct)).GetProperty("entries").EnumerateArray()
            .ToDictionary(e => e.GetProperty("target").GetProperty("name").GetString()!, e => e.GetProperty("details").GetString());
        Assert.Equal("Role: Editor; Alert rules stopped: Ed's", deletes["ed"]);
        Assert.Equal("Role: Editor", deletes["open"]);
    }

    [Fact]
    public async Task A_channel_a_restricted_editor_moved_gets_nothing_once_the_rule_reads_more_than_they_may()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var evaId = await CreateUserAsync("eva", Role.Editor);
        var policy = await PolicyAsync(TenantA(users: [edId, evaId], roles: []));
        var ed = await SignInAsync("ed");
        var eva = await SignInAsync("eva");
        var hook = await AlertTests.CreateChannel(eva, "Hook", "webhook", receiver.Url + "/hook");
        var rule = new Rule("Eva's", "@Service = 'api'", hook) { SuppressFor = "5s" };
        var id = await CreateAlertAsync(eva, rule);

        // Ed reads as much as eva, so may point the channel somewhere else, and the rule sends what ed may read there.
        (await ed.PutAsJsonAsync($"/api/alerts/channels/{hook}", new { name = "Hook", kind = "webhook", url = receiver.Url + "/eds" }, Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        Assert.Equal(["/eds"], receiver.Deliveries.Select(d => d.Path));
        receiver.Deliveries.Clear();

        // Eva reads everything now; ed doesn't: nothing more goes where ed pointed it, whatever becomes of ed.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", TenantA(users: [edId], roles: []), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        Assert.Equal(2, (await AlertStateAsync(_admin, id)).GetProperty("lastValue").GetDouble());
        Assert.Empty(receiver.Deliveries);
        Assert.Contains(AlertReads.ChannelWithheld, (await AlertStateAsync(_admin, id)).GetProperty("notificationError").GetString(), StringComparison.Ordinal);
        var test = await (await _admin.PostAsync($"/api/alerts/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(AlertReads.ChannelWithheld, test.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Empty(receiver.Deliveries);
        (await _admin.DeleteAsync($"/api/users/{edId}", Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(50), Ct);
        Assert.Empty(receiver.Deliveries);

        // Eva saves the rule, so accepts where it sends.
        (await eva.PutAsJsonAsync($"/api/alerts/{id}", rule, Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(55), Ct);
        Assert.Equal(["/eds"], receiver.Deliveries.Select(d => d.Path));
        Assert.Equal(JsonValueKind.Null, (await AlertStateAsync(_admin, id)).GetProperty("notificationError").ValueKind);
    }

    [Theory]
    [InlineData("the policy is replaced by another for the mover", false)]
    [InlineData("the mover and then the policy are deleted", false)]
    [InlineData("the policy says something else, and another keeps the mover where they were", false)]
    [InlineData("the policy is deleted and nothing restricts the mover", true)]
    [InlineData("the mover is deleted and the policy stays as it was", true)]
    public async Task A_channel_a_restricted_editor_moved_gets_only_what_they_could_read_whatever_becomes_of_the_policy(string change, bool sends)
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var evaId = await CreateUserAsync("eva", Role.Editor);
        var policy = await PolicyAsync(TenantA(users: [edId, evaId], roles: []));
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(await SignInAsync("eva"), new Rule("Eva's", "@Service = 'api'", hook));
        (await (await SignInAsync("ed")).PutAsJsonAsync($"/api/alerts/channels/{hook}", new { name = "Hook", kind = "webhook", url = receiver.Url + "/eds" }, Ct)).EnsureSuccessStatusCode();

        Task ReplaceForEdAsync() => PolicyAsync(new { name = "Ed's", filter = "Tenant = 'a'", userIds = new[] { edId } });
        async Task DeleteAsync(string path) => (await _admin.DeleteAsync(path, Ct)).EnsureSuccessStatusCode();
        switch (change)
        {
            case "the policy is replaced by another for the mover":
                await ReplaceForEdAsync();
                await DeleteAsync($"/api/access-policies/{policy}");
                break;
            case "the mover and then the policy are deleted":
                await DeleteAsync($"/api/users/{edId}");
                await DeleteAsync($"/api/access-policies/{policy}");
                break;
            case "the policy says something else, and another keeps the mover where they were":
                await ReplaceForEdAsync();
                (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "Tenants", filter = "Tenant in ['a', 'b']", userIds = new[] { evaId } }, Ct)).EnsureSuccessStatusCode();
                break;
            case "the policy is deleted and nothing restricts the mover":
                await DeleteAsync($"/api/access-policies/{policy}");
                break;
            default:
                await DeleteAsync($"/api/users/{edId}");
                break;
        }

        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);

        Assert.Equal(change.EndsWith("stays as it was", StringComparison.Ordinal) ? 1 : 2, (await AlertStateAsync(_admin, id)).GetProperty("lastValue").GetDouble());
        Assert.Equal(sends ? ["/eds"] : [], receiver.Deliveries.Select(d => d.Path));
        var error = (await AlertStateAsync(_admin, id)).GetProperty("notificationError").GetString();
        Assert.Equal(!sends, error?.Contains(AlertReads.ChannelWithheld, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_retry_stops_once_the_rules_user_may_no_longer_read_what_it_tells()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(await SignInAsync("ed"), new Rule("Api", "@Service = 'api'", hook));
        receiver.OnDelivery = async _ =>
        {
            if (receiver.Deliveries.Count > 1)
            {
                return null;
            }

            await PolicyAsync(TenantA(users: [edId], roles: []));
            return HttpStatusCode.ServiceUnavailable;
        };

        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);

        Assert.Single(receiver.Deliveries);
        Assert.Equal("Hook: HTTP 503: nope 503 (not retried: what the rule's user may read changed)", (await HistoryAsync(_admin, id))[0].Detail);

        // The next evaluation sends what ed may read.
        await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        Assert.Equal([2d, 1d], receiver.Deliveries.Select(d => d.Json.GetProperty("value").GetDouble()));
    }

    [Theory]
    [InlineData("select count(*)")]
    [InlineData("select count(*) group by @Service")]
    public async Task A_resolve_retried_after_the_rules_access_changed_tells_nothing_it_read(string query)
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var rule = new Rule("Api", query, hook) { Threshold = 1 };
        var id = await CreateAlertAsync(await SignInAsync("ed"), rule);
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        var fired = receiver.Deliveries.Count;
        receiver.OnDelivery = async _ =>
        {
            if (receiver.Deliveries.Count > fired + 1)
            {
                return null;
            }

            await PolicyAsync(TenantA(users: [edId], roles: []));
            return HttpStatusCode.ServiceUnavailable;
        };

        // Out of the window: recovered, at a value ed read before the policy.
        await Runner.EvaluateAsync(id, T0.AddHours(5), Ct);

        // The attempt before the policy was with what they read; the one after it only closes the incident.
        var last = receiver.Deliveries.Last().Json;
        Assert.True(receiver.Deliveries.Count > fired + 1);
        Assert.Equal(("resolved", JsonValueKind.Null), (last.GetProperty("status").GetString(), last.GetProperty("value").ValueKind));
        Assert.All(receiver.Deliveries.Skip(fired + 2), d => Assert.Equal(JsonValueKind.Null, d.Json.GetProperty("value").ValueKind));
    }

    [Fact]
    public async Task A_resolve_thats_retried_bare_gets_only_the_attempts_left()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(await SignInAsync("ed"), new Rule("Api", "select count(*)", hook) { Threshold = 1 });
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        var fired = receiver.Deliveries.Count;
        receiver.OnDelivery = async _ =>
        {
            // The scope changes during the second of three attempts.
            if (receiver.Deliveries.Count == fired + 2)
            {
                await PolicyAsync(TenantA(users: [edId], roles: []));
            }

            return HttpStatusCode.ServiceUnavailable;
        };
        await Runner.EvaluateAsync(id, T0.AddHours(5), Ct);

        Assert.Equal(
            [JsonValueKind.Number, JsonValueKind.Number, JsonValueKind.Null],
            receiver.Deliveries.Skip(fired).Select(d => d.Json.GetProperty("value").ValueKind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_stops_once_who_moved_the_channel_may_no_longer_read_what_it_tells(bool movedAgain)
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var evaId = await CreateUserAsync("eva", Role.Editor);
        var policy = await PolicyAsync(TenantA(users: [edId, evaId], roles: []));
        var eva = await SignInAsync("eva");
        var hook = await AlertTests.CreateChannel(eva, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(eva, new Rule("Eva's", "@Service = 'api'", hook));
        (await (await SignInAsync("ed")).PutAsJsonAsync($"/api/alerts/channels/{hook}", new { name = "Hook", kind = "webhook", url = receiver.Url + "/eds" }, Ct)).EnsureSuccessStatusCode();

        // What ed could read when they moved it, the rule doesn't read through any more; but ed may read it all now.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "Service api", filter = "@Service = 'api'", userIds = new[] { edId, evaId } }, Ct)).EnsureSuccessStatusCode();
        receiver.OnDelivery = async _ =>
        {
            if (receiver.Deliveries.Count > 1)
            {
                return null;
            }

            // Ed alone comes under another policy: the rule reads as before.
            await PolicyAsync(new { name = "Tenant b", filter = "Tenant = 'b'", userIds = new[] { edId } });
            if (movedAgain)
            {
                // An Admin moves it while the retry is being checked: that says nothing for where ed pointed it.
                _policyReads.BeforeNext = async () => (await _admin.PutAsJsonAsync(
                    $"/api/alerts/channels/{hook}", new { name = "Hook", kind = "webhook", url = receiver.Url + "/admins" }, Ct)).EnsureSuccessStatusCode();
            }

            return HttpStatusCode.ServiceUnavailable;
        };
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);

        Assert.True(_policyReads.Ran);
        Assert.Single(receiver.Deliveries);
        Assert.Contains("(not retried: the channel was last pointed somewhere else", (await HistoryAsync(_admin, id))[0].Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delivery_error_of_what_was_read_more_widely_stays_with_those_who_read_it(bool delivered)
    {
        // Not delivered: the firing's own error. Delivered: the one of its resolve, sent as the rule's access changes.
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(ed, new Rule("Only b", "Tenant = 'b'", hook));
        receiver.OnDelivery = _ => Task.FromResult<HttpStatusCode?>(delivered && receiver.Deliveries.Count == 1 ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);

        await PolicyAsync(TenantA(users: [edId], roles: []));
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(JsonValueKind.Null, (await AlertStateAsync(ed, id)).GetProperty("notificationError").ValueKind);
            await Runner.EvaluateAsync(id, T0.AddSeconds(40 + i), Ct);
        }

        Assert.Equal(JsonValueKind.Null, (await AlertStateAsync(ed, id)).GetProperty("notificationError").ValueKind);
        Assert.Empty(await HistoryAsync(ed, id));
        Assert.Equal("Hook: HTTP 400: nope 400", (await AlertStateAsync(_admin, id)).GetProperty("notificationError").GetString());

        // One of what ed reads is theirs to see.
        (await ed.PutAsJsonAsync($"/api/alerts/{id}", new Rule("Only a", "Tenant = 'a'", hook), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(50), Ct);
        Assert.Equal("Hook: HTTP 400: nope 400", (await AlertStateAsync(ed, id)).GetProperty("notificationError").GetString());
    }

    [Fact]
    public async Task Notifications_tell_no_firing_start_from_before_the_rule_read_what_it_reads_now()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var late = await AlertTests.CreateChannel(_admin, "Late", "webhook", receiver.Url + "/late");
        var both = new Rule("Both", "Tenant = 'a' or Tenant = 'b'", hook);
        var id = await CreateAlertAsync(ed, both);
        // Of each service, one event is tenant a's and one b's: not met any more once ed reads a's only.
        var grouped = await CreateAlertAsync(ed, new Rule("Grouped", "select count(*) group by @Service", hook) { Threshold = 1 });
        var byTenant = await CreateAlertAsync(ed, new Rule("By tenant", "select count(*) group by Tenant", hook) { Threshold = 1 });
        foreach (var rule in new[] { id, grouped, byTenant })
        {
            await Runner.EvaluateAsync(rule, T0.AddSeconds(30), Ct);
        }

        Assert.All(receiver.Deliveries, d => Assert.Equal(T0.AddSeconds(30), Since(d)));
        Assert.Equal(5, receiver.Deliveries.Count);
        receiver.Deliveries.Clear();

        // The firing goes on in what ed reads, and a channel added then is told it as ed sees it.
        await PolicyAsync(TenantA(users: [edId], roles: []));
        await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        Assert.Empty(receiver.Deliveries);
        (await ed.PutAsJsonAsync($"/api/alerts/{id}", both with { ChannelIds = [hook, late] }, Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(50), Ct);
        Assert.Equal((T0.AddSeconds(40), "firing"), (Since(Assert.Single(receiver.Deliveries)), Statuses(receiver)[0]));
        Assert.Equal(T0.AddSeconds(40), (await AlertStateAsync(ed, id)).GetProperty("firingSince").GetDateTimeOffset());
        Assert.Equal(T0.AddSeconds(30), (await AlertStateAsync(_admin, id)).GetProperty("firingSince").GetDateTimeOffset());
        receiver.Deliveries.Clear();

        // So are the resolves of the groups, when they fail and are sent again too: the receiver's answer may repeat it.
        // Two of them were due already, for a reason learned from all ed read before: one of a group ed still reads
        // something of, and one of a group they read nothing of.
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            foreach (var group in await db.AlertGroups.Where(g => g.Name == "@Service = web" || g.Name == "Tenant = b").ToListAsync(Ct))
            {
                (group.Status, group.FiringSince, group.FiringNotified) = (AlertStatus.Ok, null, false);
                group.Channels = [Assert.Single(group.Channels) with { FiringSince = T0.AddSeconds(30), ResolveDueSince = T0.AddSeconds(35), ResolveReason = "Learned before" }];
            }

            await db.SaveChangesAsync(Ct);
        }

        receiver.OnDelivery = _ => Task.FromResult<HttpStatusCode?>(HttpStatusCode.ServiceUnavailable);
        await Runner.EvaluateAsync(grouped, T0.AddSeconds(40), Ct);
        await Runner.EvaluateAsync(byTenant, T0.AddSeconds(40), Ct);
        receiver.OnDelivery = null;
        await Runner.EvaluateAsync(grouped, T0.AddSeconds(50), Ct);
        await Runner.EvaluateAsync(byTenant, T0.AddSeconds(50), Ct);
        Assert.Equal(3, receiver.Deliveries.Count(d => d.Json.GetProperty("at").GetDateTimeOffset() == T0.AddSeconds(50)));
        Assert.All(Statuses(receiver), s => Assert.Equal("resolved", s));
        Assert.Equal(["@Service = api", "@Service = web", "Tenant = b"], receiver.Deliveries.Select(d => d.Json.GetProperty("group").GetProperty("name").GetString()).Distinct().Order(StringComparer.Ordinal));
        Assert.All(receiver.Deliveries, d => Assert.Equal((T0.AddSeconds(40), AlertScopes.ScopeChangedReason), (Since(d), d.Json.GetProperty("reason").GetString())));

        // Nor the value read now, at first or when sent again.
        Assert.All(receiver.Deliveries, d => Assert.Equal(JsonValueKind.Null, d.Json.GetProperty("value").ValueKind));

        static DateTimeOffset Since(WebhookReceiver.Delivery delivery) => delivery.Json.GetProperty("firingSince").GetDateTimeOffset();
    }

    [Theory]
    [InlineData("select count(*)", 3)]
    [InlineData("select count(*) group by @Service", 2)]
    public async Task A_resolve_of_a_scope_change_tells_nothing_of_what_the_new_scope_reads(string query, int threshold)
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var otherId = await CreateUserAsync("other", Role.Viewer);
        var policy = await PolicyAsync(TenantA(users: [edId], roles: []));
        var ed = await SignInAsync("ed");
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");

        // Fires on tenant a's events being few; not met with everyone's, once ed reads them for a while.
        var id = await CreateAlertAsync(ed, new Rule("Few", query, hook) { Operator = "<", Threshold = threshold });
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        Assert.All(Statuses(receiver), s => Assert.Equal("firing", s));
        receiver.Deliveries.Clear();
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", TenantA(users: [otherId], roles: []), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", TenantA(users: [edId], roles: []), Ct)).EnsureSuccessStatusCode();

        // What resolved was fired through their policy, so it is theirs to see: that it resolved, not at what value.
        Assert.NotEmpty(receiver.Deliveries);
        Assert.All(receiver.Deliveries, d => Assert.Equal(("resolved", JsonValueKind.Null), (d.Json.GetProperty("status").GetString(), d.Json.GetProperty("value").ValueKind)));
        var history = await HistoryAsync(ed, id);
        Assert.Contains(history, e => e.Kind == "fired" && e.Value < threshold);
        Assert.Contains(history, e => e.Kind == "resolved");
        Assert.All(history.Where(e => e.Kind == "resolved"), e => Assert.Null(e.Value));
    }

    [Fact]
    public async Task With_sign_in_turned_off_rules_read_everything_as_everyone_does()
    {
        var path = Directory.CreateTempSubdirectory("telltail-access-").FullName;
        int id;
        await using (var server = TellTailFactory.WithDataPath(path, AlertTests.Settings()))
        {
            var admin = server.CreateAuthenticatedClient();
            (await admin.PostAsync("/api/ingest/json", new StringContent(Sample, System.Text.Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
            (await admin.PostAsJsonAsync("/api/access-policies", TenantA(roles: [Role.Editor]), Ct)).EnsureSuccessStatusCode();
            id = await CreateAlertAsync(server.CreateAuthenticatedClient(Role.Editor), new Rule("Api", "@Service = 'api'"));
            await server.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0.AddSeconds(30), Ct);
            Assert.Equal(1, (await AlertStateAsync(admin, id)).GetProperty("lastValue").GetDouble());
        }

        await using (var open = TellTailFactory.WithDataPath(path, new Dictionary<string, string>(AlertTests.Settings()) { ["Auth:Enabled"] = "false" }))
        {
            await open.Services.GetRequiredService<AlertRunner>().EvaluateAsync(id, T0.AddSeconds(40), Ct);
            var client = open.CreateClient();
            var state = await AlertStateAsync(client, id);
            Assert.Equal((2d, JsonValueKind.Null), (state.GetProperty("lastValue").GetDouble(), state.GetProperty("lastError").ValueKind));
        }
    }

    [Fact]
    public async Task An_anomaly_rules_chart_and_baseline_hold_only_what_its_user_reads()
    {
        // A week and a day of one event an hour of tenant a, and three of tenant b.
        var end = AnomalyHistory.Floor(DateTimeOffset.UtcNow, TimeSpan.FromHours(1)).AddHours(-1);
        var events = Enumerable.Range(1, 8 * 24).SelectMany(h => new[] { "a", "b", "b", "b" }.Select((tenant, i) => new { timestamp = end.AddHours(-h).AddMinutes(i + 1), message = "request", Tenant = tenant }));
        (await _admin.PostAsJsonAsync("/api/ingest/json", events, JsonSerializerOptions.Default, Ct)).EnsureSuccessStatusCode();
        await PolicyAsync(TenantA(roles: [Role.Editor, Role.Viewer]));
        var ed = _server.CreateAuthenticatedClient(Role.Editor);
        object Anomaly(string title) => new
        {
            title,
            query = "select count(*)",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "1d" },
        };
        var eds = await CreateAlertAsync(ed, Anomaly("Ed's"));
        var admins = await CreateAlertAsync(_admin, Anomaly("Admin's"));
        foreach (var id in new[] { eds, admins })
        {
            using var scope = _server.Services.CreateScope();
            Assert.True(await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(id, end, Ct));
        }

        async Task<List<double>> ValuesAsync(HttpClient client, int id, string series) =>
        [
            .. (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/anomaly?days=3", Ct)).GetProperty("points").GetProperty(series).EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.Number && v.GetDouble() > 0).Select(v => v.GetDouble()).Distinct(),
        ];
        Assert.Equal(1, Assert.Single(await ValuesAsync(_server.CreateAuthenticatedClient(Role.Viewer), eds, "values")));
        Assert.Equal(1, Assert.Single(await ValuesAsync(ed, eds, "expected")));
        Assert.Equal(1, Assert.Single(await ValuesAsync(_admin, eds, "values")));
        Assert.Equal(4, Assert.Single(await ValuesAsync(_admin, admins, "values")));
    }

    private async Task AssertEvaluatesAsync(int id, DateTimeOffset at, double value)
    {
        await Runner.EvaluateAsync(id, at, Ct);
        var state = await AlertStateAsync(_admin, id);
        Assert.Equal((value, JsonValueKind.Null), (state.GetProperty("lastValue").GetDouble(), state.GetProperty("lastError").ValueKind));
    }

    private static async Task<List<JsonElement>> GroupsAsync(HttpClient client, int id) =>
        [.. (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/groups", Ct)).EnumerateArray()];

    private static async Task<List<AlertEndpoints.AlertHistoryDto>> HistoryAsync(HttpClient client, int id) =>
        (await client.GetFromJsonAsync<List<AlertEndpoints.AlertHistoryDto>>($"/api/alerts/{id}/history", Ct))!;

    private static string Name(JsonElement group) => group.GetProperty("name").GetString()!;

    private static List<string> Statuses(WebhookReceiver receiver) => [.. receiver.Deliveries.Select(d => d.Json.GetProperty("status").GetString()!)];
}
