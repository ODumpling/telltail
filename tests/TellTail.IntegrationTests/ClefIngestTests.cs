using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using TellTail.Server;

namespace TellTail.IntegrationTests;

public sealed class ClefIngestTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Theory]
    [InlineData("/api/events/raw")]
    [InlineData("/api/events/raw?clef")]
    [InlineData("/ingest/clef")]
    public async Task Sink_payload_is_ingested_with_rendered_messages_levels_and_properties(string path)
    {
        var run = Guid.NewGuid().ToString("N");
        // As posted by a common structured-logging sink: Information omits @l; formatted tokens carry @r.
        var response = await PostClef(path, $$"""
            {"@t":"2026-12-03T10:00:00.0000000Z","@mt":"Debug value {Value,8}|","@l":"Debug","Value":"right","Run":"{{run}}"}
            {"@t":"2026-12-03T10:00:01.0000000Z","@mt":"Paid {Amount:0.00} for {@Order}","@r":["12.35"],"Amount":12.345,"Order":{"Id":1042,"Lines":["widget"]},"Run":"{{run}}"}
            {"@t":"2026-12-03T10:00:02.0000000Z","@mt":"Order {OrderId} failed","@l":"Error","@x":"System.InvalidOperationException: boom\n   at Program.Main()","@tr":"4bf92f3577b34da6a3ce929d0e0e4736","@sp":"00f067aa0ba902b7","OrderId":1042,"Run":"{{run}}"}
            """);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"MinimumLevelAccepted\":null", body);
        Assert.Equal(3, JsonDocument.Parse(body).RootElement.GetProperty("ingested").GetInt32());

        var events = await EventsOfRun(run);
        Assert.Equal(
            ["Debug value    right|", "Paid 12.35 for { Id: 1042, Lines: [\"widget\"] }", "Order 1042 failed"],
            events.Select(e => e.Message).Reverse());
        Assert.Equal(["Debug", "Information", "Error"], events.Select(e => e.Level).Reverse());

        var failed = events[0];
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:02Z"), failed.Timestamp);
        Assert.Equal("Order {OrderId} failed", failed.MessageTemplate);
        Assert.Equal("System.InvalidOperationException: boom\n   at Program.Main()", failed.Exception);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", failed.TraceId);
        Assert.Equal("00f067aa0ba902b7", failed.SpanId);
        Assert.Equal(1042, failed.Attributes["OrderId"].GetInt32());
        Assert.Equal(1042, events[1].Attributes["Order"].GetProperty("Id").GetInt32());
    }

    [Fact]
    public async Task Malformed_lines_are_counted_per_line_and_valid_lines_still_ingested()
    {
        var run = Guid.NewGuid().ToString("N");
        var response = await PostClef("/ingest/clef", $$"""
            {"@t":"2026-12-03T10:00:00Z","@mt":"kept {Run}","Run":"{{run}}"}
            {"@t":"2026-12-03T10:00:00Z","@mt":"truncated
            {"@t":"10:30","@m":"time only","Run":"{{run}}"}
            {"@t":"2026-12-03T10:00:00Z","@m":"lone \ud800","Run":"{{run}}"}
            {"@t":"2026-12-03T10:00:00Z","@m":"also kept","Run":"{{run}}"}
            """);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(2, result.GetProperty("ingested").GetInt32());
        Assert.Equal(3, result.GetProperty("rejected").GetInt32());
        Assert.Equal([2, 3, 4], result.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("line").GetInt32()));
        Assert.Equal(["also kept", $"kept {run}"], (await EventsOfRun(run)).Select(e => e.Message).Order());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"@l\":\"Error\"}\n[1]")]
    public async Task Batch_with_no_valid_line_is_400_and_stores_nothing(string body)
    {
        var before = (await _client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct))!.Events.Count;

        var response = await PostClef("/ingest/clef", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ingested").GetInt32());
        Assert.Equal(before, (await _client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct))!.Events.Count);
    }

    [Fact]
    public async Task Empty_body_is_accepted()
    {
        Assert.Equal(HttpStatusCode.Created, (await PostClef("/ingest/clef", "")).StatusCode);
    }

    [Theory]
    [InlineData("""[{"message":"x","p":"\ud800"}]""")]
    [InlineData("""[{"message":"x","timestamp":"10:30"}]""")]
    public async Task Json_ingest_rejects_lone_surrogates_and_time_only_timestamps(string body)
    {
        var response = await _client.PostAsync("/api/ingest/json", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_ingest_paths_are_404_not_spa()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/ingest/nope", Ct)).StatusCode);
    }

    private Task<HttpResponseMessage> PostClef(string path, string body) =>
        _client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/x-ndjson"), Ct);

    private async Task<List<EventDto>> EventsOfRun(string run)
    {
        var page = await _client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        return [.. page!.Events.Where(e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run)];
    }
}

public sealed class ClefIngestKeyTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Fact]
    public async Task Ingest_without_a_key_is_401()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostClef(null, """{"@t":"2026-12-03T10:00:00Z","@m":"no key"}""")).StatusCode);
    }

    [Fact]
    public async Task Key_without_ingest_permission_is_403()
    {
        var token = await CreateKey(new { title = "clef reader", permissions = new[] { "read" } });

        Assert.Equal(HttpStatusCode.Forbidden, (await PostClef(token, """{"@t":"2026-12-03T10:00:00Z","@m":"read only"}""")).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Key_filters_by_minimum_level_applies_properties_and_reports_its_level(bool compatHeader)
    {
        var token = await CreateKey(new { title = "clef", minimumLevel = "Warning", appliedProperties = new { env = "prod" } });
        var run = Guid.NewGuid().ToString("N");

        var response = await PostClef(token, $$"""
            {"@t":"2026-12-03T10:00:00Z","@mt":"dropped","Run":"{{run}}"}
            {"@t":"2026-12-03T10:00:00Z","@mt":"kept","@l":"Warning","Run":"{{run}}"}
            """, compatHeader);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"MinimumLevelAccepted\":\"Warning\"", body);
        var page = await _client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        var kept = Assert.Single(page!.Events, e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run);
        Assert.Equal("kept", kept.Message);
        Assert.Equal("prod", kept.Attributes["env"].GetString());
        Assert.NotNull(kept.ApiKeyId);
    }

    private async Task<string> CreateKey(object request)
    {
        var response = await _client.PostAsJsonAsync("/api/apikeys", request, Ct);
        return (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!.Token;
    }

    private Task<HttpResponseMessage> PostClef(string? token, string body, bool compatHeader = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/events/raw?clef")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson"),
        };
        if (token is not null && compatHeader)
        {
            request.Headers.Add(ApiKeyAuthentication.CompatHeader, token);
        }
        else if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return _client.SendAsync(request, Ct);
    }
}
