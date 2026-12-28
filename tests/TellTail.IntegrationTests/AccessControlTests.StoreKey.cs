using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data;
using TellTail.Data.Users;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

// What alert rules keep of what they read through access policies, on the store that read it (#432): the same policies
// can let other rows through on a store that changes case otherwise.
public sealed partial class AccessControlTests
{
    // How the store says it changes case (StoreCase): the embedded store's unless a test says otherwise.
    private volatile CaseMapping _storeCase = CaseMapping.Embedded;

    // Whether the store fails to say how it changes case (as ClickHouse does when it can't answer).
    private volatile bool _storeCaseFails;

    // How the store says it changes case now (CaseMappingNowAsync), when it says otherwise than _storeCase (as a server
    // upgraded since a node read it does); and how often it was asked.
    // An answer the store gives later, while set (a store first asked, whose answer takes a moment).
    private volatile TaskCompletionSource<CaseMapping>? _storeCasePending;

    private volatile CaseMapping? _storeCaseNow;
    private int _storeCaseNowReads;

    private CaseMapping StoreCaseNow()
    {
        Interlocked.Increment(ref _storeCaseNowReads);
        return _storeCaseNow ?? _storeCase;
    }

    [Fact]
    public async Task Another_store_starts_afresh_what_rules_read_through_policies_that_change_case_as_other_policies_do()
    {
        _storeCase = CaseMappingTests.Garay();
        await SeedAsync();
        await AppendMetricsAsync();
        // A week and a day of one api event an hour, for an anomaly rule's baseline.
        var end = AnomalyHistory.Floor(DateTimeOffset.UtcNow, TimeSpan.FromHours(1)).AddHours(-1);
        var history = Enumerable.Range(1, 8 * 24).Select(h => new { timestamp = end.AddHours(-h).AddMinutes(1), message = "request", service = "api", Tenant = "a" });
        (await _admin.PostAsJsonAsync("/api/ingest/json", history, JsonSerializerOptions.Default, Ct)).EnsureSuccessStatusCode();

        // Ed's policy changes case; vic's only hides an attribute.
        var edId = await CreateUserAsync("ed", Role.Editor);
        var vicId = await CreateUserAsync("vic", Role.Editor);
        await PolicyAsync(new { name = "API", filter = "@Service ci_contains 'API'", roles = Array.Empty<string>(), userIds = new[] { edId } });
        await PolicyAsync(new { name = "No emails", hiddenAttributes = new[] { "Email" }, roles = Array.Empty<string>(), userIds = new[] { vicId } });
        var (ed, vic) = (await SignInAsync("ed"), await SignInAsync("vic"));

        // An event rule, a grouped one, a metric one and an anomaly one of ed's; an event rule and an error-group rule
        // (which reads spans too) of vic's.
        var (events, grouped, metric) = (
            await CreateAlertAsync(ed, new Rule("Events", "Tenant = 'a' or Tenant = 'b'")),
            await CreateAlertAsync(ed, new Rule("Grouped", "select count(*) group by Tenant")),
            await CreateAlertAsync(ed, new Rule("CPU", "metric sum(cpu)")));
        var anomaly = await CreateAlertAsync(ed, new
        {
            title = "Anomaly",
            query = "select count(*)",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "1d" },
        });
        var vics = await CreateAlertAsync(vic, new Rule("Vic's", "Tenant = 'a'"));
        var errors = await CreateAlertAsync(vic, new { title = "New errors", kind = "errorGroups", interval = "1m", channelIds = Array.Empty<int>() });
        // And an Admin's, which reads everything on any store.
        var admins = await CreateAlertAsync(_admin, new Rule("Admin's", "Tenant ci_contains 'A'"));
        int[] eds = [events, grouped, metric];
        int[] all = [.. eds, anomaly, vics, errors, admins];
        async Task EvaluateAsync(DateTimeOffset at)
        {
            foreach (var id in all)
            {
                await Runner.EvaluateAsync(id, id == anomaly ? end : at, Ct);
            }
        }

