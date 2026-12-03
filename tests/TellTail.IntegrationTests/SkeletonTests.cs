using System.Net;
using System.Net.Http.Json;

namespace TellTail.IntegrationTests;

public sealed class SkeletonTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Health_endpoints_report_healthy(string path)
    {
        var response = await _client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Version_endpoint_returns_name_and_version()
    {
        var info = await _client.GetFromJsonAsync<VersionDto>("/api/version", TestContext.Current.CancellationToken);

        Assert.NotNull(info);
        Assert.Equal("TellTail", info.Name);
        Assert.Equal(typeof(Program).Assembly.GetName().Version!.ToString(3), info.Version);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/events")]
    [InlineData("/settings/storage")]
    public async Task Client_routes_fall_back_to_index_html(string path)
    {
        var response = await _client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(TellTailFactory.IndexMarker, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("/api/nope")]
    [InlineData("/health/nope")]
    public async Task Unknown_api_and_health_paths_are_404_not_spa(string path)
    {
        var response = await _client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed record VersionDto(string Name, string Version, string? Commit);
}
