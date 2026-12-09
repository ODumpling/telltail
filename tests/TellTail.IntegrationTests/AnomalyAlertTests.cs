using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Data;
using TellTail.Data.Alerts;
using TellTail.Data.Computed;
using TellTail.Data.Users;

namespace TellTail.IntegrationTests;

/// <summary>
/// Anomaly rules end to end on three weeks of seasonal events: a busy afternoon one day a week (normal for that day,
/// though a threshold would fire on it) and quiet hours otherwise. The baseline is learned at the start of the day under
/// test, then the test is the clock: a spike fires, the weekly peak doesn't, the next hour resolves. Also grouped
/// rules, learning, the leader's refresh job, the chart and preview endpoints and validation.
/// </summary>
public sealed class AnomalyAlertTests : IAsyncLifetime
{
    // The day under test: three days ago, so its hours (and the day after) are all in the past.
    private static readonly DateTimeOffset Day = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(-3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(AlertTests.Settings());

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

    /// <summary>
    /// Events for the service <c>api</c> per hour: 40 (±2) on the afternoons (12:00–18:00) of the day of the week under
    /// test, 4 (±1) otherwise; <c>web</c> half as many.
    /// </summary>
    private static int ApiCount(DateTimeOffset hour)
    {
        var step = (int)((hour - Day).Ticks / TimeSpan.TicksPerHour);
        var n = Math.Abs(step) + 1000;
        return hour.DayOfWeek == Day.DayOfWeek && hour.Hour is >= 12 and < 18 ? 40 + n % 5 - 2 : 4 + n % 3 - 1;
    }

    /// <summary>Three weeks before the day under test to the end of the day after it.</summary>
    private async Task Seasonal()
    {
        var events = new List<object>();
        for (var hour = Day.AddDays(-21); hour < Day.AddDays(2); hour = hour.AddHours(1))
        {
            var api = ApiCount(hour);
            events.AddRange(Events("api", api, hour));
            events.AddRange(Events("web", Math.Max(1, api / 2), hour.AddMinutes(30)));
        }

        foreach (var chunk in events.Chunk(5000))
        {
            (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", chunk, Ct)).EnsureSuccessStatusCode();
        }
    }

    private async Task Spike(string service, int count, DateTimeOffset at) =>
        (await _server.CreateClient().PostAsJsonAsync("/api/ingest/json", Events(service, count, at), Ct)).EnsureSuccessStatusCode();

    private static IEnumerable<object> Events(string service, int count, DateTimeOffset at) =>
        Enumerable.Range(0, count).Select(i => (object)new { timestamp = at.AddSeconds(i * 5), level = "Information", message = $"request {i}", service });

    private object Rule(
        string query = "@Service = 'api'", string window = "1h", double sensitivity = 3, string direction = "both", string minHistory = "7d",
        double minDeviation = 0, int[]? signals = null) => new
        {
            title = "Unusual traffic",
            query,
            window,
            interval = "1m",
            suppressFor = "0s",
            channelIds = new[] { _hook },
            anomaly = new { sensitivity, direction, minHistory, minDeviation },
            signalIds = signals ?? [],
        };

    private async Task<int> Create(object rule)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", rule, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private async Task Learn(int id, DateTimeOffset at)
    {
        using var scope = _server.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(id, at, Ct));
    }

    private Task<JsonElement> Get(int id) => _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);

    /// <summary>Each delivery as <c>status group</c> (<c>-</c> for none).</summary>
    private string[] Deliveries() =>
    [
        .. _receiver.Deliveries.Select(d => $"{d.Json.GetProperty("status").GetString()} {(d.Json.GetProperty("group").ValueKind == JsonValueKind.Null ? "-" : d.Json.GetProperty("group").GetProperty("name").GetString())}"),
    ];

    private static JsonElement Point(JsonElement chart, DateTimeOffset start)
    {
        var points = chart.GetProperty("points");
        var times = points.GetProperty("times").EnumerateArray().Select(t => t.GetInt64()).ToList();
        var i = times.IndexOf(start.ToUnixTimeMilliseconds());
        Assert.True(i >= 0, $"No point at {start:O}");
        return JsonSerializer.SerializeToElement(new
        {
            value = points.GetProperty("values")[i],
            expected = points.GetProperty("expected")[i],
            upper = points.GetProperty("upper")[i],
            anomaly = points.GetProperty("anomalies")[i].GetBoolean(),
        });
    }