        async Task<bool> LearnAsync()
        {
            using var scope = _server.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(anomaly, end, Ct);
        }

        async Task<Dictionary<int, string?>> KeysAsync()
        {
            using var scope = _server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            return await db.AlertRules.AsNoTracking().Where(r => all.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.RunScopeKey, Ct);
        }

        async Task<string> BasisAsync()
        {
            using var scope = _server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            return Assert.Single(await db.AlertBaselines.AsNoTracking().Where(b => b.RuleId == anomaly).Select(b => b.Basis).Distinct().ToListAsync(Ct));
        }

        async Task AssertSeenAsync(HttpClient client, int id, DateTimeOffset firingSince)
        {
            var state = await AlertStateAsync(client, id);
            Assert.Equal(("firing", firingSince), (state.GetProperty("status").GetString(), state.GetProperty("firingSince").GetDateTimeOffset()));
            Assert.Contains(await HistoryAsync(client, id), e => e.Kind == "fired");
        }

        await EvaluateAsync(T0.AddSeconds(30));
        Assert.True(await LearnAsync());
        var (keys, basis) = (await KeysAsync(), await BasisAsync());
        Assert.All(eds.Append(anomaly).Append(vics), id => Assert.NotNull(keys[id]));
        Assert.Null(keys[admins]);
        foreach (var id in eds)
        {
            await AssertSeenAsync(ed, id, T0.AddSeconds(30));
        }

        Assert.Equal(2, (await GroupsAsync(ed, grouped)).Count);

        // The same store read again (a restart, another node): nothing starts afresh.
        _storeCase = CaseMappingTests.Garay(reversed: true);
        await EvaluateAsync(T0.AddSeconds(35));
        Assert.True(await LearnAsync());
        Assert.Equal(keys, await KeysAsync());
        Assert.Equal(basis, await BasisAsync());
        foreach (var id in eds)
        {
            await AssertSeenAsync(ed, id, T0.AddSeconds(30));
        }

        // Another store (migrated to, or whose Unicode data changed): what ed's rules read through a policy that changes
        // case is kept from ed until they read through it, as after a policy change (an Admin still sees it all)...
        _storeCase = CaseMapping.Embedded;
        foreach (var id in eds)
        {
            var state = await AlertStateAsync(ed, id);
            Assert.Equal(("ok", JsonValueKind.Null), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").ValueKind));
            Assert.Empty(await HistoryAsync(ed, id));
            Assert.Equal("firing", (await AlertStateAsync(_admin, id)).GetProperty("status").GetString());
        }

        Assert.Empty(await GroupsAsync(ed, grouped));
        Assert.Equal(2, (await GroupsAsync(_admin, grouped)).Count);
        // Nor is the baseline learned again until the rule reads through it.
        Assert.False(await LearnAsync());
        // Vic's, whose policy doesn't change case, are kept.
        await AssertSeenAsync(vic, vics, T0.AddSeconds(30));

        // ...and then it is what they read now: still met, firing since then, with groups and a baseline of the store's.
        // The grouped rule reads a window without tenant a's api event, as a store that no longer lets it through would:
        // its group resolves as one a policy no longer lets through does.
        var groupedAt = T0.AddSeconds(60.5);
        foreach (var id in all)
        {
            await Runner.EvaluateAsync(id, id == anomaly ? end : id == grouped ? groupedAt : T0.AddSeconds(40), Ct);
        }

        var after = await KeysAsync();
        Assert.All(eds.Append(anomaly), id => Assert.NotEqual(keys[id], after[id]));
        Assert.Equal((keys[vics], keys[errors], (string?)null), (after[vics], after[errors], after[admins]));
        foreach (var id in eds)
        {
            var since = id == grouped ? groupedAt : T0.AddSeconds(40);
            var state = await AlertStateAsync(ed, id);
            Assert.Equal(("firing", since), (state.GetProperty("status").GetString(), state.GetProperty("firingSince").GetDateTimeOffset()));
            Assert.DoesNotContain(await HistoryAsync(ed, id), e => e.At < since);
        }

        Assert.Equal(["Tenant = b"], (await GroupsAsync(ed, grouped)).Select(Name));
        Assert.DoesNotContain(await HistoryAsync(ed, grouped), e => e.GroupName?.Contains('a') == true);
        Assert.Contains(
            await HistoryAsync(_admin, grouped),
            e => e.Kind == "resolved" && e.GroupName == "Tenant = a" && e.Detail?.Contains(AlertScopes.ScopeChangedReason, StringComparison.Ordinal) == true);
        Assert.True(await LearnAsync());
        Assert.NotEqual(basis, await BasisAsync());
        await AssertSeenAsync(vic, vics, T0.AddSeconds(30));
    }

