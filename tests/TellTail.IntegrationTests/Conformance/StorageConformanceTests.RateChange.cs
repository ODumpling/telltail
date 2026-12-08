using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Server;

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
        // The 0.6 changes are significant (z 3.16, over the 2.87 that a property with 2 values of the 6 compared with any
        // values needs: not @Environment),
        // the 0.4 ones not (z 2.07); significant first, then the largest change, ties by events in the spike, then by
        // name and value.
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
        Assert.Equal((2.070, false), (Math.Round(web.GetProperty("zScore").GetDouble(), 3), web.GetProperty("significant").GetBoolean()));
        Assert.True(level.GetProperty("significant").GetBoolean());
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
    public async Task Rate_change_against_an_overlapping_baseline_leaves_out_request_ids()
    {
        // One request every 6 s over 11:00-13:00 and 100 failing ones over 12:50-13:00, each with its own RequestId. A
        // two-minute spike against the whole two hours: its 40 events are sampled in both windows, which isn't a repeat.
        var id = 0;
        string Event(DateTimeOffset at, string extra = "") =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request", "RequestId": "r{{id++}}"{{extra}} }""";

        var start = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        var background = Enumerable.Range(0, 1200).Select(i => Event(start.AddSeconds(i * 6))).ToList();
        var failures = Enumerable.Range(0, 100).Select(i => Event(start.AddMinutes(110).AddSeconds((i * 6) + 3), """, "level": "Error" """));
        var data = await Backend.DatasetAsync("rate-change-overlap-ids",
            "[" + string.Join(",", background.Take(600)) + "]",
            "[" + string.Join(",", background.Skip(600)) + "]",
            "[" + string.Join(",", failures) + "]");

        var result = await RateChangeAsync(data, "from=2026-12-03T12:58:00Z&to=2026-12-03T13:00:00Z&baselineFrom=2026-12-03T11:00:00Z&baselineTo=2026-12-03T13:00:00Z");

        Assert.Equal((40, 1300), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        Assert.Equal(4, result.GetProperty("properties").GetInt32()); // the built-ins: not RequestId
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(["@Level=Error 20/100 +0.423", "@Level=Information 20/1200 -0.423"], Changes(result));
    }

    [Fact]
    public async Task Rate_change_finds_a_burst_behind_newer_events_in_its_bucket()
    {
        // Six requests a second over 11:50-12:10 and, in the second from 12:03:20, 300 failing ones with an Upstream only
        // they have: the spike's buckets are 10 s wide and the 54 requests after the burst in its bucket outnumber the
        // events sampled from it, so only a finer count of that bucket finds the burst's second.
        var id = 0;
        string Event(DateTimeOffset at, string extra = "") =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request", "RequestId": "r{{id++}}"{{extra}} }""";

        var start = new DateTimeOffset(2026, 12, 3, 11, 50, 0, TimeSpan.Zero);
        var background = Enumerable.Range(0, 7200).Select(i => Event(start.AddTicks(i * TimeSpan.TicksPerSecond / 6))).ToList();
        var burst = Enumerable.Range(0, 300).Select(i => Event(start.AddMinutes(13).AddSeconds(20).AddMilliseconds(i * 3), """, "level": "Error", "Upstream": "payments" """));
        var data = await Backend.DatasetAsync("rate-change-burst-in-bucket",
            "[" + string.Join(",", background.Take(3600)) + "]",
            "[" + string.Join(",", burst) + "]",
            "[" + string.Join(",", background.Skip(3600)) + "]");

        var result = await RateChangeAsync(data, "from=2026-12-03T12:00:00Z&to=2026-12-03T12:10:00Z");

        Assert.Equal((3900, 3600), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        Assert.Equal(
            ["@Level=Information 3600/3600 -0.077", "@Level=Error 300/0 +0.077", "Upstream=payments 300/0 +0.077"],
            Changes(result));
    }

    [Fact]
    public async Task Rate_change_samples_both_ends_of_slices_and_buckets_among_many_attributes_that_vary()
    {
        // A request every 0.6 s in the spike hour, the one 22.2 s into each minute with Upstream=payments (1%, none in the
        // baseline hour's request every 6 s): only the oldest events of a slice or a minute have it, so a sample of only
        // the newest misses it. N0-N13 vary at random (3 or 20 values) in both windows, so each shifts in the samples, most
        // more than Upstream (seen a few times) does.
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-08T12:00:00Z&to=2026-12-08T13:00:00Z&limit=100");

        Assert.Equal((6000, 600), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        // The built-ins and 12 attributes: 11 of N0-N13 and Upstream, in one of the places kept for an attribute with a
        // value only one window's sample has.
        Assert.Equal(16, result.GetProperty("properties").GetInt32());
        Assert.Contains("Upstream=payments 60/0 +0.01", Changes(result));
    }

    [Fact]
    public async Task Rate_change_in_steady_traffic_with_many_values_finds_nothing_significant()
    {
        // 100 users at random on steady traffic in both hours, and a RequestId on the 4 log lines of each request. The
        // users' largest chance swing (z 3.34) is under the cut for every user compared (3.89 for about 100 values, of 5
        // properties), not only the 10 kept; each RequestId is seen only on its request's lines, and none on more of
        // them than the others, so it isn't compared.
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-07T12:00:00Z&to=2026-12-07T13:00:00Z");

        Assert.Equal((3000, 3000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.StartsWith("User=u24 14/38 ", Changes(result)[0]);
        Assert.DoesNotContain(result.GetProperty("changes").EnumerateArray(), c => c.GetProperty("significant").GetBoolean());

        // Against the whole two hours, too.
        var whole = await RateChangeAsync(data, "from=2026-12-07T12:00:00Z&to=2026-12-07T13:00:00Z&baselineFrom=2026-12-07T11:00:00Z&baselineTo=2026-12-07T13:00:00Z");
        Assert.Equal(5, whole.GetProperty("properties").GetInt32());
    }

    // Five analyses on five days. 4 December: a request every 6 s in the baseline hour and 700 in the spike hour, each
    // from its own ClientIp but every seventh spike request from 6.6.6.6. 5 December: a request every 6 s over 11:00-13:00
    // with its own Session, and 30 more over 12:58-13:00 from Session stuck. 6 December: a request a second over
    // 11:59:30-12:00:30 and 600 in the second from 12:00:10, the first 100 failing with an Upstream only they have.
    // 7 December: 3000 log lines an hour over 11:00-13:00, each from one of 100 users at random, 4 to a RequestId.
    // 8 December: a request every 6 s in the baseline hour and every 0.6 s in the spike hour, with 14 attributes that vary
    // at random, the one 22.2 s into each spike minute with Upstream=payments. 9 December: 3000 requests an hour, each
    // from its own ClientIp but 1 in 100 of the spike's from 6.6.6.6. 10 and 11 December: 3000 log lines an hour over
    // 11:00-13:00, 12 and 30 to a RequestId. 12 December: 100 requests a minute in the baseline hour and 400 in the
    // spike hour, those in the 29th second of each spike minute with Upstream=payments. 13 December: 3000 requests an
    // hour, 2% failing in the baseline hour and 3.5% in the spike hour, each from its own ClientIp but a seventh of the
    // spike's from 6.6.6.6. 14 December: 3000 requests an hour, from 3 pods in the baseline hour and pods crash-looping
    // in the spike hour. 15 December: 3000 requests an hour in sessions of 4 minutes, a fifth of the spike's from one.
    private Task<Dataset> RateChangeRepeatsDatasetAsync()
    {
        var id = 0;
        string Event(DateTimeOffset at, string extra) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{extra}} }""";

        var ips = new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero);
        var ipBaseline = Enumerable.Range(0, 600).Select(i => Event(ips.AddSeconds(i * 6), $", \"ClientIp\": \"10.1.{i / 250}.{i % 250}\""));
        var ipSpike = Enumerable.Range(0, 700).Select(i =>
            Event(ips.AddHours(1).AddTicks(i * 3600 * TimeSpan.TicksPerSecond / 700), $", \"ClientIp\": \"{(i % 7 == 0 ? "6.6.6.6" : $"10.2.{i / 250}.{i % 250}")}\""));

        var sessions = new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.Zero);
        var sessionBackground = Enumerable.Range(0, 1200).Select(i => Event(sessions.AddSeconds(i * 6), $", \"Session\": \"s{i}\"")).ToList();
        var stuck = Enumerable.Range(0, 30).Select(i => Event(sessions.AddMinutes(118).AddSeconds((i * 4) + 1), """, "Session": "stuck" """));

        var second = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var steady = Enumerable.Range(-30, 60).Select(i => Event(second.AddSeconds(i), $", \"RequestId\": \"r{id++}\""));
        var burst = Enumerable.Range(0, 600).Select(i =>
            Event(second.AddSeconds(10).AddMilliseconds(i), $", \"RequestId\": \"r{id++}\"" + (i < 100 ? """, "level": "Error", "Upstream": "payments" """ : "")));

        var users = new Random(13);
        var lines = new DateTimeOffset(2026, 12, 7, 11, 0, 0, TimeSpan.Zero);
        var userLines = Enumerable.Range(0, 6000).Select(i =>
            Event(lines.AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10), $", \"User\": \"u{users.Next(100)}\", \"RequestId\": \"q{i / 4}\"")).ToList();

        var noise = new Random(8);
        var minutes = new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.Zero);
        string Noisy(DateTimeOffset at, string extra = "") =>
            Event(at, string.Concat(Enumerable.Range(0, 14).Select(n => $", \"N{n}\": \"v{noise.Next(n < 7 ? 3 : 20)}\"")) + extra);
        var quiet = Enumerable.Range(0, 600).Select(i => Noisy(minutes.AddSeconds(i * 6)));
        var busy = Enumerable.Range(0, 6000).Select(i => Noisy(minutes.AddHours(1).AddMilliseconds(i * 600), i % 100 == 37 ? """, "Upstream": "payments" """ : "")).ToList();

        // 1.2 s apart: 3000 an hour.
        static DateTimeOffset Steady(DateTimeOffset start, int i) => start.AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10);
        var bot = new DateTimeOffset(2026, 12, 9, 11, 0, 0, TimeSpan.Zero);
        var botBaseline = Enumerable.Range(0, 3000).Select(i => Event(Steady(bot, i), $", \"ClientIp\": \"10.1.{i / 250}.{i % 250}\""));
        var botSpike = Enumerable.Range(0, 3000).Select(i => Event(Steady(bot.AddHours(1), i), $", \"ClientIp\": \"{(i % 100 == 50 ? "6.6.6.6" : $"10.2.{i / 250}.{i % 250}")}\""));

        var longRequests = new[] { 12, 30 }.SelectMany((lines, day) =>
            Enumerable.Range(0, 6000).Select(i => Event(Steady(new DateTimeOffset(2026, 12, 10 + day, 11, 0, 0, TimeSpan.Zero), i), $", \"RequestId\": \"q{i / lines}\""))).ToList();

        var everyMinute = new DateTimeOffset(2026, 12, 12, 11, 0, 0, TimeSpan.Zero);
        var secondBaseline = Enumerable.Range(0, 6000).Select(i => Event(everyMinute.AddMilliseconds(i * 600), ""));
        var secondSpike = Enumerable.Range(0, 24000).Select(i => everyMinute.AddHours(1).AddMilliseconds(i * 150))
            .Select(at => Event(at, at.Second == 29 ? """, "Upstream": "payments" """ : "")).ToList();

        var errors = new DateTimeOffset(2026, 12, 13, 11, 0, 0, TimeSpan.Zero);
        var errorBaseline = Enumerable.Range(0, 3000).Select(i =>
            Event(Steady(errors, i), $", \"ClientIp\": \"10.3.{i / 250}.{i % 250}\"" + (i % 50 == 0 ? """, "level": "Error" """ : "")));
        var errorSpike = Enumerable.Range(0, 3000).Select(i =>
            Event(Steady(errors.AddHours(1), i), $", \"ClientIp\": \"{(i % 7 == 3 ? "6.6.6.6" : $"10.4.{i / 250}.{i % 250}")}\"" + ((i * 105) % 3000 < 105 ? """, "level": "Error" """ : "")));

        // Three pods through the baseline hour; in the spike hour pods crash-loop, each living 2 minutes, 3 at a time,
        // with 3 in 10 requests failing.
        var pods = new DateTimeOffset(2026, 12, 14, 11, 0, 0, TimeSpan.Zero);
        var podLines = Enumerable.Range(0, 6000).Select(i =>
        {
            var (slot, seconds) = (i % 3, i * 1.2);
            var pod = seconds < 3600 ? $"p{slot}" : $"c{slot}-{(int)((seconds - 3600 + (slot * 40)) / 120)}";
            return Event(Steady(pods, i), $", \"Pod\": \"{pod}\"" + (seconds >= 3600 && i % 10 < 3 ? """, "level": "Error" """ : ""));
        }).ToList();

        // Sessions of 4 minutes, 7 at a time, over 11:00-13:00, and a fifth of the spike hour's requests from session
        // stuck.
        var sessionsOf4 = new DateTimeOffset(2026, 12, 15, 11, 0, 0, TimeSpan.Zero);
        var sessionLines = Enumerable.Range(0, 6000).Select(i =>
        {
            var (slot, seconds) = (i % 7, i * 1.2);
            var session = seconds >= 3600 && i % 5 == 0 ? "stuck" : $"s{(int)((seconds + (slot * 34)) / 240)}-{slot}";
            return Event(Steady(sessionsOf4, i), $", \"Session\": \"{session}\"");
        }).ToList();

        return Backend.DatasetAsync("rate-change-repeats",
            "[" + string.Join(",", ipBaseline.Concat(sessionBackground.Take(600)).Concat(steady).Concat(userLines.Take(3000)).Concat(quiet).Concat(botBaseline).Concat(longRequests).Concat(secondBaseline).Concat(errorBaseline).Concat(podLines.Take(3000)).Concat(sessionLines.Take(3000))) + "]",
            "[" + string.Join(",", ipSpike.Concat(sessionBackground.Skip(600)).Concat(userLines.Skip(3000)).Concat(busy.Take(3000)).Concat(botSpike).Concat(secondSpike.Take(12000)).Concat(errorSpike).Concat(podLines.Skip(3000))) + "]",
            "[" + string.Join(",", stuck.Concat(burst).Concat(busy.Skip(3000)).Concat(secondSpike.Skip(12000)).Concat(sessionLines.Skip(3000))) + "]");
    }

    [Fact]
    public async Task Rate_change_finds_a_client_sending_1_percent_of_the_spike_among_addresses_each_on_one_request()
    {
        // 6.6.6.6 is on a few events of the spike's sample, the other addresses on one each: it repeats, so ClientIp is
        // compared (before, a value had to be on 5% of the events with the property in a sample to repeat).
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-09T12:00:00Z&to=2026-12-09T13:00:00Z");

        Assert.Equal((3000, 3000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal(["ClientIp=6.6.6.6 30/0 +0.01"], Changes(result));
        Assert.True(result.GetProperty("changes")[0].GetProperty("significant").GetBoolean()); // z 5.49
    }

    [Theory]
    [InlineData(10)]
    [InlineData(11)]
    public async Task Rate_change_leaves_out_request_ids_on_the_many_log_lines_of_each_request(int day)
    {
        // 12 and 30 lines to a RequestId: a sample's runs of 50 events see a request on all or most of its lines, but each
        // RequestId only in that run, and none on many more events than the others, so it isn't compared (before, each
        // request was a significant change).
        var data = await RateChangeRepeatsDatasetAsync();

        foreach (var spike in new[] { "from=2026-12-DDT12:00:00Z&to=2026-12-DDT13:00:00Z", "from=2026-12-DDT12:00:00Z&to=2026-12-DDT12:05:00Z" })
        {
            var result = await RateChangeAsync(data, spike.Replace("DD", day.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
            Assert.Equal(4, result.GetProperty("properties").GetInt32()); // the built-ins
            Assert.Empty(Changes(result));
        }
    }

    [Theory]
    [InlineData(10, "12:00:00", "12:01:00")]
    [InlineData(10, "12:00:00", "12:00:20")]
    [InlineData(10, "12:00:17", "12:01:17")]
    [InlineData(11, "12:00:00", "12:01:00")]
    public async Task Rate_change_leaves_out_request_ids_on_the_many_lines_of_each_request_in_short_windows(int day, string from, string to)
    {
        // 12 and 30 lines to a RequestId in a minute or 20 s: a request spans a fifth or more of the window, but its lines
        // are an unbroken run of the events sampled, every event between them sampled too, so it is confined to its run
        // all the same (before, each was compared and its request a significant change: 12/0 z 3.69, 30/0 z 6.55).
        var data = await RateChangeRepeatsDatasetAsync();

        var date = $"2026-12-{day.ToString(CultureInfo.InvariantCulture)}";
        var result = await RateChangeAsync(data, $"from={date}T{from}Z&to={date}T{to}Z");

        Assert.Equal(4, result.GetProperty("properties").GetInt32()); // the built-ins
        Assert.Empty(Changes(result));
    }

    [Fact]
    public async Task Rate_change_compares_pods_that_ran_through_the_baseline_beside_ones_crash_looping_in_the_spike()
    {
        // The spike's pods each live 2 minutes, a short stretch of its sample, and outnumber the baseline's 3; each window
        // is judged on its own, so Pod is compared (before, the pods pooled from both windows were confined and it wasn't).
        // The baseline's pods ran throughout, so the crash-looping is the change itself and each crash-looping pod is
        // significant (before, they were one of many that came and went, may be chance).
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-14T12:00:00Z&to=2026-12-14T13:00:00Z");

        Assert.Equal((3000, 3000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        var changes = Changes(result);
        Assert.Equal(
            ["Pod=p0 0/1000 -0.333", "Pod=p1 0/1000 -0.333", "Pod=p2 0/1000 -0.333", "@Level=Information 2100/3000 -0.3", "@Level=Error 900/0 +0.3"],
            changes.Take(5));
        Assert.Equal(12, changes.Length);
        Assert.All(changes.Skip(5), c => Assert.StartsWith("Pod=c", c, StringComparison.Ordinal));
        Assert.All(result.GetProperty("changes").EnumerateArray(), c => Assert.True(c.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_marks_values_that_come_and_go_as_chance_beside_one_that_repeats()
    {
        // Session is compared for stuck, which repeats; every other session lives 4 minutes in one window, so each changed
        // by its 29 events (z 5.40), but is one of many that came and went: only stuck is significant (before, every one
        // was).
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-15T12:00:00Z&to=2026-12-15T13:00:00Z");

        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        var changes = result.GetProperty("changes").EnumerateArray().ToList();
        Assert.True(changes.Count > 1);
        Assert.Equal("Session=stuck 600/0 +0.2", Changes(result)[0]);
        Assert.Equal([true, .. Enumerable.Repeat(false, changes.Count - 1)], changes.Select(c => c.GetProperty("significant").GetBoolean()));
    }

    // Four analyses on four days. 16 December: 9000 log lines an hour, 3 to a request, each request from its own
    // ClientIp; in the spike hour every 20th request from 6.6.6.6 and, in every other minute, one request the sample
    // doesn't take (the server's own sample ranges, worked out here) from 7.7.7.7. 17 December: 3000 requests an hour, v1
    // through the baseline hour, then six hotfix versions of 10 minutes each, a tenth of the spike's requests failing.
    // 18 and 19 December: 3000 requests an hour; failing ones, with a Code, only one-offs (A, B, C in the baseline hour;
    // on the 18th, D, G and H at 12:05, 12:17 and 12:26 too) and W then X in back-to-back 20 s runs of 100 each from 12:20.
    private Task<Dataset> RateChangeChurnDatasetAsync()
    {
        static string Event(DateTimeOffset at, string extra, bool failed = false) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{(failed ? """, "level": "Error" """ : "")}}{{extra}} }""";

        // 0.4 s apart: 9000 an hour.
        var clients = new DateTimeOffset(2026, 12, 16, 11, 0, 0, TimeSpan.Zero);
        var lineTimes = Enumerable.Range(0, 18000).Select(i => clients.AddTicks(i * 4 * TimeSpan.TicksPerSecond / 10)).ToList();
        var unsampled = UnsampledRequests(lineTimes[9000..], 3, everyMinutes: 2, free: r => r % 20 != 0);
        var clientLines = Enumerable.Range(0, 18000).Select(i =>
        {
            var request = i / 3;
            var spike = request - 3000;
            var ip = spike < 0 ? $"10.1.{request / 250}.{request % 250}"
                : spike % 20 == 0 ? "6.6.6.6"
                : unsampled.Contains(spike) ? "7.7.7.7"
                : $"10.2.{spike / 250}.{spike % 250}";
            return Event(lineTimes[i], $", \"ClientIp\": \"{ip}\"");
        }).ToList();

        // 1.2 s apart: 3000 an hour.
        static DateTimeOffset Steady(DateTimeOffset start, int i) => start.AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10);
        var hotfixes = new DateTimeOffset(2026, 12, 17, 11, 0, 0, TimeSpan.Zero);
        var versionLines = Enumerable.Range(0, 6000).Select(i =>
            Event(Steady(hotfixes, i), $", \"Version\": \"{(i < 3000 ? "v1" : $"v{2 + ((i - 3000) / 500)}")}\"", failed: i >= 3000 && i % 10 == 0)).ToList();

        var codeLines = new[] { 18, 19 }.SelectMany(day =>
        {
            var codes = new DateTimeOffset(2026, 12, day, 11, 0, 0, TimeSpan.Zero);
            (string Code, int Minute)[] oneOffs = [("A", 10), ("B", 30), ("C", 50), .. day == 18 ? new[] { ("D", 65), ("G", 77), ("H", 86) } : []];
            return Enumerable.Range(0, 6000).Select(i => Event(Steady(codes, i), ""))
                .Concat(oneOffs.Select(c => Event(codes.AddMinutes(c.Minute).AddSeconds(0.3), $", \"Code\": \"{c.Code}\"", failed: true)))
                .Concat(Enumerable.Range(0, 200).Select(i => Event(codes.AddMinutes(80).AddMilliseconds((i * 200) + 7), $", \"Code\": \"{(i < 100 ? "W" : "X")}\"", failed: true)));
        }).ToList();

        // The baselines (and all of 18 December) first, then the spikes: both batches end on 19 December, so compaction
        // merges them.
        var day19 = codeLines.FindIndex(line => line.Contains("2026-12-19T", StringComparison.Ordinal));
        return Backend.DatasetAsync("rate-change-churn",
            "[" + string.Join(",", clientLines.Take(9000).Concat(versionLines.Take(3000)).Concat(codeLines.Take(day19 + 3000))) + "]",
            "[" + string.Join(",", clientLines.Skip(9000).Concat(versionLines.Skip(3000)).Concat(codeLines.Skip(day19 + 3000))) + "]");
    }

    // Of a spike hour's events at lineTimes (requests of perRequest lines; minutes as busy as each other and as the
    // baseline hour's), in every everyMinutes-th minute, the first free request none of whose lines the analysis samples:
    // in none of its sample ranges' events (SampleRanges) and not in the bucket it looks into (ZoomBucket; the next
    // minute instead).
    private static HashSet<int> UnsampledRequests(IReadOnlyList<DateTimeOffset> lineTimes, int perRequest, int everyMinutes, Func<int, bool> free)
    {
        var window = new TimeWindow(lineTimes[0], lineTimes[0].AddHours(1));
        var minute = TimeSpan.FromMinutes(1);
        var buckets = lineTimes.GroupBy(t => (t - window.From).Ticks / minute.Ticks)
            .Select(g => new RateChangeEndpoints.Bucket(new TimeWindow(window.From + (minute * g.Key), window.From + (minute * (g.Key + 1))), g.Count()))
            .ToList();
        var otherRate = (double)lineTimes.Count / (window.To - window.From).Ticks;
        var sampled = new HashSet<int>();
        foreach (var range in RateChangeEndpoints.SampleRanges(window, buckets, otherRate))
        {
            var inRange = Enumerable.Range(0, lineTimes.Count).Where(i => lineTimes[i] >= range.Window.From && lineTimes[i] < range.Window.To);
            sampled.UnionWith((range.Order == EventOrder.OldestFirst ? inRange : inRange.Reverse()).Take(RateChangeEndpoints.SlicePerSample));
        }

        var zoom = RateChangeEndpoints.ZoomBucket(buckets, otherRate, RateChangeEndpoints.SlicePerSample);
        return
        [
            .. Enumerable.Range(0, 60 / everyMinutes).Select(k => k * everyMinutes).Select(m => zoom?.Window.From == window.From + (minute * m) ? m + 1 : m).Select(m =>
                Enumerable.Range(0, lineTimes.Count / perRequest).First(r =>
                    free(r) && lineTimes[r * perRequest] >= window.From + (minute * m) && !Enumerable.Range(r * perRequest, perRequest).Any(sampled.Contains))),
        ];
    }

    [Fact]
    public async Task Rate_change_judges_a_value_only_one_window_has_by_its_own_counts_when_the_sample_missed_it()
    {
        // 7.7.7.7 sends a request every other minute, none of them sampled: ClientIp is compared for 6.6.6.6, whose other
        // addresses each come and go with their request, but 7.7.7.7's counts are spread over the hour and are 30 times a
        // request's, so it isn't one of them (before, a value the sample missed was ordinary: 90/0, z 9.51, may be chance).
        var data = await RateChangeChurnDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-16T12:00:00Z&to=2026-12-16T13:00:00Z");

        Assert.Equal((9000, 9000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal(["ClientIp=6.6.6.6 450/0 +0.05", "ClientIp=7.7.7.7 90/0 +0.01"], Changes(result));
        Assert.All(result.GetProperty("changes").EnumerateArray(), c => Assert.True(c.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_marks_hotfix_versions_after_one_that_ran_through_the_baseline_significant()
    {
        // Six versions of 10 minutes each in the spike, v1 through the baseline: the baseline was steady, so the turnover
        // is the change itself and every version is significant, alike (before r8 only the one the sample saw most of
        // was; in r8 none of the hotfixes, as one of many that came and went).
        var data = await RateChangeChurnDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-17T12:00:00Z&to=2026-12-17T13:00:00Z");

        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        Assert.Equal(
            ["Version=v1 0/3000 -1", .. Enumerable.Range(2, 6).Select(v => $"Version=v{v} 500/0 +0.167"), "@Level=Information 2700/3000 -0.1", "@Level=Error 300/0 +0.1"],
            Changes(result));
        Assert.All(result.GetProperty("changes").EnumerateArray(), c => Assert.True(c.GetProperty("significant").GetBoolean()));
    }

    // Analyses on six days, each 3000 requests an hour over 11:00-13:00. 20-23 December: each request from its own
    // ClientIp, and bots in the spike hour only, on top: 6.6.6.0 then 6.6.6.1 taking turns over 12:10-12:30, 300 requests
    // each (20 December); 6.6.6.6 and 6.6.7.7 at once over 12:20-12:30, 150 each (21) or 60 each (22); 6.6.6.0 to
    // 6.6.6.3 in turn, 15 minutes and 300 requests each (23). 24 December: jobs of 150 lines over 3 minutes, one after
    // another, and in the spike hour a runaway job's 400 lines over 12:20-12:38 on top. 25 December: 30 log lines to a
    // RequestId, and a health check's lines with RequestId health every 10 s through both hours. 26 December: sessions
    // of 4 minutes, 7 at a time, and session stuck every 10 s through both hours.
    private Task<Dataset> RateChangeBotsDatasetAsync()
    {
        static string Event(DateTimeOffset at, string extra) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{extra}} }""";

        // 1.2 s apart: 3000 an hour.
        static DateTimeOffset Steady(DateTimeOffset start, int i) => start.AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10);

        // count lines from start, evenly over minutes, a little after the others' times.
        static IEnumerable<DateTimeOffset> Spread(DateTimeOffset start, int minutes, int count) =>
            Enumerable.Range(0, count).Select(i => start.AddTicks((i * minutes * TimeSpan.TicksPerMinute / count) + (3 * TimeSpan.TicksPerSecond / 10)));

        (int Day, (string Ip, int Minute, int Minutes, int Requests)[] Bots)[] days =
        [
            (20, [("6.6.6.0", 10, 10, 300), ("6.6.6.1", 20, 10, 300)]),
            (21, [("6.6.6.6", 20, 10, 150), ("6.6.7.7", 20, 10, 150)]),
            (22, [("6.6.6.6", 20, 10, 60), ("6.6.7.7", 20, 10, 60)]),
            (23, [.. Enumerable.Range(0, 4).Select(k => ($"6.6.6.{k}", 15 * k, 15, 300))]),
        ];
        List<string> baseline = [];
        List<string> spike = [];
        foreach (var (day, bots) in days)
        {
            var start = new DateTimeOffset(2026, 12, day, 11, 0, 0, TimeSpan.Zero);
            baseline.AddRange(Enumerable.Range(0, 3000).Select(i => Event(Steady(start, i), $", \"ClientIp\": \"10.1.{i / 250}.{i % 250}\"")));
            spike.AddRange(Enumerable.Range(0, 3000).Select(i => Event(Steady(start.AddHours(1), i), $", \"ClientIp\": \"10.2.{i / 250}.{i % 250}\"")));
            spike.AddRange(bots.SelectMany(b => Spread(start.AddHours(1).AddMinutes(b.Minute), b.Minutes, b.Requests).Select(at => Event(at, $", \"ClientIp\": \"{b.Ip}\""))));
        }

        var jobs = new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.Zero);
        baseline.AddRange(Enumerable.Range(0, 3000).Select(i => Event(Steady(jobs, i), $", \"Job\": \"j{i / 150}\"")));
        spike.AddRange(Enumerable.Range(3000, 3000).Select(i => Event(Steady(jobs, i), $", \"Job\": \"j{i / 150}\"")));
        spike.AddRange(Spread(jobs.AddHours(1).AddMinutes(20), 18, 400).Select(at => Event(at, """, "Job": "runaway" """)));

        var health = new DateTimeOffset(2026, 12, 25, 11, 0, 0, TimeSpan.Zero);
        baseline.AddRange(Enumerable.Range(0, 3000).Select(i => Event(Steady(health, i), $", \"RequestId\": \"q{i / 30}\"")));
        spike.AddRange(Enumerable.Range(3000, 3000).Select(i => Event(Steady(health, i), $", \"RequestId\": \"q{i / 30}\"")));
        baseline.AddRange(Enumerable.Range(0, 360).Select(s => Event(health.AddSeconds((s * 10) + 0.5), """, "RequestId": "health" """)));
        spike.AddRange(Enumerable.Range(360, 360).Select(s => Event(health.AddSeconds((s * 10) + 0.5), """, "RequestId": "health" """)));

        var sessions = new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero);
        string Session(int i) => Event(Steady(sessions, i), $", \"Session\": \"s{(int)(((i * 1.2) + (i % 7 * 34)) / 240)}-{i % 7}\"");
        baseline.AddRange(Enumerable.Range(0, 3000).Select(Session));
        spike.AddRange(Enumerable.Range(3000, 3000).Select(Session));
        baseline.AddRange(Enumerable.Range(0, 360).Select(s => Event(sessions.AddSeconds((s * 10) + 0.5), """, "Session": "stuck" """)));
        spike.AddRange(Enumerable.Range(360, 360).Select(s => Event(sessions.AddSeconds((s * 10) + 0.5), """, "Session": "stuck" """)));

        return Backend.DatasetAsync("rate-change-bots", "[" + string.Join(",", baseline) + "]", "[" + string.Join(",", spike) + "]");
    }

    [Theory]
    [InlineData(20, 3600, "ClientIp=6.6.6.0 300/0 +0.083", "ClientIp=6.6.6.1 300/0 +0.083")]
    [InlineData(21, 3300, "ClientIp=6.6.6.6 150/0 +0.045", "ClientIp=6.6.7.7 150/0 +0.045")]
    [InlineData(22, 3120, "ClientIp=6.6.6.6 60/0 +0.019", "ClientIp=6.6.7.7 60/0 +0.019")]
    [InlineData(23, 4200, "ClientIp=6.6.6.0 300/0 +0.071", "ClientIp=6.6.6.1 300/0 +0.071", "ClientIp=6.6.6.2 300/0 +0.071", "ClientIp=6.6.6.3 300/0 +0.071")]
    public async Task Rate_change_finds_bots_taking_turns_or_at_once_among_addresses_each_on_one_request(int day, int events, params string[] bots)
    {
        // Two bots in turn, two at once, or four in turn: each is confined to a few tenths of the spike, among addresses
        // that each come and go with their request, but the baseline's addresses are measured against, not the other bots
        // (before, each bot was ordinary next to the others, may be chance: 300/0 z 16.2, 150/0 z 11.8, 60/0 z 7.6,
        // 300/0 z 15.0).
        var data = await RateChangeBotsDatasetAsync();

        var date = $"2026-12-{day.ToString(CultureInfo.InvariantCulture)}";
        var result = await RateChangeAsync(data, $"from={date}T12:00:00Z&to={date}T13:00:00Z");

        Assert.Equal((events, 3000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal(bots, Changes(result));
        Assert.All(result.GetProperty("changes").EnumerateArray(), c => Assert.True(c.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_compares_jobs_when_one_runs_away_for_a_stretch_of_the_spike()
    {
        // Each job's lines are in a 3-minute stretch, none on many more sampled events than the others, so Job looks like
        // a request id; but the runaway's lines span 18 minutes of the spike's sample, so it is compared and the runaway
        // is significant (before, Job was left out). The jobs the baseline had come and go, so their going may be chance.
        var data = await RateChangeBotsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-24T12:00:00Z&to=2026-12-24T13:00:00Z");

        Assert.Equal((3400, 3000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal("Job=runaway 400/0 +0.118", Changes(result)[0]);
        Assert.Equal(
            [true, .. Enumerable.Repeat(false, result.GetProperty("changes").GetArrayLength() - 1)],
            result.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("significant").GetBoolean()));
    }

    [Theory]
    [InlineData("from=2026-12-24T12:00:00Z&to=2026-12-24T13:00:00Z&baselineFrom=2026-12-24T11:00:00Z&baselineTo=2026-12-24T13:00:00Z", 3400, 6400, "Job=runaway 400/400 +0.055")]
    [InlineData("from=2026-12-24T12:22:00Z&to=2026-12-24T12:40:00Z", 1255, 945, "Job=runaway 355/45 +0.235")]
    public async Task Rate_change_compares_jobs_when_one_runs_away_and_the_baseline_has_some_of_its_run(string windows, int events, int baselineEvents, string runaway)
    {
        // The runaway spans 18 minutes of the spike's sample; the baseline's sample has some of it too, a baseline of the
        // whole range (which holds the spike) or one before a spike dragged 2 minutes after the runaway started, but there
        // it spans under a fifth of the time Job does, so Job is still compared and the runaway is significant (before,
        // only a value the baseline's sample lacked could spread, and Job was left out as a request id).
        var data = await RateChangeBotsDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        Assert.Equal((events, baselineEvents, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal(runaway, Changes(result)[0]);
        Assert.True(result.GetProperty("changes")[0].GetProperty("significant").GetBoolean());
    }

    [Theory]
    [InlineData("12:18:00Z", "12:40:00Z", 1500, "Job=runaway 400/400 +0.149")]
    [InlineData("12:00:00Z", "12:40:00Z", 2400, "Job=runaway 400/400 +0.049")]
    public async Task Rate_change_compares_jobs_when_the_spike_holds_the_runaway_and_the_baseline_is_the_whole_range(string from, string to, int events, string runaway)
    {
        // A spike dragged around the runaway's 18 minutes, or from the start of the hour shown past its end, and the
        // baseline that hour: the runaway spans a fifth or more of both samples, but the baseline's spread is judged on its
        // events outside the spike, which have none of it, so Job is compared and the runaway is significant (before, it
        // was spread across both and Job was left out: no rows).
        var data = await RateChangeBotsDatasetAsync();

        var result = await RateChangeAsync(
            data, $"from=2026-12-24T{from}&to=2026-12-24T{to}&baselineFrom=2026-12-24T12:00:00Z&baselineTo=2026-12-24T13:00:00Z");

        Assert.Equal((events, 3400, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal(runaway, Changes(result)[0]);
        Assert.True(result.GetProperty("changes")[0].GetProperty("significant").GetBoolean());
    }

    // Ordinary churn over 11:00-13:00 on two days. 27 December: jobs of 150 lines over 3 minutes, one after another, and
    // nothing else. 28 December: sessions of heavy-tailed lengths (1 to 14 minutes), one starting every 30 s from 10:30,
    // a line every 20 s.
    private Task<Dataset> RateChangeWholeRangeDatasetAsync()
    {
        static string Event(DateTimeOffset at, string extra) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{extra}} }""";

        var jobs = new DateTimeOffset(2026, 12, 27, 11, 0, 0, TimeSpan.Zero);
        var lines = Enumerable.Range(0, 6000).Select(i => Event(jobs.AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10), $", \"Job\": \"j{i / 150}\"")).ToList();

        var sessions = new DateTimeOffset(2026, 12, 28, 11, 0, 0, TimeSpan.Zero);
        int[] minutes = [1, 1, 2, 2, 3, 4, 6, 9, 14];
        for (var s = 0; s < 300; s++)
        {
            var start = sessions.AddMinutes(-30).AddSeconds((s * 30) + 7);
            lines.AddRange(Enumerable.Range(0, minutes[s * 7 % minutes.Length] * 3)
                .Select(t => start.AddSeconds(t * 20))
                .Where(at => at >= sessions && at < sessions.AddHours(2))
                .Select(at => Event(at, $", \"Session\": \"s{s}\"")));
        }

        return Backend.DatasetAsync("rate-change-whole-range", "[" + string.Join(",", lines) + "]");
    }

    [Fact]
    public async Task Rate_change_against_the_whole_range_judges_jobs_in_the_spike_by_the_rest_of_it()
    {
        // Steady 3-minute jobs, a 15-minute spike and the two hours shown as the baseline: the jobs wholly in the spike have
        // all their lines in both windows, but against the baseline outside the spike they are only the spike's, one of
        // many that come and go, so they may be chance (before, they read as significant rises: 150/150 z 21.9, the
        // overlapping windows counted as two samples). The jobs the spike cuts in two are in both, ordinary on each side
        // of its edges, so they may be chance too (before r14, significant: j26 50/150 z 7.76).
        var data = await RateChangeWholeRangeDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-27T12:20:00Z&to=2026-12-27T12:35:00Z&baselineFrom=2026-12-27T11:00:00Z&baselineTo=2026-12-27T13:00:00Z");

        Assert.Equal((750, 6000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        var changes = result.GetProperty("changes").EnumerateArray().ToList();
        var inside = changes.Where(c => c.GetProperty("events").GetInt64() == 150).ToList();
        Assert.Equal(["j27", "j28", "j29", "j30"], inside.Select(c => c.GetProperty("value").GetString()).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(changes, c => c.GetProperty("significant").GetBoolean());
        Assert.Contains(changes, c => c.GetProperty("value").GetString() == "j26");
    }

    [Theory]
    [InlineData("11:15:00Z", "11:25:00Z", 500)]
    [InlineData("11:50:00Z", "12:05:00Z", 750)]
    public async Task Rate_change_against_the_whole_range_lists_each_windows_own_events(string from, string to, int events)
    {
        // Steady jobs over 11:00-13:00 and the two hours as the baseline: the baseline's time outside the spike is counted
        // in 60 buckets and a few more where its two pieces don't line up with them, all of them: 63 here, more than a
        // window without a hole can have, and reading only 62 would leave out the seconds before 13:00 (5967 events).
        var data = await RateChangeWholeRangeDatasetAsync();

        var result = await RateChangeAsync(data, $"from=2026-12-27T{from}&to=2026-12-27T{to}&baselineFrom=2026-12-27T11:00:00Z&baselineTo=2026-12-27T13:00:00Z");

        Assert.Equal((events, 6000), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
    }

    [Theory]
    [InlineData("13:00:00Z", "from=2026-12-28T12:00:00Z&to=2026-12-28T13:00:00Z")]
    [InlineData("12:30:00Z", "from=2026-12-28T12:30:00Z&to=2026-12-28T13:00:00Z&baselineFrom=2026-12-28T11:00:00Z&baselineTo=2026-12-28T12:00:00Z")]
    public async Task Rate_change_against_the_whole_range_judges_the_spike_as_against_the_rest_of_it(string baselineTo, string apart)
    {
        // Heavy-tailed sessions and a spike in the second of the two hours shown: against the whole range, every change
        // is judged on the hour before (the baseline outside the spike), so its z-scores and labels are those of the
        // period before (before r13, the overlapping windows halved each z-score: 42/42 z 3.27, where the period before
        // has 42/0 z 6.52; the longest sessions, 14 minutes, are significant there, as values spanning a fifth of the
        // window). Against a baseline overlapping the spike's first half, each window is judged on its time outside the
        // other, so as 12:30-13:00 against 11:00-12:00 (before, the spike's overlap was judged against the baseline
        // outside it).
        var data = await RateChangeWholeRangeDatasetAsync();

        var before = await RateChangeAsync(data, apart);
        var whole = await RateChangeAsync(data, $"from=2026-12-28T12:00:00Z&to=2026-12-28T13:00:00Z&baselineFrom=2026-12-28T11:00:00Z&baselineTo=2026-12-28T{baselineTo}");

        Assert.True(whole.GetProperty("baselineEvents").GetInt64() > before.GetProperty("baselineEvents").GetInt64());
        // Each value's z-score and label. Which values are listed, and their events, can differ: they are ranked by the
        // change in share, which is of the windows as a whole.
        Dictionary<string, string> Judged(JsonElement result) => result.GetProperty("changes").EnumerateArray().ToDictionary(
            c => c.GetProperty("value").GetString()!,
            c => string.Create(
                CultureInfo.InvariantCulture,
                $"z {Math.Round(c.GetProperty("zScore").GetDouble(), 2)} {c.GetProperty("significant").GetBoolean()}"));
        var (judgedBefore, judgedWhole) = (Judged(before), Judged(whole));
        var both = judgedBefore.Keys.Intersect(judgedWhole.Keys).Order(StringComparer.Ordinal).ToList();
        Assert.True(both.Count >= 3, $"{both.Count} values listed against both baselines");
        Assert.Equal(both.Select(v => $"{v} {judgedBefore[v]}"), both.Select(v => $"{v} {judgedWhole[v]}"));
    }

    [Theory]
    [InlineData("from=2026-12-25T12:00:00Z&to=2026-12-25T13:00:00Z", 3360)]
    [InlineData("from=2026-12-25T12:00:00Z&to=2026-12-25T12:05:00Z", 280)]
    public async Task Rate_change_leaves_out_request_ids_beside_one_logged_all_along(string spike, int events)
    {
        // A health check logs RequestId health every 10 s through both windows: it spans each window's sample but both
        // have it, so it doesn't say RequestId's values spread, and the requests' ids are left out (before, each was
        // compared and its request a significant change: q100 30/0 z 5.49).
        var data = await RateChangeBotsDatasetAsync();

        var result = await RateChangeAsync(data, spike);

        Assert.Equal((events, events, 4), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Empty(Changes(result));
    }

    [Fact]
    public async Task Rate_change_marks_values_that_come_and_go_as_chance_beside_one_seen_all_along()
    {
        // Sessions of 4 minutes come and go in both hours, each changing by its 29 events, and session stuck is seen
        // through both: one value seen across the windows doesn't make the others' turnover the change (before, every
        // session was significant).
        var data = await RateChangeBotsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-26T12:00:00Z&to=2026-12-26T13:00:00Z");

        Assert.Equal((3360, 3360, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        var changes = Changes(result);
        Assert.NotEmpty(changes);
        Assert.All(changes, c => Assert.StartsWith("Session=s", c, StringComparison.Ordinal));
        Assert.All(result.GetProperty("changes").EnumerateArray(), c => Assert.False(c.GetProperty("significant").GetBoolean()));
    }

    [Theory]
    [InlineData("from=2026-12-19T12:00:00Z&to=2026-12-19T13:00:00Z", 200, 3)]
    [InlineData("from=2026-12-18T12:15:00Z&to=2026-12-18T12:30:00Z", 202, 1)]
    public async Task Rate_change_of_errors_compares_two_codes_in_runs_beside_one_off_codes(string windows, int events, int baselineEvents)
    {
        // Errors only: W and X, each on a 20 s run, beside one-off codes in both windows. Only two codes are on more than
        // one event, too few to look like request ids (before, the one-off codes counted towards the four values that
        // can, and Code was left out). With so few errors in the baseline, the changes may be chance.
        var data = await RateChangeChurnDatasetAsync();

        var result = await RateChangeAsync(data, $"{windows}&filter={Uri.EscapeDataString("@Level = 'Error'")}");

        Assert.Equal((events, baselineEvents, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        var changes = Changes(result).Select(c => c[..c.LastIndexOf(' ')]).ToList();
        Assert.Contains("Code=W 100/0", changes);
        Assert.Contains("Code=X 100/0", changes);
    }

    [Fact]
    public async Task Rate_change_samples_a_value_in_the_middle_of_every_minute_at_400_events_a_minute()
    {
        // A search's 50 events span 7.5 s of the spike: the slices and minute buckets are each sampled at their own tenth
        // of the minute, so the 29th second is (before, only its first and last seconds were).
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-12T12:00:00Z&to=2026-12-12T13:00:00Z");

        Assert.Equal((24000, 6000, 5), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64(), result.GetProperty("properties").GetInt32()));
        Assert.Equal(["Upstream=payments 360/0 +0.015"], Changes(result));
    }

    [Fact]
    public async Task Rate_change_keeps_a_change_significant_beside_a_property_with_many_values()
    {
        // Failures from 2% to 3.5% (z 3.55) beside a ClientIp with about 1200 values: the 5% chance is shared among the
        // 5 properties, then among each one's values, so @Level's cut is 2.81 for its 2 values and only ClientIp's own is
        // high (4.46; before, one cut for every value, 4.10 here).
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-13T12:00:00Z&to=2026-12-13T13:00:00Z");

        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        Assert.Equal(["ClientIp=6.6.6.6 429/0 +0.143", "@Level=Information 2895/2940 -0.015", "@Level=Error 105/60 +0.015"], Changes(result));
        Assert.All(result.GetProperty("changes").EnumerateArray(), c => Assert.True(c.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_compares_a_property_whose_values_differ_but_one_repeats()
    {
        var data = await RateChangeRepeatsDatasetAsync();

        // A seventh of the spike from one address, whose other requests each have their own.
        var ips = await RateChangeAsync(data, "from=2026-12-04T12:00:00Z&to=2026-12-04T13:00:00Z");
        Assert.Equal((700, 600, 5), (ips.GetProperty("events").GetInt64(), ips.GetProperty("baselineEvents").GetInt64(), ips.GetProperty("properties").GetInt32()));
        Assert.Equal(["ClientIp=6.6.6.6 100/0 +0.143"], Changes(ips));

        // Three fifths of a two-minute spike from one session, against the whole two hours: the 20 other sessions in the
        // spike changed by two points each, on one event each, so they may be chance.
        var sessions = await RateChangeAsync(data, "from=2026-12-05T12:58:00Z&to=2026-12-05T13:00:00Z&baselineFrom=2026-12-05T11:00:00Z&baselineTo=2026-12-05T13:00:00Z");
        Assert.Equal((50, 1230, 5), (sessions.GetProperty("events").GetInt64(), sessions.GetProperty("baselineEvents").GetInt64(), sessions.GetProperty("properties").GetInt32()));
        Assert.True(sessions.GetProperty("truncated").GetBoolean());
        var changes = Changes(sessions);
        Assert.Equal(("Session=stuck 30/30 +0.576", 10), (changes[0], changes.Length));
        bool[] significant = [true, .. Enumerable.Repeat(false, 9)];
        Assert.Equal(significant, sessions.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_finds_a_burst_at_the_start_of_a_busy_second()
    {
        // The 30 s spike's buckets are seconds, which aren't counted again: the burst's second holds 600 events, the
        // failures the oldest of them.
        var data = await RateChangeRepeatsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2026-12-06T12:00:00Z&to=2026-12-06T12:00:30Z");

        Assert.Equal((630, 30), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        Assert.Equal(5, result.GetProperty("properties").GetInt32()); // the built-ins and Upstream: not RequestId
        Assert.Equal(
            ["@Level=Information 530/30 -0.159", "@Level=Error 100/0 +0.159", "Upstream=payments 100/0 +0.159"],
            Changes(result));
    }

    [Fact]
    public async Task Rate_change_breaks_ties_at_the_per_property_cut_by_events_then_value()
    {
        // Shard 1-15 on three spike events each (the same change, 3/45), none in the baseline: the 10 compared are 1-10, as
        // numbers, on every store; 11 changed as much, so the result is truncated.
        string Event(int hour, int minute, string extra = "") =>
            $$"""{ "timestamp": "2026-12-03T{{hour}}:{{minute:00}}:00Z", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{extra}} }""";

        var baseline = Enumerable.Range(0, 30).Select(i => Event(11, i));
        var spike = Enumerable.Range(0, 45).Select(i => Event(12, i, $", \"Shard\": {1 + (i % 15)}"));
        var data = await Backend.DatasetAsync("rate-change-ties", "[" + string.Join(",", baseline) + "]", "[" + string.Join(",", spike.Take(20)) + "]", "[" + string.Join(",", spike.Skip(20)) + "]");

        var result = await RateChangeAsync(data, RateSpike);

        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        // Ranked equal, so by value as JSON text.
        Assert.Equal(
            [.. new[] { 1, 10, 2, 3, 4, 5, 6, 7, 8, 9 }.Select(shard => $"Shard={shard} 3/0 +0.067")],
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

    // Analyses on ten days of 2027, over 11:00-13:00 (but 4 and 5 January: 12:00-13:00). 1 January: 15000 log lines an
    // hour, a third from session stuck and the rest in sessions of 4 minutes, 7 at a time. 2 January: jobs of 400 lines over 3 minutes, one after another, and in
    // the spike hour a runaway job's 400 lines over 12:20-12:38 on top. 3 January: ten jobs of 60 lines over 6 minutes
    // each hour, and in the spike hour a runaway job's 20 lines, one every 3 minutes. 4 and 5 January: 3000 requests an
    // hour, from 3 pods and Version v1 until 12:15 (4 January) or 12:10 (5 January), then from pods crash-looping (each
    // living 3 minutes, 3 at a time) and hotfix versions of 9 minutes each. 6 January: errors at 40% over 11:00-12:00
    // (200 requests), 80% over 12:00-12:30 (1000) and 60% over 12:30-13:00 (3000). 7 January: requests only over
    // 12:00-13:00, failing 10% then 30%. 8 January: Code 9007199254740992 on 60 requests over 11:00-12:00, then
    // 9007199254740993 on 60 over 12:00-13:00. 9 January: 30 log lines to a RequestId, and a health check's line with
    // RequestId health once a minute. 10 January: 20 requests over 11:00-12:00, one with Code X, and 1500 over
    // 12:00-13:00, 5 with Code X.
    private Task<Dataset> RateChangeWindowsDatasetAsync()
    {
        static string Event(DateTimeOffset at, string extra, bool failed = false) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{(failed ? """, "level": "Error" """ : "")}}{{extra}} }""";

        static DateTimeOffset Day(int day, int hour = 11) => new(2027, 1, day, hour, 0, 0, TimeSpan.Zero);
        List<string> lines = [];

        // 0.24 s apart: 15000 an hour.
        lines.AddRange(Enumerable.Range(0, 30000).Select(i =>
        {
            var (slot, seconds) = (i % 7, i * 0.24);
            return Event(Day(1).AddTicks(i * 24 * TimeSpan.TicksPerSecond / 100), $", \"Session\": \"{(i % 3 == 0 ? "stuck" : $"s{(int)((seconds + (slot * 34)) / 240)}-{slot}")}\"");
        }));

        // 0.45 s apart: 400 lines in 3 minutes.
        lines.AddRange(Enumerable.Range(0, 16000).Select(i => Event(Day(2).AddTicks(i * 45 * TimeSpan.TicksPerSecond / 100), $", \"Job\": \"j{i / 400}\"")));
        lines.AddRange(Enumerable.Range(0, 400).Select(i => Event(Day(2, 12).AddMinutes(20).AddTicks((i * 18 * TimeSpan.TicksPerMinute / 400) + (TimeSpan.TicksPerSecond / 10)), """, "Job": "runaway" """)));

        lines.AddRange(Enumerable.Range(0, 20).SelectMany(job => Enumerable.Range(0, 60).Select(i =>
            Event(Day(3).AddMinutes(6 * job).AddSeconds(6 * i), $", \"Job\": \"j{job}\""))));
        lines.AddRange(Enumerable.Range(0, 20).Select(i => Event(Day(3, 12).AddMinutes(3 * i).AddSeconds(90.5), """, "Job": "runaway" """)));

        // 1.2 s apart: 3000 an hour.
        foreach (var (day, steady) in new[] { (4, 900), (5, 600) })
        {
            lines.AddRange(Enumerable.Range(0, 3000).Select(i =>
            {
                var (slot, seconds) = (i % 3, i * 1.2);
                var (pod, version) = seconds < steady
                    ? ($"p{slot}", "v1")
                    : ($"c{slot}-{(int)((seconds - steady + (slot * 60)) / 180)}", $"v{2 + (int)((seconds - steady) / 540)}");
                return Event(Day(day, 12).AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10), $", \"Pod\": \"{pod}\", \"Version\": \"{version}\"");
            }));
        }

        lines.AddRange(Enumerable.Range(0, 200).Select(i => Event(Day(6).AddSeconds(i * 18), "", failed: i % 5 < 2)));
        lines.AddRange(Enumerable.Range(0, 1000).Select(i => Event(Day(6, 12).AddTicks(i * 18 * TimeSpan.TicksPerSecond / 10), "", failed: i % 5 < 4)));
        lines.AddRange(Enumerable.Range(0, 3000).Select(i => Event(Day(6, 12).AddMinutes(30).AddTicks(i * 6 * TimeSpan.TicksPerSecond / 10), "", failed: i % 5 < 3)));

        lines.AddRange(Enumerable.Range(0, 3000).Select(i => Event(Day(7, 12).AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10), "", failed: i % 10 < (i < 1500 ? 1 : 3))));

        lines.AddRange(Enumerable.Range(0, 120).Select(i => Event(Day(8).AddMinutes(i), $", \"Code\": {(i < 60 ? "9007199254740992" : "9007199254740993")}")));

        lines.AddRange(Enumerable.Range(0, 6000).Select(i => Event(Day(9).AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10), $", \"RequestId\": \"q{i / 30}\"")));
        lines.AddRange(Enumerable.Range(0, 120).Select(m => Event(Day(9).AddMinutes(m).AddSeconds(30.5), """, "RequestId": "health" """)));

        lines.AddRange(Enumerable.Range(0, 20).Select(i => Event(Day(10).AddMinutes(3 * i), i == 7 ? """, "Code": "X" """ : "")));
        lines.AddRange(Enumerable.Range(0, 1500).Select(i => Event(Day(10, 12).AddTicks(i * 24 * TimeSpan.TicksPerSecond / 10), i % 300 == 150 ? """, "Code": "X" """ : "")));

        // In batches of 15000: the first two are both of 1 January, so compaction has segments to merge.
        return Backend.DatasetAsync("rate-change-windows", [.. lines.Chunk(15000).Select(chunk => (Batch)("[" + string.Join(",", chunk) + "]"))]);
    }

    [Theory]
    [InlineData("from=2027-01-01T12:30:00Z&to=2027-01-01T13:00:00Z")]
    [InlineData("from=2027-01-01T12:30:00Z&to=2027-01-01T13:00:00Z&baselineFrom=2027-01-01T11:00:00Z&baselineTo=2027-01-01T13:00:00Z")]
    public async Task Rate_change_judges_busy_sessions_by_their_own_counts_against_an_identical_window(string windows)
    {
        // Sessions of 4 minutes, 7 at a time, beside session stuck, at 15000 lines an hour: each window's sessions came
        // and went, 96 lines each. An ordinary session's lines are the window's lines with a Session over its sessions
        // (each window's own count), not the most lines a session has in a sample of runs of 50 lines (a few; before,
        // every session was significant: 96/0 z 9.83, against the whole range 96/96 z 17.0).
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        Assert.Equal(5, result.GetProperty("properties").GetInt32());
        var changes = Changes(result);
        Assert.NotEmpty(changes);
        Assert.All(changes, c => Assert.StartsWith("Session=s", c, StringComparison.Ordinal));
        Assert.DoesNotContain(result.GetProperty("changes").EnumerateArray(), c => c.GetProperty("significant").GetBoolean());
    }

    [Theory]
    [InlineData("from=2027-01-02T12:00:00Z&to=2027-01-02T13:00:00Z")]
    [InlineData("from=2027-01-02T12:00:00Z&to=2027-01-02T12:30:00Z&baselineFrom=2027-01-02T11:00:00Z&baselineTo=2027-01-02T13:00:00Z")]
    public async Task Rate_change_judges_busy_jobs_by_their_own_counts_beside_a_runaway(string windows)
    {
        // Jobs of 400 lines in 3 minutes and a runaway over 12:20-12:38: only the runaway is significant (before, every
        // job only one window had was too: 400 lines against the most of a job in the sample, 50).
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        var changes = result.GetProperty("changes").EnumerateArray().ToList();
        Assert.StartsWith("Job=runaway ", Changes(result)[0], StringComparison.Ordinal);
        Assert.Equal([true, .. Enumerable.Repeat(false, changes.Count - 1)], changes.Select(c => c.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_judges_more_values_than_it_keeps_so_turnover_doesnt_crowd_out_a_runaway()
    {
        // Ten jobs of 60 lines in each hour, and a runaway job's 20 lines spread over the spike: the twenty jobs changed
        // more (0/60 and 60/0) but came and went as jobs do, may be chance; the runaway (z 4.47) is significant and
        // listed first (before, only the 10 values that changed most were judged, all jobs, and the runaway was left out).
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2027-01-03T12:00:00Z&to=2027-01-03T13:00:00Z");

        Assert.Equal((620, 600), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        var changes = result.GetProperty("changes").EnumerateArray().ToList();
        Assert.Equal("Job=runaway 20/0 +0.032", Changes(result)[0]);
        Assert.Equal([true, .. Enumerable.Repeat(false, changes.Count - 1)], changes.Select(c => c.GetProperty("significant").GetBoolean()));
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Theory]
    [InlineData(4, "12:15:00Z", 750)]
    [InlineData(5, "12:10:00Z", 500)]
    public async Task Rate_change_against_the_whole_range_judges_a_long_spike_by_the_baseline_outside_it(int day, string from, int steady)
    {
        // Pods and v1 ran through 12:00 to 12:15 (or 12:10), then pods crash-looped and hotfixes came and went; the spike
        // is the rest of the hour, the baseline the whole hour. The baseline outside the spike is sampled on its own, so
        // its pods and v1 ran through it: Pod is compared and they are significant, as are the crash-looping pods and
        // hotfixes (before, its whole-hour sample was mostly crash-looping pods: v1 0/1500 z -77 and the pods 0/250
        // z -28.6 read may be chance; with 10 minutes outside, Pod was left out as request ids).
        var data = await RateChangeWindowsDatasetAsync();

        var date = $"2027-01-0{day.ToString(CultureInfo.InvariantCulture)}";
        var result = await RateChangeAsync(data, $"from={date}T{from}&to={date}T13:00:00Z&baselineFrom={date}T12:00:00Z&baselineTo={date}T13:00:00Z&limit=100");

        Assert.Equal(6, result.GetProperty("properties").GetInt32());
        var changes = Changes(result).Zip(
            result.GetProperty("changes").EnumerateArray(),
            (c, e) => (Change: c[..c.LastIndexOf(' ')], Significant: e.GetProperty("significant").GetBoolean())).ToList();
        Assert.Equal(
            [.. Enumerable.Range(0, 3).Select(pod => $"Pod=p{pod} 0/{(steady + 2 - pod) / 3}"), $"Version=v1 0/{steady}"],
            changes.Select(c => c.Change).Where(c => c.StartsWith("Pod=p", StringComparison.Ordinal) || c.StartsWith("Version=v1 ", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.All(changes, c => Assert.True(c.Significant, c.Change));
    }

    [Fact]
    public async Task Rate_change_against_a_baseline_overlapping_part_of_the_spike_judges_each_outside_the_other()
    {
        // Errors at 40% over 11:00-12:00, 80% over 12:00-12:30 (the overlap) and 60% after: the spike's share (65%) is
        // under the baseline's (73%), as listed, but outside each other the spike's errors rose (60% against 40%, z 5.56).
        // A change whose judged z-score is the other way from the listed change isn't significant (before, it was).
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2027-01-06T12:00:00Z&to=2027-01-06T13:00:00Z&baselineFrom=2027-01-06T11:00:00Z&baselineTo=2027-01-06T12:30:00Z");

        Assert.Equal((4000, 1200), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        var error = result.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("value").GetString() == "Error");
        Assert.Equal("@Level=Error 2600/880 -0.083", Changes(result)[result.GetProperty("changes").EnumerateArray().ToList().IndexOf(error)]);
        Assert.Equal((5.56, false), (Math.Round(error.GetProperty("zScore").GetDouble(), 2), error.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_against_a_baseline_with_no_events_outside_the_spike_judges_nothing()
    {
        // Requests only from 12:00, and a baseline of 11:30-12:30: its events are all in the spike, so there is nothing
        // to judge the change by (before, every value on 5 events was significant, as against an empty window).
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2027-01-07T12:00:00Z&to=2027-01-07T13:00:00Z&baselineFrom=2027-01-07T11:30:00Z&baselineTo=2027-01-07T12:30:00Z");

        Assert.Equal((3000, 1500), (result.GetProperty("events").GetInt64(), result.GetProperty("baselineEvents").GetInt64()));
        Assert.Equal(["@Level=Information 2400/1350 -0.1", "@Level=Error 600/150 +0.1"], Changes(result));
        Assert.All(result.GetProperty("changes").EnumerateArray(), c =>
            Assert.Equal((JsonValueKind.Null, false), (c.GetProperty("zScore").ValueKind, c.GetProperty("significant").GetBoolean())));
    }

    [Fact]
    public async Task Rate_change_tells_integers_apart_past_double_precision()
    {
        // 2^53 and 2^53 + 1 are one double: the sample keyed them as one value that didn't change, and Code wasn't compared.
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2027-01-08T12:00:00Z&to=2027-01-08T13:00:00Z");

        Assert.Equal(["Code=9007199254740993 60/0 +1", "Code=9007199254740992 0/60 -1"], Changes(result));
    }

    [Theory]
    [InlineData("12:30:00Z", "12:31:00Z")]
    [InlineData("12:30:35Z", "12:31:20Z")]
    public async Task Rate_change_leaves_out_request_ids_in_a_short_spike_beside_a_health_check_against_the_whole_range(string from, string to)
    {
        // 30 lines to a request and a health check's line once a minute, which falls among a request's lines in the
        // minute's spike: lines of a value spread across the other window don't break a request's run; and isn't in the
        // 45 seconds' spike between two of them, where under one of its lines is expected. So RequestId is still left out
        // (before, the requests in the spike were compared and significant: q34 30/30 z 42.3 in the minute).
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, $"from=2027-01-09T{from}&to=2027-01-09T{to}&baselineFrom=2027-01-09T11:00:00Z&baselineTo=2027-01-09T13:00:00Z");

        Assert.Equal(4, result.GetProperty("properties").GetInt32());
        Assert.Empty(Changes(result));
    }

    [Fact]
    public async Task Rate_change_judges_a_change_on_few_events_by_an_exact_test()
    {
        // Code X on 1 of 20 baseline requests and 5 of 1500 in the spike: z -3.31, but under one event expected in the
        // baseline, and Fisher's exact test gives 0.077, chance (before, significant).
        var data = await RateChangeWindowsDatasetAsync();

        var result = await RateChangeAsync(data, "from=2027-01-10T12:00:00Z&to=2027-01-10T13:00:00Z");

        Assert.Equal(["Code=X 5/1 -0.047"], Changes(result));
        Assert.Equal((-3.31, false), (Math.Round(result.GetProperty("changes")[0].GetProperty("zScore").GetDouble(), 2), result.GetProperty("changes")[0].GetProperty("significant").GetBoolean()));
    }

    [Theory]
    [InlineData("from=2026-12-28T12:05:00Z&to=2026-12-28T12:55:00Z&baselineFrom=2026-12-28T12:00:00Z&baselineTo=2026-12-28T13:00:00Z")]
    [InlineData("from=2026-12-28T11:10:00Z&to=2026-12-28T12:50:00Z&baselineFrom=2026-12-28T11:00:00Z&baselineTo=2026-12-28T13:00:00Z")]
    [InlineData("from=2026-12-28T12:00:00Z&to=2026-12-28T13:00:00Z&baselineFrom=2026-12-28T12:05:00Z&baselineTo=2026-12-28T12:55:00Z")]
    public async Task Rate_change_against_the_whole_range_treats_sessions_cut_by_a_long_spikes_edges_as_ordinary(string windows)
    {
        // A spike dragged across most of the range: the baseline outside it is two slivers of 5 or 10 minutes, shorter
        // than many sessions, which its edges cut in two. A session cut so, ordinary on both sides, is ordinary (before,
        // the slivers' share of it made several significant: s240 6/21 z -7.43). So too the mirror, a spike holding a
        // baseline dragged across most of it: the spike outside it is two slivers (before, s240 21/6 z 7.43 and nine more
        // were significant).
        var data = await RateChangeWholeRangeDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        Assert.DoesNotContain(result.GetProperty("changes").EnumerateArray(), c => c.GetProperty("significant").GetBoolean());
    }

    // Analyses on days of 2028, over 11:00-13:00. 1 January: a line a second with Route, and jobs of 100 lines over 3
    // minutes every 4 minutes, but the one at 12:04 logs 400. 2 January (11:40-12:20): users of 24 lines over 2 minutes,
    // a new one every 30 seconds, but u10 (12:05) logs 144; User anonymous on 4 lines in 5 all along. 3 January: jobs of
    // 50 lines over 2.5 minutes every 3 minutes, from 11:00 and from 12:00; in the spike hour a huge job of 1000 lines
    // (12:10-12:20) and a medium one of 250 (12:35-12:45). 4 January: six jobs of 25 lines over 2 minutes in 11:00-12:00,
    // four in 12:00-13:00, and two runaways of 250 over 10 minutes. 5 January: jobs of 150 lines over 3 minutes, one after
    // another, and a runaway logging 5 lines in the 5 seconds before 12:00 and 400 over 5 minutes after. 6 January:
    // Version v1 until 11:59, then v2 for 10 minutes (a fifth failing), then hotfixes of 10 minutes each. 7 January: 26
    // jobs of 60 lines over 11:00-12:00, 27 over 12:00-13:00, and a runaway's 30 lines spread over the spike hour.
    // 8 January: 195 loggers of 100 lines each hour; target on 300 lines in 11:00-12:00 and 400 in 12:00-13:00. 9 January
    // (12:00-13:00): three lines a second, errors 2% but 4% over 12:05-12:55.
    private Task<Dataset> RateChangeOrdinaryDatasetAsync()
    {
        static string Event(DateTimeOffset at, string extra, bool failed = false) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "service": "api", "messageTemplate": "Handled request", "message": "Handled request"{{(failed ? """, "level": "Error" """ : "")}}{{extra}} }""";

        static DateTimeOffset Day(int day, int hour = 11) => new(2028, 1, day, hour, 0, 0, TimeSpan.Zero);
        static IEnumerable<DateTimeOffset> Spread(DateTimeOffset start, TimeSpan over, int count) =>
            Enumerable.Range(0, count).Select(i => start.AddTicks((over.Ticks * i / count) + (3 * TimeSpan.TicksPerSecond / 10)));
        List<string> lines = [];

        lines.AddRange(Enumerable.Range(0, 7200).Select(i => Event(Day(1).AddSeconds(i), $", \"Route\": \"/a{i % 5}\"")));
        lines.AddRange(Enumerable.Range(0, 30).SelectMany(job => Spread(Day(1).AddMinutes(4 * job), TimeSpan.FromMinutes(3), job == 16 ? 400 : 100)
            .Select(at => Event(at, $", \"Job\": \"j{job}\""))));

        lines.AddRange(Enumerable.Range(0, 80).SelectMany(user => Spread(Day(2).AddMinutes(40).AddSeconds(30 * user), TimeSpan.FromMinutes(2), user == 50 ? 144 : 24)
            .Select(at => Event(at, $", \"User\": \"u{user}\""))));
        lines.AddRange(Spread(Day(2).AddMinutes(40), TimeSpan.FromMinutes(40), 4 * 80 * 24).Select(at => Event(at, """, "User": "anonymous" """)));

        foreach (var hour in new[] { 11, 12 })
        {
            lines.AddRange(Enumerable.Range(0, 20).SelectMany(job => Spread(Day(3, hour).AddMinutes(3 * job), TimeSpan.FromMinutes(2.5), 50)
                .Select(at => Event(at, $", \"Job\": \"{(hour == 11 ? "b" : "s")}{job}\""))));
        }

        lines.AddRange(Spread(Day(3, 12).AddMinutes(10), TimeSpan.FromMinutes(10), 1000).Select(at => Event(at, """, "Job": "huge" """)));
        lines.AddRange(Spread(Day(3, 12).AddMinutes(35), TimeSpan.FromMinutes(10), 250).Select(at => Event(at, """, "Job": "medium" """)));

        lines.AddRange(Enumerable.Range(0, 6).SelectMany(job => Spread(Day(4).AddMinutes(10 * job), TimeSpan.FromMinutes(2), 25).Select(at => Event(at, $", \"Job\": \"b{job}\""))));
        lines.AddRange(new[] { 0, 25, 48, 58 }.SelectMany((minute, job) => Spread(Day(4, 12).AddMinutes(minute), TimeSpan.FromMinutes(2), 25).Select(at => Event(at, $", \"Job\": \"s{job}\""))));
        lines.AddRange(new[] { 12, 36 }.SelectMany((minute, job) => Spread(Day(4, 12).AddMinutes(minute), TimeSpan.FromMinutes(10), 250).Select(at => Event(at, $", \"Job\": \"runaway{job + 1}\""))));

        lines.AddRange(Enumerable.Range(0, 6000).Select(i => Event(Day(5).AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10), $", \"Job\": \"j{i / 150}\"")));
        lines.AddRange(Enumerable.Range(0, 5).Select(i => Event(Day(5, 12).AddSeconds(i - 5), """, "Job": "runaway" """)));
        lines.AddRange(Enumerable.Range(0, 400).Select(i => Event(Day(5, 12).AddMilliseconds((i * 800) + 200), """, "Job": "runaway" """)));

        lines.AddRange(Enumerable.Range(0, 6000).Select(i =>
        {
            var at = Day(6).AddTicks(i * 12 * TimeSpan.TicksPerSecond / 10);
            var minute = (at - Day(6)).TotalMinutes;
            var version = minute < 59 ? "v1" : $"v{2 + (int)((minute - 59) / 10)}";
            return Event(at, $", \"Version\": \"{version}\"", failed: version == "v2" && i % 5 == 0);
        }));

        lines.AddRange(Enumerable.Range(0, 53 * 60).Select(i =>
        {
            var (second, at) = (i >= 26 * 60, i % (26 * 60));
            return Event(Day(7, second ? 12 : 11).AddSeconds(at * (second ? 3600.0 / 1620 : 3600.0 / 1560)), $", \"Job\": \"j{i / 60}\"");
        }));
        lines.AddRange(Enumerable.Range(0, 30).Select(i => Event(Day(7, 12).AddSeconds(60 + (i * 115)), """, "Job": "runaway" """)));

        foreach (var hour in new[] { 11, 12 })
        {
            var start = Day(8, hour);
            lines.AddRange(Enumerable.Range(0, 195).SelectMany(logger => Enumerable.Range(0, 100).Select(i => Event(start.AddMilliseconds((logger * 18200) + (i * 100)), $", \"Logger\": \"logger{logger}\""))));
            var target = hour == 11 ? 300 : 400;
            lines.AddRange(Enumerable.Range(0, target).Select(i => Event(start.AddMilliseconds((3600000L * i / target) + 27), """, "Logger": "target" """)));
            lines.AddRange(Enumerable.Range(0, 500 - target).Select(i => Event(start.AddMilliseconds((3600000L * i / (500 - target)) + 45), $", \"Logger\": \"other{hour}\"")));
        }

        lines.AddRange(Enumerable.Range(0, 10800).Select(i =>
        {
            var at = Day(9, 12).AddTicks(i * TimeSpan.TicksPerSecond / 3);
            var high = at >= Day(9, 12).AddMinutes(5) && at < Day(9, 12).AddMinutes(55);
            return Event(at, $", \"Route\": \"/a{i % 7}\"", failed: i % (high ? 25 : 50) == 0);
        }));

        return Backend.DatasetAsync("rate-change-ordinary", [.. lines.Chunk(15000).Select(chunk => (Batch)("[" + string.Join(",", chunk) + "]"))]);
    }

    [Theory]
    [InlineData("from=2028-01-01T12:00:00Z&to=2028-01-01T12:15:00Z", "Job=j16 400/0 +0.25")]
    [InlineData("from=2028-01-02T12:00:00Z&to=2028-01-02T12:20:00Z", "User=u50 144/0 +0.029")]
    [InlineData("from=2028-01-03T12:00:00Z&to=2028-01-03T13:00:00Z", "Job=huge 1000/0 +0.444", "Job=medium 250/0 +0.111")]
    [InlineData("from=2028-01-04T12:00:00Z&to=2028-01-04T13:00:00Z", "Job=runaway1 250/0 +0.417", "Job=runaway2 250/0 +0.417")]
    public async Task Rate_change_measures_an_ordinary_value_by_the_others_not_itself_nor_a_dominant_or_runaway_one(string windows, params string[] significant)
    {
        // The size of an ordinary value is the mean of the others: not the value itself (a runaway among a few jobs was
        // a quarter of its own measure: j16 400/0 z 19.2), not a user anonymous on 4 lines in 5 (u50 144/0 z 9.6), and not
        // another runaway too large to be ordinary, found first (a huge job hid a medium one 5 times its peers, z 11.0;
        // two runaways 10 times their peers hid each other, z 9.68). Before, each was may be chance.
        var data = await RateChangeOrdinaryDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        Assert.Equal(significant, Changes(result).Where((_, i) => result.GetProperty("changes")[i].GetProperty("significant").GetBoolean()));
    }

    [Theory]
    [InlineData("from=2028-01-05T12:00:00Z&to=2028-01-05T13:00:00Z", "Job=runaway 400/5 +0.116")]
    [InlineData("from=2028-01-06T12:00:00Z&to=2028-01-06T13:00:00Z", "Version=v2 450/50 +0.133")]
    public async Task Rate_change_marks_a_value_cut_where_the_windows_meet_significant_unless_it_is_one_ordinary_value_carried_on(string windows, string value)
    {
        // A runaway of 405 lines started 5 seconds before the spike, among jobs of 150 (more than twice the largest of
        // them), and a bad deploy that replaced v1, which ran through the baseline (a steady baseline: its turnover is the
        // change itself): each is cut where the windows meet, and significant. Before, both were may be chance as
        // ordinary values carried across the edge (400/5 z 19.0; 450/50 z 18.7).
        var data = await RateChangeOrdinaryDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        var row = result.GetProperty("changes")[Array.IndexOf(Changes(result), value)];
        Assert.True(row.GetProperty("significant").GetBoolean());
    }

    [Fact]
    public async Task Rate_change_judges_hundreds_of_values_so_turnover_doesnt_crowd_out_a_runaway()
    {
        // 53 jobs of 60 lines, each only one hour has (a change of 3.6 to 3.8 points), and a runaway's 30 lines spread
        // over the spike (1.8 points, z 5.35): significant and first (before, the 50 values judged were all jobs, and the
        // runaway wasn't listed).
        var data = await RateChangeOrdinaryDatasetAsync();

        var result = await RateChangeAsync(data, "from=2028-01-07T12:00:00Z&to=2028-01-07T13:00:00Z");

        Assert.Equal("Job=runaway 30/0 +0.018", Changes(result)[0]);
        Assert.Equal([true, .. Enumerable.Repeat(false, result.GetProperty("changes").GetArrayLength() - 1)], result.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_counts_every_value_of_a_property_among_those_compared()
    {
        // 198 loggers; target from 300 to 400 of 20000 lines (z 3.81, p 0.00014): under the cut for 198 values and the
        // properties beside them, may be chance (before, the samples' estimate of the loggers was a few dozen, and it was
        // significant).
        var data = await RateChangeOrdinaryDatasetAsync();

        var result = await RateChangeAsync(data, "from=2028-01-08T12:00:00Z&to=2028-01-08T13:00:00Z");

        var target = result.GetProperty("changes")[Array.IndexOf(Changes(result), "Logger=target 400/300 +0.005")];
        Assert.Equal((3.81, false), (Math.Round(target.GetProperty("zScore").GetDouble(), 2), target.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_against_an_overlapping_baseline_lists_a_change_judged_by_half_a_point()
    {
        // Errors from 2% to 4% over 12:05-12:55, against the whole hour: as listed, 4% against 3.7% (a third of a point),
        // but as judged, 4% against the 2% outside the spike (z 4.12). Listed and significant (before, not listed at all).
        var data = await RateChangeOrdinaryDatasetAsync();

        var result = await RateChangeAsync(data, "from=2028-01-09T12:05:00Z&to=2028-01-09T12:55:00Z&baselineFrom=2028-01-09T12:00:00Z&baselineTo=2028-01-09T13:00:00Z");

        var error = result.GetProperty("changes")[Array.IndexOf(Changes(result), "@Level=Error 360/396 +0.003")];
        Assert.Equal((4.12, true), (Math.Round(error.GetProperty("zScore").GetDouble(), 2), error.GetProperty("significant").GetBoolean()));
    }

    // Sessions over 10:30-13:00 on 2 March 2029, with nothing changing: one starts every 10 s on average (at random), its
    // lines lognormal in number (median 15, sigma 1) over at most 90 s, each with a Path and, one in 50, an error.
    private Task<Dataset> RateChangeHeavyTailedDatasetAsync()
    {
        var day = new DateTimeOffset(2029, 3, 2, 0, 0, 0, TimeSpan.Zero);
        var random = new Random(7939);
        List<string> lines = [];
        var (at, id) = (day.AddHours(10.5), 0);
        while (at < day.AddHours(13))
        {
            at = at.AddSeconds(-10 * Math.Log(1 - random.NextDouble()));
            var count = Math.Max(1, (int)Math.Round(Math.Exp(Math.Log(15) + (Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble())))));
            var (session, length) = ($"s{id++}", Math.Min(count * 0.5, 90));
            for (var i = 0; i < count; i++)
            {
                var line = at.AddSeconds(length * random.NextDouble());
                if (line >= day.AddHours(13))
                {
                    break;
                }

                var path = new[] { "/a", "/a", "/a", "/b", "/b", "/c", "/d", "/e" }[random.Next(8)];
                var level = random.NextDouble() < 0.02 ? "Error" : "Information";
                lines.Add($$"""{ "timestamp": "{{line.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "level": "{{level}}", "messageTemplate": "req {Path}", "message": "req {{path}}", "Session": "{{session}}", "Path": "{{path}}" }""");
            }
        }

        return Backend.DatasetAsync("rate-change-heavy-tailed", [.. lines.Chunk(15000).Select(chunk => (Batch)("[" + string.Join(",", chunk) + "]"))]);
    }

    [Theory]
    [InlineData("from=2029-03-02T12:00:00Z&to=2029-03-02T12:10:00Z")]
    [InlineData("from=2029-03-02T12:00:00Z&to=2029-03-02T12:10:00Z&baselineFrom=2029-03-02T10:30:00Z&baselineTo=2029-03-02T13:00:00Z")]
    public async Task Rate_change_measures_heavy_tailed_sessions_by_the_long_ones_too(string windows)
    {
        // Nothing changed, so nothing is significant. An ordinary session is measured by the mean of the others, less
        // only the ones far larger than the rest (9 times their mean): before, every one over 3 times the mean of those
        // left was peeled off in turn, down to about twice the mean, and a long but ordinary session read as a
        // significant rise against the whole range.
        var data = await RateChangeHeavyTailedDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        Assert.DoesNotContain(result.GetProperty("changes").EnumerateArray(), c => c.GetProperty("significant").GetBoolean());
    }

    // Analyses on days of 2029. 1 January: 1000 events over 10:00-11:00, 2000 over 11:00-12:00 and 9000 over 12:00-13:00,
    // message template target on 10, 121 and 360 of them, and in 11:00-12:00, 500 other templates on 3 events each.
    // 2 January (no service): 20000 events each hour; target on 300 then 408, and 350 templates only 11:00-12:00 has and 350
    // only 12:00-13:00 has, on 20 each. 3 January: 10 events over 11:00-11:10 with Code c0-c9, and 10 over 11:10-11:20, 7
    // with Code 503 and s0-s2. 4 January: 20 events over 12:00-12:05, 9 with Code 503 and the rest ok; 500 over 12:05-12:55,
    // each with its own Code; 20 over 12:55-13:00 with Code ok. 5 January (11:00-13:00): three lanes of jobs of 100 lines
    // over 3 minutes, one after another, a line every 3 s, and two runaways of 250 lines over 3 minutes cut 50/200 at
    // 12:20 and 200/50 at 12:35. 6 and 7 January (11:00-13:00, each hour's events in its first 59 minutes): 20000 events each
    // hour, target on 300 then 400, and 498 (6 January) or 499 (7 January) templates on one event each in 12:00-13:00.
    // 8 and 9 January (likewise, no service): 30 templates on 100 events each hour, target on 100 then 155, and 200
    // (8 January) or 240 (9 January) templates on one event each, in each hour.
    private Task<Dataset> RateChangeFamilyDatasetAsync()
    {
        static string Event(DateTimeOffset at, string template, string extra = "", bool service = true) =>
            $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", {{(service ? "\"service\": \"api\", " : "")}}"messageTemplate": "{{template}}", "message": "{{template}}"{{extra}} }""";

        static DateTimeOffset Day(int day, int hour) => new(2029, 1, day, hour, 0, 0, TimeSpan.Zero);
        static IEnumerable<DateTimeOffset> Spread(DateTimeOffset start, TimeSpan over, int count) =>
            Enumerable.Range(0, count).Select(i => start.AddTicks((over.Ticks * i / count) + (3 * TimeSpan.TicksPerSecond / 10)));
        static List<string> Shuffled(IEnumerable<string> templates, int events, int seed)
        {
            var random = new Random(seed);
            List<string> all = [.. templates];
            all.AddRange(Enumerable.Repeat("ok", events - all.Count));
            return [.. all.Select(t => (Key: random.Next(), Template: t)).OrderBy(t => t.Key).Select(t => t.Template)];
        }

        List<string> lines = [];
        foreach (var (hour, events, target, others) in new[] { (10, 1000, 10, 0), (11, 2000, 121, 500), (12, 9000, 360, 0) })
        {
            var templates = Shuffled(Enumerable.Repeat("target", target).Concat(Enumerable.Range(0, 3 * others).Select(i => $"template{i / 3}")), events, hour);
            lines.AddRange(Spread(Day(1, hour), TimeSpan.FromHours(1), events).Select((at, i) => Event(at, templates[i])));
        }

        foreach (var (hour, prefix, target) in new[] { (11, "before", 300), (12, "after", 408) })
        {
            var templates = Shuffled(Enumerable.Repeat("target", target).Concat(Enumerable.Range(0, 350 * 20).Select(i => $"{prefix}{i / 20}")), 20000, hour);
            lines.AddRange(Spread(Day(2, hour), TimeSpan.FromHours(1), 20000).Select((at, i) => Event(at, templates[i], service: false)));
        }

        lines.AddRange(Spread(Day(3, 11), TimeSpan.FromMinutes(10), 10).Select((at, i) => Event(at, "req", $", \"Code\": \"c{i}\"")));
        lines.AddRange(Spread(Day(3, 11).AddMinutes(10), TimeSpan.FromMinutes(10), 10).Select((at, i) => Event(at, "req", $", \"Code\": \"{(i < 7 ? "503" : $"s{i - 7}")}\"")));

        lines.AddRange(Spread(Day(4, 12), TimeSpan.FromMinutes(5), 20).Select((at, i) => Event(at, "req", $", \"Code\": \"{(i < 9 ? "503" : "ok")}\"")));
        lines.AddRange(Spread(Day(4, 12).AddMinutes(5), TimeSpan.FromMinutes(50), 500).Select((at, i) => Event(at, "req", $", \"Code\": \"x{i}\"")));
        lines.AddRange(Spread(Day(4, 12).AddMinutes(55), TimeSpan.FromMinutes(5), 20).Select(at => Event(at, "req", ", \"Code\": \"ok\"")));

        for (var lane = 0; lane < 3; lane++)
        {
            for (var start = Day(5, 11).AddMinutes(lane); start < Day(5, 13); start = start.AddMinutes(3))
            {
                lines.AddRange(Spread(start, TimeSpan.FromMinutes(3), 100).Where(at => at < Day(5, 13)).Select(at => Event(at, "step", $", \"Job\": \"j{lane}-{start:HHmm}\"")));
            }
        }

        lines.AddRange(Spread(Day(5, 12).AddMinutes(20).AddSeconds(-36), TimeSpan.FromMinutes(3), 250).Select(at => Event(at, "step", """, "Job": "runaway1" """)));
        lines.AddRange(Spread(Day(5, 12).AddMinutes(35).AddSeconds(-144), TimeSpan.FromMinutes(3), 250).Select(at => Event(at, "step", """, "Job": "runaway2" """)));
        lines.AddRange(Spread(Day(5, 11), TimeSpan.FromHours(2), 2400).Select(at => Event(at, "tick")));

        foreach (var (day, singles) in new[] { (6, 498), (7, 499) })
        {
            foreach (var (hour, target) in new[] { (11, 300), (12, 400) })
            {
                var templates = Shuffled(Enumerable.Repeat("target", target).Concat(Enumerable.Range(0, hour == 12 ? singles : 0).Select(i => $"single{i}")), 20000, day + hour);
                lines.AddRange(Spread(Day(day, hour), TimeSpan.FromMinutes(59), 20000).Select((at, i) => Event(at, templates[i])));
            }
        }

        foreach (var (day, singles) in new[] { (8, 200), (9, 240) })
        {
            foreach (var (hour, target) in new[] { (11, 100), (12, 155) })
            {
                var random = new Random(day + hour);
                List<string> templates =
                [
                    .. Enumerable.Range(0, 30 * 100).Select(i => $"steady{i / 100}"),
                    .. Enumerable.Repeat("target", target),
                    .. Enumerable.Range(0, singles).Select(i => $"once{hour}-{i}"),
                ];
                templates = [.. templates.Select(t => (Key: random.Next(), Template: t)).OrderBy(t => t.Key).Select(t => t.Template)];
                lines.AddRange(Spread(Day(day, hour), TimeSpan.FromMinutes(59), templates.Count).Select((at, i) => Event(at, templates[i], service: false)));
            }
        }

        return Backend.DatasetAsync("rate-change-family", [.. lines.Chunk(15000).Select(chunk => (Batch)("[" + string.Join(",", chunk) + "]"))]);
    }

    [Fact]
    public async Task Rate_change_against_a_baseline_overlapping_part_of_the_spike_fetches_values_by_their_judged_change()
    {
        // As judged, target rose from 1% (10:00-11:00) to 4% (12:00-13:00), z 4.77; as listed, the windows share
        // 11:00-12:00, and it barely moved (0.006 points), less than 500 templates only the shared hour has, which each
        // changed by 0.07 points. Fetched, listed and significant, with nothing truncated (before, crowded out of the
        // 500 values fetched, unlisted, and the response not truncated).
        var data = await RateChangeFamilyDatasetAsync();

        var result = await RateChangeAsync(data, "from=2029-01-01T11:00:00Z&to=2029-01-01T13:00:00Z&baselineFrom=2029-01-01T10:00:00Z&baselineTo=2029-01-01T12:00:00Z");

        var target = result.GetProperty("changes")[Array.IndexOf(Changes(result), "@EventType=target 481/131 +0")];
        Assert.Equal((4.77, true), (Math.Round(target.GetProperty("zScore").GetDouble(), 2), target.GetProperty("significant").GetBoolean()));
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Rate_change_counts_values_past_those_it_fetches_among_those_compared()
    {
        // 702 message templates: target from 300 to 408 of 20000 (z 4.09, p 0.000042), over the 0.05 / (2 x 702) each of
        // them has: may be chance, the 704 templates on 5 events or more counted by the store past the 500 fetched
        // (RateChangeTests has samples that miss them).
        var data = await RateChangeFamilyDatasetAsync();

        var result = await RateChangeAsync(data, "from=2029-01-02T12:00:00Z&to=2029-01-02T13:00:00Z");

        var target = result.GetProperty("changes")[Array.IndexOf(Changes(result), "@EventType=target 408/300 +0.005")];
        Assert.Equal((4.09, false), (Math.Round(target.GetProperty("zScore").GetDouble(), 2), target.GetProperty("significant").GetBoolean()));
    }

    [Theory]
    [InlineData("from=2029-01-03T11:10:00Z&to=2029-01-03T11:20:00Z", "Code=503 7/0 +0.7")]
    [InlineData("from=2029-01-04T12:00:00Z&to=2029-01-04T12:55:00Z&baselineFrom=2029-01-04T12:05:00Z&baselineTo=2029-01-04T13:00:00Z", "Code=503 9/0 +0.017")]
    public async Task Rate_change_counts_only_values_that_could_be_significant_among_those_compared(string windows, string value)
    {
        // 10 events in each window, Code 503 on 7 of the spike's (Fisher's p 0.0031) beside 13 codes on one event each,
        // which can't be significant; and 9 of 20 outside the overlap of windows overlapping in part (p 0.0012), beside
        // 500 codes only the overlap has, which have no change as judged. Each is one of 2 values or fewer that could
        // be: significant (before, one of 14, and of 500).
        var data = await RateChangeFamilyDatasetAsync();

        var result = await RateChangeAsync(data, windows);

        Assert.True(result.GetProperty("changes")[Array.IndexOf(Changes(result), value)].GetProperty("significant").GetBoolean());
    }

    [Theory]
    [InlineData("2029-01-06", "@EventType=target 400/300 +0.005", 3.81)]
    [InlineData("2029-01-07", "@EventType=target 400/300 +0.005", 3.81)]
    [InlineData("2029-01-08", "@EventType=target 155/100 +0.016", 3.38)]
    [InlineData("2029-01-09", "@EventType=target 155/100 +0.016", 3.38)]
    public async Task Rate_change_counts_values_that_could_be_significant_the_same_past_those_it_fetches(string day, string value, double z)
    {
        // 500 or 501 message templates (target, the common one and 498 or 499 on one event each), and 431 or 511 (30
        // steady, target, and 400 or 480 on one event each): a template on one event can't be significant, fetched or
        // not, so target is one of the same 2 or 31 either way and significant (before, past the 500 fetched, one of
        // every template: 501 or 511, and may be chance).
        var data = await RateChangeFamilyDatasetAsync();

        var result = await RateChangeAsync(data, $"from={day}T12:00:00Z&to={day}T13:00:00Z");

        var target = result.GetProperty("changes")[Array.IndexOf(Changes(result), value)];
        Assert.Equal((z, true), (Math.Round(target.GetProperty("zScore").GetDouble(), 2), target.GetProperty("significant").GetBoolean()));
    }

    [Fact]
    public async Task Rate_change_marks_two_runaways_cut_where_the_windows_meet_significant()
    {
        // Two jobs of 250 lines (2.5 times their peers), one cut 50/200 by the spike's start and one 200/50 by its end,
        // against the whole range: each significant, as either alone is (before, each was the other's measure of an
        // ordinary value cut where the windows meet, and both were may be chance).
        var data = await RateChangeFamilyDatasetAsync();

        var result = await RateChangeAsync(data, "from=2029-01-05T12:20:00Z&to=2029-01-05T12:35:00Z&baselineFrom=2029-01-05T11:00:00Z&baselineTo=2029-01-05T13:00:00Z");

        var changes = result.GetProperty("changes").EnumerateArray().ToList();
        Assert.All(
            new[] { "runaway1", "runaway2" },
            job => Assert.Equal((200L, 250L, true), changes.Where(c => c.GetProperty("value").ValueKind == JsonValueKind.String && c.GetProperty("value").GetString() == job)
                .Select(c => (c.GetProperty("events").GetInt64(), c.GetProperty("baselineEvents").GetInt64(), c.GetProperty("significant").GetBoolean())).Single()));
    }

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
