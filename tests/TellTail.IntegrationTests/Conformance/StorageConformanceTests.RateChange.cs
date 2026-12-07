using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/events/rate-change</c>: which property values' share changed between a spike and a baseline window.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private const string RateSpike = "from=2026-12-03T12:00:00Z&to=2026-12-03T13:00:00Z";

    // The baseline hour [11:00, 12:00): 8 api and 2 web requests, all handled. The spike hour [12:00, 13:00): the same 8
    // api requests and 12 failing web ones, with a gold customer and a Code only they have. RequestId differs on every
    // event, so it isn't compared. Two events outside both windows (13:00 is the spike's end, excluded).
    private Task<Dataset> RateChangeDatasetAsync()
    {
        var id = 0;
        string Handled(string service, string region, int minute, int hour) =>
            $$"""{ "timestamp": "2026-12-03T{{hour}}:{{minute:00}}:00Z", "service": "{{service}}", "messageTemplate": "Handled request", "message": "Handled request", "Region": "{{region}}", "Customer": { "Tier": "free" }, "RequestId": "r{{id++}}" }""";
        string Failed(int minute, int hour = 12) =>
            $$"""{ "timestamp": "2026-12-03T{{hour}}:{{minute:00}}:00Z", "service": "web", "level": "Error", "messageTemplate": "Upstream failed", "message": "Upstream failed", "Region": "us", "Customer": { "Tier": "gold" }, "Code": 503, "RequestId": "r{{id++}}" }""";

        var baseline = Enumerable.Range(0, 8).Select(i => Handled("api", "eu", i, 11)).Concat(Enumerable.Range(0, 2).Select(i => Handled("web", "us", 30 + i, 11)));
        var spikeApi = Enumerable.Range(0, 8).Select(i => Handled("api", "eu", i, 12));
        var spikeWeb = Enumerable.Range(0, 12).Select(i => Failed(10 + i));
        var outside = new[] { Failed(30, 10), Failed(0, 13) };
        return Backend.DatasetAsync("rate-change",
            "[" + string.Join(",", baseline.Concat(outside)) + "]",
            "[" + string.Join(",", spikeApi) + "]",
            "[" + string.Join(",", spikeWeb) + "]");
    }

    [Fact]
    public async Task Rate_change_ranks_values_by_the_change_in_their_share()
    {
        var data = await RateChangeDatasetAsync();

        var result = await RateChangeAsync(data, RateSpike);

        Assert.Equal("2026-12-03T11:00:00.0000000+00:00 2026-12-03T12:00:00.0000000+00:00", $"{Time(result, "baselineFrom")} {Time(result, "baselineTo")}");
        Assert.Equal((20, 10), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        // The four built-ins (always; none has an @Environment, so it has no rows), then Region, Customer.Tier and Code: not
        // RequestId (every value differs).
        Assert.Equal(7, result.GetProperty("properties").GetInt32());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        // All significant; largest change first, ties by events in the spike, then by name and value.
        Assert.Equal(
            [
                "@EventType=Upstream failed 12/0 +0.6", "@Level=Error 12/0 +0.6", "Code=503 12/0 +0.6", "Customer.Tier=gold 12/0 +0.6",
                "@EventType=Handled request 8/10 -0.6", "@Level=Information 8/10 -0.6", "Customer.Tier=free 8/10 -0.6",
                "@Service=web 12/2 +0.4", "Region=us 12/2 +0.4", "@Service=api 8/8 -0.4", "Region=eu 8/8 -0.4",
            ],
            Changes(result));

        var tier = result.GetProperty("changes")[3];
        Assert.Equal("""{"name":"Customer.Tier","builtIn":null,"path":["Customer","Tier"],"resource":null}""", tier.GetProperty("property").GetRawText());
        Assert.Equal(JsonValueKind.Null, tier.GetProperty("ratio").ValueKind); // no baseline events
        var code = result.GetProperty("changes")[2];
        Assert.Equal("503", code.GetProperty("value").GetRawText()); // the attribute's JSON value
        var level = result.GetProperty("changes")[1];
        Assert.Equal(("Level", "Error"), (level.GetProperty("property").GetProperty("builtIn").GetString(), level.GetProperty("value").GetString()));
        var web = result.GetProperty("changes")[7];
        Assert.Equal((0.6, 0.2, 3.0), (web.GetProperty("share").GetDouble(), web.GetProperty("baselineShare").GetDouble(), Math.Round(web.GetProperty("ratio").GetDouble(), 9)));
        // (0.6 - 0.2) / sqrt(p (1 - p) (1/20 + 1/10)), p = 14/30 pooled.
        Assert.Equal(2.070, Math.Round(web.GetProperty("zScore").GetDouble(), 3));
    }

    [Fact]
    public async Task Rate_change_honours_the_filter_an_explicit_baseline_and_the_limit()
    {
        var data = await RateChangeDatasetAsync();

        // Only web events: 12 in the spike, 2 in the baseline, the 10:30 one in a baseline that reaches back to 10:00.
        var filter = Uri.EscapeDataString("@Service = 'web'");
        var result = await RateChangeAsync(data, $"{RateSpike}&baselineFrom=2026-12-03T10:00:00Z&baselineTo=2026-12-03T12:00:00Z&filter={filter}&limit=6");

        Assert.Equal((12, 3), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        Assert.True(result.GetProperty("truncated").GetBoolean());
        // Failures: all of the spike, a third of the baseline. Handled requests: none in the spike, two thirds of the
        // baseline (Customer.Tier=free is past the limit). @Service is compared (a built-in) but didn't change; Region
        // didn't either (web, us), so it isn't compared.
        Assert.Equal(6, result.GetProperty("properties").GetInt32());
        Assert.Equal(
            [
                "@EventType=Upstream failed 12/1 +0.667", "@Level=Error 12/1 +0.667", "Code=503 12/1 +0.667", "Customer.Tier=gold 12/1 +0.667",
                "@EventType=Handled request 0/2 -0.667", "@Level=Information 0/2 -0.667",
            ],
            Changes(result));
        Assert.Equal(3, Math.Round(result.GetProperty("changes")[1].GetProperty("ratio").GetDouble(), 9));
        Assert.Equal(0, result.GetProperty("changes")[4].GetProperty("ratio").GetDouble());

        // Overlapping windows: the spike hour against the whole two hours.
        var overlap = await RateChangeAsync(data, $"{RateSpike}&baselineFrom=2026-12-03T11:00:00Z&baselineTo=2026-12-03T13:00:00Z&limit=1");
        Assert.Equal((20, 30), (overlap.GetProperty("events").GetInt64(), overlap.GetProperty("baselineEvents").GetInt64()));
        Assert.Equal(["@EventType=Upstream failed 12/12 +0.2"], Changes(overlap));

        // Windows apart: the hour between them (10 events) is counted in neither. The baseline holds only the 10:30 failure.
        var apart = await RateChangeAsync(data, $"{RateSpike}&baselineFrom=2026-12-03T10:00:00Z&baselineTo=2026-12-03T11:00:00Z&limit=3");
        Assert.Equal((20, 1), (apart.GetProperty("events").GetInt64(), apart.GetProperty("baselineEvents").GetInt64()));
        Assert.Equal(["@EventType=Upstream failed 12/1 -0.4", "@Level=Error 12/1 -0.4", "@Service=web 12/1 -0.4"], Changes(apart));
    }

    [Fact]
    public async Task Rate_change_samples_across_each_window_and_skips_what_didnt_change()
    {
        // A burst of failures early in the spike hour (12:10-12:21, with a Code only they have), then 600 handled requests
        // (12:30-12:59) newer than it, as in the baseline hour. Thirteen attributes every event has with the same value
        // would take every attribute's place if the ones most events have were compared.
        var constant = string.Concat(Enumerable.Range(0, 13).Select(i => $$""", "A{{i}}": "x" """));
        var id = 0;
        string Handled(DateTimeOffset at) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request", "RequestId": "r{{id++}}"{{constant}} }""";
        string Failed(int minute) =>
            $$"""{ "timestamp": "2026-12-03T12:{{minute}}:00Z", "service": "api", "level": "Error", "messageTemplate": "Upstream failed", "message": "Upstream failed", "Code": 503, "RequestId": "r{{id++}}"{{constant}} }""";

        var hour = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        var baseline = Enumerable.Range(0, 600).Select(i => Handled(hour.AddSeconds(i * 6)));
        var failures = Enumerable.Range(10, 12).Select(Failed);
        var handled = Enumerable.Range(0, 600).Select(i => Handled(hour.AddMinutes(90).AddSeconds(i * 3)));
        var data = await Backend.DatasetAsync("rate-change-early",
            "[" + string.Join(",", baseline) + "]",
            "[" + string.Join(",", failures) + "]",
            "[" + string.Join(",", handled) + "]");

        var result = await RateChangeAsync(data, RateSpike);

        Assert.Equal((612, 600), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        // The four built-ins and Code: not A0-A12 (x throughout) nor RequestId.
        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        Assert.Equal(
            [
                "@EventType=Handled request 600/600 -0.02", "@Level=Information 600/600 -0.02",
                "@EventType=Upstream failed 12/0 +0.02", "@Level=Error 12/0 +0.02", "Code=503 12/0 +0.02",
            ],
            Changes(result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rate_change_finds_a_burst_at_the_start_of_a_slice_under_steady_traffic(bool upstream)
    {
        // One request every 6 s over 11:00-13:00, and 60 failing ones (with an Upstream only they have, when upstream) in
        // the spike's first minute: the 120 requests after them in the first fifth of the spike outnumber them, so the
        // newest events of each fifth miss the burst; the minute's count doesn't.
        var id = 0;
        string Event(DateTimeOffset at, string extra = "") =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request", "RequestId": "r{{id++}}"{{extra}} }""";

        var start = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        var background = Enumerable.Range(0, 1200).Select(i => Event(start.AddSeconds(i * 6))).ToList();
        var burst = Enumerable.Range(0, 60).Select(i => Event(start.AddHours(1).AddSeconds(i), """, "level": "Error" """ + (upstream ? """, "Upstream": "payments" """ : "")));
        var data = await Backend.DatasetAsync(upstream ? "rate-change-burst-upstream" : "rate-change-burst",
            "[" + string.Join(",", background.Take(600)) + "]",
            "[" + string.Join(",", burst) + "]",
            "[" + string.Join(",", background.Skip(600)) + "]");

        var result = await RateChangeAsync(data, RateSpike);

        Assert.Equal((660, 600), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        Assert.Equal(upstream ? 5 : 4, result.GetProperty("properties").GetInt32());
        Assert.Equal(
            ["@Level=Information 600/600 -0.091", "@Level=Error 60/0 +0.091", .. upstream ? new[] { "Upstream=payments 60/0 +0.091" } : []],
            Changes(result));
    }

    [Fact]
    public async Task Rate_change_breaks_ties_at_the_per_property_cut_by_events_then_value()
    {
        // Shard 1-15 on two spike events each (the same change, 2/30), none in the baseline: the 10 compared are 1-10, as
        // numbers, on every store; 11 changed as much, so the result is truncated.
        string Event(int hour, int minute, string extra = "") =>
            $$"""{ "timestamp": "2026-12-03T{{hour}}:{{minute:00}}:00Z", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{extra}} }""";

        var baseline = Enumerable.Range(0, 30).Select(i => Event(11, i));
        var spike = Enumerable.Range(0, 30).Select(i => Event(12, i, $", \"Shard\": {1 + (i % 15)}"));
        var data = await Backend.DatasetAsync("rate-change-ties", "[" + string.Join(",", baseline) + "]", "[" + string.Join(",", spike.Take(15)) + "]", "[" + string.Join(",", spike.Skip(15)) + "]");

        var result = await RateChangeAsync(data, RateSpike);

        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        // Ranked equal, so by value as JSON text.
        Assert.Equal(
            [.. new[] { 1, 10, 2, 3, 4, 5, 6, 7, 8, 9 }.Select(shard => $"Shard={shard} 2/0 +0.067")],
            Changes(result));
    }

    [Fact]
    public async Task Rate_change_without_events_in_either_window_is_empty()
    {
        var data = await RateChangeDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-04T12:00:00Z&to=2026-12-04T13:00:00Z");

        Assert.Equal((0, 0, 0), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal(0, result.GetProperty("changes").GetArrayLength());
    }

    private static async Task<JsonElement> RateChangeAsync(Dataset data, string query) =>
        await data.Client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + query, Ct);

    private static string Time(JsonElement result, string name) =>
        result.GetProperty(name).GetDateTimeOffset().ToString("O", CultureInfo.InvariantCulture);

    private static string[] Changes(JsonElement result) =>
    [
        .. result.GetProperty("changes").EnumerateArray().Select(c =>
        {
            var value = c.GetProperty("label").GetString() ?? (c.GetProperty("value") is { ValueKind: JsonValueKind.String } text ? text.GetString() : c.GetProperty("value").GetRawText());
            var change = c.GetProperty("change").GetDouble();
            return $"{c.GetProperty("property").GetProperty("name").GetString()}={value} {c.GetProperty("events").GetInt64()}/{c.GetProperty("baselineEvents").GetInt64()} "
                + (change >= 0 ? "+" : "") + Math.Round(change, 3).ToString(CultureInfo.InvariantCulture);
        }),
    ];
}
