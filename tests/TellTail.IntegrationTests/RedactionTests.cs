using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Ingest redaction: default rules (<c>/api/redaction</c>) and per-key rules (<c>/api/apikeys/{id}/redaction</c>).</summary>
public sealed class RedactionTests
{
    private const string Masked = "[REDACTED]";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Default_rules_mask_common_secrets_in_properties_and_the_rendered_message()
    {
        await using var factory = new TellTailFactory();
        var run = Guid.NewGuid().ToString("N");

        // The client rendering (@r) of the formatted token holds the secret too.
        var clef = $$$"""
            {"@t":"2026-12-03T10:00:00Z","@mt":"Login {User} with {Password:l}","@r":["hunter22"],"User":"ada","Password":"hunter22","Request":{"Headers":{"Authorization":"Bearer abc.def"}},"@x":"System.Exception: rejected hunter22","Run":"{{{run}}}"}
            """;
        Assert.Equal(HttpStatusCode.Created, (await factory.CreateClient().PostAsync("/ingest/clef", new StringContent(clef), Ct)).StatusCode);

        var e = Assert.Single(await EventsOfRun(factory, run));
        Assert.Equal($"Login ada with {Masked}", e.Message);
        Assert.Equal(Masked, e.Attributes["Password"].GetString());
        Assert.Equal(Masked, e.Attributes["Request"].GetProperty("Headers").GetProperty("Authorization").GetString());
        Assert.Equal($"System.Exception: rejected {Masked}", e.Exception);
    }