    [Fact]
    public async Task A_node_that_kept_how_the_store_changed_case_before_an_upgrade_doesnt_start_rules_afresh()
    {
        _storeCase = CaseMappingTests.Garay();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        await PolicyAsync(new { name = "API", filter = "@Service ci_contains 'API'", roles = Array.Empty<string>(), userIds = new[] { edId } });
        var ed = await SignInAsync("ed");
        int[] ids = [await CreateAlertAsync(ed, new Rule("Events", "Tenant = 'a' or Tenant = 'b'")), await CreateAlertAsync(ed, new Rule("Grouped", "select count(*) group by Tenant"))];
        async Task EvaluateAsync(DateTimeOffset at)
        {
            foreach (var id in ids)
            {
                await Runner.EvaluateAsync(id, at, Ct);
            }
        }

        async Task AssertKeptAsync(HttpClient client)
        {
            foreach (var id in ids)
            {
                var state = await AlertStateAsync(client, id);
                Assert.Equal(("firing", T0.AddSeconds(30)), (state.GetProperty("status").GetString(), state.GetProperty("firingSince").GetDateTimeOffset()));
            }

            Assert.Equal(2, (await GroupsAsync(client, ids[1])).Count);
        }

        await EvaluateAsync(T0.AddSeconds(30));
        var keys = await Task.WhenAll(ids.Select(RunScopeKeyAsync));

        // The rules run on a node that still has the mapping from before the store was upgraded, while the store says now
        // what they read through: their keys are read again from that, and nothing starts afresh...
        (_storeCase, _storeCaseNow) = (CaseMapping.Embedded, CaseMappingTests.Garay(reversed: true));
        await EvaluateAsync(T0.AddSeconds(40));
        Assert.Equal(keys, await Task.WhenAll(ids.Select(RunScopeKeyAsync)));
        await AssertKeptAsync(_admin);

        // ...nor once the node reads it too; keys the same as kept aren't read again.
        (_storeCase, _storeCaseNow) = (CaseMappingTests.Garay(reversed: true), null);
        var reads = Volatile.Read(ref _storeCaseNowReads);
        await EvaluateAsync(T0.AddSeconds(50));
        Assert.Equal(keys, await Task.WhenAll(ids.Select(RunScopeKeyAsync)));
        Assert.Equal(reads, Volatile.Read(ref _storeCaseNowReads));
        await AssertKeptAsync(ed);
    }

