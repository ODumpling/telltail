using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>GET /api/events/rate-change</c>: validation, access and the row cap. What it ranks, on every store, is
/// <see cref="StorageConformanceTests{TBackend}"/> (RateChange); timeouts, cancellation and the range limit are there
/// too (Limits).
/// </summary>
public sealed class RateChangeTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private const string Spike = "from=2026-12-03T12:00:00Z&to=2026-12-03T13:00:00Z";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Theory]
    [InlineData("", "from", "Give the spike window's from and to.")]
    [InlineData("from=2026-12-03T12:00:00Z", "from", "Give the spike window's from and to.")]
    [InlineData("from=2026-12-03T12:00:00Z&to=2026-12-03T12:00:00Z", "from", "From must be before to.")]
    [InlineData(Spike + "&baselineFrom=2026-12-03T10:00:00Z", "baselineFrom", "Give both baselineFrom and baselineTo, or neither for the window just before from.")]
    [InlineData(Spike + "&baselineFrom=2026-12-03T11:00:00Z&baselineTo=2026-12-03T10:00:00Z", "baselineFrom", "BaselineFrom must be before baselineTo.")]
    [InlineData("from=0001-01-01T00:10:00Z&to=0001-01-01T01:00:00Z", "baselineFrom", "There is no window as long before from; give baselineFrom and baselineTo.")]
    [InlineData(Spike + "&baselineFrom=2026-12-03T12:00:00Z&baselineTo=2026-12-03T13:00:00Z", "baselineFrom", "The baseline is the spike window itself; compare it with another window.")]
    [InlineData(Spike + "&limit=0", "limit", "The limit must be from 1 to 100.")]
    [InlineData(Spike + "&limit=101", "limit", "The limit must be from 1 to 100.")]
    public async Task Invalid_requests_are_400(string query, string key, string message)
    {
        var response = await _client.GetAsync("/api/events/rate-change?" + query, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(message, problem.GetProperty("errors").GetProperty(key)[0].GetString());
    }

    [Fact]
    public async Task An_invalid_filter_is_400_with_a_position()
    {
        var response = await _client.GetAsync($"/api/events/rate-change?{Spike}&filter={Uri.EscapeDataString("Elapsed > ")}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("filter", out _));
        Assert.True(problem.TryGetProperty("position", out _));
    }

    [Fact]
    public async Task Anonymous_is_401_and_a_read_only_api_key_can_analyse()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/events/rate-change?" + Spike, Ct)).StatusCode);

        var created = await _client.PostAsJsonAsync("/api/apikeys", new { title = "rate reader", permissions = new[] { "read" } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        var reader = factory.CreateClient();
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/events/rate-change?" + Spike, Ct)).StatusCode);
    }

    [Fact]
    public async Task Caps_values_at_the_row_limit()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "2" });
        var client = server.CreateAuthenticatedClient();
        var events = string.Join(",", Enumerable.Range(0, 9).Select(i =>
            $$"""{ "timestamp": "2026-12-03T12:{{i:00}}:00Z", "message": "m", "Shard": "s{{i % 3}}" }"""));
        (await client.PostAsync("/api/ingest/json", new StringContent($"[{events}]", Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        // @Level Information, @EventType and Shard's three values (on 3 events each, so they repeat) all rose from
        // nothing; two are returned.
        Assert.Equal(2, result.GetProperty("changes").GetArrayLength());
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Significant_changes_come_first_and_unchanged_values_are_left_out()
    {
        // 20 events an hour. Color: red 6 then 14, blue the rest (a 40 point swing whose z-score, 2.53, is under the
        // 2.58 that the five values compared need). Code=503 on 7 spike events (35 points, z 2.91; with so few events
        // Fisher's exact test decides, p 0.0083, under the 0.01 each value has; on 6 events, p 0.020, it would be chance).
        // Team: core on every event.
        await using var server = TellTailFactory.With(new Dictionary<string, string>());
        var client = server.CreateAuthenticatedClient();
        var events = Enumerable.Range(0, 20).Select(i => Event(11, i, $"\"Color\": \"{(i < 6 ? "red" : "blue")}\""))
            .Concat(Enumerable.Range(0, 20).Select(i => Event(12, i, $"\"Color\": \"{(i < 14 ? "red" : "blue")}\"" + (i % 3 == 0 && i < 21 ? ", \"Code\": 503" : ""))));
        await IngestAsync(client, events);

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        // The four built-ins (always), Code and Color; Team didn't change, so it isn't compared. No 0 point rows.
        Assert.Equal(6, result.GetProperty("properties").GetInt32());
        Assert.Equal(["Code=503 7/0 +0.35 z2.91 significant", "Color=red 14/6 +0.4 z2.53", "Color=blue 6/14 -0.4 z-2.53"], Changes(result));
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Changes_on_a_few_events_are_not_significant_whatever_their_z_score()
    {
        // 600 baseline events from a bot, and 20 spike events, 10 from the bot and 2 from each of u0-u4: each of those 5
        // users' share rose 10 points, z 7.76 (far over the cut for the 6 values), on 2 events.
        await using var server = TellTailFactory.With(new Dictionary<string, string>());
        var client = server.CreateAuthenticatedClient();
        var start = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        var events = Enumerable.Range(0, 600).Select(i => At(start.AddSeconds(i * 6), "\"User\": \"bot\""))
            .Concat(Enumerable.Range(0, 20).Select(i => At(start.AddHours(1).AddMinutes(i), $"\"User\": \"{(i < 10 ? $"u{i / 2}" : "bot")}\"")));
        await IngestAsync(client, events);

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        Assert.Equal(
            ["User=bot 10/600 -0.5 z-17.46 significant", .. Enumerable.Range(0, 5).Select(user => $"User=u{user} 2/0 +0.1 z7.76")],
            Changes(result));
        Assert.False(result.GetProperty("truncated").GetBoolean());
    }

    [Theory]
    [InlineData(1, 60, 0, 600, false)] // z 3.16
    [InlineData(2, 60, 0, 600, false)] // z 4.48
    [InlineData(4, 4, 0, 0, false)] // z null: no baseline events
    [InlineData(5, 5, 0, 0, true)]
    [InlineData(5, 60, 0, 600, true)] // z 7.1
    [InlineData(0, 60, 5, 600, false)] // z -0.97
    [InlineData(5, 1500, 1, 20, false)] // z -3.31, but under 1 event expected in the baseline: Fisher's p 0.0765
    [InlineData(60, 1500, 6, 20, true)] // z -12.3, Fisher's p far under 0.05
    [InlineData(150, 1500, 100, 2000, true)] // z 5.68, enough events expected in every cell: the z-score decides
    [InlineData(110, 1500, 120, 2000, false)] // z 1.52
    public void A_change_is_significant_on_five_events_with_a_large_enough_z_score(long events, long total, long baselineEvents, long baselineTotal, bool significant)
    {
        var z = RateChangeEndpoints.ZScore(events, total, baselineEvents, baselineTotal);

        Assert.Equal(significant, RateChangeEndpoints.IsSignificant(events, total, baselineEvents, baselineTotal, z, 1));
    }

    [Theory]
    [InlineData(5, 1500, 1, 20, 0.0765)]
    [InlineData(3, 3, 0, 3, 0.1)]
    [InlineData(0, 10, 0, 10, 1)]
    [InlineData(10, 10, 0, 10, 0.00001)]
    public void Fishers_exact_test_is_two_sided(long events, long total, long baselineEvents, long baselineTotal, double p) =>
        Assert.Equal(p, RateChangeEndpoints.FisherExact(events, total, baselineEvents, baselineTotal), 4);

    [Fact]
    public void The_z_score_a_change_needs_grows_with_the_values_compared()
    {
        Assert.Equal(
            [1.96, 1.96, 2.241, 2.807, 3.481, 4.056],
            new[] { 0, 1, 2, 10, 100, 1000 }.Select(compared => Math.Round(RateChangeEndpoints.SignificantZ(compared), 3)));
    }

    [Fact]
    public async Task Values_per_property_are_capped_while_others_wait()
    {
        // Region us replaces eu; Shard s0 gives way to s1-s5 (4 events each); Zone z1 is new on 4 spike events.
        await using var server = TellTailFactory.With(new Dictionary<string, string>());
        var client = server.CreateAuthenticatedClient();
        var events = Enumerable.Range(0, 20).Select(i => Event(11, i, "\"Region\": \"eu\", \"Shard\": \"s0\""))
            .Concat(Enumerable.Range(0, 20).Select(i => Event(12, i, $"\"Region\": \"us\", \"Shard\": \"s{1 + (i % 5)}\"" + (i < 4 ? ", \"Zone\": \"z1\"" : ""))));
        await IngestAsync(client, events);

        // Three of Shard's six changes, then Zone's (ranked after all of Shard's) rather than a fourth.
        var capped = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike + "&limit=6", Ct);
        Assert.Equal(
            ["Region=us 20/0 +1 z6.32 significant", "Region=eu 0/20 -1 z-6.32 significant", "Shard=s0 0/20 -1 z-6.32 significant", "Shard=s1 4/0 +0.2 z2.11", "Shard=s2 4/0 +0.2 z2.11", "Zone=z1 4/0 +0.2 z2.11"],
            Changes(capped));
        Assert.True(capped.GetProperty("truncated").GetBoolean());

        // With room for every change, all of them in order.
        var all = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);
        Assert.Equal(
            [
                "Region=us 20/0 +1 z6.32 significant", "Region=eu 0/20 -1 z-6.32 significant", "Shard=s0 0/20 -1 z-6.32 significant", "Shard=s1 4/0 +0.2 z2.11", "Shard=s2 4/0 +0.2 z2.11",
                "Shard=s3 4/0 +0.2 z2.11", "Shard=s4 4/0 +0.2 z2.11", "Shard=s5 4/0 +0.2 z2.11", "Zone=z1 4/0 +0.2 z2.11",
            ],
            Changes(all));
        Assert.False(all.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task A_value_past_the_ten_compared_that_a_filter_cant_name_still_truncates()
    {
        // Shard 1-10 on three spike events each (in turn, so each is seen across the spike: not a request id), then an
        // object on two and 11 on one; none in the baseline. The value after the ten compared is the object (not
        // returned), but 11 after it changed enough to report.
        await using var server = TellTailFactory.With(new Dictionary<string, string>());
        var client = server.CreateAuthenticatedClient();
        var shards = Enumerable.Range(0, 30).Select(i => $"{1 + (i % 10)}").Concat(["""{ "a": 1 }""", """{ "a": 1 }""", "11"]).ToList();
        var events = Enumerable.Range(0, 33).Select(i => Event(11, i, "\"Color\": \"red\""))
            .Concat(shards.Select((shard, i) => Event(12, i, $"\"Color\": \"red\", \"Shard\": {shard}")));
        await IngestAsync(client, events);

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        // Ranked equal, so by value as JSON text.
        Assert.Equal([.. new[] { 1, 10, 2, 3, 4, 5, 6, 7, 8, 9 }.Select(shard => $"Shard={shard} 3/0 +0.091")], Changes(result).Where(c => c.StartsWith("Shard=", StringComparison.Ordinal)).Select(c => c[..c.LastIndexOf(" z", StringComparison.Ordinal)]));
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task An_analysis_that_waits_too_long_for_its_turn_is_a_busy_503()
    {
        // Half of Query:Timeout (from the start of the request) is the longest an analysis waits for one of the gate's turns.
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:Timeout"] = "00:00:00.4" });
        var client = server.CreateAuthenticatedClient();
        var gate = server.Services.GetRequiredService<RateChangeGate>();
        var held = new List<RateChangeGate.Analysis>();
        for (var i = 0; i < RateChangeGate.Analyses; i++)
        {
            held.Add(Assert.IsType<RateChangeGate.Analysis>(await gate.EnterAsync(TimeSpan.Zero, Ct)));
        }

        using (var busy = await client.GetAsync("/api/events/rate-change?" + Spike, Ct))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
            var problem = await busy.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(("busy", "Other rate change analyses are running. Try again in a moment."), (problem.GetProperty("code").GetString(), problem.GetProperty("detail").GetString()));
        }

        // One turn free: the next analysis runs.
        held[0].Dispose();
        held[0].Dispose(); // once only
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/events/rate-change?" + Spike, Ct)).StatusCode);

        // It gave its turn back, and disposing twice gave back one: one turn free, not two.
        using (var again = await gate.EnterAsync(TimeSpan.FromSeconds(2), Ct))
        {
            Assert.NotNull(again);
            Assert.Null(await gate.EnterAsync(TimeSpan.FromMilliseconds(100), Ct));
        }

        held[1].Dispose();
    }

    [Fact]
    public async Task Windows_near_the_earliest_time_with_an_offset_are_read_in_utc()
    {
        // 01:00-06:00 at -05:00 on 1 January of year 1 is 06:00-11:00 UTC; its period before, read at the offset, started
        // before the earliest time there is (before, a 500).
        var response = await _client.GetAsync("/api/events/rate-change?from=0001-01-01T01:00:00-05:00&to=0001-01-01T06:00:00-05:00", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("0001-01-01T01:00:00.0000000+00:00", result.GetProperty("baselineFrom").GetDateTimeOffset().ToString("O", CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_change_of_exactly_half_a_point_is_listed_either_way()
    {
        // 200 events in each hour, errors 2 then 3: both shares changed by exactly half a point, where 0.015 - 0.01 in
        // doubles is just under it and 0.985 - 0.99 just over (before, only Information was listed).
        await using var server = TellTailFactory.With(new Dictionary<string, string>());
        var client = server.CreateAuthenticatedClient();
        var start = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        await IngestAsync(client, Enumerable.Range(0, 400).Select(i =>
            At(start.AddSeconds(i * 18), $"\"level\": \"{((i < 200 ? i < 2 : i < 203) ? "Error" : "Information")}\"")));

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        Assert.Equal(
            ["@Level=Information 197/198 -0.005", "@Level=Error 3/2 +0.005"],
            Changes(result).Select(c => c[..c.IndexOf(" z", StringComparison.Ordinal)]));
    }

    [Fact]
    public async Task A_query_that_fails_stops_the_others_before_the_analysis_ends()
    {
        // Jobs of 5 minutes beside one stuck (so Job is compared, comes and goes, and its reference counts are queried); each per-value query fails
        // once a reference count has started, which waits until it is cancelled. The failure is the response (400, as a
        // store's archive limit is), and the reference counts were cancelled and had ended by then (before, the gate
        // was released with them still running, and their slot's semaphore disposed under them).
        var running = new FailingQuery.Counts();
        await using var server = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton(sp => new FailingQuery(sp.GetRequiredService<DuckDbEventStore>(), running));
            services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<FailingQuery>());
        });
        var client = server.CreateAuthenticatedClient();
        var start = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        await IngestAsync(client, Enumerable.Range(0, 360).Select(i => At(start.AddSeconds(i * 20), $"\"Job\": \"{(i % 3 == 0 ? "stuck" : $"j{i / 15}")}\"")));

        using var response = await client.GetAsync("/api/events/rate-change?" + Spike, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Injected per-value failure", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
        Assert.True(running.Started > 0);
        Assert.Equal((running.Started, 0), (running.Cancelled, running.Active));
    }

    [Fact]
    public void Fishers_exact_test_of_a_large_table_sums_only_its_tails()
    {
        // 20,000 events of 20,000 against none of 100,000,000: one split of each 20,001 a loop over all of them reads;
        // the tails are a few terms either side of the mode (expected 4).
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.Equal(0, RateChangeEndpoints.FisherExact(20_000, 20_000, 0, 100_000_000), 12);
        Assert.Equal(1, RateChangeEndpoints.FisherExact(5, 100_000_000, 5, 100_000_000), 9);
        Assert.Equal(0.0765, RateChangeEndpoints.FisherExact(5, 1500, 1, 20), 4);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(1));
    }

    [Theory]
    // 5 events, all in the spike, of windows of 10^8 events: each split is about 1/32 likely, 0 in the spike a little
    // less than 5 (the spike is larger), so both ends count (before, 0.03125: one rounding step of ln(10^8!) is larger
    // than the difference, and the other tail was left out). Then the windows swapped, 6 events, and the mode at 10^9:
    // every split is as unlikely as the most likely one or less (before, 0.754).
    [InlineData(5, 100_000_001, 0, 100_000_000, 0.0625)]
    [InlineData(0, 100_000_000, 5, 100_000_001, 0.0625)]
    [InlineData(0, 100_000_000, 6, 100_000_001, 0.03125)]
    [InlineData(6, 100_000_001, 0, 100_000_000, 0.03125)]
    [InlineData(4, 1_000_000_000, 5, 1_000_000_001, 1)]
    [InlineData(5, 1_000_000_001, 4, 1_000_000_000, 1)]
    [InlineData(1, 1_000_000_000_000, 7, 1_000_000_000_000, 0.0703125)]
    // A window of 7 events against a value on half of 10^15 events (each split 7 in or 0 in 1/128 likely), and its
    // mirrors: windows swapped, the value and the rest swapped (before, 0.057); then on 0.74 of them, 0.26^7.
    [InlineData(0, 7, 500_000_000_000_000, 1_000_000_000_000_000, 0.015625)]
    [InlineData(500_000_000_000_000, 1_000_000_000_000_000, 0, 7, 0.015625)]
    [InlineData(7, 7, 500_000_000_000_000, 1_000_000_000_000_000, 0.015625)]
    [InlineData(500_000_000_000_000, 1_000_000_000_000_000, 7, 7, 0.015625)]
    [InlineData(0, 7, 740_000_000_000_000, 1_000_000_000_000_000, 0.0000803181)]
    [InlineData(7, 7, 260_000_000_000_000, 1_000_000_000_000_000, 0.0000803181)]
    public void Fishers_exact_test_of_a_few_events_in_huge_windows_is_exact(long events, long total, long baselineEvents, long baselineTotal, double p) =>
        Assert.Equal(p, RateChangeEndpoints.FisherExact(events, total, baselineEvents, baselineTotal), p * 1e-6);

    [Theory]
    // 7 events against windows of 100,000,004 and 100,000,003 (as a table: 0 of 7 against 100,000,004 of 200,000,000): 7
    // in the larger window is a little more likely than 0 (by 7e-8 in their logs), so only 0 counts; and the same table
    // transposed, mirrored and with the windows swapped (before, 0.0156: a rounding allowance took 7 for a tie).
    [InlineData(0, 7, 100_000_004, 200_000_000, 0.0078124989062500795)]
    [InlineData(0, 100_000_004, 7, 100_000_003, 0.0078124989062500795)]
    [InlineData(7, 7, 99_999_996, 200_000_000, 0.0078124989062500795)]
    [InlineData(100_000_004, 200_000_000, 0, 7, 0.0078124989062500795)]
    [InlineData(100_000_004, 100_000_004, 99_999_996, 100_000_003, 0.0078124989062500795)]
    public void Fishers_exact_test_tells_nearly_as_likely_splits_apart(long events, long total, long baselineEvents, long baselineTotal, double p) =>
        Assert.Equal(p, RateChangeEndpoints.FisherExact(events, total, baselineEvents, baselineTotal), p * 1e-9);

    [Fact]
    public void Fishers_exact_test_matches_whole_number_sums_on_near_symmetric_huge_tables()
    {
        // A few events (k) against windows of about 10^6 to 10^15 a few events apart, where splits either side of the
        // mode are nearly as likely, in every orientation (transposed, mirrored, windows swapped), against the exact sum
        // of the splits as likely as the observed one or less, by whole numbers:
        // C(k, x) total!/(total - x)! (n - total)!/(n - total - k + x)! of their sum, n!/(n - k)!.
        foreach (var size in new[] { 1_000_000L, 100_000_000L, 1_000_000_000_000L, 1_000_000_000_000_000L })
        {
            for (var k = 1; k <= 9; k++)
            {
                foreach (var (more, baselineMore) in Enumerable.Range(0, 16).Select(i => (i / 4, i % 4)))
                {
                    var (total, baselineTotal) = (size + more, size + baselineMore);
                    for (var events = 0; events <= k; events++)
                    {
                        var exact = Exact(events, total, k - events, baselineTotal);
                        var (n, rest, baselineRest) = (total + baselineTotal, total - events, baselineTotal - (k - events));
                        foreach (var (a, t, b, bt) in new[]
                        {
                            (events, total, k - events, baselineTotal),
                            (k - events, baselineTotal, events, total),
                            (events, (long)k, rest, n - k),
                            (rest, total, baselineRest, baselineTotal),
                        })
                        {
                            var fast = RateChangeEndpoints.FisherExact(a, t, b, bt);
                            Assert.True(Math.Abs(fast - exact) <= exact * 1e-9, $"{a}/{t} against {b}/{bt}: {fast}, exactly {exact}");
                        }
                    }
                }
            }
        }

        static double Exact(long events, long total, long baselineEvents, long baselineTotal)
        {
            var (k, n) = (events + baselineEvents, total + baselineTotal);
            var ways = Enumerable.Range(0, (int)k + 1)
                .Select(x => Choose(k, x) * Falling(total, x) * Falling(n - total, k - x))
                .ToList();
            var observed = ways[(int)events];
            var tails = ways.Where(w => w <= observed).Aggregate(System.Numerics.BigInteger.Zero, (sum, w) => sum + w);
            return Math.Exp(System.Numerics.BigInteger.Log(tails) - System.Numerics.BigInteger.Log(Falling(n, k)));
        }

        static System.Numerics.BigInteger Falling(long n, long k) =>
            Enumerable.Range(0, (int)k).Aggregate(System.Numerics.BigInteger.One, (c, i) => c * (n - i));

        static System.Numerics.BigInteger Choose(long n, long k) =>
            Enumerable.Range(1, (int)k).Aggregate(System.Numerics.BigInteger.One, (c, i) => c * (n - k + i) / i);
    }

    [Fact]
    public void Fishers_exact_test_matches_a_sum_over_every_split_of_small_tables()
    {
        // Every table of windows up to 14 events, against exact sums of the splits as likely as the observed one or less
        // (whole numbers: C(k, x) C(n - k, total - x) out of C(n, total)); as likely counts, exactly (before r18, within
        // 1e-7 allowed for rounding).
        for (var total = 1; total <= 14; total++)
        {
            for (var baselineTotal = 1; baselineTotal <= 14; baselineTotal++)
            {
                for (var events = 0; events <= total; events++)
                {
                    for (var baselineEvents = 0; baselineEvents <= baselineTotal; baselineEvents++)
                    {
                        var (k, n) = (events + baselineEvents, total + baselineTotal);
                        var splits = Enumerable.Range(Math.Max(0, k - baselineTotal), Math.Min(k, total) - Math.Max(0, k - baselineTotal) + 1)
                            .Select(x => (X: x, Ways: Choose(k, x) * Choose(n - k, total - x))).ToList();
                        var observed = Choose(k, events) * Choose(n - k, total - events);
                        var tails = splits.Where(s => s.Ways <= observed).Aggregate(System.Numerics.BigInteger.Zero, (sum, s) => sum + s.Ways);
                        var exact = (double)tails / (double)Choose(n, total);
                        Assert.Equal(exact, RateChangeEndpoints.FisherExact(events, total, baselineEvents, baselineTotal), 1e-12);
                    }
                }
            }
        }

        static System.Numerics.BigInteger Choose(int n, int k) =>
            Enumerable.Range(1, k).Aggregate(System.Numerics.BigInteger.One, (c, i) => c * (n - k + i) / i);
    }

    [Fact]
    public async Task A_query_cancelled_by_a_failed_one_doesnt_hide_the_failure()
    {
        // The @Level query is stopped when @Service's fails, and reports it as a store does a query it was told to stop
        // (an error of its own, not a cancellation). It is awaited first, but the response is @Service's failure, a 400
        // (before, the @Level query's error, a 500).
        await using var server = TellTailFactory.With(new Dictionary<string, string>(), services =>
        {
            services.AddSingleton(sp => new CancelledAsErrorQuery(sp.GetRequiredService<DuckDbEventStore>()));
            services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<CancelledAsErrorQuery>());
        });
        var client = server.CreateAuthenticatedClient();
        await IngestAsync(client, Enumerable.Range(0, 40).Select(i => Event(11 + (i / 20), i % 20, "\"Color\": \"red\"")));

        using var response = await client.GetAsync("/api/events/rate-change?" + Spike, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Injected @Service failure", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Values_fetched_per_property_stay_within_the_row_limit()
    {
        // Query:MaxRows 50: each per-value query asks for at most 50 rows, the one past the values fetched included
        // (before r16, 51), with no limit of its own (the store reads one past, as for any aggregate, to say there are
        // more); 60 shards that each rose from nothing, more than it fetches, still truncate.
        var limits = new List<int>();
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "50" }, services =>
        {
            services.AddSingleton(sp => new RecordingQuery(sp.GetRequiredService<DuckDbEventStore>(), limits));
            services.AddSingleton<IEventQuery>(sp => sp.GetRequiredService<RecordingQuery>());
        });
        var client = server.CreateAuthenticatedClient();
        await IngestAsync(client, Enumerable.Range(0, 20).Select(i => Event(11, i, "\"Color\": \"red\""))
            .Concat(Enumerable.Range(0, 180).Select(i => At(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero).AddSeconds(i * 20), $"\"Color\": \"red\", \"Shard\": \"s{i % 60}\""))));

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        Assert.NotEmpty(limits);
        Assert.All(limits, limit => Assert.True(limit <= 50, $"Limit {limit}"));
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Values_compared_are_counted_past_those_fetched_under_a_small_row_limit()
    {
        // Query:MaxRows 50, so 50 values fetched of 301 message templates: 300 steady on 10 events each hour, and target
        // from 10 to 35 (z 3.71), the only change listed. The store says there are more (the query has no limit of its
        // own to stop it), and more than 50 on 5 events or more, so the family is the distinct templates, at most
        // (events - distinct) / 4: 301, which every one of them being on 5 events or more makes the count under the
        // default limit too. Target may be chance; the response is truncated by that alone, with one change listed (before
        // r17, the store never read a row past the 50, so the family was the 50 fetched, target was significant, and
        // nothing was truncated). With one-off values the family is smaller than the distinct values: the next test.
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "50" });
        var client = server.CreateAuthenticatedClient();
        foreach (var (hour, target) in new[] { (11, 10), (12, 35) })
        {
            var random = new Random(hour);
            List<string> templates = [.. Enumerable.Range(0, 3000).Select(i => $"steady{i / 10}"), .. Enumerable.Repeat("target", target)];
            var start = new DateTimeOffset(2026, 12, 3, hour, 0, 0, TimeSpan.Zero);
            await IngestAsync(client, templates.OrderBy(_ => random.Next()).Select((t, i) =>
                At(start.AddTicks(TimeSpan.TicksPerHour * i / templates.Count), $"\"messageTemplate\": \"{t}\"")));
        }

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        var change = Assert.Single(result.GetProperty("changes").EnumerateArray());
        Assert.Equal(("target", 35L, 10L, 3.71, false), (change.GetProperty("label").GetString(), change.GetProperty("events").GetInt64(),
            change.GetProperty("baselineEvents").GetInt64(), Math.Round(change.GetProperty("zScore").GetDouble(), 2), change.GetProperty("significant").GetBoolean()));
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Past_the_row_limit_the_values_compared_are_bounded_by_the_propertys_own_events()
    {
        // Query:MaxRows 50, and more than 50 services on 5 events or more (60 on 5 each hour, and target, from 9 to 37 of
        // about 5300, z 4.12), so the family is bounded by the distinct services (2061: 1000 one-off services each hour)
        // and by the events with a service: at most (2646 - 2061) / 4 = 146 could be on 5 or more, so target is
        // significant (z 3.86 needed for 3 properties of 146 values). 4000 events each hour have no service (before, the
        // bound was of every event in both windows, (10646 - 2061) / 4 = 2146, so the family was all 2061 services and
        // target may be chance, needing z 4.46).
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "50" });
        var client = server.CreateAuthenticatedClient();
        foreach (var (hour, events) in new[] { (11, 9), (12, 37) })
        {
            var random = new Random(hour);
            List<string?> services =
            [
                .. Enumerable.Range(0, 300).Select(i => $"steady{i / 5}"),
                .. Enumerable.Repeat("target", events),
                .. Enumerable.Range(0, 1000).Select(i => $"once{hour}-{i}"),
                .. Enumerable.Repeat<string?>(null, 4000),
            ];
            var start = new DateTimeOffset(2026, 12, 3, hour, 0, 0, TimeSpan.Zero);
            await IngestAsync(client, services.OrderBy(_ => random.Next()).Select((s, i) =>
                At(start.AddTicks(TimeSpan.TicksPerHour * i / services.Count), s is null ? "\"Kind\": \"plain\"" : $"\"service\": \"{s}\"")));
        }

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        var target = result.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("value").GetString() == "target");
        Assert.Equal(("@Service", 37L, 9L, 4.12, true), (target.GetProperty("property").GetProperty("name").GetString(), target.GetProperty("events").GetInt64(),
            target.GetProperty("baselineEvents").GetInt64(), Math.Round(target.GetProperty("zScore").GetDouble(), 2), target.GetProperty("significant").GetBoolean()));
        Assert.True(result.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Histograms_stay_within_the_row_limit_and_count_every_event()
    {
        // A busy hour against the one before (and against both, which holds it, and against a baseline around it, with
        // the spike a hole in it), at Query:MaxRows 50: every query's limit and rows within 50, the window histograms and
        // the finer count of the hottest bucket included (before, 61 buckets of a minute, and 60 finer ones), with the
        // same response as under the default limit. At Query:MaxRows 1, where not even one bucket of the baseline's
        // two pieces fits, each window is counted whole: the same totals.
        var start = new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero);
        var lines = Enumerable.Range(0, 150 * 80).Select(i => start.AddTicks(TimeSpan.TicksPerMinute * i / 80))
            .Select((at, i) => At(at, $"\"Color\": \"{(i % (at.Hour == 12 ? 2 : 4) == 0 ? "blue" : "red")}\", \"Host\": \"h{i % 3}\""))
            .Concat(Enumerable.Range(0, 120).Select(i => At(new DateTimeOffset(2026, 12, 3, 12, 30, 0, TimeSpan.Zero).AddMilliseconds(i * 400), "\"Color\": \"green\", \"Host\": \"h0\"")))
            .ToList();
        string[] queries = [Spike, Spike + "&baselineFrom=2026-12-03T11:00:00Z&baselineTo=2026-12-03T13:00:00Z", Spike + "&baselineFrom=2026-12-03T11:00:00Z&baselineTo=2026-12-03T13:30:00Z"];

        async Task<string[]> AnalyseAsync(string maxRows, List<(int Limit, int Rows)>? calls)
        {
            await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = maxRows }, services =>
            {
                if (calls is not null)
                {
                    services.AddSingleton<IEventQuery>(sp => new RowRecordingQuery(sp.GetRequiredService<DuckDbEventStore>(), calls));
                }
            });
            var client = server.CreateAuthenticatedClient();
            foreach (var chunk in lines.Chunk(4000))
            {
                await IngestAsync(client, chunk);
            }

            return
            [
                .. await Task.WhenAll(queries.Select(async query =>
                {
                    var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + query, Ct);
                    return $"{result.GetProperty("events").GetInt64()}/{result.GetProperty("baselineEvents").GetInt64()} "
                        + $"{result.GetProperty("properties").GetInt32()} {result.GetProperty("truncated").GetBoolean()}: {string.Join(", ", Changes(result))}";
                })),
            ];
        }

        var calls = new List<(int Limit, int Rows)>();
        var limited = await AnalyseAsync("50", calls);
        var unlimited = await AnalyseAsync(EventAggregation.MaxLimit.ToString(CultureInfo.InvariantCulture), null);
        var whole = await AnalyseAsync("1", null);

        Assert.Equal(unlimited, limited);
        Assert.All(calls, call => Assert.True(call.Limit <= 50 && call.Rows <= 50, $"{call.Limit} {call.Rows}"));
        Assert.Contains(calls, call => call.Rows > 40);
        Assert.Equal(unlimited.Select(r => r.Split(' ')[0]), whole.Select(r => r.Split(' ')[0]));
        Assert.Equal(["4920/4800", "4920/9720", "4920/12120"], unlimited.Select(r => r.Split(' ')[0]));
    }

    [Fact]
    public void Histogram_buckets_fit_the_row_limit()
    {
        // Windows of a second to a day at any tick, with and without a hole: the buckets the store can return (whole
        // seconds from the epoch, counted a bucket at a time here) fit Query:MaxRows, and only under 4 can none fit. From
        // 64 up, the width splits the region's time into 60, as before r18.
        var random = new Random(18);
        for (var i = 0; i < 300; i++)
        {
            var from = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero).AddTicks(random.NextInt64(TimeSpan.TicksPerDay));
            var length = TimeSpan.FromTicks(random.NextInt64(TimeSpan.TicksPerSecond, i % 3 == 0 ? TimeSpan.TicksPerDay : TimeSpan.TicksPerHour / 4));
            var window = new TimeWindow(from, from + length);
            var holeFrom = from.AddTicks(random.NextInt64(length.Ticks));
            TimeWindow? hole = i % 2 == 0 ? null : new TimeWindow(holeFrom, holeFrom.AddTicks(random.NextInt64(window.To.UtcTicks - holeFrom.UtcTicks)));
            List<TimeWindow> pieces = hole is not { } h ? [window] : [.. new[] { new TimeWindow(window.From, h.From), new TimeWindow(h.To, window.To) }.Where(p => p.From < p.To)];
            foreach (var maxRows in new[] { 1, 2, 3, 4, 5, 8, 50, 61, 63, 64, 100, 10_000 })
            {
                if (RateChangeEndpoints.HistogramWidth(window, hole, maxRows) is not { } width)
                {
                    Assert.True(maxRows < 4, $"{maxRows}");
                    continue;
                }

                var seconds = (long)width.TotalSeconds;
                var buckets = pieces.SelectMany(p => Enumerable.Range(0, (int)((p.To - p.From).Ticks / width.Ticks) + 2)
                        .Select(s => Math.Min(p.From.UtcTicks + (s * width.Ticks), p.To.UtcTicks - 1)))
                    .Select(t => (t - DateTimeOffset.UnixEpoch.UtcTicks) / width.Ticks)
                    .Distinct().Count();
                Assert.Equal(buckets, RateChangeEndpoints.AlignedBuckets(pieces, width));
                Assert.True(buckets <= maxRows, $"{buckets} of {maxRows}");
                if (maxRows >= 64)
                {
                    var ticks = pieces.Sum(p => (p.To - p.From).Ticks);
                    Assert.Equal(Math.Max(1, (ticks + (60 * TimeSpan.TicksPerSecond) - 1) / (60 * TimeSpan.TicksPerSecond)), seconds);
                }
            }
        }
    }

    [Theory]
    // The baseline (11:00-12:00) or the spike (12:00-13:00) empty: no change has a z-score, so one on 5 events or more is
    // significant however many values are compared, and the count of them isn't queried (before r19, once per crowded
    // property); both with events, it is.
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, true, 1)]
    public async Task Values_compared_are_counted_only_when_both_windows_have_events(bool spike, bool baseline, int queries)
    {
        // Query:MaxRows 50, so 50 of 61 services are fetched: 60 steady on 5 events each, and target
        // on 40 in the spike (5 in the baseline; 40 when the spike is empty).
        var having = new List<AggregateQuery>();
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "50" }, services =>
            services.AddSingleton<IEventQuery>(sp => new HavingRecordingQuery(sp.GetRequiredService<DuckDbEventStore>(), having)));
        var client = server.CreateAuthenticatedClient();
        foreach (var (hour, rows) in new[] { (11, baseline ? (spike ? 5 : 40) : 0), (12, spike ? 40 : 0) }.Where(w => w.Item2 > 0))
        {
            List<string> shards = [.. Enumerable.Range(0, 300).Select(i => $"steady{i / 5}"), .. Enumerable.Repeat("target", rows)];
            var start = new DateTimeOffset(2026, 12, 3, hour, 0, 0, TimeSpan.Zero);
            await IngestAsync(client, shards.Select((s, i) => At(start.AddTicks(TimeSpan.TicksPerHour * i / shards.Count), $"\"service\": \"{s}\"")));
        }

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        Assert.Equal(queries, having.Count);
        var target = result.GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("value") is { ValueKind: JsonValueKind.String } value && value.GetString() == "target");
        Assert.True(target.GetProperty("significant").GetBoolean());
        Assert.Equal(spike && baseline, target.GetProperty("zScore").ValueKind == JsonValueKind.Number);
    }

    [Theory]
    // 300 one-off services in the spike, so none of the 50 fetched could be significant, and whether @Service is compared at
    // all is unknown; but nothing depends on it with the baseline empty (11:00-12:00), nor when it holds the spike
    // (11:00-13:00), so the baseline's time outside it is empty and nothing can be judged (before r19, a count of its
    // values each time).
    [InlineData("")]
    [InlineData("&baselineFrom=2026-12-03T11:00:00Z&baselineTo=2026-12-03T13:00:00Z")]
    public async Task Values_compared_arent_counted_when_nothing_depends_on_it(string baseline)
    {
        var having = new List<AggregateQuery>();
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "50" }, services =>
            services.AddSingleton<IEventQuery>(sp => new HavingRecordingQuery(sp.GetRequiredService<DuckDbEventStore>(), having)));
        var client = server.CreateAuthenticatedClient();
        var start = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        await IngestAsync(client, Enumerable.Range(0, 300).Select(i => At(start.AddSeconds(i * 12), $"\"service\": \"s{i}\"")));

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike + baseline, Ct);

        Assert.Empty(having);
        Assert.Equal(300, result.GetProperty("events").GetInt64());
    }

    [Fact]
    public async Task Values_compared_arent_counted_for_a_change_that_cant_be_listed()
    {
        // 505 services, so 500 fetched: 504 steady on 20 events an hour, and target from 5 to 50, significant (z 6.06)
        // but a change of 0.22 points, under the half point to be listed. Its count of values can't change the response
        // (before r19, it was queried), which lists nothing but whether more changed.
        var having = new List<AggregateQuery>();
        await using var server = TellTailFactory.With(new Dictionary<string, string>(), services =>
            services.AddSingleton<IEventQuery>(sp => new HavingRecordingQuery(sp.GetRequiredService<DuckDbEventStore>(), having)));
        var client = server.CreateAuthenticatedClient();
        foreach (var (hour, target) in new[] { (11, 5), (12, 50) })
        {
            var random = new Random(hour);
            List<string> services = [.. Enumerable.Range(0, 504 * 20).Select(i => $"steady{i / 20}"), .. Enumerable.Repeat("target", target)];
            var start = new DateTimeOffset(2026, 12, 3, hour, 0, 0, TimeSpan.Zero);
            foreach (var chunk in services.OrderBy(_ => random.Next()).Select((s, i) => At(start.AddTicks(TimeSpan.TicksPerHour * i / services.Count), $"\"service\": \"{s}\"")).Chunk(4000))
            {
                await IngestAsync(client, chunk);
            }
        }

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        Assert.Empty(having);
        Assert.Equal(6.06, Math.Round(RateChangeEndpoints.ZScore(50, 10_130, 5, 10_085)!.Value, 2));
        Assert.DoesNotContain(Changes(result), c => c.StartsWith("@Service=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_change_and_its_opposite_tie_and_go_by_spike_events_under_a_row_limit_of_one()
    {
        // Query:MaxRows 1, so one value of Color is fetched. Red from 7 of 10 to 2 of 10 (+0.5) and blue from 3 to 8
        // (-0.5) tie, so red is fetched, on more spike events (before r19, 3/10 - 8/10 squared to a little more than
        // 7/10 - 2/10 did, so blue was).
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "1" });
        var client = server.CreateAuthenticatedClient();
        await IngestAsync(client, new[] { (11, 2), (12, 7) }.SelectMany(w => Enumerable.Range(0, 10)
            .Select(i => Event(w.Item1, i * 6, $"\"Color\": \"{(i < w.Item2 ? "red" : "blue")}\""))));

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        Assert.Equal(["Color=red 7/2 +0.5"], Changes(result).Where(c => c.StartsWith("Color=", StringComparison.Ordinal)).Select(c => c[..c.IndexOf(" z", StringComparison.Ordinal)]));
    }

    [Theory]
    // 2500 seconds from Unix second 1800000001 at 50 rows: 50 seconds is in 51 buckets, 51 in 50 (before r19, the next
    // tried was 52, in 49).
    [InlineData(1_800_000_001, 1_800_002_501, null, null, 50, 51)]
    // 1800000003-1800000013 less 1800000005-1800000011 at 3 rows: 2 and 4 seconds are in 4 buckets, 3 in 3 (before r19, 3
    // wasn't tried, so the window was counted whole).
    [InlineData(1_800_000_003, 1_800_000_013, 1_800_000_005L, 1_800_000_011L, 3, 3)]
    public void Histogram_buckets_are_the_narrowest_that_fit(long from, long to, long? holeFrom, long? holeTo, int maxRows, int seconds)
    {
        TimeWindow? hole = holeFrom is { } f && holeTo is { } t ? new(DateTimeOffset.FromUnixTimeSeconds(f), DateTimeOffset.FromUnixTimeSeconds(t)) : null;
        Assert.Equal(TimeSpan.FromSeconds(seconds), RateChangeEndpoints.HistogramWidth(new(DateTimeOffset.FromUnixTimeSeconds(from), DateTimeOffset.FromUnixTimeSeconds(to)), hole, maxRows));
    }

    [Fact]
    public void Histogram_buckets_are_the_narrowest_that_fit_any_window()
    {
        // Windows of a second to an hour at any tick, with and without a hole, before and after the epoch: no narrower
        // whole seconds (from a 60th of the region's time) fit Query:MaxRows; none up to the region's time when none fits.
        // And windows thousands of years long, and weeks (the slowest: tens of milliseconds under 4 rows), near the
        // earliest and latest times, are quick at any limit.
        var random = new Random(19);
        for (var i = 0; i < 400; i++)
        {
            var from = new DateTimeOffset(i % 4 == 0 ? 1950 : 2026, 12, 3, 0, 0, 0, TimeSpan.Zero).AddTicks(random.NextInt64(TimeSpan.TicksPerDay));
            var window = new TimeWindow(from, from.AddTicks(random.NextInt64(TimeSpan.TicksPerSecond, TimeSpan.TicksPerHour)));
            var holeFrom = from.AddTicks(random.NextInt64((window.To - from).Ticks));
            TimeWindow? hole = i % 2 == 0 ? null : new TimeWindow(holeFrom, holeFrom.AddTicks(random.NextInt64(window.To.UtcTicks - holeFrom.UtcTicks)));
            List<TimeWindow> pieces = hole is not { } h ? [window] : [.. new[] { new TimeWindow(window.From, h.From), new TimeWindow(h.To, window.To) }.Where(p => p.From < p.To)];
            var ticks = pieces.Sum(p => (p.To - p.From).Ticks);
            foreach (var maxRows in new[] { 1, 2, 3, 4, 5, 7, 13, 50, 63 })
            {
                var width = RateChangeEndpoints.HistogramWidth(window, hole, maxRows);
                var narrowest = Math.Max(1, (ticks + (60 * TimeSpan.TicksPerSecond) - 1) / (60 * TimeSpan.TicksPerSecond));
                var widest = width is { } w ? (long)w.TotalSeconds - 1 : Math.Max(1, (ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond);
                Assert.True(width is null || RateChangeEndpoints.AlignedBuckets(pieces, width.Value) <= maxRows);
                for (var seconds = narrowest; seconds <= widest; seconds++)
                {
                    Assert.True(RateChangeEndpoints.AlignedBuckets(pieces, TimeSpan.FromSeconds(seconds)) > maxRows, $"{window} less {hole}: {seconds} s fits {maxRows}, {width} chosen");
                }
            }
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (window, hole) in new (TimeWindow, TimeWindow?)[]
        {
            (new(DateTimeOffset.MinValue.AddDays(1), DateTimeOffset.MaxValue.AddDays(-1)), new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero))),
            (new(DateTimeOffset.MinValue.AddDays(1), DateTimeOffset.MinValue.AddYears(3000)), new(DateTimeOffset.MinValue.AddYears(1000).AddTicks(1234567), DateTimeOffset.MinValue.AddYears(2000))),
            (new(DateTimeOffset.MaxValue.AddYears(-3000), DateTimeOffset.MaxValue.AddDays(-1)), new(DateTimeOffset.MaxValue.AddYears(-2000).AddTicks(7654321), DateTimeOffset.MaxValue.AddYears(-1000))),
            (new(DateTimeOffset.MaxValue.AddYears(-3000), DateTimeOffset.MaxValue.AddDays(-1)), null),
            (new(DateTimeOffset.MaxValue.AddDays(-30), DateTimeOffset.MaxValue.AddDays(-1)), new(DateTimeOffset.MaxValue.AddDays(-20).AddTicks(7654321), DateTimeOffset.MaxValue.AddDays(-10))),
            (new(DateTimeOffset.MinValue.AddDays(1), DateTimeOffset.MinValue.AddDays(17)), new(DateTimeOffset.MinValue.AddDays(5).AddTicks(1234567), DateTimeOffset.MinValue.AddDays(9))),
            (new(DateTimeOffset.MaxValue.AddDays(-400), DateTimeOffset.MaxValue.AddDays(-1)), new(DateTimeOffset.MaxValue.AddDays(-300).AddTicks(7654321), DateTimeOffset.MaxValue.AddDays(-100))),
        })
        {
            foreach (var maxRows in new[] { 1, 2, 3, 4, 5, 13, 63 })
            {
                _ = RateChangeEndpoints.HistogramWidth(window, hole, maxRows);
            }
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task Values_compared_are_counted_past_those_fetched_and_sampled()
    {
        // 702 message templates, 350 only before and 352 only after at 20 events each, beside target, from 300 to 408 of
        // 20000 (z 4.1, p 0.000041), with samples that see only the common template: compared against all 702 (each on 5
        // events or more, counted by the store past the 500 fetched, whatever was sampled), over the 0.05 / (2 x 702) each
        // has, it may be chance (before r16, against the 500 fetched, significant).
        await using var server = TellTailFactory.With(new Dictionary<string, string>(), services =>
            services.AddSingleton<IEventQuery>(sp => new CommonSampleQuery(sp.GetRequiredService<DuckDbEventStore>())));
        var client = server.CreateAuthenticatedClient();
        foreach (var (hour, prefix, count) in new[] { (11, "before", 300), (12, "after", 408) })
        {
            var random = new Random(hour);
            List<string> templates = [.. Enumerable.Repeat("target", count), .. Enumerable.Range(0, (prefix == "after" ? 352 : 350) * 20).Select(i => $"{prefix}{i / 20}")];
            templates.AddRange(Enumerable.Repeat("ok", 20000 - templates.Count));
            var start = new DateTimeOffset(2026, 12, 3, hour, 0, 0, TimeSpan.Zero);
            await IngestAsync(client, templates.OrderBy(_ => random.Next()).Select((t, i) =>
                At(start.AddTicks(TimeSpan.TicksPerHour * i / 20000), $"\"messageTemplate\": \"{t}\"")));
        }

        var result = await client.GetFromJsonAsync<JsonElement>("/api/events/rate-change?" + Spike, Ct);

        var target = result.GetProperty("changes").EnumerateArray()
            .Single(c => c.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.String && label.GetString() == "target");
        Assert.Equal((408L, 300L, 4.1, false), (target.GetProperty("events").GetInt64(), target.GetProperty("baselineEvents").GetInt64(),
            Math.Round(target.GetProperty("zScore").GetDouble(), 1), target.GetProperty("significant").GetBoolean()));
    }

    // Reads through the embedded store; searches return only events of the template "ok", so a sample sees one value.
    private sealed class CommonSampleQuery(IEventQuery inner) : IEventQuery
    {
        public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            [.. (await inner.SearchAsync(search, cancellationToken)).Where(e => e.MessageTemplate == "ok")];

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            inner.ListPropertiesAsync(sampleSize, cancellationToken);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            inner.AggregateAsync(aggregation, cancellationToken);
    }

    // Reads through the embedded store; the @Service per-value query fails once the @Level one has started, which waits
    // until it is cancelled and then throws an error of its own, as a store reporting a query it stopped can.
    private sealed class CancelledAsErrorQuery(IEventQuery inner) : IEventQuery
    {
        private readonly TaskCompletionSource _levelStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(search, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            inner.ListPropertiesAsync(sampleSize, cancellationToken);

        public async Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
        {
            switch (aggregation.Query.GroupBy.FirstOrDefault())
            {
                case PropertyGroup { Property: BuiltInProperty { Field: BuiltIn.Level } }:
                    _levelStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw new InvalidOperationException("Query was cancelled");
                    }

                    break;
                case PropertyGroup { Property: BuiltInProperty { Field: BuiltIn.Service } }:
                    await _levelStarted.Task.WaitAsync(cancellationToken);
                    throw new QueryTooLargeException("Injected @Service failure");
            }

            return await inner.AggregateAsync(aggregation, cancellationToken);
        }
    }

    // Reads through the embedded store, recording each query's row limit and the rows it returned.
    private sealed class RowRecordingQuery(IEventQuery inner, List<(int Limit, int Rows)> calls) : IEventQuery
    {
        public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
        {
            var found = await inner.SearchAsync(search, cancellationToken);
            Record(search.Limit, found.Count);
            return found;
        }

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            inner.ListPropertiesAsync(sampleSize, cancellationToken);

        public async Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
        {
            var result = await inner.AggregateAsync(aggregation, cancellationToken);
            Record(Math.Max(aggregation.Limit, aggregation.Query.Limit ?? 0), result.Rows.Count);
            return result;
        }

        private void Record(int limit, int rows)
        {
            lock (calls)
            {
                calls.Add((limit, rows));
            }
        }
    }

    // Reads through the embedded store, recording each query with a having (a count of the values compared).
    private sealed class HavingRecordingQuery(IEventQuery inner, List<AggregateQuery> queries) : IEventQuery
    {
        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(search, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            inner.ListPropertiesAsync(sampleSize, cancellationToken);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
        {
            if (aggregation.Query.Having is not null)
            {
                lock (queries)
                {
                    queries.Add(aggregation.Query);
                }
            }

            return inner.AggregateAsync(aggregation, cancellationToken);
        }
    }

    // Reads through the embedded store, recording each per-value query's row limit.
    private sealed class RecordingQuery(IEventQuery inner, List<int> limits) : IEventQuery
    {
        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(search, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            inner.ListPropertiesAsync(sampleSize, cancellationToken);

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
        {
            if (aggregation.Query.GroupBy.Any(g => g is PropertyGroup))
            {
                lock (limits)
                {
                    limits.Add(Math.Max(aggregation.Limit, aggregation.Query.Limit ?? 0));
                }
            }

            return inner.AggregateAsync(aggregation, cancellationToken);
        }
    }

    // Reads through the embedded store; a per-value query fails once a reference count (count distinct) has started,
    // and a reference count waits until it is cancelled.
    private sealed class FailingQuery(IEventQuery inner, FailingQuery.Counts counts) : IEventQuery
    {
        private readonly TaskCompletionSource _referenceStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public sealed class Counts
        {
            public int Started;
            public int Cancelled;
            public int Active;
        }

        public Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(search, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            inner.ListPropertiesAsync(sampleSize, cancellationToken);

        public async Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default)
        {
            if (aggregation.Query.Aggregates.Any(a => a.Function == AggregateFunction.CountDistinct))
            {
                Interlocked.Increment(ref counts.Started);
                Interlocked.Increment(ref counts.Active);
                _referenceStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref counts.Cancelled);
                    throw;
                }
                finally
                {
                    Interlocked.Decrement(ref counts.Active);
                }
            }

            if (aggregation.Query.GroupBy.Any(g => g is PropertyGroup))
            {
                await _referenceStarted.Task.WaitAsync(cancellationToken);
                throw new QueryTooLargeException("Injected per-value failure");
            }

            return await inner.AggregateAsync(aggregation, cancellationToken);
        }
    }

    // An event at hour:minute with these attributes (JSON members).
    private static string Event(int hour, int minute, string attributes) =>
        $$"""{ "timestamp": "2026-12-03T{{hour}}:{{minute:00}}:00Z", "message": "m", "Team": "core", {{attributes}} }""";

    // An event at a time with these attributes.
    private static string At(DateTimeOffset at, string attributes) =>
        $$"""{ "timestamp": "{{at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)}}", "message": "m", {{attributes}} }""";

    private static async Task IngestAsync(HttpClient client, IEnumerable<string> events) =>
        (await client.PostAsync("/api/ingest/json", new StringContent($"[{string.Join(",", events)}]", Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();

    private static string[] Changes(JsonElement result) =>
    [
        .. result.GetProperty("changes").EnumerateArray().Select(c =>
        {
            var value = c.GetProperty("value") is { ValueKind: JsonValueKind.String } text ? text.GetString() : c.GetProperty("value").GetRawText();
            var change = c.GetProperty("change").GetDouble();
            return $"{c.GetProperty("property").GetProperty("name").GetString()}={value} {c.GetProperty("events").GetInt64()}/{c.GetProperty("baselineEvents").GetInt64()} "
                + (change >= 0 ? "+" : "") + Math.Round(change, 3).ToString(CultureInfo.InvariantCulture)
                + " z" + Math.Round(c.GetProperty("zScore").GetDouble(), 2).ToString(CultureInfo.InvariantCulture)
                + (c.GetProperty("significant").GetBoolean() ? " significant" : "");
        }),
    ];
}
