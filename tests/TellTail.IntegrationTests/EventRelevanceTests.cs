using System.Net;
using System.Net.Http.Json;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>GET /api/events?order=relevance</c>: the newest matches of a word search, best matches first, in one page. Which
/// events match is <see cref="StorageConformanceTests{TBackend}"/>; this is the ranking and the request rules.
/// </summary>
public sealed class EventRelevanceTests : IAsyncDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddMinutes(-30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task Ranks_exact_short_matches_above_fuzzy_and_long_ones()
    {
        var client = _server.CreateAuthenticatedClient();
        // Oldest first, so newest-first order is the reverse of the ranking.
        await IngestAsync(client,
            "card declined",
            "card dclined",
            "the card was declined by the issuer after a long wait on the payment network today",
            "timeout talking to the card network");

        var ranked = await PageAsync(client, "@Message search 'card declined~'", "&order=relevance");

        Assert.Equal(3, ranked.Events.Count);
        Assert.Equal("card declined", ranked.Events[0].Message);
        Assert.Equal(3, ranked.Ranked);
        Assert.Null(ranked.Truncated);
        Assert.Null(ranked.Next);

        // By time it's newest first, as without order.
        var newest = await PageAsync(client, "@Message search 'card declined~'", "&order=time");
        Assert.Equal("card declined", newest.Events[^1].Message);
        Assert.Null(newest.Ranked);
    }

    [Fact]
    public async Task More_occurrences_rank_higher_and_the_limit_takes_the_best()
    {
        var client = _server.CreateAuthenticatedClient();
        await IngestAsync(client, "retry once", "retry retry retry", "retry retry", "no match here");

        var ranked = await PageAsync(client, "@Message search 'retry'", "&order=relevance&limit=2");

        Assert.Equal(["retry retry retry", "retry retry"], ranked.Events.Select(e => e.Message));
        Assert.Equal(3, ranked.Ranked);
    }

    [Fact]
    public async Task A_filter_without_a_word_search_keeps_newest_first()
    {
        var client = _server.CreateAuthenticatedClient();
        await IngestAsync(client, "alpha one", "alpha two", "alpha three");

        var page = await PageAsync(client, "@Message like 'alpha%'", "&order=relevance");

        Assert.Equal(["alpha three", "alpha two", "alpha one"], page.Events.Select(e => e.Message));
    }

    [Fact]
    public async Task Ranking_stops_at_the_row_cap_and_says_so()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRows"] = "3" });
        var client = server.CreateAuthenticatedClient();
        await IngestAsync(client, "disk full disk full", "disk full", "disk", "disk nearly full", "disk full again");

        var ranked = await PageAsync(client, "@Message search 'disk full'", "&order=relevance");

        // The oldest match ("disk full disk full", the best) is past the newest three.
        Assert.Equal(3, ranked.Ranked);
        Assert.True(ranked.Truncated);
        Assert.Equal(["disk full", "disk full again", "disk nearly full"], ranked.Events.Select(e => e.Message).Order(StringComparer.Ordinal));

        // Exactly as many matches as the cap: all of them, not cut off.
        var from = Uri.EscapeDataString(T0.AddMilliseconds(500).ToString("O"));
        var all = await PageAsync(client, "@Message search 'disk full'", $"&order=relevance&from={from}");
        Assert.Equal(3, all.Ranked);
        Assert.Null(all.Truncated);
    }

    [Theory]
    [InlineData("order=bogus", "order")]
    [InlineData("order=relevance&after=abc", "after")]
    public async Task Rejects_bad_orders(string query, string field)
    {
        var client = _server.CreateAuthenticatedClient();

        var response = await client.GetAsync($"/api/events?filter={Uri.EscapeDataString("@Message search 'x'")}&{query}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private static async Task IngestAsync(HttpClient client, params string[] messages) =>
        (await client.PostAsJsonAsync("/api/ingest/json", messages.Select((m, i) => new { timestamp = T0.AddSeconds(i), message = m }), Ct))
            .EnsureSuccessStatusCode();

    private static async Task<RankedPageDto> PageAsync(HttpClient client, string filter, string query) =>
        (await client.GetFromJsonAsync<RankedPageDto>($"/api/events?filter={Uri.EscapeDataString(filter)}{query}", Ct))!;

    private sealed record RankedPageDto(List<EventDto> Events, string? Next, int? Ranked, bool? Truncated);
}
