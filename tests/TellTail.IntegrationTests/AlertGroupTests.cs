using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;

namespace TellTail.IntegrationTests;

/// <summary>
/// Grouped alert rules (<c>… group by @Service</c>): validation, each group firing, reminding, resolving and muted on its
/// own, notifications naming the group, the cap on groups, history per group, and switching a rule between grouped and
/// ungrouped. The scheduler is off, so the test is the clock.
/// </summary>
public sealed class AlertGroupTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private const string PerService = "select count(*) where @Level = 'Error' group by @Service";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string>(AlertTests.Settings())
    {
        ["Alerts:MaxGroupsPerRule"] = "3",
    });

    private WebhookReceiver _receiver = null!;
    private HttpClient _client = null!;
    private int _hook;

    public async ValueTask InitializeAsync()
    {
        _receiver = await WebhookReceiver.StartAsync();
        _client = _server.CreateAuthenticatedClient();
        _hook = await AlertTests.CreateChannel(_client, "Hook", "webhook", _receiver.Url + "/hook");
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private AlertRunner Runner => _server.Services.GetRequiredService<AlertRunner>();

    private object Rule(string query = PerService, string op = ">", double threshold = 3, string suppressFor = "5m", int[]? channels = null) => new
    {
        title = "Errors",
        query,
        @operator = op,
        threshold,
        window = "1m",
        interval = "10s",
        suppressFor,
        channelIds = channels ?? [_hook],
    };

    private async Task<int> Create(object rule)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", rule, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    /// <summary>Errors for <paramref name="service"/> (none: events without a service).</summary>
    private async Task Errors(string? service, int count, DateTimeOffset at)
    {
        var events = Enumerable.Range(0, count).Select(i => service is null
            ? (object)new { timestamp = at.AddMilliseconds(i), level = "Error", message = $"boom {i}" }
            : new { timestamp = at.AddMilliseconds(i), level = "Error", message = $"boom {i}", service });
        (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
    }

    private async Task<JsonElement> State(int id) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");

    private async Task<Dictionary<string, JsonElement>> Groups(int id) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/groups", Ct)).EnumerateArray()
            .ToDictionary(g => g.GetProperty("name").GetString()!);

    private async Task<List<(string Kind, string Delivery, double? Value, string? Group)>> History(int id, string? group = null) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history{(group is null ? "" : $"?group={group}")}", Ct)).EnumerateArray().Select(h => (
            h.GetProperty("kind").GetString()!,
            h.GetProperty("delivery").GetString()!,
            h.GetProperty("value").ValueKind == JsonValueKind.Null ? (double?)null : h.GetProperty("value").GetDouble(),
            h.GetProperty("groupName").GetString()))];

    /// <summary>Each delivery as <c>status group</c> (<c>-</c> for none).</summary>
    private string[] Deliveries() =>
    [
        .. _receiver.Deliveries.Select(d => $"{d.Json.GetProperty("status").GetString()} {(d.Json.GetProperty("group").ValueKind == JsonValueKind.Null ? "-" : d.Json.GetProperty("group").GetProperty("name").GetString())}"),
    ];

    [Theory]
    [InlineData("select count(*) group by time(5m)", "can't group by time()", 25)]
    [InlineData("select count(*) group by @Service, time(5m)", "can't group by time()", 35)]
    [InlineData("select count(*) group by Elapsed / 100", "group by properties only", 25)]
    [InlineData("select count(*) group by @Service, @Service", "@Service is listed twice", 35)]
    [InlineData("select count(*), avg(Elapsed) group by @Service", "one number per group; select one aggregate", 17)]
    [InlineData("select count(*) group by @Service having count(*) > 3", "threshold tests each group's value", 41)]
    [InlineData("select count(*) group by @Service order by count(*)", "can't use order by or limit", 43)]
    [InlineData("select count(*) group by @Service limit 5", "can't use order by or limit", 34)]
    public async Task Grouped_queries_are_validated(string query, string error, int position)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", Rule(query), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(error, problem.GetProperty("errors").GetProperty("query")[0].GetString());
        Assert.Equal(position, problem.GetProperty("position").GetInt32());
    }

    [Fact]
    public async Task Each_group_fires_reminds_and_resolves_on_its_own_and_its_notifications_name_it()
    {
        var id = await Create(Rule(suppressFor: "30s"));
        var rule = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Equal((0, 0, false), Brief(rule.GetProperty("state")));

        await Errors("api", 4, T0.AddSeconds(-10));
        await Errors("web", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal(["firing @Service = api"], Deliveries());
        var fired = _receiver.Deliveries.Single().Json;
        Assert.Equal("[FIRING] Errors — @Service = api: count(*) = 4 (count(*) > 3 in 1m)", fired.GetProperty("text").GetString());
        Assert.Equal(4, fired.GetProperty("value").GetDouble());
        Assert.Equal("""{"@Service":"api"}""", fired.GetProperty("group").GetProperty("values").GetRawText());
        var apiId = fired.GetProperty("group").GetProperty("id").GetString()!;
        Assert.Matches("^[0-9a-f]{32}$", apiId);

        var state = await State(id);
        Assert.Equal(("firing", 4.0, T0), (state.GetProperty("status").GetString(), state.GetProperty("lastValue").GetDouble(), state.GetProperty("firingSince").GetDateTimeOffset()));
        Assert.Equal((2, 1, false), Brief(state));
        var groups = await Groups(id);
        Assert.Equal(["@Service = api", "@Service = web"], groups.Keys);
        Assert.Equal((apiId, "firing", 4.0), (groups["@Service = api"].GetProperty("id").GetString(), groups["@Service = api"].GetProperty("status").GetString(), groups["@Service = api"].GetProperty("lastValue").GetDouble()));
        Assert.Equal(("ok", 1.0), (groups["@Service = web"].GetProperty("status").GetString(), groups["@Service = web"].GetProperty("lastValue").GetDouble()));

        // web fires too; api, still firing within the suppression window, isn't sent again.
        await Errors("web", 4, T0.AddSeconds(5));
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["firing @Service = api", "firing @Service = web"], Deliveries());

        // The window passed for api only: its reminder.
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        Assert.Equal(["firing @Service = api", "firing @Service = web", "firing @Service = api"], Deliveries());
        Assert.True(_receiver.Deliveries.Last().Json.GetProperty("reminder").GetBoolean());

        // api's errors leave the window, so it is missing from the results: no events, a count of 0, resolved. web fires on
        // (and is reminded).
        await Runner.EvaluateAsync(id, T0.AddSeconds(55), Ct);
        Assert.Equal("resolved @Service = api", Deliveries()[^1]);
        Assert.Equal(0, _receiver.Deliveries.Last().Json.GetProperty("value").GetDouble());
        Assert.Equal(apiId, _receiver.Deliveries.Last().Json.GetProperty("group").GetProperty("id").GetString());
        groups = await Groups(id);
        Assert.Equal(("ok", 0.0), (groups["@Service = api"].GetProperty("status").GetString(), groups["@Service = api"].GetProperty("lastValue").GetDouble()));
        Assert.Equal("firing", groups["@Service = web"].GetProperty("status").GetString());
        Assert.Equal((2, 1, false), Brief(await State(id)));

        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal("resolved @Service = web", Deliveries()[^1]);
        Assert.Equal("ok", (await State(id)).GetProperty("status").GetString());

        Assert.Equal(
            [("resolved", "sent", 0.0, "@Service = api"), ("reminder", "sent", 4.0, "@Service = api"), ("fired", "sent", 4.0, "@Service = api")],
            await History(id, apiId));
        Assert.Equal(6, (await History(id)).Count);

        // Missing for a day: dropped.
        await Runner.EvaluateAsync(id, T0.AddDays(1).AddMinutes(2), Ct);
        Assert.Empty(await Groups(id));
        Assert.Equal(6, _receiver.Deliveries.Count);
    }

    private static (int Count, int Firing, bool Capped) Brief(JsonElement state)
    {
        var groups = state.GetProperty("groups");
        return (groups.GetProperty("count").GetInt32(), groups.GetProperty("firing").GetInt32(), groups.GetProperty("capped").GetBoolean());
    }

    [Fact]
    public async Task Events_without_the_property_are_a_group_of_their_own()
    {
        var id = await Create(Rule(threshold: 1));
        await Errors(null, 2, T0.AddSeconds(-10));
        await Errors("api", 2, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);

        Assert.Equal(["firing @Service = (none)", "firing @Service = api"], Deliveries().Order(StringComparer.Ordinal));
        var none = _receiver.Deliveries.Single(d => d.Json.GetProperty("group").GetProperty("name").GetString() == "@Service = (none)").Json;
        Assert.Equal("""{"@Service":null}""", none.GetProperty("group").GetProperty("values").GetRawText());
    }

    [Fact]
    public async Task Only_the_groups_furthest_past_the_threshold_are_evaluated_and_the_cap_is_recorded_once()
    {
        var id = await Create(Rule(threshold: 0));
        foreach (var (service, count) in new[] { ("a", 1), ("b", 5), ("c", 2), ("d", 4) })
        {
            await Errors(service, count, T0.AddSeconds(-10));
        }

        // MaxGroupsPerRule is 3: b, d and c, the highest counts.
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["firing @Service = b", "firing @Service = c", "firing @Service = d"], Deliveries().Order(StringComparer.Ordinal));
        Assert.Equal(["@Service = b", "@Service = c", "@Service = d"], (await Groups(id)).Keys.Order(StringComparer.Ordinal));
        Assert.Equal((3, 3, true), Brief(await State(id)));
        Assert.Equal(5.0, (await State(id)).GetProperty("lastValue").GetDouble());
        var capped = Assert.Single(await History(id), h => h.Kind == "capped");
        Assert.Null(capped.Group);

        // Lowest first for <: a (1) and c (2), then d (4) of the four.
        var low = await Create(Rule(op: "<", threshold: 3));
        await Runner.EvaluateAsync(low, T0.AddSeconds(10), Ct);
        Assert.Equal(["@Service = a", "@Service = c", "@Service = d"], (await Groups(low)).Keys.Order(StringComparer.Ordinal));
        Assert.Equal((3, 2, true), Brief(await State(low)));
    }

    [Fact]
    public async Task A_muted_group_sends_nothing_while_the_others_notify_and_gets_the_firing_once_unmuted()
    {
        var id = await Create(Rule(suppressFor: "0s"));
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        var apiId = (await Groups(id))["@Service = api"].GetProperty("id").GetString();
        Assert.Equal(["firing @Service = api"], Deliveries());

        // Muting a group: Editors only, unknown groups 404.
        var viewer = _server.CreateAuthenticatedClient(TellTail.Data.Users.Role.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync($"/api/alerts/{id}/groups/{apiId}/muted", new { muted = true }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{new string('0', 32)}/muted", new { muted = true }, Ct)).StatusCode);
        var muted = await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{apiId}/muted", new { muted = true }, Ct);
        Assert.True((await muted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("muted").GetBoolean());

        // api resolves and fires again muted; web fires and is notified.
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        await Errors("api", 4, T0.AddMinutes(3));
        await Errors("web", 4, T0.AddMinutes(3));
        await Runner.EvaluateAsync(id, T0.AddMinutes(3).AddSeconds(10), Ct);
        Assert.Equal(["firing @Service = api", "firing @Service = web"], Deliveries());
        Assert.Equal(("fired", "muted"), (await History(id, apiId)).Select(h => (h.Kind, h.Delivery)).First());

        // Unmuted while still firing: the group's firing goes out on the next evaluation.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{apiId}/muted", new { muted = false }, Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddMinutes(3).AddSeconds(20), Ct);
        Assert.Equal(["firing @Service = api", "firing @Service = web", "firing @Service = api"], Deliveries());
    }

    [Fact]
    public async Task Switching_between_grouped_and_ungrouped_resolves_what_the_old_form_fired()
    {
        var id = await Create(Rule(query: "@Level = 'Error'", suppressFor: "0s"));
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal(["firing -"], Deliveries());
        Assert.Equal(JsonValueKind.Null, (await State(id)).GetProperty("groups").ValueKind);

        // Grouped: the rule's firing resolves, its groups take over.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(suppressFor: "0s"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["firing -", "resolved -", "firing @Service = api"], Deliveries());

        // By another key: the old groups are dropped (resolved first), the new ones fire.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule("select count(*) where @Level = 'Error' group by @Service, @Level", suppressFor: "0s"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(20), Ct);
        Assert.Equal(["firing -", "resolved -", "firing @Service = api", "firing @Service = api, @Level = Error", "resolved @Service = api"], Deliveries());
        Assert.Equal(["@Service = api, @Level = Error"], (await Groups(id)).Keys);

        // Ungrouped again: the groups resolve and go, the rule fires afresh.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "@Level = 'Error'", suppressFor: "0s"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        Assert.Equal("resolved @Service = api, @Level = Error", Deliveries()[^2]);
        Assert.Equal("firing -", Deliveries()[^1]);
        Assert.Empty(await Groups(id));
        Assert.Equal("firing", (await State(id)).GetProperty("status").GetString());
    }
}
