using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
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
    [InlineData("Service")]
    [InlineData("EVENTTYPE")]
    [InlineData("time")]
    public async Task Takes_group_names_in_any_case(string by)
    {
        var response = await _server.CreateAuthenticatedClient().GetAsync($"/api/admin/storage/usage?by={by}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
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
