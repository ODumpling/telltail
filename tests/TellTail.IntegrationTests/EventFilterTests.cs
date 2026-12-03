using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>Seeds one sealed segment and some hot events, so every filter runs over both.</summary>
public sealed class FilterFixture : IAsyncLifetime
{
    public TellTailFactory Server { get; } = new();

    public HttpClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Client = Server.CreateAuthenticatedClient();
        await Post(
            """
            [
              { "timestamp": "2026-12-03T10:00:01Z", "level": "Error", "message": "slow order",
                "Elapsed": 900, "Customer": { "Tier": "gold" }, "Retry": true },
              { "timestamp": "2026-12-03T10:00:02Z", "level": "info", "message": "fast order",
                "Elapsed": 20, "Customer": { "Tier": "silver" }, "Retry": false },
              { "timestamp": "2026-12-03T10:00:03Z", "message": "string elapsed", "Elapsed": "900" }
            ]
            """);
        var store = Server.Services.GetRequiredService<DuckDbEventStore>();
        await store.SealAsync(TestContext.Current.CancellationToken);
        await Post(
            """
            [
              { "timestamp": "2026-12-03T10:00:04Z", "level": "warn", "message": "hot slow", "Elapsed": 501.5,
                "exception": "System.TimeoutException", "traceId": "t-1" },
              { "timestamp": "2026-12-03T10:00:05Z", "message": "no props" },
              { "timestamp": "2026-12-03T10:00:06Z", "message": "null prop", "Elapsed": null },
              { "timestamp": "2026-12-03T10:00:07Z", "message": "quote's", "Name": "O'Brien" }
            ]
            """);

        Assert.Single(await store.ListSegmentsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, store.HotRowCount);
    }

    public async ValueTask DisposeAsync() => await Server.DisposeAsync();

    private async Task Post(string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        (await Client.PostAsync("/api/ingest/json", content, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}

/// <summary><c>GET /api/events?filter=</c>: TQL end to end over sealed segments and the hot table.</summary>
public sealed class EventFilterTests(FilterFixture fixture) : IClassFixture<FilterFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Elapsed > 500", "hot slow|slow order")] // numeric only: "900" (a string) is not > 500
    [InlineData("Elapsed >= 20 and Elapsed <= 501.5", "hot slow|fast order")]
    [InlineData("Elapsed = '900'", "string elapsed")]
    [InlineData("Elapsed = 900", "slow order")]
    [InlineData("Elapsed != 900", "quote's|null prop|no props|hot slow|string elapsed|fast order")]
    [InlineData("not (Elapsed > 500)", "quote's|null prop|no props|string elapsed|fast order")]
    [InlineData("Elapsed = null", "quote's|null prop|no props")]
    [InlineData("Elapsed != null", "hot slow|string elapsed|fast order|slow order")]
    [InlineData("Customer.Tier = 'gold'", "slow order")]
    [InlineData("Customer.Tier > 'a' and Customer.Tier < 'h'", "slow order")]
    [InlineData("Customer = 'gold'", "")]
    [InlineData("Retry = true", "slow order")]
    [InlineData("Retry != true", "quote's|null prop|no props|hot slow|string elapsed|fast order")]
    [InlineData("@Level = 'Error' or @Level = 'Warning'", "hot slow|slow order")]
    [InlineData("@level != 'Information'", "hot slow|slow order")]
    [InlineData("@Message = 'no props'", "no props")]
    [InlineData("@Exception != null", "hot slow")]
    [InlineData("@Exception = 'System.TimeoutException'", "hot slow")]
    [InlineData("@TraceId = 't-1'", "hot slow")]
    [InlineData("@TraceId != 't-1' and @Timestamp > '2026-12-03T10:00:05Z'", "quote's|null prop")]
    [InlineData("@Timestamp >= '2026-12-03T10:00:03Z' and @Timestamp < '2026-12-03T12:00:05+02:00'", "hot slow|string elapsed")]
    [InlineData("Name = 'O''Brien'", "quote's")]
    [InlineData("Name = 'x'' OR ''1''=''1'", "")]
    [InlineData("(Elapsed > 500 or Retry = false) and not @Level = 'Warning'", "fast order|slow order")]
    public async Task Filters_events_across_segments_and_hot(string filter, string expected)
    {
        var messages = await Messages($"?filter={Uri.EscapeDataString(filter)}");

        Assert.Equal(expected, string.Join('|', messages));
    }

    [Fact]
    public async Task Filter_combines_with_time_range_and_limit()
    {
        var query = "?filter=" + Uri.EscapeDataString("Elapsed != null") + "&from=2026-12-03T10:00:02Z&to=2026-12-03T10:00:04Z";

        Assert.Equal(["string elapsed", "fast order"], await Messages(query));
        Assert.Equal(["string elapsed"], await Messages(query + "&limit=1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_filter_means_no_filter(string filter) =>
        Assert.Equal(7, (await Messages($"?filter={Uri.EscapeDataString(filter)}")).Count);

    [Theory]
    [InlineData("Elapsed >", "ends too early", 9, 0)]
    [InlineData("@Level = 'Error' and Elapsed", "Expected a comparison for Elapsed", 21, 7)]
    [InlineData("@Nope = 1", "Unknown built-in property @Nope", 0, 5)]
    [InlineData("Name = 'x'; DROP TABLE events", "Unexpected character ';'", 10, 1)]
    public async Task Invalid_filter_is_a_400_with_message_and_position(string filter, string message, int position, int length)
    {
        var response = await fixture.Client.GetAsync($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Invalid filter", problem.GetProperty("title").GetString());
        Assert.Contains(message, problem.GetProperty("errors").GetProperty("filter")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal(position, problem.GetProperty("position").GetInt32());
        Assert.Equal(length, problem.GetProperty("length").GetInt32());
    }

    [Fact]
    public async Task Injection_attempts_leave_the_store_intact()
    {
        foreach (var filter in new[] { "Name = ''') OR 1=1; DROP TABLE events; --'", "@Message = '\\''; DELETE FROM events; --'" })
        {
            Assert.Empty(await Messages($"?filter={Uri.EscapeDataString(filter)}"));
        }

        Assert.Equal(7, (await Messages("")).Count);
    }

    private async Task<List<string>> Messages(string query) =>
        (await fixture.Client.GetFromJsonAsync<EventPageDto>($"/api/events{query}", Ct))!.Events.Select(e => e.Message).ToList();
}