    [Fact]
    public async Task Otlp_template_attribute_is_stored_and_redaction_renders_from_it()
    {
        await using var factory = new TellTailFactory();
        var run = Guid.NewGuid().ToString("N");
        var ingest = factory.CreateClient();

        // Serilog OTLP sink shape: rendered body + message_template.text.
        var protobuf = OtlpIngestTests.Request(run);
        var record = protobuf.ResourceLogs[0].ScopeLogs[0].LogRecords[0];
        record.Body = new AnyValue { StringValue = "Order 1042 failed" };
        record.Attributes.Add(Kv("message_template.text", "Order {OrderId} failed"));
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(protobuf), Ct)).StatusCode);

        var json = $$$"""
            {"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"Login ada with hunter22"},"attributes":[
              {"key":"User","value":{"stringValue":"ada"}},{"key":"Password","value":{"stringValue":"hunter22"}},
              {"key":"message_template.text","value":{"stringValue":"Login {User} with {Password}"}},
              {"key":"Run","value":{"stringValue":"{{{run}}}"}}]}]}]}]}
            """;
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/v1/logs", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        var events = await EventsOfRun(factory, run);
        Assert.Equal(2, events.Count);
        var order = Assert.Single(events, e => e.MessageTemplate == "Order {OrderId} failed");
        Assert.Equal("Order 1042 failed", order.Message);
        var login = Assert.Single(events, e => e.MessageTemplate == "Login {User} with {Password}");
        Assert.Equal($"Login ada with {Masked}", login.Message);
        Assert.Equal(Masked, login.Attributes["Password"].GetString());
        Assert.All(events, e => Assert.False(e.Attributes.ContainsKey("message_template.text")));
    }

    [Fact]
    public async Task Saved_default_rules_apply_to_json_otlp_logs_and_spans()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var rules = new[] { new { pattern = "card*", action = "drop" }, new { pattern = "*password*", action = "mask" } };

        var saved = await admin.PutAsJsonAsync("/api/redaction", new { rules }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var dto = (await admin.GetFromJsonAsync<RedactionEndpoints.RedactionDto>("/api/redaction", Ct))!;
        Assert.Equal([("card*", "drop"), ("*password*", "mask")], dto.Rules.Select(r => (r.Pattern, r.Action)));
        Assert.Contains(dto.Defaults, r => r.Pattern == "*token");

        var run = Guid.NewGuid().ToString("N");
        var ingest = factory.CreateClient();
        var json = $$"""[{"messageTemplate":"Paid with {Card}","Card":"4111111111111111","token":"still here","Run":"{{run}}"}]""";
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        var otlp = OtlpIngestTests.Request(run);
        otlp.ResourceLogs[0].ScopeLogs[0].LogRecords[0].Attributes.Add(Kv("card.number", "4111111111111111"));
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(otlp), Ct)).StatusCode);

        var grpc = OtlpIngestTests.Request(run);
        grpc.ResourceLogs[0].ScopeLogs[0].LogRecords[0].Attributes.Add(Kv("db.password", "pg-secret"));
        await OtlpGrpcTests.Invoker(factory).AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), grpc);

        var events = await EventsOfRun(factory, run);
        Assert.Equal(3, events.Count);
        var fromJson = Assert.Single(events, e => e.MessageTemplate == "Paid with {Card}");
        Assert.Equal("Paid with {Card}", fromJson.Message);
        Assert.False(fromJson.Attributes.ContainsKey("Card"));
        Assert.Equal("still here", fromJson.Attributes["token"].GetString()); // the defaults were replaced
        Assert.DoesNotContain(events, e => e.Attributes.ContainsKey("card.number"));
        Assert.Contains(events, e => e.Attributes.TryGetValue("db.password", out var v) && v.GetString() == Masked);

        var traceId = OtlpTraceTests.NewTraceId();
        var traces = OtlpTraceTests.Request(traceId);
        traces.ResourceSpans[0].ScopeSpans[0].Spans[0].Attributes.Add(Kv("user.password", "span-secret"));
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/v1/traces", OtlpTraceTests.Protobuf(traces), Ct)).StatusCode);
        var trace = await admin.GetStringAsync($"/api/traces/{traceId}", Ct);
        Assert.DoesNotContain("span-secret", trace, StringComparison.Ordinal);
        Assert.Contains(Masked, trace, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Key_rules_override_the_defaults_for_events_sent_with_that_key()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var created = await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "legacy" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct);
        var keyRules = new[] { new { pattern = "password", action = "keep" }, new { pattern = "email", action = "mask" } };

        var saved = await admin.PutAsJsonAsync($"/api/apikeys/{created!.ApiKey.Id}/redaction", new { rules = keyRules }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var listed = (await admin.GetFromJsonAsync<List<ApiKeyEndpoints.ApiKeyDto>>("/api/apikeys", Ct))!;
        Assert.Equal([("password", "keep"), ("email", "mask")], Assert.Single(listed).RedactionRules.Select(r => (r.Pattern, r.Action)));

        var run = Guid.NewGuid().ToString("N");
        var json = $$"""[{"message":"signup","Password":"hunter22","Email":"ada@example.com","Run":"{{run}}"}]""";
        var withKey = factory.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.OK, (await withKey.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        var events = await EventsOfRun(factory, run);
        var keyed = Assert.Single(events, e => e.ApiKeyId is not null);
        Assert.Equal(("hunter22", Masked), (keyed.Attributes["Password"].GetString(), keyed.Attributes["Email"].GetString()));
        var unkeyed = Assert.Single(events, e => e.ApiKeyId is null);
        Assert.Equal((Masked, "ada@example.com"), (unkeyed.Attributes["Password"].GetString(), unkeyed.Attributes["Email"].GetString()));
    }

    [Fact]
    public async Task Rules_are_validated_and_admin_only()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/redaction", new { rules = new[] { new { pattern = "x", action = "keep" } } }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/redaction", new { rules = new[] { new { pattern = " ", action = "mask" } } }, Ct)).StatusCode);
        var duplicate = new[] { new { pattern = "Token", action = "mask" }, new { pattern = "token", action = "drop" } };
        var response = await admin.PutAsJsonAsync("/api/redaction", new { rules = duplicate }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("rules[1]", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var complex = Enumerable.Range(0, 200).Select(i => new { pattern = $"*{i}*" + string.Concat(Enumerable.Repeat("a*b?", 40)), action = "mask" });
        response = await admin.PutAsJsonAsync("/api/redaction", new { rules = complex }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("too complex", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/apikeys/999/redaction", new { rules = Array.Empty<object>() }, Ct)).StatusCode);

        var editor = factory.CreateAuthenticatedClient(Role.Editor);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync("/api/redaction", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PutAsJsonAsync("/api/redaction", new { rules = Array.Empty<object>() }, Ct)).StatusCode);
    }

    private static KeyValue Kv(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };

    private static async Task<List<EventDto>> EventsOfRun(TellTailFactory factory, string run)
    {
        var page = await factory.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        return [.. page!.Events.Where(e => e.Attributes.TryGetValue("Run", out var r) && r.GetString() == run)];
    }
}
