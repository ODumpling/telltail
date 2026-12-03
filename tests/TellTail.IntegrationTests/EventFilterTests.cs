using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/events?filter=</c>: invalid filters. What filters match is <see cref="StorageConformanceTests{TBackend}"/>.</summary>
public sealed class EventFilterTests(TellTailFactory server) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Elapsed >", "ends too early", 9, 0)]
    [InlineData("@Level = 'Error' and Elapsed", "Expected a comparison for Elapsed", 21, 7)]
    [InlineData("@Nope = 1", "Unknown built-in property @Nope", 0, 5)]
    [InlineData("Name = 'x'; DROP TABLE events", "Unexpected character ';'", 10, 1)]
    public async Task Invalid_filter_is_a_400_with_message_and_position(string filter, string message, int position, int length)
    {
        var response = await server.CreateAuthenticatedClient().GetAsync($"/api/events?filter={Uri.EscapeDataString(filter)}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Invalid filter", problem.GetProperty("title").GetString());
        Assert.Contains(message, problem.GetProperty("errors").GetProperty("filter")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal(position, problem.GetProperty("position").GetInt32());
        Assert.Equal(length, problem.GetProperty("length").GetInt32());
    }

    [Fact]
    public void Level_severity_matches_the_canonical_levels() =>
        Assert.Equal(LogLevels.All, BuiltInExtensions.LevelsBySeverity);
}
