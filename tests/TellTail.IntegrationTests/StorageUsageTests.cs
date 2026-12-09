using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Query;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>GET /api/admin/storage/usage</c>: parameters, defaults and the trend's bucket width (what the stores count is in
/// <see cref="StorageConformanceTests{TBackend}"/>).
/// </summary>
public sealed class StorageUsageTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string>());

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Theory]
    [InlineData("", "by")]
    [InlineData("by=host", "by")]
    [InlineData("by=service&sort=size", "sort")]
    [InlineData("by=service&sort=bytes&bytes=false", "sort")]
    [InlineData("by=service&top=0", "top")]
    [InlineData("by=service&top=101", "top")]
    [InlineData("by=service&from=2026-12-04T10:00:00Z&to=2026-12-04T10:00:00Z", "from")]
    public async Task Rejects_invalid_parameters(string query, string field)
    {
        var response = await _server.CreateAuthenticatedClient().GetAsync("/api/admin/storage/usage?" + query, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _));
    }

    [Theory]
    [InlineData("Service", "service")]
    [InlineData("EVENTTYPE", "eventType")]
    [InlineData("time", "time")]
    [InlineData("SIGNAL", "signal")]
    public async Task Takes_group_names_in_any_case_and_echoes_the_canonical_one(string by, string canonical)
    {
        var response = await _server.CreateAuthenticatedClient().GetAsync($"/api/admin/storage/usage?by={by}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(canonical, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("by").GetString());
    }

    [Fact]
    public async Task Without_signals_returns_none()
    {
        var result = await _server.CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>("/api/admin/storage/usage?by=signal", Ct);

        Assert.Equal(0, result.GetProperty("groups").GetArrayLength());
        Assert.Equal(0, result.GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task Skips_signals_past_the_filter_text_cap()
    {
        var client = _server.CreateAuthenticatedClient();
        // Each filter is 4,000 characters (the most a signal takes): 8 add up to the 32,000 counted, the 9th is skipped.
        var filter = "@Message = '" + new string('a', 4000 - "@Message = ''".Length) + "'";
        for (var i = 0; i < 9; i++)
        {
            var created = await client.PostAsJsonAsync("/api/signals", new { title = $"long {i}", filter }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var result = await client.GetFromJsonAsync<JsonElement>("/api/admin/storage/usage?by=signal", Ct);

        Assert.Equal(8, result.GetProperty("groups").GetArrayLength());
        Assert.Equal(1, result.GetProperty("skipped").GetInt32());
        Assert.DoesNotContain(result.GetProperty("groups").EnumerateArray(), g => g.GetProperty("label").GetString() == "long 8");
    }

    [Fact]
    public async Task Skips_signals_past_the_term_cap()
    {
        var client = _server.CreateAuthenticatedClient();
        // Each filter is 4,000 characters of the densest terms: two add up to under 10,000 terms, the third doesn't
        // (though the three come to 12,000 characters, under the text cap).
        var filter = SignalFilterTests.UpToTheLimit(_ => "a[*][*][*][*]=1", Data.Signals.Signal.MaxFilterLength);
        Assert.InRange(TqlParser.Parse(filter).Size(), Data.Signals.SignalFilter.MaxCombinedSize / 3 + 1, Data.Signals.SignalFilter.MaxCombinedSize / 2);
        for (var i = 0; i < 3; i++)
        {
            var created = await client.PostAsJsonAsync("/api/signals", new { title = $"dense {i}", filter }, Ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var result = await client.GetFromJsonAsync<JsonElement>("/api/admin/storage/usage?by=signal", Ct);

        Assert.Equal(2, result.GetProperty("groups").GetArrayLength());
        Assert.Equal(1, result.GetProperty("skipped").GetInt32());
        Assert.DoesNotContain(result.GetProperty("groups").EnumerateArray(), g => g.GetProperty("label").GetString() == "dense 2");
    }

    [Fact]
    public async Task Defaults_to_the_last_24_hours()
    {
        var now = DateTimeOffset.Parse("2026-12-04T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        await using var server = TellTailFactory.With(new Dictionary<string, string>(), s => s.AddSingleton<TimeProvider>(new FixedTime(now)));

        var result = await server.CreateAuthenticatedClient().GetFromJsonAsync<JsonElement>("/api/admin/storage/usage?by=time", Ct);

        Assert.Equal(now.AddDays(-1), result.GetProperty("from").GetDateTimeOffset());
        Assert.Equal(now, result.GetProperty("to").GetDateTimeOffset());
        Assert.Equal(15 * 60_000, result.GetProperty("bucketMs").GetInt64());
        Assert.Equal(0, result.GetProperty("total").GetProperty("events").GetInt64());
    }

    [Theory]
    [InlineData("2026-12-04T10:00:00Z", "2026-12-04T10:05:00Z", 5_000)]
    [InlineData("2026-12-04T10:00:00Z", "2026-12-04T11:00:00Z", 30_000)]
    [InlineData("2026-12-04T10:00:00Z", "2026-12-05T10:00:00Z", 15 * 60_000)]
    [InlineData("2026-12-01T10:00:00Z", "2026-12-08T10:00:00Z", 2 * 3_600_000)]
    // 30 days from 10:00: 6-hour buckets from 06:00 to 12:00 are 121.
    [InlineData("2026-11-04T10:00:00Z", "2026-12-04T10:00:00Z", 12 * 3_600_000)]
    // Partial buckets at either end count: 10:00:30 to 12:00:30 needs 121 one-minute buckets.
    [InlineData("2026-12-04T10:00:30Z", "2026-12-04T12:00:30Z", 2 * 60_000)]
    public void Picks_the_narrowest_trend_bucket_that_fits(string from, string to, long expectedMs)
    {
        var bucket = StorageAdminEndpoints.TrendBucket(DateTimeOffset.Parse(from, System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse(to, System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(expectedMs, (long)bucket.TotalMilliseconds);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