    /// <summary>
    /// An anomaly rule whose signals are edited past the size cap (#206): its baselines can't be learned (the refresh's
    /// error says why, on the rule) and its chart is the same 400 a search gets (<c>signals_too_large</c>).
    /// </summary>
    [Fact]
    public async Task A_rule_whose_signals_grew_past_the_size_cap_says_so_on_its_baselines_and_chart()
    {
        var signals = new List<Server.SignalEndpoints.SignalDto>();
        for (var n = 1; n <= 3; n++)
        {
            signals.Add(await SignalTests.CreateAsync(_client, $"Small {n}", "@Service = 'api'"));
        }

        var id = await Create(Rule(signals: [.. signals.Select(s => s.Id)]));

        var dense = SignalFilterTests.UpToTheLimit(_ => "a[*][?].b[*][?]=1", Data.Signals.Signal.MaxFilterLength);
        foreach (var signal in signals)
        {
            Assert.Equal(HttpStatusCode.OK, (await _client.PutAsJsonAsync($"/api/signals/{signal.Id}", new { title = signal.Title, filter = dense }, Ct)).StatusCode);
        }

        await Learn(id, Day);
        var baseline = (await Get(id)).GetProperty("anomaly").GetProperty("baseline");
        Assert.Equal("error", baseline.GetProperty("status").GetString());
        var error = baseline.GetProperty("error").GetString();
        Assert.StartsWith("The selected signals and the query are too large to run together: ", error, StringComparison.Ordinal);

        var chart = await _client.GetAsync($"/api/alerts/{id}/anomaly", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, chart.StatusCode);
        var problem = await chart.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(
            ("signals_too_large", "Signals and query too large", error),
            (problem.GetProperty("code").GetString(), problem.GetProperty("title").GetString(), problem.GetProperty("detail").GetString()));
    }

