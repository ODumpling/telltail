using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TellTail.Data;
using TellTail.Data.Users;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// User changes stay serialized across nodes sharing one metadata store. Every request gets its own
/// <see cref="UserAuthentication.UserGate"/>, as if each ran on another node, so only the database lock keeps the
/// "no user yet" and "another enabled Admin is left" checks from racing.
/// </summary>
public sealed class UserGateTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        NpgsqlConnection.ClearAllPools();
    }

    [Theory]
    [InlineData("Sqlite")]
    [InlineData("Postgres")]
    public async Task Concurrent_setups_on_separate_nodes_create_one_admin(string provider)
    {
        await using var server = Server(provider);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Browser(server).PostAsJsonAsync(
            "/api/auth/setup",
            new { userName = $"admin{i}", password = TellTailFactory.AdminPassword, setupToken = TellTailFactory.SetupToken },
            Ct)));

        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(5, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, await CountAsync(server, db => db.Users));
    }

    [Theory]
    [InlineData("Sqlite")]
    [InlineData("Postgres")]
    public async Task Admins_demoting_each_other_on_separate_nodes_leave_an_admin(string provider)
    {
        await using var server = Server(provider);
        var first = server.CreateAuthenticatedClient();
        var second = server.CreateAuthenticatedClient(Role.Admin, "admin2");
        var ids = await first.GetFromJsonAsync<List<UserSummary>>("/api/users", Ct);
        var firstId = ids!.Single(u => u.UserName == "admin").Id;
        var secondId = ids!.Single(u => u.UserName == "admin2").Id;

        // Several rounds: without the database lock both demotions often pass the check before either commits.
        for (var round = 0; round < 5; round++)
        {
            var results = await Task.WhenAll(
                first.PatchAsJsonAsync($"/api/users/{secondId}", new { role = "Viewer" }, Ct),
                second.PatchAsJsonAsync($"/api/users/{firstId}", new { role = "Viewer" }, Ct));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Equal(1, await CountAsync(server, db => db.UserRoles.Where(r => r.RoleId == Role.Id(Role.Admin))));

            // The remaining Admin promotes the other back for the next round.
            var (admin, demoted) = results[0].IsSuccessStatusCode ? (first, firstId) : (second, secondId);
            Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/users/{demoted}", new { role = "Admin" }, Ct)).StatusCode);
        }
    }

    private TellTailFactory Server(string provider)
    {
        var settings = new Dictionary<string, string>();
        if (provider == "Postgres")
        {
            if (!postgres.Available)
            {
                Assert.Skip("Docker is not available.");
            }

            settings["Metadata:Provider"] = "Postgres";
            settings["Metadata:ConnectionString"] = postgres.NewDatabase();
        }

        return TellTailFactory.With(settings, services => services.AddTransient<UserAuthentication.UserGate>());
    }

    private static HttpClient Browser(TellTailFactory server)
    {
        var client = server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        return client;
    }

    private static async Task<int> CountAsync<T>(TellTailFactory server, Func<MetadataDbContext, IQueryable<T>> query)
    {
        await using var scope = server.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<MetadataDbContext>()).CountAsync(Ct);
    }

    private sealed record UserSummary(string Id, string UserName);
}
