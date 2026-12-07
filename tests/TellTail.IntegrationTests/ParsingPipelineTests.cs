using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TellTail.Core.Pipelines;
using TellTail.Data;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Parsing pipelines: global (<c>/api/pipelines</c>), per key (<c>/api/apikeys/{id}/pipeline</c>) and the test run.</summary>
public sealed class ParsingPipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_global_pipeline_parses_events_from_every_http_format_before_filters_and_redaction()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        object[] processors =
        [
            new { type = "extract", pattern = @"^%{word:verb} %{uripath:path} %{int:status}" },
            new { type = "kv", condition = "@Message like '%=%'" },
            new { type = "level", field = "lvl", mapping = new Dictionary<string, string> { ["notice"] = "Information" } },
            new { type = "remove", fields = new[] { "lvl" } },
        ];
        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var dto = (await admin.GetFromJsonAsync<PipelineEndpoints.PipelineDto>("/api/pipelines", Ct))!;
        Assert.Equal(["extract", "kv", "level", "remove"], dto.Processors.Select(p => p.Type));
        Assert.Equal("@Message", dto.Processors[0].Field);
        Assert.Null(dto.Processors[0].Delimiter);

        // Filters see what the pipeline extracted; redaction masks extracted secrets.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/ingest-filters", new { filters = new[] { new { filter = "path = '/health'", mode = "drop" } } }, Ct)).StatusCode);

        var run = Run();
        var ingest = factory.CreateClient();
        var json = $$"""
            [{"message":"GET /orders 200","Run":"{{run}}"},
             {"message":"GET /health 200","Run":"{{run}}"},
             {"message":"login user=ada password=hunter2 lvl=warn","Run":"{{run}}"}]
            """;
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);
        var clef = $$"""{"@t":"2026-12-06T10:00:00Z","@m":"POST /cart 201","Run":"{{run}}"}""";
        Assert.Equal(HttpStatusCode.Created, (await ingest.PostAsync("/ingest/clef", new StringContent(clef), Ct)).StatusCode);
        var gelf = $$"""{"version":"1.1","host":"h","short_message":"PUT /items 204","_Run":"{{run}}"}""";
        Assert.Equal(HttpStatusCode.Accepted, (await ingest.PostAsync("/ingest/gelf", new StringContent(gelf), Ct)).StatusCode);
        var otlp = OtlpIngestTests.Request(run);
        otlp.ResourceLogs[0].ScopeLogs[0].LogRecords[0].Body = new() { StringValue = "DELETE /old 404" };
        Assert.Equal(HttpStatusCode.OK, (await ingest.PostAsync("/v1/logs", OtlpIngestTests.Protobuf(otlp), Ct)).StatusCode);

        var events = (await EventsOfRun(factory, run)).ToDictionary(e => e.Message);
        const string Login = "login user=ada password=[REDACTED] lvl=warn";
        Assert.Equal(["DELETE /old 404", "GET /orders 200", "POST /cart 201", "PUT /items 204", Login], events.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(200, events["GET /orders 200"].Attributes["status"].GetInt32());
        Assert.Equal("/cart", events["POST /cart 201"].Attributes["path"].GetString());
        Assert.Equal("PUT", events["PUT /items 204"].Attributes["verb"].GetString());
        Assert.Equal(404, events["DELETE /old 404"].Attributes["status"].GetInt32());

        var login = events[Login];
        Assert.Equal("ada", login.Attributes["user"].GetString());
        Assert.Equal("[REDACTED]", login.Attributes["password"].GetString());
        Assert.Equal("Warning", login.Level);
        Assert.False(login.Attributes.ContainsKey("lvl"));

        // Every event that didn't match the extraction is kept, and tagged.
        Assert.Equal("global[0] extract: the pattern didn't match", login.Attributes[Pipeline.ErrorAttribute].GetString());
        Assert.False(events["GET /orders 200"].Attributes.ContainsKey(Pipeline.ErrorAttribute));
    }

    [Fact]
    public async Task A_keys_pipeline_runs_after_the_global_one_on_that_keys_events()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "nginx" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "set", field = "stage", value = "global" } } }, Ct)).StatusCode);
        object[] own =
        [
            new { type = "rename", field = "stage", to = "first" },
            new { type = "split", delimiter = "|", columns = new[] { "client", "", "@Service" } },
            new { type = "timestamp", field = "client", formats = new[] { "unix" }, ignoreFailure = true },
        ];
        var saved = await admin.PutAsJsonAsync($"/api/apikeys/{created.ApiKey.Id}/pipeline", new { processors = own }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var listed = Assert.Single((await admin.GetFromJsonAsync<List<ApiKeyEndpoints.ApiKeyDto>>("/api/apikeys", Ct))!);
        Assert.Equal(["rename", "split", "timestamp"], listed.Pipeline.Select(p => p.Type));

        var run = Run();
        var json = $$"""[{"message":"10.0.0.1 | x | web","Run":"{{run}}"}]""";
        var withKey = factory.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        Assert.Equal(HttpStatusCode.OK, (await withKey.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        var events = await EventsOfRun(factory, run);
        var keyed = Assert.Single(events, e => e.ApiKeyId is not null);
        Assert.Equal("global", keyed.Attributes["first"].GetString());
        Assert.False(keyed.Attributes.ContainsKey("stage"));
        Assert.Equal("10.0.0.1", keyed.Attributes["client"].GetString());
        Assert.Equal("web", keyed.Service);

        // The failed timestamp ignores failures: not tagged.
        Assert.False(keyed.Attributes.ContainsKey(Pipeline.ErrorAttribute));

        var plain = Assert.Single(events, e => e.ApiKeyId is null);
        Assert.Equal("global", plain.Attributes["stage"].GetString());
        Assert.Null(plain.Service);
    }

    [Fact]
    public async Task Syslog_listener_events_go_through_the_global_pipeline()
    {
        await using var factory = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Ingest:Syslog:Listeners:0:Protocol"] = "Udp",
            ["Ingest:Syslog:Listeners:0:Port"] = "0",
            ["Ingest:Syslog:Listeners:0:Address"] = "127.0.0.1",
        });
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "kv" } } }, Ct)).StatusCode);

        var run = Run();
        var endPoint = factory.Services.GetRequiredService<SyslogListeners>().EndPoints[0];
        using var udp = new UdpClient();
        await udp.SendAsync(Encoding.UTF8.GetBytes($"<14>1 - host app - - - run={run} job=backup"), endPoint, Ct);

        var deadline = DateTime.UtcNow.AddSeconds(20);
        List<EventDto> events;
        do
        {
            await Task.Delay(50, Ct);
            events = await EventsWith(admin, "run", run);
        }
        while (events.Count == 0 && DateTime.UtcNow < deadline);

        Assert.Equal("backup", Assert.Single(events).Attributes["job"].GetString());
    }

    [Fact]
    public async Task Invalid_processors_get_errors_by_position_and_setting()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        object[] processors =
        [
            new { type = "extract", pattern = "(?<=x)y" },
            new { type = "nope" },
            new { type = "kv", condition = "A = " },
            new { type = "timestamp", field = "t", timeZone = "Nowhere/Here" },
            new { type = "set", field = "@Timestamp", value = "x" },
            new { type = "level" },
        ];
        var response = await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors;
        Assert.Equal(
            ["processors[0].pattern", "processors[1].type", "processors[2].condition", "processors[3].timeZone", "processors[4].field"],
            errors.Keys.Order(StringComparer.Ordinal));
        Assert.Empty((await admin.GetFromJsonAsync<PipelineEndpoints.PipelineDto>("/api/pipelines", Ct))!.Processors);

        var tooMany = Enumerable.Repeat(new { type = "kv" }, Pipeline.MaxKeyProcessors + 1).ToArray();
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "k" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        response = await admin.PutAsJsonAsync($"/api/apikeys/{created.ApiKey.Id}/pipeline", new { processors = tooMany }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("processors", (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors.Keys);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/apikeys/999/pipeline", new { processors = Array.Empty<object>() }, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_test_runs_a_draft_on_a_line_or_an_event_with_a_trace_and_saves_nothing()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        object[] draft =
        [
            new { type = "extract", pattern = @"^%{iso8601:ts} %{level:lvl} %{greedy:@Message}$" },
            new { type = "timestamp", field = "ts" },
            new { type = "level", field = "lvl" },
            new { type = "remove", fields = new[] { "ts", "lvl" } },
            new { type = "json", condition = "@Message like '%{%'" },
        ];
        var response = await admin.PostAsJsonAsync("/api/pipelines/test", new { processors = draft, line = "2026-12-01T10:30:00Z WARN disk almost full" }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<TestResult>(Ct))!;

        Assert.Equal("2026-12-01T10:30:00Z WARN disk almost full", result.Input.Message);
        Assert.Equal("disk almost full", result.Output.Message);
        Assert.Equal("Warning", result.Output.Level);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero), result.Output.Timestamp);
        Assert.Empty(result.Output.Attributes);
        Assert.Equal(["applied", "applied", "applied", "applied", "skipped"], result.Steps.Select(s => s.Outcome));
        Assert.Contains(result.Steps[0].Changes, c => c.Field == "@Message" && c.After!.Value.GetString() == "disk almost full");
        Assert.Contains(result.Steps[0].Changes, c => c.Field == "ts" && c.Before is null);
        Assert.Equal(["@Timestamp"], result.Steps[1].Changes.Select(c => c.Field));

        // An event (CLEF here), and a failure.
        response = await admin.PostAsJsonAsync(
            "/api/pipelines/test",
            new { processors = new[] { new { type = "json" } }, @event = new Dictionary<string, object> { ["@t"] = "2026-12-01T00:00:00Z", ["@m"] = "no json" } },
            Ct);
        result = (await response.Content.ReadFromJsonAsync<TestResult>(Ct))!;
        var step = Assert.Single(result.Steps);
        Assert.Equal(("failed", "there is no JSON object"), (step.Outcome, step.Error));
        Assert.Equal("global[0] json: there is no JSON object", result.Output.Attributes[Pipeline.ErrorAttribute].GetString());

        // As a key's pipeline: the saved global pipeline runs first.
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/pipelines", new { processors = new[] { new { type = "kv" } } }, Ct)).StatusCode);
        response = await admin.PostAsJsonAsync(
            "/api/pipelines/test", new { processors = new[] { new { type = "rename", field = "a", to = "b" } }, line = "a=1", scope = "key" }, Ct);
        result = (await response.Content.ReadFromJsonAsync<TestResult>(Ct))!;
        Assert.Equal([("global", "kv"), ("key", "rename")], result.Steps.Select(s => (s.Pipeline, s.Type)));
        Assert.Equal("1", result.Output.Attributes["b"].GetString());

        // Invalid drafts and inputs.
        response = await admin.PostAsJsonAsync("/api/pipelines/test", new { processors = new[] { new { type = "kv" } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("event", (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors.Keys);
        response = await admin.PostAsJsonAsync("/api/pipelines/test", new { processors = new[] { new { type = "extract" } }, line = "x" }, Ct);
        Assert.Contains("processors[0].pattern", (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors.Keys);

        // Nothing was stored by the tests.
        Assert.Empty((await admin.GetFromJsonAsync<EventPageDto>("/api/events?limit=10", Ct))!.Events);
    }

    [Fact]
    public async Task The_named_patterns_are_listed()
    {
        await using var factory = new TellTailFactory();
        var patterns = await factory.CreateAuthenticatedClient().GetFromJsonAsync<List<PipelineEndpoints.NamedPatternDto>>("/api/pipelines/patterns", Ct);

        Assert.Contains(patterns!, p => p is { Name: "int", Type: "number" });
        Assert.Contains(patterns!, p => p is { Name: "ip", Type: "string" });
    }

    [Fact]
    public async Task Processors_are_counted_by_pipeline_position_and_type()
    {
        await using var factory = new TellTailFactory();
        var meters = factory.Services.GetRequiredService<IMeterFactory>();
        var counts = new ConcurrentDictionary<string, long>();
        var durations = new ConcurrentBag<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Name.StartsWith("telltail.ingest.pipeline.", StringComparison.Ordinal))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var tag = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
            counts.AddOrUpdate($"{instrument.Name[(instrument.Name.LastIndexOf('.') + 1)..]} {tag["pipeline"]}[{tag["processor"]}] {tag["type"]}", value, (_, total) => total + value);
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            durations.Add($"{tags.ToArray().Single(t => t.Key == "processor").Value}"));
        listener.Start();

        var admin = factory.CreateAuthenticatedClient();
        object[] processors = [new { type = "kv", condition = "Parse = true" }, new { type = "json" }];
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct)).StatusCode);

        var json = """[{"message":"a=1","Parse":true},{"message":"nothing","Parse":true},{"message":"b=2"},{"message":"{\"c\":3}"}]""";
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);

        Assert.Equal(2, counts["runs global[0] kv"]);
        Assert.Equal(1, counts["matches global[0] kv"]);
        Assert.Equal(1, counts["failures global[0] kv"]);
        Assert.Equal(4, counts["runs global[1] json"]);
        Assert.Equal(1, counts["matches global[1] json"]);
        Assert.Equal(3, counts["failures global[1] json"]);
        Assert.Equal(["0", "1"], durations.Order());
    }

    [Fact]
    public async Task Another_nodes_change_applies_after_the_refresh_interval_and_broken_processors_are_skipped()
    {
        var clock = new OffsetTime();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<TimeProvider>(clock));
        var admin = factory.CreateAuthenticatedClient();
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            "/api/pipelines", new { processors = new[] { new { type = "set", field = "v", value = 1 } } }, Ct)).StatusCode);

        var ingest = factory.CreateClient();
        async Task<EventDto> SendAsync()
        {
            var run = Run();
            var response = await ingest.PostAsync(
                "/api/ingest/json", new StringContent($$"""[{"message":"m","Run":"{{run}}"}]""", Encoding.UTF8, "application/json"), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Assert.Single(await EventsOfRun(factory, run));
        }

        Assert.Equal(1, (await SendAsync()).Attributes["v"].GetInt32());

        // Another node saves (straight to the metadata store): a valid processor, and one that no longer compiles.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var settings = await db.PipelineSettings.SingleAsync(Ct);
            settings.Processors =
            [
                new ExtractProcessor { Pattern = "(?<=broken)" },
                new SetProcessor { Field = "v", Value = JsonSerializer.SerializeToElement(2) },
            ];
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(1, (await SendAsync()).Attributes["v"].GetInt32());
        clock.Offset = ParsingPipelines.RefreshInterval;
        var refreshed = await SendAsync();
        Assert.Equal(2, refreshed.Attributes["v"].GetInt32());
        Assert.False(refreshed.Attributes.ContainsKey(Pipeline.ErrorAttribute));
    }

    [Fact]
    public async Task Stored_processors_of_an_unknown_type_are_skipped_with_one_warning_and_kept_when_saved()
    {
        var logs = new ListLoggerProvider();
        await using var factory = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<ILoggerProvider>(logs));
        var admin = factory.CreateAuthenticatedClient();
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "edge" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        var keyId = created.ApiKey.Id;

        // Saved by a newer server (a rolling upgrade, or after a rollback): a type this one doesn't know (with a duplicate
        // property and an integer past 2^53, which must survive the round trip as written), and a type it knows with a
        // setting it doesn't (whose processor must not run without it, nor lose it when saved here).
        const string Future = """{"type":"future","x":1.50,"x":12345678901234567890}""";
        const string NewSetting = """{"type":"set","field":"n","value":1,"since":"v9"}""";
        const string GlobalJson = $$"""[{{Future}},{"type":"set","field":"g","value":"global"},{{NewSetting}}]""";
        const string KeyJson = """[{"type":"set","field":"k","value":"key"},{"type":"future"}]""";
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            await db.Database.ExecuteSqlRawAsync("""UPDATE "PipelineSettings" SET "Processors" = {0}""", [GlobalJson], Ct);
            await db.Database.ExecuteSqlRawAsync("""UPDATE "ApiKeys" SET "Pipeline" = {0} WHERE "Id" = {1}""", [KeyJson, keyId], Ct);
        }

        // Ingest still works, the other processors run, and each unknown processor is logged once.
        var withKey = factory.CreateClient();
        withKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
        var run = Run();
        for (var i = 0; i < 2; i++)
        {
            var json = $$"""[{"message":"m","Run":"{{run}}"}]""";
            Assert.Equal(HttpStatusCode.OK, (await withKey.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);
        }

        var events = await EventsOfRun(factory, run);
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal("global", e.Attributes["g"].GetString());
            Assert.Equal("key", e.Attributes["k"].GetString());
            Assert.False(e.Attributes.ContainsKey("n"));
            Assert.False(e.Attributes.ContainsKey(Pipeline.ErrorAttribute));
        });
        var warnings = logs.Messages.Where(m => m.Level == LogLevel.Warning && m.Text.Contains("Parsing pipeline", StringComparison.Ordinal)).Select(m => m.Text).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("processors[0] (global, future)", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("processors[2] (global, set)", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains($"processors[1] (API key {keyId}, future)", StringComparison.Ordinal));

        // Listed as stored (raw: the JSON text, exactly); saved back unchanged (with a warning), but not edited.
        var listed = Assert.Single((await admin.GetFromJsonAsync<List<ApiKeyEndpoints.ApiKeyDto>>("/api/apikeys", Ct))!);
        Assert.Equal("future", listed.Pipeline[1].Type);
        Assert.Equal("""{"type":"future"}""", listed.Pipeline[1].Raw);
        var global = (await admin.GetFromJsonAsync<PipelineEndpoints.PipelineDto>("/api/pipelines", Ct))!;
        Assert.Equal("future", global.Processors[0].Type);
        Assert.Equal(Future, global.Processors[0].Raw);
        Assert.Equal("set", global.Processors[2].Type);
        Assert.Equal(NewSetting, global.Processors[2].Raw);
        Assert.Null(global.Warnings);

        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors = global.Processors }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var dto = (await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!;
        Assert.Contains("doesn't know the processor type future", Assert.Single(dto.Warnings!["processors[0].type"]), StringComparison.Ordinal);
        Assert.Contains("can't read the settings of this set processor", Assert.Single(dto.Warnings!["processors[2].type"]), StringComparison.Ordinal);
        Assert.Contains("is kept as it is", dto.Warnings!["processors[0].type"][0], StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/apikeys/{keyId}/pipeline", new { processors = listed.Pipeline }, Ct)).StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var stored = await db.Database.SqlQueryRaw<string>("""SELECT "Processors" AS "Value" FROM "PipelineSettings" """).SingleAsync(Ct);
            Assert.StartsWith($"[{Future},", stored, StringComparison.Ordinal);
            Assert.EndsWith($",{NewSetting}]", stored, StringComparison.Ordinal);
            var key = await db.Database.SqlQueryRaw<string>("""SELECT "Pipeline" AS "Value" FROM "ApiKeys" """).SingleAsync(Ct);
            Assert.EndsWith(""",{"type":"future"}]""", key, StringComparison.Ordinal);
        }

        // Warned about again once saved: the global pipeline on any save here, a key's once it changed (this save didn't).
        async Task SendAgain()
        {
            var again = $$"""[{"message":"m","Run":"{{Run()}}"}]""";
            Assert.Equal(HttpStatusCode.OK, (await withKey.PostAsync("/api/ingest/json", new StringContent(again, Encoding.UTF8, "application/json"), Ct)).StatusCode);
        }

        int Logged(string what) => logs.Messages.Count(m => m.Text.Contains(what, StringComparison.Ordinal));
        await SendAgain();
        Assert.Equal(2, Logged("processors[0] (global, future)"));
        Assert.Equal(1, Logged($"processors[1] (API key {keyId}, future)"));
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            $"/api/apikeys/{keyId}/pipeline", new { processors = new object[] { new { type = "set", field = "k", value = "changed" }, listed.Pipeline[1] } }, Ct)).StatusCode);
        await SendAgain();
        Assert.Equal(2, Logged($"processors[1] (API key {keyId}, future)"));

        async Task<ValidationProblem> Refused(object processor)
        {
            var response = await admin.PutAsJsonAsync("/api/pipelines", new { processors = new[] { processor } }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!;
        }

        // Edited, or not JSON: refused.
        Assert.Contains("processors[0].type", (await Refused(new { type = "future", raw = """{"type":"future","x":2}""" })).Errors.Keys);
        Assert.Contains("JSON text", (await Refused(new { type = "future", raw = "{not json" })).Errors["processors[0].type"][0], StringComparison.Ordinal);

        // Each saved one is kept once: sent twice, the second is refused.
        var twice = await admin.PutAsJsonAsync("/api/pipelines", new { processors = new[] { global.Processors[0], global.Processors[0] } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);
        Assert.Equal(["processors[1].type"], (await twice.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors.Keys);

        // The test takes any (not too long), skips it, and says so.
        var tested = await admin.PostAsJsonAsync(
            "/api/pipelines/test", new { processors = new object[] { new { type = "future", raw = """{"type":"future","y":1}""" } }, line = "x" }, Ct);
        Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
        var skipped = Assert.Single((await tested.Content.ReadFromJsonAsync<TestResult>(Ct))!.Warnings["processors[0].type"]);
        Assert.Contains("the test skips it", skipped, StringComparison.Ordinal);
        Assert.DoesNotContain("kept", skipped, StringComparison.Ordinal);
        var tooLong = await admin.PostAsJsonAsync(
            "/api/pipelines/test",
            new { processors = new object[] { new { type = "future", raw = $$"""{"type":"future","y":"{{new string('a', 70_000)}}"}""" } }, line = "x" },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("at most 65536 characters", (await tooLong.Content.ReadFromJsonAsync<ValidationProblem>(Ct))!.Errors["processors[0].type"][0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Moving_a_redacted_field_where_redaction_doesnt_reach_saves_with_a_warning()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        object[] processors =
        [
            new { type = "rename", field = "password", to = "pw" },
            new { type = "set", field = "@Message", copyFrom = "api_token" },
            new { type = "rename", field = "password", to = "old_password" },
            new { type = "rename", field = "pin", to = "p" },
        ];
        var saved = await admin.PutAsJsonAsync("/api/pipelines", new { processors }, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var warnings = (await saved.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings!;
        Assert.Equal(["processors[0].to", "processors[1].field"], warnings.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("no rule matches pw", warnings["processors[0].to"][0], StringComparison.Ordinal);
        Assert.Contains("built-ins such as @Message are never redacted", warnings["processors[1].field"][0], StringComparison.Ordinal);

        // A copy leaves its source, whose value redaction scrubs from the copy too: the warning says it holds only while
        // the source is kept.
        Assert.Contains("the copy is only redacted while api_token is kept", warnings["processors[1].field"][0], StringComparison.Ordinal);

        var tested = await admin.PostAsJsonAsync("/api/pipelines/test", new { processors, line = "x" }, Ct);
        Assert.Equal(HttpStatusCode.OK, tested.StatusCode);
        Assert.Equal(warnings.Keys.Order(StringComparer.Ordinal), (await tested.Content.ReadFromJsonAsync<TestResult>(Ct))!.Warnings.Keys.Order(StringComparer.Ordinal));

        // A key's own rules count for its pipeline.
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "app" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(
            $"/api/apikeys/{created.ApiKey.Id}/redaction", new { rules = new[] { new { pattern = "pin", action = "mask" } } }, Ct)).StatusCode);
        var own = await admin.PutAsJsonAsync($"/api/apikeys/{created.ApiKey.Id}/pipeline", new { processors = new[] { processors[3] } }, Ct);
        Assert.Equal(["processors[0].to"], (await own.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings!.Keys);
        var ownTest = await admin.PostAsJsonAsync(
            "/api/pipelines/test", new { processors = new[] { processors[3] }, line = "x", scope = "key", keyId = created.ApiKey.Id }, Ct);
        Assert.Equal(["processors[0].to"], (await ownTest.Content.ReadFromJsonAsync<TestResult>(Ct))!.Warnings.Keys);
    }

    [Fact]
    public async Task Copying_a_redacted_field_warns_that_the_copy_is_unredacted_only_when_a_later_processor_takes_the_source_away()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        async Task<string?> CopyWarning(string url, params object[] processors)
        {
            var response = await admin.PutAsJsonAsync(url, new { processors }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var warnings = (await response.Content.ReadFromJsonAsync<PipelineEndpoints.PipelineDto>(Ct))!.Warnings;
            return warnings is not null && warnings.TryGetValue("processors[0].field", out var w) ? Assert.Single(w) : null;
        }

        object copy = new { type = "set", field = "pw", copyFrom = "password" };

        // Kept: the copy is redacted with it.
        var kept = await CopyWarning("/api/pipelines", copy);
        Assert.Contains("the copy is only redacted while password is kept", kept, StringComparison.Ordinal);
        Assert.Contains("3 or more characters", kept, StringComparison.Ordinal);
        var run = Run();
        var json = $$"""[{"message":"login","password":"hunter2","Run":"{{run}}"}]""";
        Assert.Equal(HttpStatusCode.OK, (await factory.CreateClient().PostAsync(
            "/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct)).StatusCode);
        var stored = Assert.Single(await EventsOfRun(factory, run));
        Assert.Equal("[REDACTED]", stored.Attributes["pw"].GetString());

        // Removed, renamed or overwritten later in the same pipeline: the copy is stored unredacted.
        Assert.Contains(
            "processors[1] removes password later: copying it there stores its value unredacted",
            await CopyWarning("/api/pipelines", copy, new { type = "remove", fields = new[] { "password" } }),
            StringComparison.Ordinal);
        Assert.Contains(
            "processors[2] renames password later",
            await CopyWarning("/api/pipelines", copy, new { type = "set", field = "x", value = 1 }, new { type = "rename", field = "password", to = "old_password" }),
            StringComparison.Ordinal);

        // For the global pipeline, a key's pipeline (which runs after it) counts too.
        var created = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "app" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        var keyUrl = $"/api/apikeys/{created.ApiKey.Id}/pipeline";
        Assert.Null(await CopyWarning(keyUrl, new { type = "remove", fields = new[] { "password" } }));
        Assert.Contains(
            "API key app's pipeline (processors[0]) removes password",
            await CopyWarning("/api/pipelines", copy),
            StringComparison.Ordinal);

        // A key's own copy only looks at the key's later processors.
        Assert.Contains("the copy is only redacted while password is kept", await CopyWarning(keyUrl, copy), StringComparison.Ordinal);
        Assert.Contains("processors[1] overwrites password later", await CopyWarning(keyUrl, copy, new { type = "set", field = "password", value = "x" }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_keys_that_send_events_can_have_a_pipeline()
    {
        await using var factory = new TellTailFactory();
        var admin = factory.CreateAuthenticatedClient();
        var body = new { processors = new[] { new { type = "set", field = "a", value = "b" } } };
        var readOnly = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "reader", permissions = new[] { "read" } }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        var revoked = (await (await admin.PostAsJsonAsync("/api/apikeys", new { title = "old" }, Ct))
            .Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/apikeys/{revoked.ApiKey.Id}", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/apikeys/{readOnly.ApiKey.Id}/pipeline", body, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/apikeys/{revoked.ApiKey.Id}/pipeline", body, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/apikeys/9999/pipeline", body, Ct)).StatusCode);
        Assert.All(
            (await admin.GetFromJsonAsync<List<ApiKeyEndpoints.ApiKeyDto>>("/api/apikeys", Ct))!,
            k => Assert.Empty(k.Pipeline));
    }

    [Fact]
    public async Task Only_admins_can_see_change_or_test_pipelines()
    {
        await using var factory = new TellTailFactory();
        foreach (var role in new[] { Role.Viewer, Role.Editor })
        {
            var client = factory.CreateAuthenticatedClient(role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/pipelines", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/pipelines/patterns", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/pipelines", new { processors = Array.Empty<object>() }, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/pipelines/test", new { processors = Array.Empty<object>(), line = "x" }, Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/apikeys/1/pipeline", new { processors = Array.Empty<object>() }, Ct)).StatusCode);
        }

        // Cookie requests that change state need the CSRF header, the test run too.
        var noCsrf = factory.CreateAuthenticatedClient();
        noCsrf.DefaultRequestHeaders.Remove("X-TellTail-Csrf");
        Assert.Equal(HttpStatusCode.BadRequest, (await noCsrf.PostAsJsonAsync("/api/pipelines/test", new { processors = Array.Empty<object>(), line = "x" }, Ct)).StatusCode);
    }

    private static string Run() => Guid.NewGuid().ToString("N");

    private static async Task<List<EventDto>> EventsOfRun(TellTailFactory factory, string run) =>
        await EventsWith(factory.CreateAuthenticatedClient(), "Run", run);

    private static async Task<List<EventDto>> EventsWith(HttpClient client, string attribute, string value)
    {
        var page = await client.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        return [.. page!.Events.Where(e => e.Attributes.TryGetValue(attribute, out var r) && r.ValueKind == JsonValueKind.String && r.GetString() == value)];
    }

    private sealed record ValidationProblem(Dictionary<string, string[]> Errors);

    private sealed record TestResult(EventDto Input, EventDto Output, List<StepResult> Steps, Dictionary<string, string[]> Warnings);

    private sealed record StepResult(string Pipeline, int Index, string Type, string Outcome, string? Error, List<ChangeResult> Changes);

    private sealed record ChangeResult(string Field, JsonElement? Before, JsonElement? After);

    /// <summary>The system clock moved forward by <see cref="Offset"/>.</summary>
    private sealed class OffsetTime : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
    }
}
