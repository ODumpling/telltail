using System.Globalization;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.Utility;
using TellTail.Storage.ClickHouse;

namespace TellTail.IntegrationTests;

/// <summary>
/// The ClickHouse store as a tenant's own user (<c>Tenants:DatabaseUsers</c>, #372) on a server that keeps system tables
/// behind grants: what the conformance suite can't see from outside the store.
/// </summary>
public sealed class TenantUserClickHouseTests(TenantUserClickHouseBackend backend) : IClassFixture<TenantUserClickHouseBackend>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_cancelled_query_of_a_tenants_user_is_stopped_on_the_server()
    {
        var (database, connectionString) = backend.NewTenantStore();
        using (var admin = backend.Client(database))
        {
            await admin.ExecuteNonQueryAsync("CREATE TABLE slow (x UInt64) ENGINE = MergeTree ORDER BY x SETTINGS index_granularity = 1", null, null, Ct);
            await admin.ExecuteNonQueryAsync("INSERT INTO slow SELECT number FROM numbers(120)", null, null, Ct);
        }

        using var client = new ClickHouseClient(connectionString);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var queryId = Guid.NewGuid().ToString();
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));

        // A minute of work, half a second a row; dropping the HTTP request alone leaves it running.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClickHouseEventStore.ReadAsync(
            client, client, "SELECT sleepEachRow(0.5) FROM slow SETTINGS max_block_size = 1, max_threads = 1", null, r => r.ReadAsync(cancel.Token), cancel.Token, queryId));

        using var server = backend.Client("default");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Convert.ToInt64(await server.ExecuteScalarAsync($"SELECT count() FROM system.processes WHERE query_id = '{queryId}'", null, null, Ct), CultureInfo.InvariantCulture) > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The tenant's query is still running on the server.");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task A_tenants_user_sees_only_its_own_queries_running()
    {
        var (database, connectionString) = backend.NewTenantStore();
        using var tenant = new ClickHouseClient(connectionString);
        using var server = backend.Client(database);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var others = Guid.NewGuid().ToString();
        var running = server.ExecuteScalarAsync(
            "SELECT count() FROM system.numbers WHERE sipHash64(number) = 0", null, new QueryOptions { QueryId = others }, stop.Token);
        try
        {
            await Tenancy.EventuallyAsync(
                async () => Convert.ToInt64(await server.ExecuteScalarAsync($"SELECT count() FROM system.processes WHERE query_id = '{others}'", null, null, Ct), CultureInfo.InvariantCulture) > 0,
                "the server's query to run");
            var users = (string[])(await tenant.ExecuteScalarAsync("SELECT groupUniqArray(user) FROM system.processes", null, null, Ct))!;
            Assert.Equal([new ClickHouseClientSettings(connectionString).Username], users);
        }
        finally
        {
            await server.ExecuteNonQueryAsync($"KILL QUERY WHERE query_id = '{others}' SYNC", null, new QueryOptions { UseSession = false }, Ct);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => running);
        }
    }
}
