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

    // A server store whose Unicode data lower-cases Garay (Unicode 16), as ClickHouse 25.8's does; reversed, the same
    // mapping as read again (after a restart, or by another node), listed in another order.
    private static CaseMapping Garay(bool reversed = false)
    {
        KeyValuePair<int, string>[] lower = [KeyValuePair.Create(0x10D50, "\U00010D70"), KeyValuePair.Create(0x10D51, "\U00010D71")];
        return CaseMapping.FromCodePoints("clickhouse", reversed ? lower.Reverse() : lower, []);
    }

    [Fact]
    public void A_scopes_key_names_the_store_only_when_its_filters_change_case()
    {
        AccessScope Of(string? filter) => AccessScope.Of([new AccessRule(1, "P", filter, ["Email"])]);
        foreach (var filter in new[] { "@Service ci_contains 'API'", "lower(Tenant) = 'a'", "upper(@Resource.host) = 'H1'", "@Service = 'api' and Tenant search 'a'" })
        {
            var scope = Of(filter);
            Assert.True(scope.ChangesCase, filter);
            Assert.Throws<ArgumentNullException>(() => scope.KeyOn(null));
            Assert.Equal(AccessScope.KeyLength, scope.KeyOn(Garay()).Length);
            Assert.Equal(scope.KeyOn(Garay()), scope.KeyOn(Garay(reversed: true)));
            Assert.Equal(scope.KeyOn(CaseMapping.Embedded), Of(filter).KeyOn(CaseMapping.Embedded));
            Assert.Equal(4, new[] { scope.Key, scope.KeyOn(CaseMapping.Embedded), scope.KeyOn(Garay()), scope.KeyOn(CaseMapping.FromCodePoints("other", [], [])) }.Distinct().Count());
        }

        foreach (var filter in new[] { null, "@Service = 'api'", "Tenant like 'a%' and @Service in ['api', 'web']" })
        {
            var scope = Of(filter);
            Assert.False(scope.ChangesCase, filter);
            Assert.Equal([scope.Key], new[] { scope.KeyOn(null), scope.KeyOn(CaseMapping.Embedded), scope.KeyOn(Garay()) }.Distinct());
        }

        Assert.Equal("", AccessScope.Unrestricted.KeyOn(null));
    }

    [Fact]
    public void A_case_mappings_key_is_its_stores_kind_and_what_it_maps()
    {
        Assert.Matches("^embedded:[0-9a-f]{32}$", CaseMapping.Embedded.Key);
        Assert.Matches("^clickhouse:[0-9a-f]{32}$", Garay().Key);
        Assert.Equal(Garay().Key, Garay(reversed: true).Key);
        // ASCII and code points it doesn't change aren't part of it; what it maps to, the direction and the kind are.
        var plain = CaseMapping.FromCodePoints("clickhouse", [], []);
        Assert.Equal(plain.Key, CaseMapping.FromCodePoints("clickhouse", [KeyValuePair.Create((int)'A', "a")], []).Key);
        string[] keys =
        [
            plain.Key,
            Garay().Key,
            CaseMapping.FromCodePoints("clickhouse", [KeyValuePair.Create(0x10D50, "\U00010D70")], []).Key,
            CaseMapping.FromCodePoints("clickhouse", [KeyValuePair.Create(0x10D50, "\U00010D71")], []).Key,
            CaseMapping.FromCodePoints("clickhouse", [], [KeyValuePair.Create(0x10D50, "\U00010D70")]).Key,
            CaseMapping.FromCodePoints("other", [], []).Key,
        ];
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public async Task Another_store_starts_afresh_what_rules_read_through_policies_that_change_case_as_other_policies_do()
    {
        _storeCase = Garay();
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
        int[] eds = [events, grouped, metric];
        int[] all = [.. eds, anomaly, vics, errors];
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
        foreach (var id in eds)
        {
            await AssertSeenAsync(ed, id, T0.AddSeconds(30));
        }

        Assert.Equal(2, (await GroupsAsync(ed, grouped)).Count);

        // The same store read again (a restart, another node): nothing starts afresh.
        _storeCase = Garay(reversed: true);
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
        await EvaluateAsync(T0.AddSeconds(40));
        var after = await KeysAsync();
        Assert.All(eds.Append(anomaly), id => Assert.NotEqual(keys[id], after[id]));
        Assert.Equal((keys[vics], keys[errors]), (after[vics], after[errors]));
        foreach (var id in eds)
        {
            var state = await AlertStateAsync(ed, id);
            Assert.Equal(("firing", T0.AddSeconds(40)), (state.GetProperty("status").GetString(), state.GetProperty("firingSince").GetDateTimeOffset()));
            Assert.DoesNotContain(await HistoryAsync(ed, id), e => e.At < T0.AddSeconds(40));
        }

        Assert.Equal(["Tenant = a", "Tenant = b"], (await GroupsAsync(ed, grouped)).Select(Name).Order(StringComparer.Ordinal));
        Assert.True(await LearnAsync());
        Assert.NotEqual(basis, await BasisAsync());
        await AssertSeenAsync(vic, vics, T0.AddSeconds(30));
    }

    // The embedded store, saying it changes case as caseMapping does.
    private sealed class StoreCase(DuckDbEventStore store, Func<CaseMapping> caseMapping) : IEventQuery
    {
        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            store.SearchAsync(search, cancellationToken);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            store.AggregateAsync(aggregation, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            store.ListPropertiesAsync(sampleSize, cancellationToken);

        public Task<CaseMapping> CaseMappingAsync(CancellationToken cancellationToken = default) => Task.FromResult(caseMapping());

        public Task<EventUsage> UsageAsync(EventUsageQuery query, CancellationToken cancellationToken = default) =>
            store.UsageAsync(query, cancellationToken);
    }
}