    [Fact]
    public async Task A_store_that_cant_say_how_it_changes_case_fails_evaluations_but_not_views_saves_or_tests()
    {
        _storeCase = CaseMappingTests.Garay();
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        const string Filter = "@Service ci_contains 'API'";
        var policy = await PolicyAsync(new { name = "API", filter = Filter, roles = Array.Empty<string>(), userIds = new[] { edId } });
        var ed = await SignInAsync("ed");
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(ed, new Rule("Events", "Tenant = 'a' or Tenant = 'b'", hook));
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        var key = await RunScopeKeyAsync(id);

        _storeCaseFails = true;

        // An evaluation fails; the rule's state stays what it read, under the key it was read through.
        await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        var state = await AlertStateAsync(_admin, id);
        Assert.Equal(("firing", 2d), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").GetDouble()));
        Assert.Equal(JsonValueKind.String, state.GetProperty("lastError").ValueKind);
        Assert.Equal(key, await RunScopeKeyAsync(id));

        // Ed is shown the rule without its state (nothing tells which state is of what ed's policy reads here), and still
        // mutes it, tests its channels and saves another; the new one's state is keyed when it is first evaluated.
        state = await AlertStateAsync(ed, id);
        Assert.Equal(("ok", JsonValueKind.Null), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").ValueKind));
        Assert.Empty(await HistoryAsync(ed, id));
        Assert.Contains((await ed.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray(), r => r.GetProperty("id").GetInt32() == id);
        (await ed.PutAsJsonAsync($"/api/alerts/{id}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();
        (await ed.PutAsJsonAsync($"/api/alerts/{id}/muted", new { muted = false }, Ct)).EnsureSuccessStatusCode();
        (await ed.PostAsync($"/api/alerts/{id}/test", null, Ct)).EnsureSuccessStatusCode();
        var second = await CreateAlertAsync(ed, new Rule("Second", "Tenant = 'a'"));
        Assert.Equal(AccessScope.Of([new AccessRule(policy, "API", Filter, [])]).Key, await RunScopeKeyAsync(second));

        // An anomaly rule's chart is shown too, to ed and an Admin (who reads it as the rule's user does).
        var anomaly = await CreateAlertAsync(ed, new
        {
            title = "Anomaly",
            query = "select count(*)",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "1d" },
        });
        foreach (var client in new[] { ed, _admin })
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/alerts/{anomaly}/anomaly", Ct)).StatusCode);
        }

        // The store says again: both read through the same key, and ed sees what was read through it (the test too).
        _storeCaseFails = false;
        await Runner.EvaluateAsync(id, T0.AddSeconds(50), Ct);
        await Runner.EvaluateAsync(second, T0.AddSeconds(50), Ct);
        Assert.Equal((key, key), (await RunScopeKeyAsync(id), await RunScopeKeyAsync(second)));
        state = await AlertStateAsync(ed, id);
        Assert.Equal(("firing", T0.AddSeconds(30)), (state.GetProperty("status").GetString(), state.GetProperty("firingSince").GetDateTimeOffset()));
        Assert.Contains(await HistoryAsync(ed, id), e => e.Kind == "test");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_stops_once_the_store_changes_case_otherwise_or_cant_say_how(bool cantSay)
    {
        _storeCase = CaseMappingTests.Garay();
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        await PolicyAsync(new { name = "API", filter = "@Service ci_contains 'API'", roles = Array.Empty<string>(), userIds = new[] { edId } });
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(await SignInAsync("ed"), new Rule("Api", "Tenant = 'a' or Tenant = 'b'", hook));
        receiver.OnDelivery = _ =>
        {
            if (receiver.Deliveries.Count > 1)
            {
                return Task.FromResult<HttpStatusCode?>(null);
            }

            if (cantSay)
            {
                _storeCaseFails = true;
            }
            else
            {
                _storeCase = CaseMapping.Embedded;
            }

            return Task.FromResult<HttpStatusCode?>(HttpStatusCode.ServiceUnavailable);
        };

        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);

        Assert.Single(receiver.Deliveries);
        Assert.Equal("Hook: HTTP 503: nope 503 (not retried: what the rule's user may read changed)", (await HistoryAsync(_admin, id))[0].Detail);

        // The next evaluation (on a store that says how it changes case) sends what it reads then.
        _storeCaseFails = false;
        await Runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        Assert.Equal(["firing", "firing"], Statuses(receiver));
    }

    [Fact]
    public async Task A_retry_goes_on_on_a_node_that_kept_how_the_store_changed_case_before_an_upgrade()
    {
        _storeCase = CaseMappingTests.Garay();
        await using var receiver = await WebhookReceiver.StartAsync();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        await PolicyAsync(new { name = "API", filter = "@Service ci_contains 'API'", roles = Array.Empty<string>(), userIds = new[] { edId } });
        var hook = await AlertTests.CreateChannel(_admin, "Hook", "webhook", receiver.Url + "/hook");
        var id = await CreateAlertAsync(await SignInAsync("ed"), new Rule("Api", "Tenant = 'a' or Tenant = 'b'", hook));
        receiver.OnDelivery = _ =>
        {
            if (receiver.Deliveries.Count > 1)
            {
                return Task.FromResult<HttpStatusCode?>(null);
            }

            // The retry runs where the mapping is one from before the store's upgrade, which says now what was read.
            (_storeCase, _storeCaseNow) = (CaseMapping.Embedded, CaseMappingTests.Garay(reversed: true));
            return Task.FromResult<HttpStatusCode?>(HttpStatusCode.ServiceUnavailable);
        };

        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);

        Assert.Equal(["firing", "firing"], Statuses(receiver));
        Assert.DoesNotContain(await HistoryAsync(_admin, id), e => e.Detail?.Contains("not retried", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_group_is_muted_and_deleted_while_the_store_is_first_asked_how_it_changes_case()
    {
        _storeCase = CaseMappingTests.Garay();
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        await PolicyAsync(new { name = "API", filter = "@Service ci_contains 'API'", roles = Array.Empty<string>(), userIds = new[] { edId } });
        var ed = await SignInAsync("ed");
        var id = await CreateAlertAsync(ed, new Rule("Grouped", "select count(*) group by Tenant"));
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        var groups = (await GroupsAsync(ed, id)).Select(g => g.GetProperty("id").GetString()!).ToList();
        Assert.Equal(2, groups.Count);

        // On a node that hasn't asked the store yet, whose answer takes a moment: a change asks before its transaction,
        // which doesn't wait for the store, so the group isn't taken for gone.
        async Task<HttpResponseMessage> AnsweredLaterAsync(Func<Task<HttpResponseMessage>> send)
        {
            var pending = new TaskCompletionSource<CaseMapping>(TaskCreationOptions.RunContinuationsAsynchronously);
            _storeCasePending = pending;
            try
            {
                var sent = send();
                await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
                _storeCasePending = null;
                pending.SetResult(_storeCase);
                return await sent;
            }
            finally
            {
                _storeCasePending = null;
            }
        }

        (await AnsweredLaterAsync(() => ed.PutAsJsonAsync($"/api/alerts/{id}/groups/{groups[0]}/muted", new { muted = true }, Ct))).EnsureSuccessStatusCode();
        (await AnsweredLaterAsync(() => ed.DeleteAsync($"/api/alerts/{id}/groups/{groups[1]}", Ct))).EnsureSuccessStatusCode();
        var left = Assert.Single(await GroupsAsync(ed, id));
        Assert.Equal((groups[0], true), (left.GetProperty("id").GetString(), left.GetProperty("muted").GetBoolean()));
    }

    private async Task<string?> RunScopeKeyAsync(int id)
    {
        using var scope = _server.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertRules.AsNoTracking()
            .Where(r => r.Id == id).Select(r => r.RunScopeKey).SingleAsync(Ct);
    }

    // The embedded store, saying it changes case as caseMapping does. Every reader of the class reads through it, so it
    // forwards every member of IEventQuery (a new one must be forwarded too).
    private sealed class StoreCase(DuckDbEventStore store, Func<bool, Task<CaseMapping>> caseMapping) : IEventQuery
    {
        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            store.SearchAsync(search, cancellationToken);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            store.AggregateAsync(aggregation, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            store.ListPropertiesAsync(sampleSize, cancellationToken);

        public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default) => Read(now: false);

        public Task<CaseMapping> CaseMappingNowAsync(CancellationToken cancellationToken = default) => Read(now: true);

        private Task<CaseMapping> Read(bool now)
        {
            try
            {
                return caseMapping(now);
            }
            catch (InvalidOperationException ex)
            {
                return Task.FromException<CaseMapping>(ex);
            }
        }

        public Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default) =>
            store.UsageAsync(query, cancellationToken);
    }
}
