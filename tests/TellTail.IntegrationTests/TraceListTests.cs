using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/traces</c>: validation and access. What lists return is <see cref="StorageConformanceTests{TBackend}"/>.</summary>
public sealed class TraceListTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Theory]
    [InlineData("@Level = 'Error'", "Unknown span property @Level")]
    [InlineData("@Duration > '5'", "@Duration is in milliseconds")]
    [InlineData("a = ", "Query ends too early")]
    public async Task Invalid_filters_are_400_with_a_position(string filter, string message)
    {
        var response = await _client.GetAsync($"/api/traces?filter={Uri.EscapeDataString(filter)}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(message, problem.GetProperty("errors").GetProperty("filter")[0].GetString(), StringComparison.Ordinal);
        Assert.True(problem.TryGetProperty("position", out _));
    }

    [Fact]
    public async Task Bad_sort_is_400_and_anonymous_is_401()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/traces?sort=name", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/traces", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_read_only_api_key_can_list_and_open_traces()
    {
        var traceId = OtlpTraceTests.NewTraceId();
        (await factory.CreateClient().PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).EnsureSuccessStatusCode();
        var created = await _client.PostAsJsonAsync("/api/apikeys", new { title = "trace reader", permissions = new[] { "read" } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        var reader = factory.CreateClient();
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/traces?filter={Uri.EscapeDataString($"@TraceId = '{traceId}'")}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/traces/{traceId}", Ct)).StatusCode);
    }
}
