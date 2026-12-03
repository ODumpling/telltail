using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.ApiKeys;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Server with ingest keys required (the production default).</summary>
public sealed class KeyRequiredFactory : TellTailFactory
{
    public KeyRequiredFactory() => RequireApiKey = true;
}

public sealed class ApiKeyTests(KeyRequiredFactory factory) : IClassFixture<KeyRequiredFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Signed in, for key management and reads; ingest goes through the cookie-free <see cref="_client"/>.</summary>
    private readonly HttpClient _admin = factory.CreateAuthenticatedClient();
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Metadata_database_is_created_and_fully_migrated_on_startup()
    {
        Assert.True(File.Exists(Path.Combine(factory.DataPath, SqliteMetadataDbContext.FileName)));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Assert.IsType<SqliteMetadataDbContext>(db);
        Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.False(db.Database.HasPendingModelChanges(), "Model changed without a migration: run dotnet ef migrations add.");
    }

    [Fact]
    public async Task Created_key_is_listed_without_its_token_and_stored_only_as_a_hash()
    {
        var created = await CreateKey(new { title = "  Orders API  ", minimumLevel = "warn", appliedProperties = new { env = "prod" } });

        Assert.StartsWith("tt_", created.Token);
        Assert.True(created.Token.Length >= 40);
        Assert.Equal("Orders API", created.ApiKey.Title);
        Assert.Equal("Warning", created.ApiKey.MinimumLevel);
        Assert.Equal("prod", created.ApiKey.AppliedProperties["env"]);
        Assert.Equal(["ingest"], created.ApiKey.Permissions);
        Assert.Equal(created.Token[..created.ApiKey.TokenPrefix.Length], created.ApiKey.TokenPrefix);
        Assert.Null(created.ApiKey.RevokedAt);

        var listJson = await _admin.GetStringAsync("/api/apikeys", Ct);
        Assert.DoesNotContain(created.Token, listJson);
        var listed = Assert.Single(JsonSerializer.Deserialize<List<ApiKeyDto>>(listJson, JsonSerializerOptions.Web)!, k => k.Id == created.ApiKey.Id);
        Assert.Equal(created.ApiKey.TokenPrefix, listed.TokenPrefix);

        await using var connection = new SqliteConnection(SqliteMetadataDbContext.ConnectionString(factory.DataPath));
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TokenHash FROM ApiKeys WHERE Id = $id";
        command.Parameters.AddWithValue("$id", created.ApiKey.Id);
        Assert.Equal(ApiKeyTokens.Hash(created.Token), await command.ExecuteScalarAsync(Ct));
        command.CommandText = "SELECT COUNT(*) FROM ApiKeys WHERE TokenHash = $t OR TokenPrefix = $t OR AppliedProperties LIKE '%' || $t || '%'";
        command.Parameters.AddWithValue("$t", created.Token);
        Assert.Equal(0L, await command.ExecuteScalarAsync(Ct));
    }

    [Theory]
    [InlineData("""{"title":""}""")]
    [InlineData("""{"title":"x","minimumLevel":"loud"}""")]
    [InlineData("""{"title":"x","permissions":[]}""")]
    [InlineData("""{"title":"x","permissions":["ingest","admin"]}""")]
    [InlineData("""{"title":"x","appliedProperties":{" ":"a"}}""")]
    [InlineData("""{"title":"x","appliedProperties":{"a":null}}""")]
    public async Task Invalid_key_requests_are_rejected(string body)
    {
        var response = await _admin.PostAsync("/api/apikeys", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Revoking_an_unknown_key_is_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.DeleteAsync("/api/apikeys/999999", Ct)).StatusCode);
    }

    [Fact]
    public async Task Ingest_without_a_key_is_401_before_the_body_is_read()
    {
        var response = await Ingest(null, "not json");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ingest_accepts_a_valid_key_and_rejects_an_unknown_one_via_either_header(bool compatHeader)
    {
        var created = await CreateKey(new { title = "either header" });

        Assert.Equal(HttpStatusCode.OK, (await Ingest(created.Token, Batch("valid key"), compatHeader)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ingest(created.Token + "x", Batch("bad key"), compatHeader)).StatusCode);
    }

    [Theory]
    [InlineData("/api/ingest/json")]
    [InlineData("/api/events/raw?clef")]
    public async Task Ingest_accepts_a_key_in_the_query_string(string path)
    {
        var created = await CreateKey(new { title = "query string" });
        var content = path.Contains("clef", StringComparison.Ordinal)
            ? ("""{"@t":"2026-12-03T10:00:00Z","@mt":"via query"}""", "application/x-ndjson")
            : (Batch("via query"), "application/json");
        var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        HttpRequestMessage Request(string token) => new(HttpMethod.Post, $"{path}{separator}apiKey={Uri.EscapeDataString(token)}")
        {
            Content = new StringContent(content.Item1, System.Text.Encoding.UTF8, content.Item2),
        };

        Assert.True((await _client.SendAsync(Request(created.Token), Ct)).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(Request(created.Token + "x"), Ct)).StatusCode);
    }

    [Fact]
    public async Task Read_endpoints_ignore_a_key_in_the_query_string()
    {
        var created = await CreateKey(new { title = "query reader", permissions = new[] { "read" } });

        var response = await _client.GetAsync($"/api/events?apiKey={Uri.EscapeDataString(created.Token)}", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Revoked_key_is_rejected_and_stays_listed_as_revoked()
    {
        var created = await CreateKey(new { title = "to revoke" });
        Assert.Equal(HttpStatusCode.OK, (await Ingest(created.Token, Batch("before revoke"))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/apikeys/{created.ApiKey.Id}", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await Ingest(created.Token, Batch("after revoke"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Ingest(created.Token, Batch("after revoke"), compatHeader: true)).StatusCode);
        var listed = (await _admin.GetFromJsonAsync<List<ApiKeyDto>>("/api/apikeys", Ct))!.Single(k => k.Id == created.ApiKey.Id);
        Assert.NotNull(listed.RevokedAt);
    }

    [Fact]
    public async Task Key_without_ingest_permission_is_403()
    {
        var created = await CreateKey(new { title = "reader", permissions = new[] { "read" } });

        Assert.Equal(HttpStatusCode.Forbidden, (await Ingest(created.Token, Batch("read only"))).StatusCode);
    }

    [Fact]
    public async Task Key_drops_events_below_its_minimum_level_and_applies_its_properties()
    {
        var created = await CreateKey(new { title = "filtered", minimumLevel = "Warning", appliedProperties = new { env = "prod", team = "orders" } });
        var run = Guid.NewGuid().ToString("N");

        var response = await Ingest(created.Token, $$"""
            [
              { "level": "Debug", "message": "dropped debug", "run": "{{run}}" },
              { "level": "info", "message": "dropped info", "run": "{{run}}" },
              { "level": "WARN", "message": "kept warning", "run": "{{run}}", "env": "dev" },
              { "level": "Error", "message": "kept error", "run": "{{run}}" },
              { "level": "custom", "message": "kept unknown level", "run": "{{run}}" }
            ]
            """);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("ingested").GetInt32());

        var page = await _admin.GetFromJsonAsync<EventPageDto>("/api/events?limit=1000", Ct);
        var events = page!.Events.Where(e => e.Attributes.TryGetValue("run", out var r) && r.GetString() == run).ToList();
        Assert.Equal(["kept error", "kept unknown level", "kept warning"], events.Select(e => e.Message).Order());
        Assert.All(events, e =>
        {
            Assert.Equal("prod", e.Attributes["env"].GetString());
            Assert.Equal("orders", e.Attributes["team"].GetString());
            Assert.Equal((uint)created.ApiKey.Id, e.ApiKeyId);
        });
    }

    [Fact]
    public async Task Keys_survive_a_restart()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-restart-").FullName;
        try
        {
            CreatedApiKeyDto created;
            await using (var first = TellTailFactory.WithDataPath(dataPath, requireApiKey: true))
            {
                var response = await first.CreateAuthenticatedClient().PostAsJsonAsync("/api/apikeys", new { title = "durable" }, Ct);
                created = (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!;
            }

            SqliteConnection.ClearAllPools();
            await using var second = TellTailFactory.WithDataPath(dataPath, requireApiKey: true);
            var client = second.CreateAuthenticatedClient();
            Assert.Contains(await client.GetFromJsonAsync<List<ApiKeyDto>>("/api/apikeys", Ct) ?? [], k => k.Id == created.ApiKey.Id);
            var ingest = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json") { Content = new StringContent(Batch("after restart"), System.Text.Encoding.UTF8, "application/json") };
            ingest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", created.Token);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(ingest, Ct)).StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private async Task<CreatedApiKeyDto> CreateKey(object request)
    {
        var response = await _admin.PostAsJsonAsync("/api/apikeys", request, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedApiKeyDto>(Ct))!;
    }

    private Task<HttpResponseMessage> Ingest(string? token, string json, bool compatHeader = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/json")
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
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

    private static string Batch(string message) => JsonSerializer.Serialize(new[] { new { message } });
}

internal sealed record ApiKeyDto(
    int Id,
    string Title,
    string TokenPrefix,
    string? MinimumLevel,
    Dictionary<string, string> AppliedProperties,
    List<string> Permissions,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt);

internal sealed record CreatedApiKeyDto(ApiKeyDto ApiKey, string Token);
