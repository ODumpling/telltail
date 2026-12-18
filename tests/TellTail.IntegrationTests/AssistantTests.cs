using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TellTail.Core.Redaction;
using TellTail.Core.Traces;
using TellTail.Data;
using TellTail.Data.Assistant;
using TellTail.Data.Audit;
using TellTail.Data.Redaction;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// One server and one fake model endpoint shared by <see cref="AssistantTests"/>, with the events and the trace they
/// explain ingested once. Each test resets the assistant settings and the fake (<see cref="ResetAsync"/>), and uses its
/// own users, since the hourly limit is per user and lasts for the server's life.
/// </summary>
public sealed class AssistantFixture : IAsyncLifetime
{
    public const string ApiKey = "sk-assistant-test-key-secret";

    public TellTailFactory Server { get; } = TellTailFactory.With(new Dictionary<string, string>
    {
        ["Assistant:AllowLoopback"] = "true",
        ["Assistant:RequestsPerHour"] = "5",
    });

    public FakeLlmServer Llm { get; private set; } = null!;

    /// <summary>The signup event (with an email, a password and an exception) the explain tests send.</summary>
    public string SignupEventId { get; private set; } = "";

    /// <summary>A two-span trace: the root, and a failed child with a password attribute.</summary>
    public string TraceId { get; } = Guid.NewGuid().ToString("N");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Llm = await FakeLlmServer.StartAsync();
        var ingest = Server.CreateClient();
        foreach (var clef in new[]
        {
            """{"@t":"2026-12-03T10:00:00Z","@mt":"Order {OrderId} paid","OrderId":"order-value-not-to-send"}""",
            """{"@t":"2026-12-03T10:00:01Z","@mt":"Signup failed for {CustomerEmail}","CustomerEmail":"ada@example.com","Password":"hunter22","@x":"System.Exception: duplicate"}""",
        })
        {
            Assert.Equal(HttpStatusCode.Created, (await ingest.PostAsync("/ingest/clef", new StringContent(clef), Ct)).StatusCode);
        }

        var json = $$$"""
            {"resourceSpans":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"checkout"}}]},"scopeSpans":[{"spans":[
              {"traceId":"{{{TraceId}}}","spanId":"0000000000000001","name":"POST /pay","kind":2,"startTimeUnixNano":"1764756000000000000","endTimeUnixNano":"1764756000500000000"},
              {"traceId":"{{{TraceId}}}","spanId":"0000000000000002","parentSpanId":"0000000000000001","name":"charge card","kind":3,"startTimeUnixNano":"1764756000100000000","endTimeUnixNano":"1764756000400000000",
               "status":{"code":2,"message":"card declined"},"attributes":[{"key":"db.password","value":{"stringValue":"pw-not-to-send"}}]}
            ]}]}]}
            """;
        (await ingest.PostAsync("/v1/traces", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();

        var page = await Server.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events?filter=" + Uri.EscapeDataString("has(CustomerEmail)"), Ct);
        SignupEventId = Assert.Single(page!.Events).Id.ToString();

        await using var scope = Server.Services.CreateAsyncScope();
        _redactionRules = await scope.ServiceProvider.GetRequiredService<RedactionSettingsService>().GetDefaultsAsync(Ct);
    }

    private IReadOnlyList<RedactionRule> _redactionRules = [];

    /// <summary>
    /// The assistant back to its defaults (off, no endpoint or key), the default redaction rules back to the server's
    /// first ones, and the fake with no replies or requests.
    /// </summary>
    public async Task ResetAsync()
    {
        await using var scope = Server.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<RedactionSettingsService>().SaveDefaultsAsync(_redactionRules, Ct);
        scope.ServiceProvider.GetRequiredService<IngestRedaction>().Invalidate();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        var settings = await db.AssistantSettings.SingleAsync(Ct);
        settings.Enabled = false;
        settings.Provider = AssistantProvider.OpenAiCompatible;
        settings.BaseUrl = null;
        settings.Model = null;
        settings.ApiKey = null;
        settings.DataSharing = false;
        settings.UpdatedAt = null;
        await db.SaveChangesAsync(Ct);
        Llm.Reset();
    }

    public async ValueTask DisposeAsync()
    {
        await Llm.DisposeAsync();
        await Server.DisposeAsync();
    }
}

/// <summary>
/// The natural-language assistant (<c>/api/assistant</c>) against a fake model endpoint: off by default, Admin-only
/// settings with a write-only key, both providers' request shapes, questions answered with queries the parser accepts
/// (asked again once), explanations only with data sharing on and only of redacted data, and the per-user rate limit.
/// </summary>
public sealed class AssistantTests(AssistantFixture fixture) : IClassFixture<AssistantFixture>, IAsyncLifetime
{
    private const string ApiKey = AssistantFixture.ApiKey;

