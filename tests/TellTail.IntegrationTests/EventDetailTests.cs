using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// The click-to-filter fixture event stored twice, once sealed into a segment and once hot, plus an unrelated hot event,
/// so lookups and generated filters run over both.
/// </summary>
public sealed class EventDetailFixture : IAsyncLifetime
{
    public TellTailFactory Server { get; } = new();

    public HttpClient Client { get; private set; } = null!;

    /// <summary><c>web/src/lib/property-filter.cases.json</c>, shared with the web tests.</summary>
    public static JsonElement File { get; } =
        JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "property-filters.json"))).RootElement;

    internal EventDto Sealed { get; private set; } = null!;

    internal EventDto Hot { get; private set; } = null!;

    internal EventDto Other { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Client = Server.CreateAuthenticatedClient();
        var fixtureEvent = File.GetProperty("event").GetRawText();
        await Post($"[{fixtureEvent}]");
        Sealed = Assert.Single(await All());
        await Server.Services.GetRequiredService<DuckDbEventStore>().SealAsync(TestContext.Current.CancellationToken);
        await Post($$"""[{{fixtureEvent}}, { "timestamp": "2026-12-03T09:00:00Z", "message": "other", "Retry": false }]""");
        var all = await All();
        Hot = Assert.Single(all, e => e.Id != Sealed.Id && e.Message == Sealed.Message);
        Other = Assert.Single(all, e => e.Message == "other");
    }

    public async ValueTask DisposeAsync() => await Server.DisposeAsync();

    public async Task<List<Guid>> Search(string filter)
    {
        var response = await Client.GetAsync($"/api/events?limit=1000&filter={Uri.EscapeDataString(filter)}", TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{filter}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
        var page = await response.Content.ReadFromJsonAsync<EventPageDto>(TestContext.Current.CancellationToken);
        return page!.Events.Select(e => e.Id).ToList();
    }

    private async Task<List<EventDto>> All() =>
        (await Client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", TestContext.Current.CancellationToken))!.Events;

    private async Task Post(string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        (await Client.PostAsync("/api/ingest/json", content, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
    }
}

/// <summary><c>GET /api/events/{id}</c>, and the drawer's click-to-filter TQL run for real.</summary>
public sealed class EventDetailTests(EventDetailFixture fixture) : IClassFixture<EventDetailFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Gets_sealed_and_hot_events_by_id()
    {
        foreach (var expected in new[] { fixture.Sealed, fixture.Hot, fixture.Other })
        {
            var response = await fixture.Client.GetAsync($"/api/events/{expected.Id}", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var actual = (await response.Content.ReadFromJsonAsync<EventDto>(Ct))!;
            Assert.Equal(expected.Id, actual.Id);
            Assert.Equal(expected.Message, actual.Message);
            Assert.Equal(expected.Exception, actual.Exception);
            Assert.Equal(expected.Attributes.Keys.Order(), actual.Attributes.Keys.Order());
        }

        // Any UUID spelling works.
        var sealedEvent = await fixture.Client.GetFromJsonAsync<EventDto>($"/api/events/{fixture.Sealed.Id.ToString().ToUpperInvariant()}", Ct);
        Assert.Equal("Zürich", sealedEvent!.Attributes["Customer"].GetProperty("Address").GetProperty("City").GetString());
        Assert.Contains("\n   at Checkout.Pay()", sealedEvent.Exception, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_id_is_404_and_malformed_id_is_400()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.GetAsync($"/api/events/{Guid.CreateVersion7()}", Ct)).StatusCode);

        var malformed = await fixture.Client.GetAsync("/api/events/not-a-uuid", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var problem = await malformed.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("An event id is a UUID.", problem.GetProperty("errors").GetProperty("id")[0].GetString());
    }

    [Fact]
    public async Task Needs_a_signed_in_user_or_a_read_key()
    {
        var path = $"/api/events/{fixture.Hot.Id}";
        var anonymous = fixture.Server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.Server.CreateAuthenticatedClient(Data.Users.Role.Viewer).GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.SendAsync(WithKey(path, await CreateKey("read")), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(WithKey(path, await CreateKey("ingest")), Ct)).StatusCode);
    }

    public static TheoryData<string> Cases() => new(EventDetailFixture.File.GetProperty("cases").EnumerateArray()
        .Where(c => c.GetProperty("include").ValueKind == JsonValueKind.String)
        .Select(c => c.GetProperty("include").GetString()!));

    /// <summary>Every include clause the web app generates matches the event (hot and sealed); its exclude clause doesn't.</summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Generated_include_and_exclude_filters_parse_and_match(string include)
    {
        var clause = EventDetailFixture.File.GetProperty("cases").EnumerateArray().First(c => c.GetProperty("include").GetString() == include);
        var exclude = clause.GetProperty("exclude").GetString()!;

        var included = await fixture.Search(include);
        Assert.Contains(fixture.Sealed.Id, included);
        Assert.Contains(fixture.Hot.Id, included);
        // `= null` also matches events without the property, such as Other.
        if (clause.GetProperty("value").ValueKind != JsonValueKind.Null)
        {
            Assert.DoesNotContain(fixture.Other.Id, included);
        }

        var excluded = await fixture.Search(exclude);
        Assert.DoesNotContain(fixture.Sealed.Id, excluded);
        Assert.DoesNotContain(fixture.Hot.Id, excluded);
    }

    [Fact]
    public async Task Combined_filters_parse_and_match_as_expected()
    {
        foreach (var c in EventDetailFixture.File.GetProperty("combined").EnumerateArray())
        {
            var filter = c.GetProperty("expected").GetString()!;
            var ids = await fixture.Search(filter);
            Assert.True(c.GetProperty("matches").GetBoolean() == ids.Contains(fixture.Hot.Id), filter);
            Assert.True(c.GetProperty("matches").GetBoolean() == ids.Contains(fixture.Sealed.Id), filter);
        }
    }

    private async Task<string> CreateKey(string permission)
    {
        var response = await fixture.Client.PostAsJsonAsync("/api/apikeys", new { title = permission, permissions = new[] { permission } }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
    }

    private static HttpRequestMessage WithKey(string path, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }
}
