using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/events/{id}</c>: validation and access. Lookups and click-to-filter are <see cref="StorageConformanceTests{TBackend}"/>.</summary>
public sealed class EventDetailTests(TellTailFactory server) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Malformed_id_is_400()
    {
        var malformed = await server.CreateAuthenticatedClient().GetAsync("/api/events/not-a-uuid", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var problem = await malformed.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("An event id is a UUID.", problem.GetProperty("errors").GetProperty("id")[0].GetString());
    }

    [Fact]
    public async Task Needs_a_signed_in_user_or_a_read_key()
    {
        var admin = server.CreateAuthenticatedClient();
        using var content = new StringContent("""[{ "message": "secret" }]""", Encoding.UTF8, "application/json");
        (await admin.PostAsync("/api/ingest/json", content, Ct)).EnsureSuccessStatusCode();
        var id = (await admin.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events[0].Id;
        var path = $"/api/events/{id}";

        var anonymous = server.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await server.CreateAuthenticatedClient(Data.Users.Role.Viewer).GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.SendAsync(WithKey(path, await CreateKey(admin, "read")), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(WithKey(path, await CreateKey(admin, "ingest")), Ct)).StatusCode);
    }

    private static async Task<string> CreateKey(HttpClient admin, string permission)
    {
        var response = await admin.PostAsJsonAsync("/api/apikeys", new { title = permission, permissions = new[] { permission } }, Ct);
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
