using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Traces;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// The natural-language assistant (<c>/api/assistant</c>) against a fake model endpoint: off by default, Admin-only
/// settings with a write-only key, both providers' request shapes, questions answered with queries the parser accepts
/// (asked again once), explanations only with data sharing on and only of redacted data, and the per-user rate limit.
/// </summary>
public sealed class AssistantTests : IAsyncLifetime
{
    private const string ApiKey = "sk-assistant-test-key-secret";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string>
    {
        ["Assistant:AllowLoopback"] = "true",
        ["Assistant:RequestsPerHour"] = "5",
    });

    private FakeLlmServer _llm = null!;

    public async ValueTask InitializeAsync() => _llm = await FakeLlmServer.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _llm.DisposeAsync();
        await _server.DisposeAsync();
    }

    [Fact]
    public async Task Off_by_default_and_only_Admins_see_or_change_the_settings()
    {
        await using var server = new TellTailFactory();
        var admin = server.CreateAuthenticatedClient();
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);
        var editor = server.CreateAuthenticatedClient(Role.Editor);

        Assert.Equal(new AssistantEndpoints.AssistantStatusDto(false, false), await viewer.GetFromJsonAsync<AssistantEndpoints.AssistantStatusDto>("/api/assistant", Ct));
        var ask = await viewer.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.NotFound, ask.StatusCode);
        Assert.Contains(AssistantEndpoints.OffCode, await ask.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = Guid.NewGuid() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsJsonAsync("/api/assistant/explain-query", new { query = "a =" }, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/assistant/settings", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PutAsJsonAsync("/api/assistant/settings", new { enabled = true }, Ct)).StatusCode);
        var settings = (await admin.GetFromJsonAsync<AssistantEndpoints.AssistantSettingsDto>("/api/assistant/settings", Ct))!;
        Assert.False(settings.Enabled);
        Assert.False(settings.DataSharing);
        Assert.False(settings.HasApiKey);
        Assert.Equal("openai-compatible", settings.Provider);

        // Turning it on needs a complete endpoint; loopback is refused unless Assistant:AllowLoopback is set.
        var incomplete = await admin.PutAsJsonAsync("/api/assistant/settings", new { enabled = true }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        var errors = await Errors(incomplete);
        Assert.Contains("baseUrl", errors.Keys);
        Assert.Contains("model", errors.Keys);
        var loopback = await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "http://127.0.0.1:11434/v1", model = "m" }, Ct);
        Assert.Contains("AllowLoopback", (await Errors(loopback))["baseUrl"][0], StringComparison.Ordinal);
        var metadata = await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "http://169.254.169.254/v1", model = "m" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, metadata.StatusCode);
    }

    [Fact]
    public async Task The_api_key_is_never_returned_or_audited_and_must_be_entered_again_for_a_new_address()
    {
        var admin = _server.CreateAuthenticatedClient();
        var saved = await Enable(admin, "openai-compatible");
        Assert.True(saved.HasApiKey);
        var text = await admin.GetStringAsync("/api/assistant/settings", Ct);
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
        Assert.Contains("\"hasApiKey\":true", text, StringComparison.Ordinal);

        // A new address without the key again is refused; with it (or cleared), saved.
        var moved = await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "https://models.example.com/v1" }, Ct);
        Assert.Contains("apiKey", (await Errors(moved)).Keys);
        (await admin.PutAsJsonAsync("/api/assistant/settings", new { model = "other-model" }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/assistant/settings", new { enabled = false, baseUrl = "https://models.example.com/v1", apiKey = "" }, Ct)).EnsureSuccessStatusCode();
        Assert.False((await admin.GetFromJsonAsync<AssistantEndpoints.AssistantSettingsDto>("/api/assistant/settings", Ct))!.HasApiKey);

        var entries = await AuditAsync(AuditActions.AssistantUpdate);
        Assert.Equal(["Turned on; URL: 127.0.0.1; Model: local-model; API key set", "Model: other-model", "Turned off; URL: models.example.com; API key removed"], entries.Select(e => e.Details));
        Assert.All(entries, e => Assert.DoesNotContain(ApiKey, e.Details!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_question_becomes_a_query_the_parser_accepts_without_sending_event_data()
    {
        var admin = _server.CreateAuthenticatedClient();
        await Ingest("""{"@t":"2026-12-03T10:00:00Z","@mt":"Order {OrderId} paid","OrderId":"order-value-not-to-send"}""");
        await Enable(admin, "openai-compatible");
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        _llm.Reply("""Here you go: {"query": "OrderId = 'x'\n and @Level = 'Error'", "explanation": "Errors for order x."}""");

        var response = await viewer.PostAsJsonAsync("/api/assistant/query", new { question = "failed orders", query = "@Level = 'Warning'" }, Ct);
        response.EnsureSuccessStatusCode();
        var answer = (await response.Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("OrderId = 'x' and @Level = 'Error'", answer.Query);
        Assert.Equal("Errors for order x.", answer.Explanation);

        // Chat completions shape: bearer key, system then user message, no sampling settings; names but no values.
        var request = Assert.Single(_llm.Requests);
        Assert.Equal("/v1/chat/completions", request.Path);
        Assert.Equal($"Bearer {ApiKey}", request.Headers["Authorization"]);
        Assert.Equal("local-model", request.Json.GetProperty("model").GetString());
        Assert.False(request.Json.TryGetProperty("temperature", out _));
        var messages = request.Json.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Contains("TQL", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        var user = messages[1].GetProperty("content").GetString()!;
        Assert.Contains("OrderId", user, StringComparison.Ordinal);
        Assert.Contains("@Level = 'Warning'", user, StringComparison.Ordinal);
        Assert.Contains("Question: failed orders", user, StringComparison.Ordinal);
        Assert.DoesNotContain("order-value-not-to-send", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_that_does_not_parse_is_sent_back_once_with_the_error()
    {
        var admin = _server.CreateAuthenticatedClient();
        await Enable(admin, "openai-compatible");
        _llm.Reply("""{"query": "1 < Elapsed < 5", "explanation": "x"}""", """{"query": "Elapsed > 1 and Elapsed < 5", "explanation": "Between 1 and 5."}""");

        var answer = (await (await admin.PostAsJsonAsync("/api/assistant/query", new { question = "elapsed between 1 and 5" }, Ct))
            .Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("Elapsed > 1 and Elapsed < 5", answer.Query);
        var retry = _llm.Requests.ToArray()[1].Json.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("`1 < Elapsed < 5`, which doesn't parse: Comparisons can't be chained", retry, StringComparison.Ordinal);

        // Twice wrong: a 422 with the last attempt, never an invalid query as an answer. Span filters parse as spans.
        _llm.Reply("""{"query": "a = ", "explanation": ""}""", "no json here");
        var failed = await admin.PostAsJsonAsync("/api/assistant/query", new { question = "?" }, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        _llm.Reply("""{"query": "@Level = 'Error'", "explanation": ""}""", """{"query": "@Duration > 500", "explanation": "Slow spans."}""");
        var spans = (await (await admin.PostAsJsonAsync("/api/assistant/query", new { question = "slow", target = "spans" }, Ct))
            .Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("@Duration > 500", spans.Query);
    }

    [Fact]
    public async Task Anthropic_requests_use_the_messages_api_with_a_cached_system_prompt()
    {
        var admin = _server.CreateAuthenticatedClient();
        var settings = await Enable(admin, "anthropic", model: "");
        Assert.Equal(AssistantClient.DefaultAnthropicModel, settings.DefaultAnthropicModel);

        var answer = (await (await admin.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct))
            .Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("@Level = 'Error'", answer.Query);

        var request = Assert.Single(_llm.Requests);
        Assert.Equal("/v1/messages", request.Path);
        Assert.Equal(ApiKey, request.Headers["x-api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.Equal(AssistantClient.AnthropicVersion, request.Headers["anthropic-version"]);
        Assert.Equal(AssistantClient.FallbackBeta, request.Headers["anthropic-beta"]);
        var body = request.Json;
        Assert.Equal(AssistantClient.DefaultAnthropicModel, body.GetProperty("model").GetString());
        Assert.Equal("default", body.GetProperty("fallbacks").GetString());
        Assert.Equal("ephemeral", body.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("json_schema", body.GetProperty("output_config").GetProperty("format").GetProperty("type").GetString());
        Assert.Equal("user", body.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.False(body.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task Explaining_needs_data_sharing_and_sends_only_redacted_data()
    {
        var admin = _server.CreateAuthenticatedClient();
        await Ingest("""{"@t":"2026-12-03T10:00:00Z","@mt":"Signup failed for {CustomerEmail}","CustomerEmail":"ada@example.com","Password":"hunter22","@x":"System.Exception: duplicate"}""");
        var id = (await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events[0].Id;
        await Enable(admin, "openai-compatible");
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var off = await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = id }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, off.StatusCode);
        Assert.Contains(AssistantEndpoints.DataSharingOffCode, await off.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.False((await viewer.GetFromJsonAsync<AssistantEndpoints.AssistantStatusDto>("/api/assistant", Ct))!.DataSharing);
        Assert.Empty(_llm.Requests);

        // A rule added after the event was stored applies too.
        (await admin.PutAsJsonAsync("/api/assistant/settings", new { dataSharing = true }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/redaction", new { rules = new[] { new { pattern = "*password*", action = "mask" }, new { pattern = "*email*", action = "mask" } } }, Ct))
            .EnsureSuccessStatusCode();
        _llm.Reply("A signup failed because the account already exists.");
        var response = await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = id }, Ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal("A signup failed because the account already exists.", (await response.Content.ReadFromJsonAsync<AssistantEndpoints.ExplanationDto>(Ct))!.Explanation);

        var sent = Assert.Single(_llm.Requests).Body;
        Assert.Contains("Signup failed", sent, StringComparison.Ordinal);
        Assert.Contains("duplicate", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("ada@example.com", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter22", sent, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", sent, StringComparison.Ordinal);
        Assert.Contains(await AuditAsync(AuditActions.AssistantExplain), e => e.TargetType == AuditTargets.Event && e.TargetId == id.ToString());

        Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = Guid.NewGuid() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = id, traceId = new string('a', 32) }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_trace_is_sent_redacted_root_and_failures_first()
    {
        var admin = _server.CreateAuthenticatedClient();
        var traceId = Guid.NewGuid().ToString("N");
        var json = $$$"""
            {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"checkout"}}]},"scopeSpans":[{"spans":[
              {"traceId":"{{{traceId}}}","spanId":"0000000000000001","name":"POST /pay","kind":2,"startTimeUnixNano":"1764756000000000000","endTimeUnixNano":"1764756000500000000"},
              {"traceId":"{{{traceId}}}","spanId":"0000000000000002","parentSpanId":"0000000000000001","name":"charge card","kind":3,"startTimeUnixNano":"1764756000100000000","endTimeUnixNano":"1764756000400000000",
               "status":{"code":2,"message":"card declined"},"attributes":[{"key":"db.password","value":{"stringValue":"pw-not-to-send"}}]}
            ]}]}]}
            """;
        (await _server.CreateClient().PostAsync("/v1/traces", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
        await Enable(admin, "openai-compatible", dataSharing: true);

        (await admin.PostAsJsonAsync("/api/assistant/explain", new { traceId = traceId.ToUpperInvariant() }, Ct)).EnsureSuccessStatusCode();
        var sent = Assert.Single(_llm.Requests).Json.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("checkout: POST /pay (Server, Unset)", sent, StringComparison.Ordinal);
        Assert.Contains("charge card (Client, Error: card declined)", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("pw-not-to-send", sent, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("/api/assistant/explain", new { traceId = new string('f', 32) }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Query_errors_are_explained_from_the_query_and_the_parsers_message_only()
    {
        var admin = _server.CreateAuthenticatedClient();
        await Enable(admin, "openai-compatible");
        _llm.Reply("Comparisons can't be chained: write Elapsed > 1 and Elapsed < 5.");

        var response = await admin.PostAsJsonAsync("/api/assistant/explain-query", new { query = "1 < Elapsed < 5" }, Ct);
        response.EnsureSuccessStatusCode();
        Assert.StartsWith("Comparisons can't be chained", (await response.Content.ReadFromJsonAsync<AssistantEndpoints.ExplanationDto>(Ct))!.Explanation, StringComparison.Ordinal);
        var user = Assert.Single(_llm.Requests).Json.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("Query: 1 < Elapsed < 5", user, StringComparison.Ordinal);
        Assert.Contains("Error: Comparisons can't be chained", user, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/assistant/explain-query", new { query = "Elapsed > 1" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Each_user_has_an_hourly_limit_and_endpoint_errors_do_not_leak_its_answer()
    {
        var admin = _server.CreateAuthenticatedClient();
        await Enable(admin, "openai-compatible");
        _llm.Reply((401, $"Incorrect API key provided: {ApiKey[..8]}"));

        var refused = await admin.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        var body = await refused.Content.ReadAsStringAsync(Ct);
        Assert.Contains("API key", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Incorrect", body, StringComparison.Ordinal);

        for (var i = 1; i < 5; i++)
        {
            (await admin.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).EnsureSuccessStatusCode();
        }

        var limited = await admin.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Contains(AssistantEndpoints.RateLimitedCode, await limited.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Another user has their own allowance.
        (await _server.CreateAuthenticatedClient(Role.Viewer).PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("""{"query": "a = 1", "explanation": "x"}""", "a = 1", "x")]
    [InlineData("```json\n{\"query\": \"a = 1\"}\n```", "a = 1", null)]
    [InlineData("Try this:\n```tql\n@Level = 'Error'\n```", "@Level = 'Error'", null)]
    [InlineData("nothing useful", null, null)]
    public void Answers_are_read_leniently(string answer, string? query, string? explanation)
    {
        Assert.Equal((query, explanation), AssistantPrompts.ParseQueryAnswer(answer));
    }

    [Fact]
    public void A_large_trace_keeps_its_root_and_failures_within_the_budget()
    {
        var start = DateTimeOffset.Parse("2026-12-03T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var spans = Enumerable.Range(0, 400).Select(i => new Span
        {
            TraceId = new string('a', 32),
            SpanId = i.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
            ParentSpanId = i == 0 ? null : "0000000000000000",
            Name = $"step {i}",
            Kind = "Internal",
            Start = start.AddMilliseconds(i),
            DurationNs = 1_000_000,
            Status = i == 399 ? "Error" : "Unset",
            IngestedAt = start,
            Service = "api",
        }).ToList();

        var text = AssistantPrompts.TraceDocument(new string('a', 32), spans, moreStored: false, maxCharacters: 5000);
        Assert.InRange(text.Length, 1000, 5000);
        Assert.Contains("step 0 (Internal, Unset)", text, StringComparison.Ordinal);
        Assert.Contains("step 399 (Internal, Error)", text, StringComparison.Ordinal);
        Assert.Contains("more spans left out", text, StringComparison.Ordinal);
    }

    private async Task<AssistantEndpoints.AssistantSettingsDto> Enable(HttpClient admin, string provider, string model = "local-model", bool dataSharing = false)
    {
        var response = await admin.PutAsJsonAsync(
            "/api/assistant/settings",
            new { enabled = true, provider, baseUrl = provider == "anthropic" ? _llm.Url : _llm.Url + "/v1", model, apiKey = ApiKey, dataSharing },
            Ct);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Ct));
        var settings = (await response.Content.ReadFromJsonAsync<AssistantEndpoints.AssistantSettingsDto>(Ct))!;
        Assert.DoesNotContain(ApiKey, JsonSerializer.Serialize(settings), StringComparison.Ordinal);
        return settings;
    }

    private async Task Ingest(string clef) =>
        Assert.Equal(HttpStatusCode.Created, (await _server.CreateClient().PostAsync("/ingest/clef", new StringContent(clef), Ct)).StatusCode);

    private async Task<List<AuditEntry>> AuditAsync(string action)
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action).OrderBy(e => e.Id).ToListAsync(Ct);
    }

    private static async Task<Dictionary<string, string[]>> Errors(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return problem.GetProperty("errors").Deserialize<Dictionary<string, string[]>>()!;
    }
}