    [Fact]
    public async Task Fires_on_a_spike_not_on_the_weekly_peak_and_resolves()
    {
        await Seasonal();
        var id = await Create(Rule());
        await Learn(id, Day);
        var rule = await Get(id);
        Assert.Equal("ready", rule.GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());
        // 03:00–04:00 is usually quiet (about 4): 50 more requests are an anomaly.
        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));
        Assert.True(await Runner.EvaluateAsync(id, Day.AddHours(4), Ct));
        Assert.Equal(["firing -"], Deliveries());
        var firing = _receiver.Deliveries.Single().Json;
        var expected = firing.GetProperty("expected");
        Assert.InRange(expected.GetProperty("value").GetDouble(), 3, 5);
        Assert.InRange(expected.GetProperty("upper").GetDouble(), 8, 12);
        Assert.InRange(firing.GetProperty("value").GetDouble(), 52, 56);
        Assert.Equal("both", firing.GetProperty("rule").GetProperty("anomaly").GetProperty("direction").GetString());
        var state = (await Get(id)).GetProperty("state");
        Assert.InRange(state.GetProperty("lastExpected").GetDouble(), 3, 5);

        // Back to normal an hour later.
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -"], Deliveries());

        // The weekly peak (about 40 from 12:00) is what this day of the week usually has: no alert, though a
        // threshold of 20 would fire.
        foreach (var hour in new[] { 13, 15, 18 })
        {
            await Runner.EvaluateAsync(id, Day.AddHours(hour), Ct);
        }

        Assert.Equal(["firing -", "resolved -"], Deliveries());
        Assert.InRange((await Get(id)).GetProperty("state").GetProperty("lastExpected").GetDouble(), 36, 44);
    }

    [Fact]
    public async Task A_firing_rule_stays_firing_while_its_changed_query_is_learned_again()
    {
        await Seasonal();
        var id = await Create(Rule());
        await Learn(id, Day);
        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing -"], Deliveries());

        // A changed query has no baseline until it is learned again: nothing is judged meanwhile, so the rule doesn't
        // resolve (nor fire) for that alone.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "@Service = 'api' or @Service = 'none'"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing -"], Deliveries());
        Assert.Equal("firing", (await Get(id)).GetProperty("state").GetProperty("status").GetString());

        await Learn(id, Day.AddHours(5));
        await Runner.EvaluateAsync(id, Day.AddHours(6), Ct);
        Assert.Equal(["firing -", "resolved -"], Deliveries());
    }

    [Fact]
    public async Task A_firing_rule_resolves_after_a_day_without_a_baseline()
    {
        await Seasonal();
        var id = await Create(Rule());
        await Learn(id, Day);
        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing -"], Deliveries());

        // Its query changed and was never learned again (say every refresh timed out without saying so): it stays firing
        // only until it has had no baseline for a day (Alerts' group expiry), not for ever.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "@Service = 'api' or @Service = 'none'"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        await Runner.EvaluateAsync(id, Day.AddDays(1).AddHours(4), Ct);
        Assert.Equal(["firing -"], Deliveries());
        await Runner.EvaluateAsync(id, Day.AddDays(1).AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -"], Deliveries());
        var resolved = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray()
            .First(h => h.GetProperty("kind").GetString() == "resolved");
        Assert.Contains("No baseline to judge it by for 1d", resolved.GetProperty("detail").GetString());

        // Not a recovery: the resolve says so (webhook reason; the summary and other channels too, see ChannelTests).
        Assert.Contains("No baseline to judge it by for 1d", _receiver.Deliveries.Last().Json.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, _receiver.Deliveries.First().Json.GetProperty("reason").ValueKind);
    }

    [Fact]
    public async Task A_firing_group_resolves_when_learning_its_changed_rule_fails()
    {
        await Seasonal();
        var id = await Create(Rule(query: "select count(*) group by @Service"));
        await Learn(id, Day);
        await Spike("web", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing @Service = web"], Deliveries());

        // The window changed, and learning it failed (the baselines it has are for the old window): with no baseline that
        // may ever come, the group resolves now, saying why.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "select count(*) group by @Service", window: "30m"), Ct)).EnsureSuccessStatusCode();
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var rule = await db.AlertRules.Include(r => r.Signals).SingleAsync(r => r.Id == id, Ct);
            var basis = AnomalyBaselines.Basis(rule, await db.LoadComputedFieldsAsync(Ct));
            await db.AlertRules.Where(r => r.Id == id).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.BaselineError, "The query timed out.").SetProperty(r => r.BaselineBasis, basis).SetProperty(r => r.BaselineRefreshedAt, Day.AddHours(4)),
                Ct);
        }

        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing @Service = web", "resolved @Service = web"], Deliveries());
        var resolved = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray()
            .First(h => h.GetProperty("kind").GetString() == "resolved");
        Assert.Contains("learning it failed", resolved.GetProperty("detail").GetString());
        Assert.Contains("learning it failed", _receiver.Deliveries.Last().Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_resolve_because_the_baseline_learned_the_level_it_fired_on_says_so()
    {
        await Seasonal();
        var id = await Create(Rule());
        await Learn(id, Day);
        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing -"], Deliveries());

        // The level stays up, and a refresh after the firing started learned it as the series' new normal (as a level
        // shift held long enough does): the next evaluation resolves, but not as a recovery.
        await Spike("api", 50, Day.AddHours(4).AddMinutes(10));
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var baseline = await db.AlertBaselines.SingleAsync(b => b.RuleId == id, Ct);
            baseline.Slots = baseline.Slots with
            {
                Expected = [.. baseline.Slots.Expected.Select(_ => (double?)54)],
                Spread = [.. baseline.Slots.Spread.Select(_ => (double?)3)],
                ShiftedAt = Day.AddHours(3),
            };
            baseline.ComputedAt = Day.AddHours(4).AddMinutes(30);
            await db.SaveChangesAsync(Ct);
        }

        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -"], Deliveries());
        var resolved = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray()
            .First(h => h.GetProperty("kind").GetString() == "resolved");
        Assert.Contains("The baseline learned the new level as normal", resolved.GetProperty("detail").GetString());
        Assert.Contains("The baseline learned the new level as normal", _receiver.Deliveries.Last().Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_resolve_because_the_baseline_learned_a_stopped_count_says_so_and_one_with_traffic_doesnt()
    {
        await Seasonal();
        var id = await Create(Rule());
        await Learn(id, Day);
        static BaselineSlots Stopped(BaselineSlots s, DateTimeOffset at) =>
            s with { Expected = [.. s.Expected.Select(_ => (double?)4)], Spread = [.. s.Spread.Select(_ => (double?)3)], StoppedAt = at };

        // A refresh after the firing started learned an outage that began then as normal (as one that has gone on for nine
        // tenths of the lookback is; the slots here are made up, so the next window is within them), but the count has
        // traffic again (about 4 an hour) by the next evaluation: it started again since that refresh, so it resolves on
        // its own traffic, and it once said the baseline learned the outage.
        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing -"], Deliveries());
        await Slots(id, s => Stopped(s, Day.AddHours(3).AddMinutes(30)), computedAt: Day.AddHours(4).AddMinutes(30));
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -"], Deliveries());
        Assert.Null(await ResolveDetail(id));

        // Still at 0 (no events after the second day): the next evaluation resolves, but not as a recovery.
        var after = Day.AddDays(2);
        await Slots(id, s => s with { Expected = [.. s.Expected.Select(_ => (double?)400)], Spread = [.. s.Spread.Select(_ => (double?)1)], StoppedAt = null });
        await Runner.EvaluateAsync(id, after.AddHours(4), Ct);
        await Slots(id, s => Stopped(s, after.AddHours(3).AddMinutes(30)), computedAt: after.AddHours(4).AddMinutes(30));
        await Runner.EvaluateAsync(id, after.AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -", "firing -", "resolved -"], Deliveries());
        Assert.Contains("The baseline learned the outage as normal", await ResolveDetail(id));
        Assert.Contains("The baseline learned the outage as normal", _receiver.Deliveries.Last().Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_resolve_of_a_firing_that_started_long_after_the_count_stopped_says_so()
    {
        await Seasonal();
        var id = await Create(Rule());
        await Learn(id, Day);

        // No events after the second day: expecting 400 an hour, it fires.
        var after = Day.AddDays(2);
        await Slots(id, s => s with { Expected = [.. s.Expected.Select(_ => (double?)400)], Spread = [.. s.Spread.Select(_ => (double?)1)] });
        await Runner.EvaluateAsync(id, after.AddHours(4), Ct);
        Assert.Equal(["firing -"], Deliveries());

        // A refresh from before the firing started learned an outage that began 20 days before it as normal: the count
        // has been at 0 since, so the firing was on the outage (as when an outage is learned hour by hour on the day it is,
        // and a firing starts and resolves again then). It once had to start within a day of the stop to say so.
        await Slots(
            id,
            s => s with { Expected = [.. s.Expected.Select(_ => (double?)0)], Spread = [.. s.Spread.Select(_ => (double?)1)], StoppedAt = after.AddDays(-20) },
            computedAt: after.AddHours(3));
        await Runner.EvaluateAsync(id, after.AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -"], Deliveries());
        Assert.Contains("The baseline learned the outage as normal", await ResolveDetail(id));
        Assert.Contains("The baseline learned the outage as normal", _receiver.Deliveries.Last().Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_resolve_while_the_count_is_still_stopped_says_so_and_one_with_traffic_doesnt()
    {
        await Seasonal();
        var id = await Create(Rule());
        await Learn(id, Day);
        static BaselineSlots Expecting(BaselineSlots s, double expected, double spread) =>
            s with { Expected = [.. s.Expected.Select(_ => (double?)expected)], Spread = [.. s.Spread.Select(_ => (double?)spread)] };

        // Traffic back (about 4 an hour) where the hour's range (4 ± 9) takes in 0, with an outage at the last refresh:
        // a recovery, as far as anyone can tell, so nothing said.
        await Slots(id, s => Expecting(s, 400, 1));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        await Slots(id, s => Expecting(s, 4, 3) with { OutageSince = Day.AddHours(3) });
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -"], Deliveries());
        Assert.Null(await ResolveDetail(id));

        // Still none (no events after the second day): not a recovery, and the resolve says so.
        var after = Day.AddDays(2);
        await Slots(id, s => Expecting(s, 400, 1) with { OutageSince = null });
        await Runner.EvaluateAsync(id, after.AddHours(4), Ct);
        await Slots(id, s => Expecting(s, 4, 3) with { OutageSince = after });
        await Runner.EvaluateAsync(id, after.AddHours(5), Ct);
        Assert.Equal(["firing -", "resolved -", "firing -", "resolved -"], Deliveries());
        Assert.Contains("Not a recovery: the count has been at or near 0 since", await ResolveDetail(id));
        Assert.Contains("Not a recovery", _receiver.Deliveries.Last().Json.GetProperty("reason").GetString());
    }

    // Changes the rule's baseline's slots (as a refresh at `computedAt` would have learned them, if given).
    private async Task Slots(int id, Func<BaselineSlots, BaselineSlots> change, DateTimeOffset? computedAt = null)
    {
        using var scope = _server.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var baseline = await db.AlertBaselines.SingleAsync(b => b.RuleId == id, Ct);
        baseline.Slots = change(baseline.Slots);
        baseline.ComputedAt = computedAt ?? baseline.ComputedAt;
        await db.SaveChangesAsync(Ct);
    }

    // The detail of the rule's latest resolve.
    private async Task<string?> ResolveDetail(int id) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/history", Ct)).EnumerateArray()
            .First(h => h.GetProperty("kind").GetString() == "resolved").GetProperty("detail") is { ValueKind: JsonValueKind.String } detail
            ? detail.GetString()
            : null;

    [Fact]
    public async Task A_resolve_sent_again_after_a_failed_delivery_still_says_why()
    {
        await Seasonal();
        var id = await Create(Rule(query: "select count(*) group by @Service"));
        await Learn(id, Day);
        await Spike("web", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing @Service = web"], Deliveries());

        // The group resolves with no baseline (learning the edited rule failed), but the channel is down: the resolve stays
        // due, and when it is sent again on the next evaluation it gives the same reason (it was decided only once).
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "select count(*) group by @Service", window: "30m"), Ct)).EnsureSuccessStatusCode();
        using (var scope = _server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var rule = await db.AlertRules.Include(r => r.Signals).SingleAsync(r => r.Id == id, Ct);
            var basis = AnomalyBaselines.Basis(rule, await db.LoadComputedFieldsAsync(Ct));
            await db.AlertRules.Where(r => r.Id == id).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.BaselineError, "The query timed out.").SetProperty(r => r.BaselineBasis, basis).SetProperty(r => r.BaselineRefreshedAt, Day.AddHours(4)),
                Ct);
        }

        var down = true;
        _receiver.OnDelivery = _ => Task.FromResult<HttpStatusCode?>(down ? HttpStatusCode.ServiceUnavailable : null);
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        down = false;
        await Runner.EvaluateAsync(id, Day.AddHours(5).AddMinutes(1), Ct);
        var resolves = _receiver.Deliveries.Where(d => d.Json.GetProperty("status").GetString() == "resolved").ToList();
        Assert.NotEmpty(resolves);
        Assert.Contains("learning it failed", resolves.Last().Json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_refresh_that_failed_before_an_edit_doesnt_resolve_the_edited_rule()
    {
        await Seasonal();
        var id = await Create(Rule(query: "select count(*) group by @Service"));
        await Learn(id, Day);
        await Spike("web", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing @Service = web"], Deliveries());

        // The last refresh failed (its baselines kept), then the window changed: that error was for the rule before the
        // edit, so the group waits for the edited rule to be learned rather than resolving as if learning it had failed.
        using (var scope = _server.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertRules.Where(r => r.Id == id).ExecuteUpdateAsync(
                set => set.SetProperty(r => r.BaselineError, "The query timed out."), Ct);
        }

        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "select count(*) group by @Service", window: "30m"), Ct)).EnsureSuccessStatusCode();
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing @Service = web"], Deliveries());
        var baseline = (await Get(id)).GetProperty("anomaly").GetProperty("baseline");
        Assert.Equal(("pending", JsonValueKind.Null), (baseline.GetProperty("status").GetString(), baseline.GetProperty("error").ValueKind));
    }

    [Fact]
    public async Task Redefining_a_computed_field_the_query_uses_learns_it_again()
    {
        var field = await _client.PostAsJsonAsync("/api/computed-fields", new { name = "svc", kind = "expression", expression = "lower(@Service)" }, Ct);
        Assert.Equal(HttpStatusCode.Created, field.StatusCode);
        var fieldId = (await field.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        var id = await Create(Rule(query: "$svc = 'api'"));
        await Learn(id, Day);
        Assert.Equal("none", (await Get(id)).GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());

        (await _client.PutAsJsonAsync($"/api/computed-fields/{fieldId}", new { name = "svc", kind = "expression", expression = "upper(@Service)" }, Ct))
            .EnsureSuccessStatusCode();
        Assert.Equal("pending", (await Get(id)).GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());
        Assert.Equal(1, await _server.Services.GetRequiredService<AnomalyBaselineJob>().RefreshDueAsync(Ct));
        Assert.Equal("none", (await Get(id)).GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_same_peak_on_another_day_of_the_week_fires()
    {
        await Seasonal();
        var id = await Create(Rule(direction: "above"));
        await Learn(id, Day.AddDays(1));

        // The day after has no afternoon peak: 40 requests at 14:00 are unusual there.
        await Spike("api", 36, Day.AddDays(1).AddHours(14));
        await Runner.EvaluateAsync(id, Day.AddDays(1).AddHours(15), Ct);
        Assert.Equal(["firing -"], Deliveries());
    }

    [Fact]
    public async Task Direction_and_least_deviation_narrow_what_fires()
    {
        await Seasonal();
        var below = await Create(Rule(direction: "below"));
        var least = await Create(Rule(minDeviation: 100));
        await Learn(below, Day);
        await Learn(least, Day);

        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(below, Day.AddHours(4), Ct);
        await Runner.EvaluateAsync(least, Day.AddHours(4), Ct);
        Assert.Empty(Deliveries());
    }

    [Fact]
    public async Task Each_group_has_its_own_baseline()
    {
        await Seasonal();
        var id = await Create(Rule(query: "select count(*) group by @Service"));
        await Learn(id, Day);

        // Only web spikes: api is as usual.
        await Spike("web", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Equal(["firing @Service = web"], Deliveries());
        await Runner.EvaluateAsync(id, Day.AddHours(5), Ct);
        Assert.Equal(["firing @Service = web", "resolved @Service = web"], Deliveries());

        var groups = (await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/groups", Ct)).EnumerateArray()
            .ToDictionary(g => g.GetProperty("name").GetString()!);
        Assert.InRange(groups["@Service = api"].GetProperty("lastExpected").GetDouble(), 3, 5);
        Assert.InRange(groups["@Service = web"].GetProperty("lastExpected").GetDouble(), 1, 3);

        // The chart offers both groups; the web one shows the spike against its band.
        var chart = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/anomaly?days=7&group={groups["@Service = web"].GetProperty("id").GetString()}", Ct);
        Assert.Equal(["@Service = api", "@Service = web"], chart.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("name").GetString()));
        Assert.True(Point(chart, Day.AddHours(3)).GetProperty("anomaly").GetBoolean());
    }

    [Fact]
    public async Task A_baseline_with_too_little_history_learns_and_doesnt_fire()
    {
        await Seasonal();
        // The most a rule may ask for: a day less than the lookback (28d).
        var id = await Create(Rule(minHistory: "27d"));
        await Learn(id, Day);
        var baseline = (await Get(id)).GetProperty("anomaly").GetProperty("baseline");
        Assert.Equal("learning", baseline.GetProperty("status").GetString());
        Assert.Equal(Day.AddDays(-21).AddDays(27), baseline.GetProperty("readyAt").GetDateTimeOffset());

        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));
        await Runner.EvaluateAsync(id, Day.AddHours(4), Ct);
        Assert.Empty(Deliveries());

        var chart = await _client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/anomaly?days=7", Ct);
        Assert.Equal("learning", chart.GetProperty("status").GetString());
        Assert.False(Point(chart, Day.AddHours(3)).GetProperty("anomaly").GetBoolean());
    }

    [Fact]
    public async Task The_leader_job_learns_due_rules_and_relearns_changed_ones()
    {
        await Seasonal();
        var id = await Create(Rule());
        await _client.PostAsJsonAsync("/api/alerts", new
        {
            title = "Threshold",
            query = "@Service = 'api'",
            @operator = ">",
            threshold = 100,
            window = "5m",
            interval = "1m",
            suppressFor = "0s",
            channelIds = new[] { _hook },
        }, Ct);
        Assert.Equal("pending", (await Get(id)).GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());

        var job = _server.Services.GetRequiredService<AnomalyBaselineJob>();
        Assert.Equal(1, await job.RefreshDueAsync(Ct));
        var baseline = (await Get(id)).GetProperty("anomaly").GetProperty("baseline");
        Assert.Equal(("ready", 1), (baseline.GetProperty("status").GetString(), baseline.GetProperty("series").GetInt32()));

        // Learned within the refresh interval: not due.
        Assert.Equal(0, await job.RefreshDueAsync(Ct));

        // A changed query is relearned at once; until then its old baseline is never used.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", Rule(query: "select count(*) group by @Service"), Ct)).EnsureSuccessStatusCode();
        Assert.Equal("pending", (await Get(id)).GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());
        Assert.Equal(1, await job.RefreshDueAsync(Ct));
        Assert.Equal(2, (await Get(id)).GetProperty("anomaly").GetProperty("baseline").GetProperty("series").GetInt32());

        // Back to a threshold: the baselines go.
        (await _client.PutAsJsonAsync($"/api/alerts/{id}", new
        {
            title = "Unusual traffic",
            query = "@Service = 'api'",
            @operator = ">",
            threshold = 100,
            window = "5m",
            interval = "1m",
            suppressFor = "0s",
            channelIds = new[] { _hook },
        }, Ct)).EnsureSuccessStatusCode();
        using var scope = _server.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertBaselines.AnyAsync(b => b.RuleId == id, Ct));
        Assert.Equal(JsonValueKind.Null, (await Get(id)).GetProperty("anomaly").ValueKind);
        Assert.Equal(0, await job.RefreshDueAsync(Ct));
    }

    [Fact]
    public async Task A_refresh_that_times_out_keeps_its_baselines_and_the_next_rule_still_learns()
    {
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>(AlertTests.Settings()) { ["Alerts:Anomaly:RefreshTimeout"] = "00:00:01" }, StalledQueries.Register);
        var stalls = server.Services.GetRequiredService<StalledQueries>();
        stalls.Stalled = false;
        var events = Enumerable.Range(0, 7 * 24).SelectMany(h => Events("api", 4, Day.AddDays(-7).AddHours(h))).ToList();
        (await server.CreateClient().PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
        var client = server.CreateAuthenticatedClient();
        var ids = new List<int>();
        foreach (var query in new[] { "@Service = 'api'", "@Service = 'api' or @Service = 'web'" })
        {
            var response = await client.PostAsJsonAsync("/api/alerts", new { title = "Unusual traffic", query, window = "1h", interval = "1m", suppressFor = "0s", channelIds = Array.Empty<int>(), anomaly = new { sensitivity = 3, direction = "both", minHistory = "7d", minDeviation = 0 } }, Ct);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            ids.Add((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32());
        }

        async Task<bool> Refresh(int id, DateTimeOffset at)
        {
            using var scope = server.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<AnomalyBaselines>().RefreshAsync(id, at, Ct);
        }

        Assert.True(await Refresh(ids[0], Day));

        // The first rule's read stalls past the deadline: the refresh fails with that said, keeps what it learned before
        // and is done (refreshed now, so not picked again at once); the next rule then learns as usual.
        stalls.StallNext(1);
        Assert.True(await Refresh(ids[0], Day.AddHours(1)));
        Assert.True(await Refresh(ids[1], Day.AddHours(1)));
        Assert.Equal(1, stalls.Cancelled);

        using var check = server.Services.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var rules = await db.AlertRules.AsNoTracking().Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).ToListAsync(Ct);
        Assert.Equal(
            "Learning took longer than Alerts:Anomaly:RefreshTimeout (1s): the baselines learned before are kept.",
            rules[0].BaselineError);
        Assert.Equal([Day.AddHours(1), Day.AddHours(1)], rules.Select(r => r.BaselineRefreshedAt));
        Assert.Null(rules[1].BaselineError);
        var baselines = await db.AlertBaselines.AsNoTracking().Where(b => ids.Contains(b.RuleId)).ToListAsync(Ct);
        Assert.Equal(Day, Assert.Single(baselines, b => b.RuleId == ids[0]).ComputedAt);
        Assert.Equal(Day.AddHours(1), Assert.Single(baselines, b => b.RuleId == ids[1]).ComputedAt);
    }

    [Fact]
    public async Task Preview_learns_from_history_and_marks_what_would_fire()
    {
        await Seasonal();
        await Spike("api", 50, Day.AddHours(3).AddMinutes(10));

        var response = await _client.PostAsJsonAsync("/api/alerts/preview", new
        {
            query = "@Service = 'api'",
            window = "1h",
            anomaly = new { sensitivity = 3, direction = "above", minHistory = "7d" },
            days = 7,
        }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var chart = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("ready", chart.GetProperty("status").GetString());
        Assert.Equal(Day.AddDays(-21), chart.GetProperty("historyFrom").GetDateTimeOffset());

        var spike = Point(chart, Day.AddHours(3));
        Assert.True(spike.GetProperty("anomaly").GetBoolean());
        Assert.InRange(spike.GetProperty("expected").GetDouble(), 3, 5);
        var peak = Point(chart, Day.AddHours(14));
        Assert.False(peak.GetProperty("anomaly").GetBoolean());
        Assert.InRange(peak.GetProperty("expected").GetDouble(), 36, 44);
        Assert.Equal(0, Point(chart, Day.AddDays(2).AddHours(3)).GetProperty("value").GetDouble());

        // Nothing is saved, and only Editors may preview (only they can save the rule).
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/alerts/preview", new { query = "@Service = 'api'", window = "1h" }, Ct)).StatusCode);
        using var scope = _server.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().AlertBaselines.AnyAsync(Ct));
    }

    [Fact]
    public async Task Preview_with_no_history_says_so()
    {
        var chart = await (await _client.PostAsJsonAsync("/api/alerts/preview", new { query = "@Service = 'none'", window = "10m" }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("none", chart.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, chart.GetProperty("points").ValueKind);
    }

    [Theory]
    [InlineData("window", "2h", 3, "both", "7d")]
    [InlineData("sensitivity", "1h", 0.1, "both", "7d")]
    [InlineData("direction", "1h", 3, "sideways", "7d")]
    [InlineData("minHistory", "1h", 3, "both", "12h")]
    [InlineData("minHistory", "1h", 3, "both", "28d")]
    [InlineData("minHistory", "1h", 3, "both", "60d")]
    public async Task Invalid_anomaly_settings_are_rejected(string key, string window, double sensitivity, string direction, string minHistory)
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", Rule(window: window, sensitivity: sensitivity, direction: direction, minHistory: minHistory), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(key, out _), key);

        var preview = await _client.PostAsJsonAsync("/api/alerts/preview", new
        {
            query = "@Service = 'api'",
            window,
            anomaly = new { sensitivity, direction, minHistory },
        }, Ct);
        if (minHistory is not "60d" and not "28d")
        {
            Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
        }
    }

    [Fact]
    public async Task Error_group_rules_take_no_anomaly_condition()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/alerts",
            new { title = "New errors", kind = "errorGroups", interval = "1m", channelIds = new[] { _hook }, anomaly = new { sensitivity = 3 } },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("anomaly", out _));
    }

    [Fact]
    public async Task Threshold_rules_have_no_anomaly_chart()
    {
        var response = await _client.PostAsJsonAsync("/api/alerts", new
        {
            title = "Threshold",
            query = "@Service = 'api'",
            @operator = ">",
            threshold = 100,
            window = "5m",
            interval = "1m",
            suppressFor = "0s",
            channelIds = new[] { _hook },
        }, Ct);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync($"/api/alerts/{id}/anomaly", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/api/alerts/9999/anomaly", Ct)).StatusCode);
    }
}
