using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

public sealed class EventIngestTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Fact]
    public async Task Ingested_events_are_listed_newest_first_with_normalized_fields()
    {
        var service = $"svc-{Guid.NewGuid():N}";
        var response = await PostJson($$"""
            [
              { "timestamp": "2026-12-03T10:00:00Z", "level": "info", "message": "first", "service": "{{service}}" },
              {
                "timestamp": "2026-12-03T12:00:02+02:00",
                "level": "WARN",
                "messageTemplate": "User {UserId} logged in from {Ip}",
                "properties": { "UserId": 42, "Ip": "10.0.0.1" },
                "exception": "System.Exception: boom",
                "service": "{{service}}",
                "environment": "prod",
                "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
                "spanId": "00f067aa0ba902b7",
                "resource": { "host.name": "web-1" },
                "RequestPath": "/orders"
              },
              { "timestamp": "2026-12-03T10:00:01Z", "message": "second", "service": "{{service}}" }
            ]
            """);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ingested").GetInt32());

        var events = (await GetEvents()).Where(e => e.Service == service).ToList();

        Assert.Equal(["first", "second", "User 42 logged in from 10.0.0.1"], events.Select(e => e.Message).Reverse());

        var first = events[2];
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:00Z"), first.Timestamp);
        Assert.Equal("Information", first.Level);
        Assert.Equal("first", first.MessageTemplate);
        Assert.Null(first.Exception);
        Assert.Empty(first.Attributes);
        Assert.Empty(first.Resource);

        Assert.Equal("Information", events[1].Level); // level defaults when omitted

        var rich = events[0];
        Assert.Equal(7, rich.Id.Version);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:02Z"), rich.Timestamp);
        Assert.Equal(TimeSpan.Zero, rich.Timestamp.Offset);
        Assert.Equal("Warning", rich.Level);
        Assert.Equal("User {UserId} logged in from {Ip}", rich.MessageTemplate);
        Assert.NotEqual(0u, rich.TemplateHash);
        Assert.Equal("System.Exception: boom", rich.Exception);
        Assert.Equal("prod", rich.Environment);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", rich.TraceId);
        Assert.Equal("00f067aa0ba902b7", rich.SpanId);
        Assert.Equal(42, rich.Attributes["UserId"].GetInt32());
        Assert.Equal("10.0.0.1", rich.Attributes["Ip"].GetString());
        Assert.Equal("/orders", rich.Attributes["RequestPath"].GetString());
        Assert.Equal("web-1", rich.Resource["host.name"]);
        Assert.True(rich.IngestedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task Events_endpoint_honours_limit()
    {
        var batch = Enumerable.Range(0, 5).Select(i => new { message = $"limit {i}" }).ToArray();
        (await _client.PostAsJsonAsync("/api/ingest/json", batch, Ct)).EnsureSuccessStatusCode();

        Assert.Equal(2, (await GetEvents("?limit=2")).Count);
    }

    [Theory]
    [InlineData("""{"message":"not an array"}""")]
    [InlineData("""[{"message":"ok"},{"level":"Error"}]""")]
    [InlineData("""[{"message":"ok","timestamp":"yesterday"}]""")]
    [InlineData("""[{"message":"ok","timestamp":"1969-12-31T23:59:59Z"}]""")]
    [InlineData("""[{"message":"before\u0000after"}]""")]
    [InlineData("""[{"message":"ok","resource":{"host":"a\u0000b"}}]""")]
    [InlineData("""[{"messageTemplate":"Host {host}","host":"a\u0000b"}]""")]
    [InlineData("""[42]""")]
    [InlineData("""not json""")]
    public async Task Invalid_batches_are_rejected_without_storing_anything(string body)
    {
        var before = (await GetEvents("?limit=1000")).Count;

        var response = await PostJson(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, (await GetEvents("?limit=1000")).Count);
    }

    [Fact]
    public async Task Events_are_stored_in_the_configured_data_folder()
    {
        (await _client.PostAsJsonAsync("/api/ingest/json", new[] { new { message = "on disk" } }, Ct)).EnsureSuccessStatusCode();

        Assert.True(File.Exists(Path.Combine(factory.DataPath, DuckDbEventStore.FileName)));
    }

    [Theory]
    [InlineData("Authorization", "Bearer tt_unknown")]
    [InlineData(TellTail.Server.ApiKeyAuthentication.CompatHeader, "tt_unknown")]
    public async Task Unknown_key_is_rejected_even_when_keys_are_optional(string header, string value)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json")
        {
            Content = new StringContent("""[{"message":"unknown key"}]""", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation(header, value);

        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(request, Ct)).StatusCode);
    }

    // The endpoint reads its own body (for the 413's CORS headers): as a bound body did, a body that isn't JSON is 415, an
    // empty or malformed one 400, and one that isn't an array a validation problem.
    [Theory]
    [InlineData("""[{"message":"ok"}]""", "text/plain", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("", "application/json", HttpStatusCode.BadRequest)]
    [InlineData("""[{"message":""", "application/json", HttpStatusCode.BadRequest)]
    [InlineData("""{"message":"not an array"}""", "application/json", HttpStatusCode.BadRequest)]
    [InlineData("""[{"message":"charset"}]""", "application/json; charset=utf-8", HttpStatusCode.OK)]
    public async Task Json_ingest_checks_the_body_as_before(string body, string contentType, HttpStatusCode expected)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);

        var response = await _client.PostAsync("/api/ingest/json", content, Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    // Its items are counted on the bytes before the document is built (JsonItems), reading the body as the serializer
    // reads a stream: a UTF-8 byte order mark is skipped, another charset is transcoded, whitespace may surround the array,
    // and anything after it, a trailing comma or a comment is malformed. A charset may be quoted.
    [Theory]
    [InlineData("﻿[{\"message\":\"bom\"}]", "utf-8", HttpStatusCode.OK)]
    [InlineData("[{\"message\":\"utf-16\"}]", "utf-16", HttpStatusCode.OK)]
    [InlineData("[{\"message\":\"quoted\"}]", "\"utf-8\"", HttpStatusCode.OK)]
    [InlineData("[{\"message\":\"quoted utf-16\"}]", "\"utf-16\"", HttpStatusCode.OK)]
    [InlineData(" \r\n [{\"message\":\"spaced\"}] \n", "utf-8", HttpStatusCode.OK)]
    [InlineData("[{\"message\":\"x\"}] x", "utf-8", HttpStatusCode.BadRequest)]
    [InlineData("[{\"message\":\"x\"}] []", "utf-8", HttpStatusCode.BadRequest)]
    [InlineData("[{\"message\":\"x\"},]", "utf-8", HttpStatusCode.BadRequest)]
    [InlineData("[{\"message\":\"x\"}] /* c */", "utf-8", HttpStatusCode.BadRequest)]
    [InlineData("5", "utf-8", HttpStatusCode.BadRequest)]
    public async Task Json_ingest_reads_the_body_as_the_serializer_did(string body, string charset, HttpStatusCode expected)
    {
        var encoding = Encoding.GetEncoding(charset.Trim('"'));
        var content = new ByteArrayContent([.. charset.Trim('"') == "utf-8" ? Encoding.UTF8.GetBytes(body) : encoding.GetBytes(body)]);
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse($"application/json; charset={charset}");

        var response = await _client.PostAsync("/api/ingest/json", content, Ct);

        Assert.Equal(expected, response.StatusCode);
    }

    // A charset that isn't a known encoding, empty included, is 415 naming it (it was a 500).
    [Theory]
    [InlineData("bogus")]
    [InlineData("\"bogus\"")]
    [InlineData("\"\"")]
    [InlineData("")]
    public async Task Json_ingest_refuses_an_unknown_charset(string charset)
    {
        var content = new ByteArrayContent("[{\"message\":\"x\"}]"u8.ToArray());
        Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={charset}"));

        var response = await _client.PostAsync("/api/ingest/json", content, Ct);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains($"charset '{charset.Trim('"')}'", problem.GetProperty("title").GetString());
    }

    private Task<HttpResponseMessage> PostJson(string json) =>
        _client.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

    private async Task<List<EventDto>> GetEvents(string query = "")
    {
        var page = await _client.GetFromJsonAsync<EventPageDto>($"/api/events{query}", Ct);
        return page!.Events;
    }
}

public sealed class EventPersistenceTests
{
    [Fact]
    public async Task Events_survive_a_server_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataPath = Directory.CreateTempSubdirectory("telltail-restart-").FullName;
        try
        {
            await using (var first = TellTailFactory.WithDataPath(dataPath))
            {
                var response = await first.CreateClient().PostAsJsonAsync("/api/ingest/json", new[] { new { message = "before restart" } }, ct);
                response.EnsureSuccessStatusCode();
            }

            await using var second = TellTailFactory.WithDataPath(dataPath);
            var page = await second.CreateAuthenticatedClient().GetFromJsonAsync<EventPageDto>("/api/events", ct);

            Assert.Equal("before restart", Assert.Single(page!.Events).Message);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }
}

internal sealed record EventPageDto(List<EventDto> Events, string? Next = null);

internal sealed record EventDto(
    Guid Id,
    DateTimeOffset Timestamp,
    DateTimeOffset IngestedAt,
    string Level,
    string MessageTemplate,
    string Message,
    uint TemplateHash,
    string? Exception,
    string? Service,
    string? Environment,
    string? TraceId,
    string? SpanId,
    Dictionary<string, JsonElement> Attributes,
    Dictionary<string, string> Resource,
    uint? ApiKeyId,
    string? ErrorGroup = null);