    private readonly TellTailFactory _server = fixture.Server;
    private readonly FakeLlmServer _llm = fixture.Llm;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Off_by_default_and_only_Admins_see_or_change_the_settings()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = NewUser();
        var editor = NewUser(Role.Editor);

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

        // Turning it on needs a complete endpoint; a metadata address is refused even with loopback allowed.
        var incomplete = await admin.PutAsJsonAsync("/api/assistant/settings", new { enabled = true }, Ct);
        var errors = await Errors(incomplete);
        Assert.Contains("baseUrl", errors.Keys);
        Assert.Contains("model", errors.Keys);
        var metadata = await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "http://169.254.169.254/v1", model = "m" }, Ct);
        Assert.Contains("baseUrl", (await Errors(metadata)).Keys);
        Assert.Empty(_llm.Requests);
    }

    [Fact]
    public void A_loopback_address_is_refused_unless_Assistant_AllowLoopback_is_set()
    {
        using var client = new AssistantClient(Options.Create(new AssistantOptions()), NullLogger<AssistantClient>.Instance);
        Assert.Contains("AllowLoopback", client.Validate("http://127.0.0.1:11434/v1"), StringComparison.Ordinal);
        Assert.Null(client.Validate("https://models.example.com/v1"));
        Assert.Null(client.Validate("https://models.example.com/v1/@team"));

        // An @ in the authority is refused even with an empty user name (UserInfo is then empty).
        Assert.NotNull(client.Validate("https://@models.example.com/v1"));
        Assert.NotNull(client.Validate("https://user@models.example.com/v1"));
        Assert.NotNull(client.Validate("https://:@models.example.com"));
    }

    [Fact]
    public async Task A_save_from_an_older_version_is_refused_and_api_keys_must_be_printable_ascii()
    {
        var admin = _server.CreateAuthenticatedClient();
        var opened = await Settings(admin);
        var saved = await Enable(admin, "openai-compatible");
        Assert.Equal(opened.Version + 1, saved.Version);

        // Another Admin's form, opened before that save: refused, nothing changed.
        var stale = await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "https://models.example.com/v1", apiKey = "sk-other", version = opened.Version }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(_llm.Url + "/v1", (await Settings(admin)).BaseUrl);
        var current = await admin.PutAsJsonAsync("/api/assistant/settings", new { model = "m2", version = saved.Version }, Ct);
        current.EnsureSuccessStatusCode();
        Assert.Equal(saved.Version + 1, (await current.Content.ReadFromJsonAsync<AssistantEndpoints.AssistantSettingsDto>(Ct))!.Version);

        foreach (var key in new[] { "sk-with space", "sk-ключ", "sk- x", "sk-\u007f" })
        {
            Assert.Contains("apiKey", (await Errors(await admin.PutAsJsonAsync("/api/assistant/settings", new { apiKey = key }, Ct))).Keys);
        }

        (await admin.PutAsJsonAsync("/api/assistant/settings", new { apiKey = "sk-proj_A1.b2~c3+/=" }, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task The_api_key_is_never_returned_or_audited_and_must_be_entered_again_for_a_new_address()
    {
        var admin = _server.CreateAuthenticatedClient();
        var since = await LastAuditIdAsync();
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
        Assert.False((await Settings(admin)).HasApiKey);

        var entries = await AuditAsync(AuditActions.AssistantUpdate, since);
        Assert.Equal(["Turned on; URL: 127.0.0.1; Model: local-model; API key set", "Model: other-model", "Turned off; URL: models.example.com; API key removed"], entries.Select(e => e.Details));
        Assert.All(entries, e => Assert.DoesNotContain(ApiKey, e.Details!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Removing_the_url_or_changing_the_provider_needs_the_key_again_when_the_address_changes()
    {
        var admin = _server.CreateAuthenticatedClient();

        // Anthropic through a gateway: removing the URL would send the key to the public API.
        await Enable(admin, "anthropic");
        Assert.Contains("apiKey", (await Errors(await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "" }, Ct))).Keys);

        // A chat completions endpoint: switching to Anthropic (its default address) too.
        await Enable(admin, "openai-compatible");
        Assert.Contains("apiKey", (await Errors(await admin.PutAsJsonAsync("/api/assistant/settings", new { provider = "anthropic", baseUrl = "" }, Ct))).Keys);
        Assert.Equal(_llm.Url + "/v1", (await Settings(admin)).BaseUrl);

        // The same scheme, host and port keeps the key: another path, or the default address written out.
        (await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = _llm.Url + "/v2" }, Ct)).EnsureSuccessStatusCode();
        Assert.True((await Settings(admin)).HasApiKey);
        (await admin.PutAsJsonAsync("/api/assistant/settings", new { provider = "anthropic", baseUrl = "", apiKey = ApiKey }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "HTTPS://API.anthropic.com:443/" }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "" }, Ct)).EnsureSuccessStatusCode();
        var kept = await Settings(admin);
        Assert.True(kept.HasApiKey);
        Assert.Null(kept.BaseUrl);
        Assert.Contains("apiKey", (await Errors(await admin.PutAsJsonAsync("/api/assistant/settings", new { baseUrl = "http://api.anthropic.com" }, Ct))).Keys);
    }

    [Fact]
    public async Task A_question_becomes_a_query_the_parser_accepts_without_sending_event_data()
    {
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible");
        _llm.Reply("""Here you go: {"query": "OrderId = 'x'\n and @Level = 'Error'", "explanation": "Errors for order x."}""");

        var response = await NewUser().PostAsJsonAsync("/api/assistant/query", new { question = "failed orders", query = "@Level = 'Warning'" }, Ct);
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
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible");
        var user = NewUser();
        _llm.Reply("""{"query": "1 < Elapsed < 5", "explanation": "x"}""", """{"query": "Elapsed > 1 and Elapsed < 5", "explanation": "Between 1 and 5."}""");

        var answer = (await (await user.PostAsJsonAsync("/api/assistant/query", new { question = "elapsed between 1 and 5" }, Ct))
            .Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("Elapsed > 1 and Elapsed < 5", answer.Query);
        var retry = _llm.Requests.ToArray()[1].Json.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("`1 < Elapsed < 5`, which doesn't parse: Comparisons can't be chained", retry, StringComparison.Ordinal);

        // Twice wrong: a 422 with the last attempt, never an invalid query as an answer. Span filters parse as spans.
        _llm.Reply("""{"query": "a = ", "explanation": ""}""", "no json here");
        var failed = await user.PostAsJsonAsync("/api/assistant/query", new { question = "?" }, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        _llm.Reply("""{"query": "@Level = 'Error'", "explanation": ""}""", """{"query": "@Duration > 500", "explanation": "Slow spans."}""");
        var spans = (await (await user.PostAsJsonAsync("/api/assistant/query", new { question = "slow", target = "spans" }, Ct))
            .Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("@Duration > 500", spans.Query);
    }

    [Fact]
    public async Task Anthropic_requests_through_a_gateway_use_the_messages_api_without_the_fallback()
    {
        var admin = _server.CreateAuthenticatedClient();
        var settings = await Enable(admin, "anthropic", model: "", dataSharing: true);
        Assert.Equal(AssistantClient.DefaultAnthropicModel, settings.DefaultAnthropicModel);
        var user = NewUser();

        var answer = (await (await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct))
            .Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("@Level = 'Error'", answer.Query);

        // The base URL isn't api.anthropic.com: the older API version, no server-side fallback beta or parameter.
        var request = Assert.Single(_llm.Requests);
        Assert.Equal("/v1/messages", request.Path);
        Assert.Equal(ApiKey, request.Headers["x-api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.Equal(AssistantClient.GatewayAnthropicVersion, request.Headers["anthropic-version"]);
        Assert.False(request.Headers.ContainsKey("anthropic-beta"));
        var body = request.Json;
        Assert.Equal(AssistantClient.DefaultAnthropicModel, body.GetProperty("model").GetString());
        Assert.False(body.TryGetProperty("fallbacks", out _));
        Assert.Equal("ephemeral", body.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());
        var output = body.GetProperty("output_config");
        Assert.Equal("json_schema", output.GetProperty("format").GetProperty("type").GetString());
        Assert.Equal("low", output.GetProperty("effort").GetString());
        Assert.Equal("user", body.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.False(body.TryGetProperty("temperature", out _));
        Assert.False(body.TryGetProperty("thinking", out _));

        // Explaining: medium effort, and its short system prompt isn't marked for a cache it can't use.
        _llm.Reply("An explanation.");
        (await user.PostAsJsonAsync("/api/assistant/explain", new { eventId = fixture.SignupEventId }, Ct)).EnsureSuccessStatusCode();
        var explain = _llm.Requests.Last().Json;
        Assert.Equal("medium", explain.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.False(explain.GetProperty("output_config").TryGetProperty("format", out _));
        Assert.False(explain.GetProperty("system")[0].TryGetProperty("cache_control", out _));
    }

    [Fact]
    public async Task Requests_to_the_Claude_API_get_the_current_version_and_the_server_side_fallback()
    {
        using var client = new AssistantClient(Options.Create(new AssistantOptions()), NullLogger<AssistantClient>.Instance);
        var prompt = new AssistantPrompt("system", "question", AssistantPrompts.QuerySchema(), AssistantPrompts.QueryEffort);

        using var claude = client.AnthropicRequest(new Uri("https://api.anthropic.com/v1/messages"), ApiKey, AssistantClient.DefaultAnthropicModel, prompt);
        Assert.Equal(AssistantClient.AnthropicVersion, Assert.Single(claude.Headers.GetValues("anthropic-version")));
        Assert.Equal(AssistantClient.FallbackBeta, Assert.Single(claude.Headers.GetValues("anthropic-beta")));
        var body = JsonNode.Parse(await claude.Content!.ReadAsStringAsync(Ct))!;
        Assert.Equal("default", body["fallbacks"]!.GetValue<string>());

        // A model without the fallback gets neither; a gateway gets neither for any model.
        using var older = client.AnthropicRequest(new Uri("https://api.anthropic.com/v1/messages"), ApiKey, "claude-haiku-4-5", prompt);
        Assert.False(older.Headers.Contains("anthropic-beta"));
        using var gateway = client.AnthropicRequest(new Uri("https://llm-gateway.example.com/v1/messages"), ApiKey, AssistantClient.DefaultAnthropicModel, prompt);
        Assert.False(gateway.Headers.Contains("anthropic-beta"));
        Assert.Equal(AssistantClient.GatewayAnthropicVersion, Assert.Single(gateway.Headers.GetValues("anthropic-version")));
        Assert.DoesNotContain("fallbacks", await gateway.Content!.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("claude-opus-5-5", true)]
    [InlineData("claude-sonnet-5-5", true)]
    [InlineData("claude-haiku-5-5", true)]
    [InlineData("claude-fable-5-2", true)]
    [InlineData("claude-opus-4-7", true)]
    [InlineData("claude-sonnet-4-6", true)]
    [InlineData("anthropic.claude-opus-5-5", true)]
    [InlineData("claude-opus-5.5", true)]
    [InlineData("claude-sonnet-4.6", true)]
    [InlineData("claude-opus-6-0", false)]
    [InlineData("claude-haiku-4.5", false)]
    [InlineData("claude-haiku-4-5", false)]
    [InlineData("claude-sonnet-4-5-20250929", false)]
    [InlineData("claude-opus-4-5", false)]
    [InlineData("local-model", false)]
    public void Effort_is_sent_only_to_models_that_take_it(string model, bool effort)
    {
        Assert.Equal(effort, AssistantClient.TakesEffort(model));
        var body = AssistantClient.AnthropicBody(model, new AssistantPrompt("s", "u", AssistantPrompts.QuerySchema(), "low"), 1000, fallback: false);
        Assert.Equal(effort, body["output_config"]!.AsObject().ContainsKey("effort"));
        Assert.Equal("json_schema", body["output_config"]!["format"]!["type"]!.GetValue<string>());
        Assert.Null(AssistantClient.AnthropicBody("claude-haiku-4-5", new AssistantPrompt("s", "u", Effort: "low"), 1000, fallback: false)["output_config"]);
    }

    [Fact]
    public async Task Explaining_needs_data_sharing_and_sends_only_redacted_data()
    {
        var admin = _server.CreateAuthenticatedClient();
        var id = fixture.SignupEventId;
        await Enable(admin, "openai-compatible");
        var viewer = NewUser();
        var since = await LastAuditIdAsync();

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
        var audited = Assert.Single(await AuditAsync(AuditActions.AssistantExplain, since));
        Assert.Equal((AuditTargets.Event, id, AuditOutcome.Success), (audited.TargetType, audited.TargetId, audited.Outcome));

        Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = Guid.NewGuid() }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = id, traceId = new string('a', 32) }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Questions_and_explanations_go_through_the_askers_access_policies()
    {
        var admin = _server.CreateAuthenticatedClient();
        await Enable(admin, "openai-compatible", dataSharing: true);
        var name = $"viewer-{Guid.NewGuid():N}";
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer, name);
        var id = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == name).Id;
        var created = await admin.PostAsJsonAsync("/api/access-policies", new { name = $"No passwords {id}", hiddenAttributes = new[] { "Password" }, userIds = new[] { id } }, Ct);
        created.EnsureSuccessStatusCode();
        var policy = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        try
        {
            // The names a question is sent with leave out the hidden ones.
            _llm.Reply("""{"query": "has(OrderId)", "explanation": "Orders."}""");
            (await viewer.PostAsJsonAsync("/api/assistant/query", new { question = "orders" }, Ct)).EnsureSuccessStatusCode();
            var asked = Assert.Single(_llm.Requests).Body;
            Assert.Contains("OrderId", asked, StringComparison.Ordinal);
            Assert.Contains("CustomerEmail", asked, StringComparison.Ordinal);
            Assert.DoesNotContain("Password", asked, StringComparison.Ordinal);

            // An event is sent to be explained without them.
            _llm.Reply("A signup failed.");
            (await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = fixture.SignupEventId }, Ct)).EnsureSuccessStatusCode();
            var explained = _llm.Requests.Last().Body;
            Assert.Contains("Signup failed", explained, StringComparison.Ordinal);
            Assert.DoesNotContain("Password", explained, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter22", explained, StringComparison.Ordinal);

            // One outside a row filter isn't sent at all.
            (await admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = $"Orders {id}", filter = "has(OrderId)", userIds = new[] { id } }, Ct)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsJsonAsync("/api/assistant/explain", new { eventId = fixture.SignupEventId }, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsJsonAsync("/api/assistant/explain", new { traceId = fixture.TraceId }, Ct)).StatusCode);
            Assert.Equal(2, _llm.Requests.Count);
        }
        finally
        {
            (await admin.DeleteAsync($"/api/access-policies/{policy}", Ct)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task A_trace_is_sent_redacted_root_and_failures_first()
    {
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible", dataSharing: true);
        var user = NewUser();

        (await user.PostAsJsonAsync("/api/assistant/explain", new { traceId = fixture.TraceId.ToUpperInvariant() }, Ct)).EnsureSuccessStatusCode();
        var sent = Assert.Single(_llm.Requests).Json.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("checkout: POST /pay (Server, Unset)", sent, StringComparison.Ordinal);
        Assert.Contains("charge card (Client, Error: card declined)", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("pw-not-to-send", sent, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await user.PostAsJsonAsync("/api/assistant/explain", new { traceId = new string('f', 32) }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Query_errors_are_explained_from_the_query_and_the_parsers_message_only()
    {
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible");
        var user = NewUser();
        _llm.Reply("Comparisons can't be chained: write Elapsed > 1 and Elapsed < 5.");

        var response = await user.PostAsJsonAsync("/api/assistant/explain-query", new { query = "1 < Elapsed < 5" }, Ct);
        response.EnsureSuccessStatusCode();
        Assert.StartsWith("Comparisons can't be chained", (await response.Content.ReadFromJsonAsync<AssistantEndpoints.ExplanationDto>(Ct))!.Explanation, StringComparison.Ordinal);
        var sent = Assert.Single(_llm.Requests).Json.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("Query: 1 < Elapsed < 5", sent, StringComparison.Ordinal);
        Assert.Contains("Error: Comparisons can't be chained", sent, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await user.PostAsJsonAsync("/api/assistant/explain-query", new { query = "Elapsed > 1" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task Each_user_has_an_hourly_limit_and_endpoint_errors_do_not_leak_its_answer()
    {
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible", dataSharing: true);
        var user = NewUser();
        _llm.Reply((401, $"Incorrect API key provided: {ApiKey[..8]}"));

        var refused = await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        var body = await refused.Content.ReadAsStringAsync(Ct);
        Assert.Contains("API key", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Incorrect", body, StringComparison.Ordinal);

        // Explaining something that isn't there doesn't use up a request.
        Assert.Equal(HttpStatusCode.NotFound, (await user.PostAsJsonAsync("/api/assistant/explain", new { eventId = Guid.NewGuid() }, Ct)).StatusCode);
        for (var i = 1; i < 5; i++)
        {
            (await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).EnsureSuccessStatusCode();
        }

        var limited = await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Contains(AssistantEndpoints.RateLimitedCode, await limited.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Another user has their own allowance.
        (await NewUser().PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task An_overloaded_endpoint_is_asked_again_once()
    {
        await Enable(_server.CreateAuthenticatedClient(), "anthropic");
        var user = NewUser();
        _llm.Reply((529, "Overloaded"));
        (await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(2, _llm.Requests.Count);

        _llm.Reply((503, "Unavailable"), (529, "Overloaded"));
        var failed = await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.Contains("overloaded (529)", await failed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(4, _llm.Requests.Count);
    }

    [Fact]
    public void An_overloaded_answer_is_retried_only_if_the_wait_leaves_time()
    {
        using var overloaded = new HttpResponseMessage((HttpStatusCode)529);
        Assert.Equal(AssistantClient.DefaultRetryDelay, AssistantClient.RetryDelay(overloaded, TimeSpan.FromSeconds(60)));
        overloaded.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromSeconds(10), AssistantClient.RetryDelay(overloaded, TimeSpan.FromSeconds(60)));
        Assert.Null(AssistantClient.RetryDelay(overloaded, TimeSpan.FromSeconds(15)));
        using var failed = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        Assert.Null(AssistantClient.RetryDelay(failed, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task Chat_endpoints_that_refuse_max_tokens_get_max_completion_tokens_and_content_parts_are_read()
    {
        // A model name of its own: which endpoints take max_completion_tokens is remembered for the server's life.
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible", model: "reasoning-model");
        var user = NewUser();
        _llm.Reply((400, "Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead."));
        _llm.ReplyJson(200, new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = """{"query": "@Level = 'Fatal'", """ },
                        new JsonObject { ["type"] = "text", ["text"] = """ "explanation": "Fatal events."}""" }),
                },
                ["finish_reason"] = "stop",
            }),
        });

        var answer = (await (await user.PostAsJsonAsync("/api/assistant/query", new { question = "fatal" }, Ct))
            .Content.ReadFromJsonAsync<AssistantEndpoints.AskResponse>(Ct))!;
        Assert.Equal("@Level = 'Fatal'", answer.Query);
        Assert.Equal("Fatal events.", answer.Explanation);

        (await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).EnsureSuccessStatusCode();
        var requests = _llm.Requests.Select(r => r.Json).ToArray();
        Assert.Equal(3, requests.Length);
        Assert.True(requests[0].TryGetProperty("max_tokens", out _));
        Assert.All(requests[1..], r =>
        {
            Assert.True(r.TryGetProperty("max_completion_tokens", out _));
            Assert.False(r.TryGetProperty("max_tokens", out _));
        });
    }

    [Fact]
    public async Task A_max_tokens_too_large_for_the_model_points_at_the_setting_and_the_switch_waits_for_an_answer()
    {
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible", model: "capped-model");
        var user = NewUser();

        // Refused for its value: not sent again with max_completion_tokens, which a server may ignore (losing the cap).
        _llm.ReplyJson(400, Error("max_tokens is too large: 8192. This model supports at most 4096 completion tokens, whereas you provided 8192.", param: "max_tokens", code: "invalid_value"));
        var capped = await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.BadGateway, capped.StatusCode);
        Assert.Contains("Assistant:MaxOutputTokens", await capped.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.True(Assert.Single(_llm.Requests).Json.TryGetProperty("max_tokens", out _));

        // Unsupported, but the retry with max_completion_tokens fails too: not remembered, so the next request sends max_tokens.
        _llm.Requests.Clear();
        _llm.ReplyJson(400, Error("Unsupported parameter: 'max_tokens'.", param: "max_tokens", code: "unsupported_parameter"));
        _llm.Reply((500, "Internal error"));
        Assert.Equal(HttpStatusCode.BadGateway, (await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).StatusCode);
        (await user.PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(["max_tokens", "max_completion_tokens", "max_tokens"], _llm.Requests.Select(r => r.Json.TryGetProperty("max_tokens", out _) ? "max_tokens" : "max_completion_tokens"));
    }

    [Theory]
    [InlineData("Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.", null, null, false, "Unsupported")]
    [InlineData("Invalid request", "max_tokens", "unsupported_parameter", false, "Unsupported")]
    [InlineData("This model takes max_completion_tokens.", null, null, false, "Unsupported")]
    [InlineData("max_tokens is too large: 8192. This model supports at most 4096 completion tokens.", "max_tokens", null, false, "Cap")]
    [InlineData("Invalid value", "max_tokens", "invalid_value", false, "Cap")]
    [InlineData("max_completion_tokens is too large: 8192.", "max_completion_tokens", null, true, "Cap")]
    [InlineData("Unknown model 'x'.", "model", null, false, "None")]
    [InlineData("messages must not be empty", null, null, true, "None")]
    public void A_400_about_the_output_cap_is_read_as_unsupported_or_as_its_value(string message, string? param, string? code, bool completionTokens, string expected)
    {
        var body = JsonSerializer.SerializeToElement(Error(message, param, code));
        Assert.Equal(expected, AssistantClient.MaxTokensErrorOf(body, completionTokens).ToString());
    }

    [Fact]
    public async Task One_deadline_covers_every_call_a_request_makes()
    {
        using var client = new AssistantClient(
            Options.Create(new AssistantOptions { AllowLoopback = true, Timeout = TimeSpan.FromSeconds(2) }), NullLogger<AssistantClient>.Instance);
        var settings = new AssistantSettings { Enabled = true, BaseUrl = _llm.Url + "/v1", Model = "local-model" };
        var prompt = new AssistantPrompt("system", "question");
        _llm.ReplyAfter(TimeSpan.FromSeconds(1.2), "first");
        _llm.ReplyAfter(TimeSpan.FromSeconds(1.2), "second");

        // Each call alone fits in the timeout; the two together don't.
        var deadline = client.StartDeadline();
        Assert.Equal("first", await client.CompleteAsync(settings, prompt, deadline, Ct));
        var late = await Assert.ThrowsAsync<AssistantException>(() => client.CompleteAsync(settings, prompt, deadline, Ct));
        Assert.Equal(504, late.Status);
    }

    [Fact]
    public async Task An_explanation_the_caller_leaves_is_audited_as_a_failure()
    {
        await Enable(_server.CreateAuthenticatedClient(), "openai-compatible", dataSharing: true);
        var since = await LastAuditIdAsync();
        _llm.ReplyAfter(TimeSpan.FromSeconds(5), "Too late.");

        // The caller leaves once the event has been sent.
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var explain = NewUser().PostAsJsonAsync("/api/assistant/explain", new { eventId = fixture.SignupEventId }, leave.Token);
        for (var i = 0; i < 100 && _llm.Requests.IsEmpty; i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Single(_llm.Requests);
        await leave.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => explain);

        // Recorded once the server sees the request aborted.
        List<AuditEntry> entries = [];
        for (var i = 0; i < 50 && entries.Count == 0; i++)
        {
            await Task.Delay(100, Ct);
            entries = await AuditAsync(AuditActions.AssistantExplain, since);
        }

        var entry = Assert.Single(entries);
        Assert.Equal((AuditTargets.Event, fixture.SignupEventId, AuditOutcome.Failure), (entry.TargetType, entry.TargetId, entry.Outcome));
    }

    private static JsonObject Error(string message, string? param = null, string? code = null) => new()
    {
        ["error"] = new JsonObject { ["message"] = message, ["type"] = "invalid_request_error", ["param"] = param, ["code"] = code },
    };

    [Fact]
    public async Task A_blocked_address_is_not_named_to_the_user()
    {
        // Saved directly: the settings endpoint refuses it, but a host name can resolve to such an address.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var settings = await db.AssistantSettings.SingleAsync(Ct);
            (settings.Enabled, settings.BaseUrl, settings.Model) = (true, "http://169.254.169.254/v1", "m");
            await db.SaveChangesAsync(Ct);
        }

        var response = await NewUser().PostAsJsonAsync("/api/assistant/query", new { question = "errors" }, Ct);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("server log", body, StringComparison.Ordinal);
        Assert.DoesNotContain("169.254", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Assistant:", body, StringComparison.Ordinal);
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

    /// <summary>A new user (the hourly limit is per user, and the server is shared by the tests).</summary>
    private HttpClient NewUser(string role = Role.Viewer) =>
        _server.CreateAuthenticatedClient(role, $"{role.ToLowerInvariant()}-{Guid.NewGuid():N}");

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

    private static async Task<AssistantEndpoints.AssistantSettingsDto> Settings(HttpClient admin) =>
        (await admin.GetFromJsonAsync<AssistantEndpoints.AssistantSettingsDto>("/api/assistant/settings", Ct))!;

    /// <summary>This test's entries: those for <paramref name="action"/> after <paramref name="since"/> (<see cref="LastAuditIdAsync"/>).</summary>
    private async Task<List<AuditEntry>> AuditAsync(string action, long since)
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        return await db.AuditEntries.AsNoTracking().Where(e => e.Action == action && e.Id > since).OrderBy(e => e.Id).ToListAsync(Ct);
    }

    private async Task<long> LastAuditIdAsync()
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        return await db.AuditEntries.MaxAsync(e => (long?)e.Id, Ct) ?? 0;
    }

    private static async Task<Dictionary<string, string[]>> Errors(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return problem.GetProperty("errors").Deserialize<Dictionary<string, string[]>>()!;
    }
}
