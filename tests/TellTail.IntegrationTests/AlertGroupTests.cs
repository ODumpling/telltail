using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Core.Events;
using TellTail.Data.Alerts;
using TellTail.Query;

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

    private object Rule(
        string query = PerService, string op = ">", double threshold = 3, string suppressFor = "5m", int[]? channels = null, string interval = "10s") => new
        {
            title = "Errors",
            query,
            @operator = op,
            threshold,
            window = "1m",
            interval,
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

        // api's errors leave the window, so it is missing from the results: no events, a count of 0, resolved (missing
        // groups go first). It is kept while within its suppression (reminded at 30 s), so it would fire suppressed if
        // it came back now. web fires on (and is reminded).
        await Runner.EvaluateAsync(id, T0.AddSeconds(55), Ct);
        Assert.Equal(["resolved @Service = api", "firing @Service = web"], Deliveries()[^2..]);
        var resolved = _receiver.Deliveries.ToArray()[^2].Json;
        Assert.Equal(0, resolved.GetProperty("value").GetDouble());
        Assert.Equal(apiId, resolved.GetProperty("group").GetProperty("id").GetString());
        groups = await Groups(id);
        Assert.Equal(["@Service = web", "@Service = api"], groups.Keys);
        Assert.Equal(("firing", "ok"), (groups["@Service = web"].GetProperty("status").GetString(), groups["@Service = api"].GetProperty("status").GetString()));
        Assert.Equal((2, 1, false), Brief(await State(id)));

        // Past their suppression, both are dropped once OK and missing (OK and unmuted, nothing left to keep).
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal("resolved @Service = web", Deliveries()[^1]);
        Assert.Equal("ok", (await State(id)).GetProperty("status").GetString());
        Assert.Empty(await Groups(id));

        Assert.Equal(
            [("resolved", "sent", 0.0, "@Service = api"), ("reminder", "sent", 4.0, "@Service = api"), ("fired", "sent", 4.0, "@Service = api")],
            await History(id, apiId));
        Assert.Equal(6, (await History(id)).Count);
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
        Assert.Equal(["firing -", "resolved -", "firing @Service = api", "resolved @Service = api", "firing @Service = api, @Level = Error"], Deliveries());
        Assert.Equal(["@Service = api, @Level = Error"], (await Groups(id)).Keys);

        // Ungrouped again: the groups resolve and go, the rule fires afresh.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "@Level = 'Error'", suppressFor: "0s"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        Assert.Equal("resolved @Service = api, @Level = Error", Deliveries()[^2]);
        Assert.Equal("firing -", Deliveries()[^1]);
        Assert.Empty(await Groups(id));
        Assert.Equal("firing", (await State(id)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_groups_a_rule_keeps_stay_bounded_however_many_keys_come_and_go()
    {
        // New services every evaluation, the old ones gone quiet: each fires, then resolves once missing and is dropped.
        var id = await Create(Rule(threshold: 0, suppressFor: "0s"));
        for (var i = 0; i < 20; i++)
        {
            var at = T0.AddMinutes(2 * i);
            foreach (var service in new[] { "a", "b", "c" })
            {
                await Errors($"{i}-{service}", 1, at.AddSeconds(-10));
            }

            await Runner.EvaluateAsync(id, at, Ct);
            Assert.Equal(3, (await Groups(id)).Count);
        }

        Assert.Equal((20 * 3) + (19 * 3), _receiver.Deliveries.Count);
        Assert.Equal((3, 3, false), Brief(await State(id)));

        // More services than are evaluated (MaxGroupsPerRule is 3, so a rule keeps 6): the ones left out by the cap while
        // firing stay firing (their value is unknown, so no resolve), new ones are kept up to 6 and then refused.
        var capped = await Create(Rule(threshold: 0, suppressFor: "0s"));
        var t1 = T0.AddHours(2);
        _receiver.Deliveries.Clear();
        for (var i = 0; i < 4; i++)
        {
            var at = t1.AddMinutes(2 * i);
            foreach (var (service, count) in new[] { ("a", 4), ("b", 3), ("c", 2), ("d", 1) })
            {
                await Errors($"{i}-{service}", count, at.AddSeconds(-10));
            }

            await Runner.EvaluateAsync(capped, at, Ct);
            Assert.True((await Groups(capped)).Count <= 6);
        }

        Assert.Equal(
            ["0-a", "0-b", "0-c", "1-a", "1-b", "1-c"],
            (await Groups(capped)).Keys.Select(k => k["@Service = ".Length..]).Order(StringComparer.Ordinal));
        Assert.Equal(6, _receiver.Deliveries.Count);
        Assert.All(Deliveries(), d => Assert.StartsWith("firing ", d));
        Assert.Equal((6, 6, true), Brief(await State(capped)));
        Assert.Single(await History(capped), h => h.Kind == "capped");

        // No longer capped: the groups missing now have no events, so they resolve and go.
        await Errors("z", 1, t1.AddMinutes(10).AddSeconds(-10));
        await Runner.EvaluateAsync(capped, t1.AddMinutes(10), Ct);
        Assert.Equal(["@Service = z"], (await Groups(capped)).Keys);
        Assert.Equal(6, Deliveries().Count(d => d.StartsWith("resolved ", StringComparison.Ordinal)));
        Assert.Equal((1, 1, false), Brief(await State(capped)));
    }

    [Fact]
    public async Task A_group_that_goes_quiet_stays_firing_past_a_day_while_no_events_meets_the_condition()
    {
        var id = await Create(Rule(op: "<", threshold: 1, suppressFor: "0s"));
        await Errors("api", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        await Runner.EvaluateAsync(id, T0.AddDays(2), Ct);
        Assert.Equal(["firing @Service = api"], Deliveries());
        Assert.Equal("firing", (await Groups(id))["@Service = api"].GetProperty("status").GetString());

        // Its events come back: resolved.
        await Errors("api", 1, T0.AddDays(2).AddSeconds(5));
        await Runner.EvaluateAsync(id, T0.AddDays(2).AddSeconds(10), Ct);
        Assert.Equal(["firing @Service = api", "resolved @Service = api"], Deliveries());
    }

    [Theory]
    [InlineData("10s", 1)]
    [InlineData("1d", 3)]
    public async Task A_muted_group_that_goes_quiet_keeps_its_mute_until_it_expires(string interval, int days)
    {
        // Expiry: a day, or three intervals if longer.
        var id = await Create(Rule(interval: interval));
        await Errors("api", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        var api = (await Groups(id))["@Service = api"].GetProperty("id").GetString();
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{api}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();

        await Runner.EvaluateAsync(id, T0.AddHours(12), Ct);
        await Runner.EvaluateAsync(id, T0.AddDays(days).AddMinutes(-1), Ct);
        Assert.True((await Groups(id))["@Service = api"].GetProperty("muted").GetBoolean());

        await Runner.EvaluateAsync(id, T0.AddDays(days), Ct);
        Assert.Empty(await Groups(id));
        Assert.Empty(_receiver.Deliveries);
    }

    [Fact]
    public async Task A_channel_that_fails_for_one_group_is_skipped_for_the_rest_of_the_evaluation()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = true;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, channels: [_hook, down]));
        foreach (var service in new[] { "a", "b", "c" })
        {
            await Errors(service, 2, T0.AddSeconds(-10));
        }

        // Down is tried for the first group only (its 3 attempts); Hook gets every group.
        await Runner.EvaluateAsync(id, T0, Ct);
        int Sent(string path) => _receiver.Deliveries.Count(d => d.Path == path);
        Assert.Equal((3, 3), (Sent("/down"), Sent("/hook")));
        var history = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray().ToList();
        Assert.Equal(3, history.Count(h => h.GetProperty("kind").GetString() == "fired" && h.GetProperty("delivery").GetString() == "sent"));
        Assert.Equal(2, history.Count(h => h.GetProperty("detail").GetString()?.Contains(AlertEvaluator.SkippedError, StringComparison.Ordinal) == true));
        Assert.StartsWith("Down: ", (await State(id)).GetProperty("notificationError").GetString());

        // Each evaluation tries it again (for one group while it fails); once it works, every group's firing goes out.
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal((6, 3), (Sent("/down"), Sent("/hook")));
        failing = false;
        await Runner.EvaluateAsync(id, T0.AddSeconds(20), Ct);
        Assert.Equal((9, 3), (Sent("/down"), Sent("/hook")));
        Assert.Equal(JsonValueKind.Null, (await State(id)).GetProperty("notificationError").ValueKind);
    }

    [Fact]
    public async Task Listing_the_keys_in_another_order_or_case_keeps_the_groups()
    {
        var id = await Create(Rule("select count(*) where @Level = 'Error' group by @Service, @Level"));
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        var before = Assert.Single(await Groups(id)).Value.GetProperty("id").GetString();

        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule("select count(*) where @level = 'Error' group by @level, @service"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["firing @Service = api, @Level = Error"], Deliveries());
        var after = Assert.Single(await Groups(id));
        Assert.Equal((before, "firing"), (after.Value.GetProperty("id").GetString(), after.Value.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Control_characters_in_a_key_value_are_written_out_in_its_name()
    {
        var id = await Create(Rule(threshold: 0));
        // (Ingest refuses NUL; A_group_key_is_the_same_in_any_column_order_and_shortened_safely covers it.)
        await Errors("a\u0001b\nc\u007F", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);

        // Saved (so fired once), named with the characters written out, with the value as it is.
        Assert.Equal([@"firing @Service = a\u0001b\nc\u007F"], Deliveries());
        var group = Assert.Single(await Groups(id)).Value;
        Assert.Equal("a\u0001b\nc\u007F", group.GetProperty("values").GetProperty("@Service").GetString());
        Assert.Equal(@"@Service = a\u0001b\nc\u007F", Assert.Single(await History(id)).Group);
    }

    // A group's id hashes its key columns' names, which are the group keys as printed: printing them differently would
    // give every group of a saved rule a new id (resolving and re-firing them, restarting baselines). This is the id the
    // printing before dashboard variables gave a chained condition.
    [Fact]
    public void A_group_id_is_the_same_as_before_for_a_chained_condition()
    {
        var query = TqlParser.ParseAggregate("select count(*) group by if a = 1 and b = 2 and c = 3 or d = 4 then 'x' else 'y'");
        var column = query.Columns[0];
        Assert.Equal("if ((((a = 1) and (b = 2)) and (c = 3)) or (d = 4)) then 'x' else 'y'", column.Name);
        Assert.Equal("746bf6c33acbac2d33bf2329e0beeb71", AlertGroupKey.From(query.Columns, ["x", 3.0]).Id);
    }

    [Fact]
    public void A_group_key_is_the_same_in_any_column_order_and_shortened_safely()
    {
        static JsonElement Value(object? value) => JsonSerializer.SerializeToElement(value);
        var key = AlertGroupKey.From([("@Service", Value("api")), ("Region", Value("eu"))]);
        var reordered = AlertGroupKey.From([("Region", Value("eu")), ("@Service", Value("api"))]);
        Assert.Equal(key.Id, reordered.Id);
        Assert.Equal("Region = eu, @Service = api", reordered.Name);
        Assert.NotEqual(key.Id, AlertGroupKey.From([("@Service", Value("eu")), ("Region", Value("api"))]).Id);

        // NUL, which some stores refuse in text, is written out in the name; the values keep it (JSON-escaped).
        var nul = AlertGroupKey.From([("@Service", Value("a\0b\tc"))]);
        Assert.Equal(@"@Service = a\u0000b\tc", nul.Name);
        Assert.Equal("""{"@Service":"a\u0000b\tc"}""", nul.Values);
        Assert.Equal("a\0b\tc", JsonElement.Parse(nul.Values).GetProperty("@Service").GetString());

        // A long value is cut before a surrogate pair rather than between its halves, and a link leaves it out.
        var text = new string('x', AlertGroupKey.MaxDisplayLength - 2) + "😀 and more";
        var group = AlertGroupKey.From([("Detail", Value(text)), ("@Service", Value("api"))]);
        Assert.Equal($"Detail = {new string('x', AlertGroupKey.MaxDisplayLength - 2)}…, @Service = api", group.Name);
        Assert.Equal(["Detail"], group.Shortened);
        Assert.True(group.IsShortened("Detail"));
        Assert.False(group.IsShortened("@Service"));
        var link = AlertMessage.EventsLink("https://logs.example.com", "select count(*) where @Level = 'Error' group by Detail, @Service", T0, T0, group: group)!;
        Assert.Contains(Uri.EscapeDataString("(@Level = 'Error') and @Service = 'api'") + "&", link);

        // A value that only looks shortened (as long as one, ending in …) is whole, and the link narrows by it.
        var ellipsis = new string('x', AlertGroupKey.MaxDisplayLength - 1) + "…";
        var whole = AlertGroupKey.From([("Detail", Value(ellipsis))]);
        Assert.Empty(whole.Shortened);
        Assert.Equal(ellipsis, JsonElement.Parse(whole.Values).GetProperty("Detail").GetString());
        Assert.Contains(
            Uri.EscapeDataString($"Detail = '{ellipsis}'"),
            AlertMessage.EventsLink("https://logs.example.com", "select count(*) group by Detail", T0, T0, group: whole));

        // A non-text value too long to keep is shortened to text, and said so.
        var number = AlertGroupKey.From([("Big", JsonElement.Parse(new string('9', 300)))]);
        Assert.Equal(["Big"], number.Shortened);

        // Key names too long to keep at all: {} (the keys are unknown), nothing marked shortened.
        var unnamed = AlertGroupKey.From([(new string('k', TellTail.Data.Alerts.AlertGroupState.MaxValuesLength), Value("api"))]);
        Assert.Equal(("{}", 0), (unnamed.Values, unnamed.Shortened.Count));
    }

    [Theory]
    [InlineData("select count(*) group by Status", ">", new double[] { 5, 4 })]
    [InlineData("select max(Elapsed) group by Status", ">", new double[] { 3, 4 })]
    [InlineData("select avg(Elapsed) group by Status", "<", new double[] { 2, 4 })]
    [InlineData("select count(distinct Region) group by Status", ">", new double[] { 5, 4 })]
    [InlineData("select count(distinct Region) group by Status", "<", new double[] { 3, 4 })]
    public async Task Rows_that_are_the_same_group_are_one(string query, string op, double[] values)
    {
        // JSON 500 and 500.0, grouped apart by the store, read the same: one group.
        var columns = new[] { new ResultColumn("Status", ColumnType.Json, ColumnKind.Group), new ResultColumn("value", ColumnType.Number, ColumnKind.Aggregate) };
        object?[][] rows = [[JsonElement.Parse("500"), 3.0], [JsonElement.Parse("600"), 4.0], [JsonSerializer.SerializeToElement(500.0), 2.0]];
        var store = new StubEvents(new AggregateResult(columns, rows, Truncated: false));
        var parsed = AlertQuery.Parse(query);
        var result = await AlertEvaluator.GroupsAsync(
            store, parsed, op == ">" ? TellTail.Data.Alerts.AlertOperator.GreaterThan : TellTail.Data.Alerts.AlertOperator.LessThan, 10, T0, T0, T0, Ct);
        Assert.Equal(["Status = 500", "Status = 600"], result.Groups.Select(g => g.Key.Name).Order(StringComparer.Ordinal));
        Assert.Equal(values, result.Groups.OrderBy(g => g.Key.Name, StringComparer.Ordinal).Select(g => g.Value!.Value));
        Assert.Equal(
            op == ">" ? result.Groups.Select(g => g.Value).OrderDescending() : result.Groups.Select(g => g.Value).Order(),
            result.Groups.Select(g => g.Value));
    }

    private sealed class StubEvents(AggregateResult result) : IEventQuery
    {
        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            Task.FromResult(result);

        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task An_ungrouped_firing_never_sent_is_recorded_resolved_when_the_rule_is_grouped()
    {
        var id = await Create(Rule(query: "@Level = 'Error'", channels: []));
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(channels: []), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);

        Assert.Equal(
            [("fired", "none", 4.0, "@Service = api"), ("resolved", "none", null, null), ("fired", "none", 4.0, null)],
            await History(id));
    }

    [Theory]
    [InlineData(PerService, "@Service = api")]
    [InlineData("@Level = 'Error' and @Service = 'api'", "-")]
    public async Task A_group_that_resolves_and_comes_back_within_its_suppression_fires_suppressed_as_an_ungrouped_rule_does(string query, string name)
    {
        var id = await Create(Rule(query, suppressFor: "5m"));
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);

        // Quiet: resolved (a group is kept, being within its suppression). Back within 5 minutes of the firing: fires,
        // suppressed, rather than notifying afresh every time it flaps.
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        if (name != "-")
        {
            Assert.Equal("ok", (await Groups(id))[name].GetProperty("status").GetString());
        }

        await Errors("api", 4, T0.AddMinutes(3));
        await Runner.EvaluateAsync(id, T0.AddMinutes(3).AddSeconds(10), Ct);
        Assert.Equal([$"firing {name}", $"resolved {name}"], Deliveries());
        Assert.Equal(("fired", "suppressed"), (await History(id)).Select(h => (h.Kind, h.Delivery)).First());

        // Still firing once the suppression has passed: its firing goes out (not as a reminder).
        await Errors("api", 4, T0.AddMinutes(5));
        await Runner.EvaluateAsync(id, T0.AddMinutes(5).AddSeconds(10), Ct);
        Assert.Equal([$"firing {name}", $"resolved {name}", $"firing {name}"], Deliveries());
        Assert.False(_receiver.Deliveries.Last().Json.GetProperty("reminder").GetBoolean());

        // Resolved again, and quiet past its suppression (a group is dropped then): back, it notifies at once.
        await Runner.EvaluateAsync(id, T0.AddMinutes(7), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(11), Ct);
        if (name != "-")
        {
            Assert.Empty(await Groups(id));
        }

        await Errors("api", 4, T0.AddMinutes(12));
        await Runner.EvaluateAsync(id, T0.AddMinutes(12).AddSeconds(10), Ct);
        Assert.Equal([$"firing {name}", $"resolved {name}", $"firing {name}", $"resolved {name}", $"firing {name}"], Deliveries());
    }

    [Fact]
    public async Task A_muted_group_firing_on_no_events_is_removed_once_missing_for_its_expiry()
    {
        var id = await Create(Rule(op: "<", threshold: 1, suppressFor: "0s"));
        await Errors("api", 1, T0.AddSeconds(-10));
        await Errors("web", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal(["firing @Service = api", "firing @Service = web"], Deliveries().Order(StringComparer.Ordinal));
        var api = (await Groups(id))["@Service = api"].GetProperty("id").GetString();
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{api}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();

        // Missing for a day since last seen: the muted one is removed (no resolve: it is muted), the other fires on.
        await Runner.EvaluateAsync(id, T0.AddDays(1).AddMinutes(-1), Ct);
        Assert.Equal(2, (await Groups(id)).Count);
        await Runner.EvaluateAsync(id, T0.AddDays(1), Ct);
        Assert.Equal(["@Service = web"], (await Groups(id)).Keys);
        Assert.Equal(2, _receiver.Deliveries.Count);
        Assert.Equal(("removed", "muted", "@Service = api"), (await History(id, api)).Select(h => (h.Kind, h.Delivery, h.Group)).First());
        Assert.Equal((1, 1, false), Brief(await State(id)));
    }

    [Fact]
    public async Task An_editor_removes_a_group_without_a_resolve_and_it_comes_back_afresh()
    {
        var id = await Create(Rule(op: "<", threshold: 1, suppressFor: "0s"));
        await Errors("api", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        var api = (await Groups(id))["@Service = api"].GetProperty("id").GetString();
        Assert.Equal("firing", (await State(id)).GetProperty("status").GetString());

        // Editors only; an unknown rule or group 404s.
        var viewer = _server.CreateAuthenticatedClient(TellTail.Data.Users.Role.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/alerts/{id}/groups/{api}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/alerts/{id}/groups/{new string('0', 32)}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/alerts/{id + 1000}/groups/{api}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/alerts/{id}/groups/{api}", Ct)).StatusCode);

        // Gone and recorded, the rule OK; no resolve is sent, and while missing it isn't evaluated again.
        Assert.Empty(await Groups(id));
        var state = await State(id);
        Assert.Equal(("ok", (0, 0, false)), (state.GetProperty("status").GetString(), Brief(state)));
        Assert.Equal(("removed", "none", "@Service = api"), (await History(id)).Select(h => (h.Kind, h.Delivery, h.Group)).First());
        await Runner.EvaluateAsync(id, T0.AddMinutes(3), Ct);
        Assert.Empty(await Groups(id));
        Assert.Equal(["firing @Service = api"], Deliveries());

        // Its events back: a new group.
        await Errors("api", 1, T0.AddMinutes(4));
        await Runner.EvaluateAsync(id, T0.AddMinutes(4).AddSeconds(10), Ct);
        Assert.Equal("ok", (await Groups(id))["@Service = api"].GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_channel_that_rejects_one_groups_notification_still_gets_the_others()
    {
        var picky = await AlertTests.CreateChannel(_client, "Picky", "webhook", _receiver.Url + "/picky");
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(
            d.Path == "/picky" && d.Json.GetProperty("group").GetProperty("name").GetString() == "@Service = a" ? HttpStatusCode.BadRequest : null);
        var id = await Create(Rule(threshold: 0, channels: [_hook, picky]));
        foreach (var (service, count) in new[] { ("a", 3), ("b", 2), ("c", 1) })
        {
            await Errors(service, count, T0.AddSeconds(-10));
        }

        // a, first (furthest past the threshold), is rejected at once (a 4xx isn't retried): b and c still go to Picky.
        await Runner.EvaluateAsync(id, T0, Ct);
        string[] PickyGot() => [.. _receiver.Deliveries.Where(d => d.Path == "/picky").Select(d => d.Json.GetProperty("group").GetProperty("name").GetString()!)];
        Assert.Equal(["@Service = a", "@Service = b", "@Service = c"], PickyGot());
        Assert.Equal(3, _receiver.Deliveries.Count(d => d.Path == "/hook"));
        var history = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray().ToList();
        Assert.StartsWith("Picky: HTTP 400", history.Single(h => h.GetProperty("groupName").GetString() == "@Service = a").GetProperty("detail").GetString());
        Assert.DoesNotContain(history, h => h.GetProperty("detail").GetString()?.Contains(AlertEvaluator.SkippedError, StringComparison.Ordinal) == true);

        // b and c got through after a was rejected: the rule still shows Picky's error (a fails every evaluation).
        Assert.StartsWith("Picky: HTTP 400", (await State(id)).GetProperty("notificationError").GetString());

        // Next evaluation: only a's firing is still due for Picky; b and c aren't sent again.
        await Runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(["@Service = a", "@Service = b", "@Service = c", "@Service = a"], PickyGot());
    }

    [Fact]
    public async Task A_resolve_to_a_channel_that_failed_for_another_group_is_tried_once_rather_than_skipped()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [_hook, down]));
        await Errors("a", 1, T0.AddSeconds(-10));
        await Errors("b", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        int Sent(string path) => _receiver.Deliveries.Count(d => d.Path == path);
        Assert.Equal((2, 2), (Sent("/down"), Sent("/hook")));

        // Down goes down as a and b resolve and c fires: a's resolve is tried 3 times (it fails slowly), b's once (a
        // resolve isn't sent again later, so it isn't skipped), and c's firing is skipped (it stays due).
        failing = true;
        await Errors("c", 1, T0.AddMinutes(2).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal((2 + 3 + 1, 2 + 3), (Sent("/down"), Sent("/hook")));
        Assert.Equal(
            ["@Service = a", "@Service = a", "@Service = a", "@Service = b"],
            _receiver.Deliveries.Where(d => d.Path == "/down" && d.Json.GetProperty("status").GetString() == "resolved")
                .Select(d => d.Json.GetProperty("group").GetProperty("name").GetString()));
        var c = (await History(id)).First(h => h.Group == "@Service = c");
        Assert.Equal(("fired", "sent"), (c.Kind, c.Delivery));
    }

    [Fact]
    public async Task A_group_whose_key_names_were_too_long_to_keep_is_not_taken_for_one_of_other_keys()
    {
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: []));
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
            db.AlertGroups.Add(new AlertGroupState
            {
                RuleId = id,
                Id = new string('f', 32),
                Name = "long…",
                Values = "{}",
                Status = AlertStatus.Firing,
                FiringSince = T0,
                LastSeenAt = T0,
            });
            await db.SaveChangesAsync(Ct);
        }

        // Capped (4 services, 3 evaluated) with the last one evaluated past the threshold: a missing group's value is
        // unknown, so it stays firing. Its keys unknown ({}), it isn't resolved as if the query's keys had changed.
        foreach (var service in new[] { "a", "b", "c", "d" })
        {
            await Errors(service, 1, T0.AddMinutes(1));
        }

        await Runner.EvaluateAsync(id, T0.AddMinutes(1).AddSeconds(10), Ct);
        Assert.Equal("firing", (await Groups(id))["long…"].GetProperty("status").GetString());
        Assert.DoesNotContain(await History(id), h => h.Group == "long…");
    }

    [Fact]
    public async Task Resolves_to_a_hanging_channel_cost_one_groups_retries_and_one_more_attempt_and_stay_due()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string>(AlertTests.Settings())
        {
            ["Alerts:MaxGroupsPerRule"] = "10",
            ["Alerts:Webhook:Timeout"] = "00:00:00.200",
        });
        var client = server.CreateAuthenticatedClient();
        var hang = await AlertTests.CreateChannel(client, "Hangs", "webhook", _receiver.Url + "/hang");
        var hanging = true;
        _receiver.OnDelivery = async d =>
        {
            if (hanging)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            }

            return null;
        };
        var created = await client.PostAsJsonAsync("/api/alerts", Rule(threshold: 0, suppressFor: "0s", channels: [hang]), Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        // 20 firing groups (as many as the rule keeps) that got their firing on the channel.
        using (var scope = server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
            var revision = (await db.AlertRules.Include(r => r.ChannelStates).SingleAsync(r => r.Id == id, Ct)).ChannelStates.Single().Revision;
            foreach (var n in Enumerable.Range(0, 20))
            {
                var key = AlertGroupKey.From([("@Service", JsonSerializer.SerializeToElement($"s{n:00}"))]);
                db.AlertGroups.Add(new AlertGroupState
                {
                    RuleId = id,
                    Id = key.Id,
                    Name = key.Name,
                    Values = key.Values,
                    Status = AlertStatus.Firing,
                    FiringSince = T0.AddMinutes(-5),
                    FiringNotified = true,
                    LastSeenAt = T0.AddMinutes(-1),
                    Channels = [new AlertGroupChannel { ChannelId = hang, Revision = revision, FiringNotified = true, LastNotifiedAt = T0.AddMinutes(-5) }],
                });
            }

            await db.SaveChangesAsync(Ct);
        }

        // No events: all 20 resolve. The first resolve times out 3 times, the second once; the rest aren't tried.
        var runner = server.Services.GetRequiredService<AlertRunner>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await runner.EvaluateAsync(id, T0, Ct);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString());
        Assert.Equal(3 + 1, _receiver.Deliveries.Count);
        var history = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray().ToList();
        Assert.Equal(20, history.Count(h => h.GetProperty("kind").GetString() == "resolved" && h.GetProperty("delivery").GetString() == "failed"));
        Assert.Equal(18, history.Count(h => h.GetProperty("detail").GetString()?.Contains(AlertEvaluator.SkippedError, StringComparison.Ordinal) == true));

        // Each resolve stays due (the groups are kept, OK). Still hanging on the next evaluation, they are sent again the
        // same way, and only the two tried are recorded: the 18 skipped add nothing.
        var groups = await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/groups", Ct);
        Assert.Equal(20, groups.EnumerateArray().Count(g => g.GetProperty("status").GetString() == "ok"));
        await runner.EvaluateAsync(id, T0.AddSeconds(5), Ct);
        Assert.Equal(2 * (3 + 1), _receiver.Deliveries.Count);
        var again = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray().ToList();
        Assert.Equal(history.Count + 2, again.Count);
        Assert.Equal(18, again.Count(h => h.GetProperty("detail").GetString()?.Contains(AlertEvaluator.SkippedError, StringComparison.Ordinal) == true));

        // They go out once the channel answers, saying when the firing started; then the groups go.
        hanging = false;
        await runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(8 + 20, _receiver.Deliveries.Count);
        Assert.All(_receiver.Deliveries.Skip(8), d => Assert.Equal("resolved", d.Json.GetProperty("status").GetString()));
        Assert.All(_receiver.Deliveries.Skip(8), d => Assert.Equal(T0.AddMinutes(-5), d.Json.GetProperty("firingSince").GetDateTimeOffset()));
        Assert.Equal(20, _receiver.Deliveries.Skip(8).Select(d => d.Json.GetProperty("group").GetProperty("name").GetString()).Distinct().Count());
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/groups", Ct)).EnumerateArray());
        await runner.EvaluateAsync(id, T0.AddSeconds(20), Ct);
        Assert.Equal(28, _receiver.Deliveries.Count);
    }

    [Fact]
    public async Task A_channel_still_due_a_resolve_and_within_its_suppression_when_the_group_fires_again_gets_the_next_resolve()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(suppressFor: "15m", channels: [_hook, down]));
        string[] DownGot() => [.. _receiver.Deliveries.Where(d => d.Path == "/down").Select(d => d.Json.GetProperty("status").GetString()!)];

        // Fires to both, then resolves while Down fails (3 attempts): its resolve stays due.
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddMinutes(5), Ct);
        Assert.Equal(["firing", "resolved", "resolved", "resolved"], DownGot());

        // Fires again within both channels' suppression: nothing is sent (Down still shows the first firing). Once it
        // clears, Down gets the resolve, rather than showing the first firing for good.
        failing = false;
        await Errors("api", 4, T0.AddMinutes(10).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(10), Ct);
        Assert.Equal(["firing", "resolved", "resolved", "resolved"], DownGot());
        Assert.Equal(("fired", "suppressed"), (await History(id)).Select(h => (h.Kind, h.Delivery)).First());
        await Runner.EvaluateAsync(id, T0.AddMinutes(20), Ct);
        Assert.Equal(["firing", "resolved", "resolved", "resolved", "resolved"], DownGot());
        Assert.Equal(("resolved", "sent"), (await History(id)).Select(h => (h.Kind, h.Delivery)).First());
        Assert.Equal(["firing @Service = api", "resolved @Service = api"], [.. _receiver.Deliveries.Where(d => d.Path == "/hook").Select(d => $"{d.Json.GetProperty("status").GetString()} {d.Json.GetProperty("group").GetProperty("name").GetString()}")]);
    }

    [Fact]
    public async Task Resolves_sent_again_are_recorded_only_when_tried_and_given_up_and_recorded_on_a_mute()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [down]));
        foreach (var service in new[] { "a", "b", "c" })
        {
            await Errors(service, 1, T0.AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal(3, _receiver.Deliveries.Count);

        // All three resolve while Down fails: a's resolve is tried 3 times, b's once, c's skipped; each resolve is
        // recorded. Sent again on each evaluation the same way, only the two tried are recorded.
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        Assert.Equal((3 + 4, 3 + 3), (_receiver.Deliveries.Count, (await History(id)).Count));
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(3), Ct);
        Assert.Equal((3 + 3 * 4, 6 + 2 * 2), (_receiver.Deliveries.Count, (await History(id)).Count));

        // Muting a gives its resolve up, recorded so; the others' go out once Down answers, saying when the firing started.
        var a = (await Groups(id))["@Service = a"].GetProperty("id").GetString();
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{a}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();
        failing = false;
        await Runner.EvaluateAsync(id, T0.AddMinutes(4), Ct);
        var resent = _receiver.Deliveries.Skip(15).ToList();
        Assert.Equal(["@Service = b", "@Service = c"], resent.Select(d => d.Json.GetProperty("group").GetProperty("name").GetString()));
        Assert.All(resent, d => Assert.Equal(("resolved", T0), (d.Json.GetProperty("status").GetString(), d.Json.GetProperty("firingSince").GetDateTimeOffset())));
        var muted = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history?group={a}", Ct)).EnumerateArray().First();
        Assert.Equal(("resolved", "muted", $"{AlertEvaluator.MutedResolveDetail} Down."), (muted.GetProperty("kind").GetString(), muted.GetProperty("delivery").GetString(), muted.GetProperty("detail").GetString()));
        await Runner.EvaluateAsync(id, T0.AddMinutes(5), Ct);
        Assert.Equal(17, _receiver.Deliveries.Count);
    }

    /// <summary>The rule's history entries (newest first) as kind, delivery and detail, for one group (by name) or all.</summary>
    private async Task<List<(string Kind, string Delivery, string? Detail)>> Details(int id, string? group = null) =>
        [.. (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray()
            .Where(h => group is null || h.GetProperty("groupName").GetString() == group)
            .Select(h => (h.GetProperty("kind").GetString()!, h.GetProperty("delivery").GetString()!, h.GetProperty("detail").GetString()))];

    /// <summary>What <paramref name="path"/> got, as <c>status reminder firingSince</c>.</summary>
    private string[] Got(string path) =>
    [
        .. _receiver.Deliveries.Where(d => d.Path == path).Select(d =>
            $"{d.Json.GetProperty("status").GetString()} {(d.Json.TryGetProperty("reminder", out var r) && r.GetBoolean() ? "reminder" : "-")} {d.Json.GetProperty("firingSince").GetDateTimeOffset():HH:mm}"),
    ];

    [Fact]
    public async Task A_resolve_still_due_to_a_channel_that_stays_down_is_given_up_once_the_group_expiry_passes()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(channels: [_hook, down]));
        int DownGot() => _receiver.Deliveries.Count(d => d.Path == "/down");

        // Fires to both, then resolves (still in the results, below the threshold) while Down fails: its resolve stays
        // due, and is sent again on each evaluation while the group stays OK.
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        failing = true;
        await Errors("api", 1, T0.AddMinutes(5).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(5), Ct);
        await Errors("api", 1, T0.AddHours(1).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddHours(1), Ct);
        Assert.Equal(1 + 3 + 3, DownGot());

        // A day after Down's firing notification, but not yet a day after its resolve became due: sent again.
        await Errors("api", 1, T0.AddDays(1).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddDays(1), Ct);
        Assert.Equal(1 + 3 + 3 + 3, DownGot());

        // A day after the resolve became due (the group expiry for a 10s interval), it is given up and recorded once;
        // Down isn't tried again.
        var expired = T0.AddMinutes(5).AddDays(1);
        await Errors("api", 1, expired.AddSeconds(-10));
        await Runner.EvaluateAsync(id, expired, Ct);
        Assert.Equal(1 + 3 + 3 + 3, DownGot());
        Assert.Equal(("resolved", "failed", $"{AlertEvaluator.GivenUpResolveDetail} 1d: the resolve still due is not sent to Down."), (await Details(id, "@Service = api"))[0]);
        var count = (await Details(id)).Count;
        await Errors("api", 1, expired.AddMinutes(1).AddSeconds(-10));
        await Runner.EvaluateAsync(id, expired.AddMinutes(1), Ct);
        Assert.Equal((1 + 3 + 3 + 3, count), (DownGot(), (await Details(id)).Count));
        Assert.Equal("ok", (await Groups(id))["@Service = api"].GetProperty("status").GetString());
        Assert.Equal(["firing - 12:00", "resolved - 12:00"], Got("/hook"));
    }

    [Fact]
    public async Task A_group_that_resolves_by_going_missing_is_kept_until_its_resolve_still_due_is_given_up_and_recorded()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(suppressFor: "0s", channels: [_hook, down]));
        int DownGot() => _receiver.Deliveries.Count(d => d.Path == "/down");

        // Fires to both at 12:00 (last in the results), then resolves at 12:01 by going missing while Down fails.
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        Assert.Equal(1 + 3, DownGot());

        // A day after it was last in the results, but not yet after its resolve became due: sent again, and kept.
        await Runner.EvaluateAsync(id, T0.AddDays(1), Ct);
        Assert.Equal(1 + 3 + 3, DownGot());
        Assert.Equal("ok", (await Groups(id))["@Service = api"].GetProperty("status").GetString());

        // A day after the resolve became due: given up and recorded once, then the group is dropped.
        var expired = T0.AddMinutes(1).AddDays(1);
        await Runner.EvaluateAsync(id, expired, Ct);
        Assert.Equal(1 + 3 + 3, DownGot());
        Assert.Equal(("resolved", "failed", $"{AlertEvaluator.GivenUpResolveDetail} 1d: the resolve still due is not sent to Down."), (await Details(id, "@Service = api"))[0]);
        Assert.Empty(await Groups(id));
        Assert.Single(await Details(id), d => d.Detail?.StartsWith(AlertEvaluator.GivenUpResolveDetail, StringComparison.Ordinal) == true);
        Assert.Equal(["firing - 12:00", "resolved - 12:00"], Got("/hook"));
    }

    [Fact]
    public async Task A_firing_group_left_out_by_the_cap_for_over_a_day_that_resolves_keeps_its_resolve_due_for_a_day()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [down]));
        string[] GotA() => [.. _receiver.Deliveries.Where(d => d.Json.GetProperty("group").GetProperty("name").GetString() == "@Service = a")
            .Select(d => d.Json.GetProperty("status").GetString()!)];

        // a fires at 12:00; an hour later four services further past the threshold cap it out, its value unknown, so it
        // stays firing.
        await Errors("a", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        foreach (var service in new[] { "b", "c", "d", "e" })
        {
            await Errors(service, 3, T0.AddHours(1).AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, T0.AddHours(1), Ct);
        Assert.Equal("firing", (await Groups(id))["@Service = a"].GetProperty("status").GetString());

        // Two days on, no events: no longer capped, a resolves (missing for two days) while Down fails. Its resolve stays
        // due, and is sent again, for a day.
        failing = true;
        var resolved = T0.AddDays(2);
        await Runner.EvaluateAsync(id, resolved, Ct);
        Assert.Equal(["firing", "resolved", "resolved", "resolved"], GotA());
        Assert.Equal("ok", (await Groups(id))["@Service = a"].GetProperty("status").GetString());
        failing = false;
        await Runner.EvaluateAsync(id, resolved.AddHours(1), Ct);
        Assert.Equal(["firing", "resolved", "resolved", "resolved", "resolved"], GotA());
        Assert.DoesNotContain(await Details(id), d => d.Detail?.StartsWith(AlertEvaluator.GivenUpResolveDetail, StringComparison.Ordinal) == true);
        Assert.Empty(await Groups(id));
    }

    [Fact]
    public async Task A_resolve_still_due_for_a_group_left_out_by_the_cap_is_given_up_and_recorded_when_the_group_is_dropped()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(d.Path == "/down" && d.Json.GetProperty("status").GetString() == "resolved" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [down]));

        // a fires at 12:00 and resolves at 12:01 (missing) while Down fails its resolve.
        await Errors("a", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        Assert.Equal("ok", (await Groups(id))["@Service = a"].GetProperty("status").GetString());

        // A day after the resolve became due, the results are capped with every group returned past the threshold: a's
        // value is unknown (not evaluated), but its resolve is given up and recorded as it is dropped.
        var expired = T0.AddMinutes(1).AddDays(1);
        foreach (var service in new[] { "b", "c", "d", "e" })
        {
            await Errors(service, 3, expired.AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, expired, Ct);
        Assert.DoesNotContain("@Service = a", (await Groups(id)).Keys);
        Assert.Equal(
            ("resolved", "failed", $"{AlertEvaluator.GivenUpResolveDetail} 1d: the resolve still due is not sent to Down."),
            Assert.Single(await Details(id, "@Service = a"), d => d.Detail?.StartsWith(AlertEvaluator.GivenUpResolveDetail, StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task A_resolve_still_due_for_a_muted_group_left_out_by_the_cap_is_recorded_as_muted_when_the_group_is_dropped()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(d.Path == "/down" && d.Json.GetProperty("status").GetString() == "resolved" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [down]));

        // a fires at 12:00 and resolves at 12:01 (missing) while Down fails its resolve.
        await Errors("a", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        Assert.Equal("ok", (await Groups(id))["@Service = a"].GetProperty("status").GetString());

        // Muted, then a day after the resolve became due the results are capped with every group returned past the
        // threshold: a isn't evaluated, and its resolve is given up as muted as it is dropped.
        var a = (await Groups(id))["@Service = a"].GetProperty("id").GetString();
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{a}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();
        var expired = T0.AddMinutes(1).AddDays(1);
        foreach (var service in new[] { "b", "c", "d", "e" })
        {
            await Errors(service, 3, expired.AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, expired, Ct);
        Assert.DoesNotContain("@Service = a", (await Groups(id)).Keys);
        var details = await Details(id, "@Service = a");
        Assert.Equal(
            ("resolved", "muted", $"{AlertEvaluator.MutedResolveDetail} Down."),
            Assert.Single(details, d => d.Detail?.StartsWith(AlertEvaluator.MutedResolveDetail, StringComparison.Ordinal) == true));
        Assert.DoesNotContain(details, d => d.Detail?.StartsWith(AlertEvaluator.GivenUpResolveDetail, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_resolve_still_due_for_a_group_dropped_to_make_room_is_given_up_and_recorded()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(d.Path == "/down" && d.Json.GetProperty("status").GetString() == "resolved" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [down]));

        // a fires at 12:00 and resolves at 12:01 (missing) while Down fails its resolve: kept, its resolve still due.
        await Errors("a", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);

        // Capped twice by services further past the threshold (MaxGroupsPerRule is 3, so a rule keeps 6): b, c and d
        // fire and then stay firing, left out by the cap; with a that makes 4, so f, g and h need one more place, and a,
        // the only OK group missing, is dropped to make room, its resolve given up and recorded so.
        foreach (var service in new[] { "b", "c", "d", "e" })
        {
            await Errors(service, service == "e" ? 1 : 4, T0.AddMinutes(2).AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal("ok", (await Groups(id))["@Service = a"].GetProperty("status").GetString());
        foreach (var service in new[] { "f", "g", "h", "i" })
        {
            await Errors(service, service == "i" ? 1 : 5, T0.AddMinutes(3).AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, T0.AddMinutes(3), Ct);
        Assert.Equal(
            ["b", "c", "d", "f", "g", "h"],
            (await Groups(id)).Keys.Select(k => k["@Service = ".Length..]).Order(StringComparer.Ordinal));
        Assert.Equal(
            ("resolved", "failed", $"{AlertEvaluator.DroppedResolveDetail} Down."),
            Assert.Single(await Details(id, "@Service = a"), d => d.Detail?.StartsWith(AlertEvaluator.DroppedResolveDetail, StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task A_resolve_that_fails_once_after_a_firing_of_over_a_day_without_reminders_is_sent_again()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(suppressFor: "0s", channels: [_hook, down]));

        // Notified once per firing (no reminders), the group fires for over a day: the channels' last firing notification
        // is a day old when it resolves (missing) while Down fails once.
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        await Errors("api", 4, T0.AddDays(1).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddDays(1), Ct);
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddDays(1).AddMinutes(1), Ct);
        failing = false;

        // Down answers again: the resolve, due for a minute, is sent again rather than given up.
        await Runner.EvaluateAsync(id, T0.AddDays(1).AddMinutes(2), Ct);
        Assert.Equal(["firing - 12:00", "resolved - 12:00", "resolved - 12:00", "resolved - 12:00", "resolved - 12:00"], Got("/down"));
        Assert.Equal(["firing - 12:00", "resolved - 12:00"], Got("/hook"));
        Assert.Equal(("resolved", "sent", null), (await Details(id, "@Service = api"))[0]);
        await Runner.EvaluateAsync(id, T0.AddDays(1).AddMinutes(3), Ct);
        Assert.Equal(5, Got("/down").Length);
    }

    [Fact]
    public async Task Resolves_skipped_for_a_channel_down_when_day_long_firings_resolve_are_sent_once_it_answers()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [down]));
        foreach (var service in new[] { "a", "b", "c" })
        {
            await Errors(service, 1, T0.AddSeconds(-10));
            await Errors(service, 1, T0.AddDays(1).AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, T0, Ct);
        await Runner.EvaluateAsync(id, T0.AddDays(1), Ct);
        Assert.Equal(3, _receiver.Deliveries.Count);

        // All three resolve while Down fails: a's resolve is tried 3 times, b's once, c's skipped untried. All three are
        // sent once Down answers, none given up.
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddDays(1).AddMinutes(1), Ct);
        Assert.Equal(3 + 4, _receiver.Deliveries.Count);
        failing = false;
        await Runner.EvaluateAsync(id, T0.AddDays(1).AddMinutes(2), Ct);
        var resent = _receiver.Deliveries.Skip(7).ToList();
        Assert.Equal(["@Service = a", "@Service = b", "@Service = c"], resent.Select(d => d.Json.GetProperty("group").GetProperty("name").GetString()).Order());
        Assert.All(resent, d => Assert.Equal(("resolved", T0), (d.Json.GetProperty("status").GetString(), d.Json.GetProperty("firingSince").GetDateTimeOffset())));
        Assert.DoesNotContain(await Details(id), d => d.Detail?.StartsWith(AlertEvaluator.GivenUpResolveDetail, StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task One_evaluation_gives_up_a_resolve_due_for_the_group_expiry_and_sends_again_one_due_since_later()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(suppressFor: "0s", channels: [_hook, down]));

        // Fires to both, then resolves while both fail: due to both since 12:05.
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        failing = true;
        await Errors("api", 1, T0.AddMinutes(5).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(5), Ct);

        // Hook's as stored before the time it became due was kept: taken as due from the next evaluation (13:00), not
        // given up at once.
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
            var group = await db.AlertGroups.SingleAsync(g => g.RuleId == id, Ct);
            Assert.All(group.Channels, c => Assert.Equal(T0.AddMinutes(5), c.ResolveDueSince));
            group.Channels = [.. group.Channels.Select(c => c.ChannelId == _hook ? c with { ResolveDueSince = null } : c)];
            await db.SaveChangesAsync(Ct);
        }

        await Errors("api", 1, T0.AddHours(1).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddHours(1), Ct);
        Assert.Equal(("resolved", "failed"), (await Details(id, "@Service = api")).Select(d => (d.Kind, d.Delivery)).First());

        // A day after 12:05, both answer: Down's resolve is given up, Hook's (due since 13:00) is sent.
        failing = false;
        var count = _receiver.Deliveries.Count;
        var expired = T0.AddMinutes(5).AddDays(1);
        await Errors("api", 1, expired.AddSeconds(-10));
        await Runner.EvaluateAsync(id, expired, Ct);
        Assert.Equal(["/hook"], _receiver.Deliveries.Skip(count).Select(d => d.Path));
        Assert.Equal(
            [("resolved", "sent", null), ("resolved", "failed", $"{AlertEvaluator.GivenUpResolveDetail} 1d: the resolve still due is not sent to Down.")],
            (await Details(id, "@Service = api")).Take(2));
    }

    [Fact]
    public async Task A_channel_still_showing_the_earlier_firing_is_reminded_of_it_once_the_suppression_passes_while_the_other_gets_the_firing()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(suppressFor: "15m", channels: [_hook, down]));

        // Fires to both (12:00), resolves while Down fails (its resolve stays due), and fires again at 12:10 within both
        // channels' suppression: nothing is sent, Down still shows the first firing.
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddMinutes(5), Ct);
        failing = false;
        await Errors("api", 4, T0.AddMinutes(10).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(10), Ct);

        // Still firing once the window passes: Down is reminded of the firing it shows (since 12:00), Hook gets this
        // firing (since 12:10) as a new one. Each resolve then says when the firing it got started.
        await Errors("api", 4, T0.AddMinutes(16).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(16), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(20), Ct);
        Assert.Equal(["firing - 12:00", "resolved - 12:00", "resolved - 12:00", "resolved - 12:00", "firing reminder 12:00", "resolved - 12:00"], Got("/down"));
        Assert.Equal(["firing - 12:00", "resolved - 12:00", "firing - 12:10", "resolved - 12:10"], Got("/hook"));
        Assert.Equal(
            [("resolved", "sent"), ("reminder", "sent"), ("fired", "sent"), ("fired", "suppressed")],
            (await History(id)).Take(4).Select(h => (h.Kind, h.Delivery)));
    }

    [Fact]
    public async Task An_ungrouped_rule_whose_resolve_failed_gets_a_fresh_firing_once_the_suppression_passes_as_before()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(query: "select count(*) where @Level = 'Error'", suppressFor: "15m", channels: [_hook, down]));

        // The same timeline as a group's: an ungrouped rule's failed resolve isn't kept, so the firing again within the
        // suppression starts afresh on both channels, and each gets it as a new firing once the window passes.
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddMinutes(5), Ct);
        failing = false;
        await Errors("api", 4, T0.AddMinutes(10).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(10), Ct);
        Assert.Equal(("fired", "suppressed"), (await History(id)).Select(h => (h.Kind, h.Delivery)).First());
        await Errors("api", 4, T0.AddMinutes(16).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(16), Ct);
        await Runner.EvaluateAsync(id, T0.AddMinutes(20), Ct);
        Assert.Equal(["firing - 12:00", "resolved - 12:00", "resolved - 12:00", "resolved - 12:00", "firing - 12:10", "resolved - 12:10"], Got("/down"));
        Assert.Equal(["firing - 12:00", "resolved - 12:00", "firing - 12:10", "resolved - 12:10"], Got("/hook"));
        Assert.All(_receiver.Deliveries, d => Assert.Equal(JsonValueKind.Null, d.Json.GetProperty("group").ValueKind));
    }

    [Fact]
    public async Task A_resolve_still_due_when_a_muted_group_fires_again_outside_its_suppression_is_recorded_given_up()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var failing = false;
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(failing && d.Path == "/down" ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(suppressFor: "0s", channels: [down]));
        await Errors("api", 4, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        failing = true;
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        failing = false;

        // Muted, it fires again before its resolve is sent again: the resolve is given up, recorded so.
        var group = (await Groups(id))["@Service = api"].GetProperty("id").GetString();
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{group}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();
        await Errors("api", 4, T0.AddMinutes(2).AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        var details = await Details(id);
        Assert.Contains(("resolved", "muted", $"{AlertEvaluator.MutedResolveDetail} Down."), details);
        Assert.Contains(("fired", "muted", null), details);
        Assert.Equal(1 + 3, _receiver.Deliveries.Count);
    }

    [Fact]
    public async Task A_resolve_sent_again_names_the_channels_skipped_for_it()
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        var (hookFails, downFails) = (false, false);
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(
            (d.Path == "/hook" && hookFails) || (d.Path == "/down" && downFails) ? HttpStatusCode.InternalServerError : null);
        var id = await Create(Rule(threshold: 0, suppressFor: "0s", channels: [_hook, down]));
        foreach (var service in new[] { "a", "b", "c" })
        {
            await Errors(service, 1, T0.AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, T0, Ct);

        // All three resolve while both channels fail: every resolve stays due on both.
        (hookFails, downFails) = (true, true);
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);

        // Hook answers again; Down fails a's resolve and b's, so is skipped for c's: c's entry says so.
        hookFails = false;
        await Runner.EvaluateAsync(id, T0.AddMinutes(2), Ct);
        Assert.Equal(("resolved", "sent", $"Down: {AlertEvaluator.SkippedError}"), (await Details(id, "@Service = c"))[0]);
        Assert.Equal(["a", "b", "c"], (await Groups(id)).Keys.Select(k => k[^1..]).Order());
    }

    [Fact]
    public async Task A_failed_sign_in_to_smtp_is_tried_once_per_evaluation_not_once_per_group()
    {
        await using var smtp = new SmtpReceiver { RejectSignIn = true };
        var settings = new Dictionary<string, string>(AlertTests.Settings()) { ["Alerts:MaxGroupsPerRule"] = "3" };
        foreach (var (key, value) in smtp.Settings())
        {
            settings[key] = value;
        }

        settings["Alerts:Email:UserName"] = "alerts";
        settings["Alerts:Email:Password"] = "expired";
        await using var server = TellTailFactory.With(settings);
        var client = server.CreateAuthenticatedClient();
        var mail = await AlertTests.CreateChannel(client, "Mail", "email", recipients: "ops@telltail.test");
        var created = await client.PostAsJsonAsync("/api/alerts", Rule(threshold: 0, channels: [mail]), Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        foreach (var service in new[] { "a", "b", "c" })
        {
            var events = new[] { new { timestamp = T0.AddSeconds(-10), level = "Error", message = "boom", service } };
            (await server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        }

        var runner = server.Services.GetRequiredService<AlertRunner>();
        await runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal(1, smtp.Connections);
        var history = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray().ToList();
        Assert.Equal(3, history.Count(h => h.GetProperty("kind").GetString() == "fired" && h.GetProperty("delivery").GetString() == "failed"));
        Assert.Equal(2, history.Count(h => h.GetProperty("detail").GetString()?.Contains(AlertEvaluator.SkippedError, StringComparison.Ordinal) == true));
        var state = (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.StartsWith("Mail: SMTP sign-in failed", state.GetProperty("notificationError").GetString());

        await runner.EvaluateAsync(id, T0.AddSeconds(10), Ct);
        Assert.Equal(2, smtp.Connections);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task A_channel_that_refuses_at_once_for_reasons_not_of_the_payload_is_skipped_for_the_other_groups(HttpStatusCode status)
    {
        var down = await AlertTests.CreateChannel(_client, "Down", "webhook", _receiver.Url + "/down");
        _receiver.OnDelivery = d => Task.FromResult<HttpStatusCode?>(d.Path == "/down" ? status : null);
        var id = await Create(Rule(threshold: 0, channels: [_hook, down]));
        foreach (var service in new[] { "a", "b", "c" })
        {
            await Errors(service, 2, T0.AddSeconds(-10));
        }

        // Not retried, and not tried for b and c either; Hook gets every group.
        await Runner.EvaluateAsync(id, T0, Ct);
        Assert.Equal((1, 3), (_receiver.Deliveries.Count(d => d.Path == "/down"), _receiver.Deliveries.Count(d => d.Path == "/hook")));
        var history = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray().ToList();
        Assert.Equal(2, history.Count(h => h.GetProperty("detail").GetString()?.Contains(AlertEvaluator.SkippedError, StringComparison.Ordinal) == true));
        Assert.StartsWith($"Down: HTTP {(int)status}", (await State(id)).GetProperty("notificationError").GetString());
    }

    [Fact]
    public async Task A_muted_firing_group_left_out_by_the_cap_keeps_its_mute_past_its_expiry()
    {
        var id = await Create(Rule(threshold: 0));
        await Errors("a", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        var a = (await Groups(id))["@Service = a"].GetProperty("id").GetString();
        (await _client.PutAsJsonAsync($"/api/alerts/{id}/groups/{a}/muted", new { muted = true }, Ct)).EnsureSuccessStatusCode();

        // Two days on, four services are further past the threshold than a: capped at 3, the last of them past the
        // threshold too, so a's value is unknown (it may still be firing). It stays, firing and muted.
        var later = T0.AddDays(2);
        await Errors("a", 1, later.AddSeconds(-10));
        foreach (var service in new[] { "b", "c", "d", "e" })
        {
            await Errors(service, 3, later.AddSeconds(-10));
        }

        await Runner.EvaluateAsync(id, later, Ct);
        var group = (await Groups(id))["@Service = a"];
        Assert.Equal(("firing", true), (group.GetProperty("status").GetString(), group.GetProperty("muted").GetBoolean()));
        Assert.DoesNotContain(await History(id, a), h => h.Kind == "removed");
        Assert.Single(_receiver.Deliveries, d => d.Json.GetProperty("group").GetProperty("name").GetString() == "@Service = a");
    }

    [Fact]
    public async Task A_group_removed_while_it_is_being_notified_stays_removed_and_the_rule_says_so()
    {
        var id = await Create(Rule(suppressFor: "0s"));
        await Errors("api", 1, T0.AddSeconds(-10));
        await Runner.EvaluateAsync(id, T0, Ct);
        var api = (await Groups(id))["@Service = api"].GetProperty("id").GetString();

        // It fires; while its notification is out (and failing), an Editor removes it: the retry stops, and the
        // evaluation's state for it doesn't bring it back.
        var removed = false;
        _receiver.OnDelivery = async d =>
        {
            if (!removed)
            {
                removed = true;
                Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/alerts/{id}/groups/{api}", Ct)).StatusCode);
            }

            return HttpStatusCode.InternalServerError;
        };
        await Errors("api", 5, T0.AddSeconds(50));
        await Runner.EvaluateAsync(id, T0.AddMinutes(1), Ct);
        Assert.Single(_receiver.Deliveries);
        Assert.Empty(await Groups(id));
        var state = await State(id);
        Assert.Equal(("ok", (0, 0, false)), (state.GetProperty("status").GetString(), Brief(state)));
        var history = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct);
        Assert.Contains("not retried: the group was removed", history.EnumerateArray().First(h => h.GetProperty("kind").GetString() == "fired").GetProperty("detail").GetString());
    }
}
