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
        var (_, connectionString, slow) = await TenantQueries.SlowTableAsync(backend);
        using var client = new ClickHouseClient(connectionString);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var queryId = Guid.NewGuid().ToString();
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));

        // A minute of work, half a second a row; dropping the HTTP request alone leaves it running.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClickHouseEventStore.ReadAsync(
            client, client, slow, null, r => r.ReadAsync(cancel.Token), cancel.Token, queryId));

        using var server = backend.Client("default");
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await TenantQueries.RunningAsync(server, queryId))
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
            await Tenancy.EventuallyAsync(() => TenantQueries.RunningAsync(server, others), "the server's query to run");
            var users = (string[])(await tenant.ExecuteScalarAsync("SELECT groupUniqArray(user) FROM system.processes", null, null, Ct))!;
            Assert.Equal([new ClickHouseClientSettings(connectionString).Username], users);
        }
        finally
        {
            await TenantQueries.KillAsync(server, others);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => running);
        }
    }

    [Fact]
    public async Task Taking_a_right_from_a_user_that_is_gone_says_it_is_no_role()
    {
        // TenantStorage takes system.processes from tenants' users that another node may be deleting: it ignores this error.
        using var server = backend.Client("default");
        var ex = await Assert.ThrowsAsync<ClickHouseServerException>(
            () => server.ExecuteNonQueryAsync("REVOKE SELECT ON system.processes FROM telltail_nobody_00000000", null, null, Ct));
        Assert.Equal(511, ex.ErrorCode);
    }

    [Fact]
    public Task Other_users_still_see_a_tenants_queries_running() => TenantQueries.OthersSeeAsync(backend);

    [Fact]
    public async Task A_tenants_user_opens_its_store_under_query_settings_and_a_profile()
    {
        // Storage:ClickHouse:QuerySettings (#370) as a tenant's own user: the startup check and the settings spilling reads
        // read system tables behind grants, and the user (no profile of its own) switches to the operator's.
        var (_, connectionString) = backend.NewTenantStore();
        var profile = "p370_" + Guid.NewGuid().ToString("N")[..8];
        using (var server = backend.Client("default"))
        {
            await server.ExecuteNonQueryAsync($"CREATE SETTINGS PROFILE {profile} SETTINGS max_execution_time = 77, max_threads = 5", null, null, Ct);
        }

        using var store = await ClickHouseEventStore.OpenAsync(
            new ClickHouseOptions { ConnectionString = connectionString, QuerySettings = { ["max_threads"] = "2", ["profile"] = profile } }, Ct);

        Assert.Equal(TimeSpan.FromSeconds(77), store.QueryExecutionTimeLimit);
        Assert.Equal(2, store.ServerThreads); // the setting named outright, sent after the profile
    }
}

/// <summary>
/// The tenant's user's row policy on <c>system.processes</c> on a server with <c>users_without_row_policies_can_read_rows</c>
/// off, where any policy on a table hides its rows from users without one: the tenant's user gets none, and other users
/// see every query still.
/// </summary>
public sealed class StrictTenantUserClickHouseTests(StrictTenantUserClickHouseBackend backend) : IClassFixture<StrictTenantUserClickHouseBackend>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public Task Other_users_still_see_a_tenants_queries_running() => TenantQueries.OthersSeeAsync(backend);

    [Fact]
    public async Task Grants_and_policies_made_while_the_setting_was_on_go_as_a_tenant_starts()
    {
        using var server = backend.Client("default");
        // Another tenant's user (named as a database), as the server left it while the setting was on.
        var leftover = $"telltail_leftover_{Guid.NewGuid():N}"[..26];
        await server.ExecuteNonQueryAsync($"CREATE USER {leftover} IDENTIFIED WITH no_password", null, null, Ct);
        try
        {
            await server.ExecuteNonQueryAsync(
                $"CREATE ROW POLICY {leftover} ON system.processes AS RESTRICTIVE FOR SELECT USING user = currentUser() TO {leftover}", null, null, Ct);
            await server.ExecuteNonQueryAsync($"GRANT SELECT(query_id, user, query) ON system.processes TO {leftover}", null, null, Ct);
            // Hidden from the server's user now: even the query that counts them.
            Assert.Equal(0L, await TenantQueries.CountAsync(server, "SELECT count() FROM system.processes"));

            backend.NewTenantStore();

            Assert.Equal(0L, await TenantQueries.CountAsync(server, $"SELECT count() FROM system.row_policies WHERE short_name = '{leftover}'"));
            // Without a policy on the table, the grant would show it every query.
            Assert.Equal(0L, await TenantQueries.CountAsync(server, $"SELECT count() FROM system.grants WHERE user_name = '{leftover}'"));
            Assert.True(await TenantQueries.CountAsync(server, "SELECT count() FROM system.processes") > 0);
        }
        finally
        {
            await server.ExecuteNonQueryAsync($"DROP ROW POLICY IF EXISTS {leftover} ON system.processes", null, null, Ct);
            await server.ExecuteNonQueryAsync($"DROP USER IF EXISTS {leftover}", null, null, Ct);
        }
    }

    [Fact]
    public async Task A_tenants_user_gets_no_row_policy_nor_running_queries_and_its_cancelled_reads_still_end()
    {
        var (database, connectionString, slow) = await TenantQueries.SlowTableAsync(backend);
        using var tenant = new ClickHouseClient(connectionString);
        using var server = backend.Client("default");
        var user = new ClickHouseClientSettings(connectionString).Username;

        Assert.Equal(0L, await TenantQueries.CountAsync(server, $"SELECT count() FROM system.row_policies WHERE short_name = '{user}'"));
        var denied = await Assert.ThrowsAsync<ClickHouseServerException>(() => tenant.ExecuteScalarAsync("SELECT count() FROM system.processes", null, null, Ct));
        Assert.Equal(497, denied.ErrorCode);

        // Its KILL QUERY is refused, which isn't an error of the read's; the query runs on.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var read = Guid.NewGuid().ToString();
        cancel.CancelAfter(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClickHouseEventStore.ReadAsync(
            tenant, tenant, slow, null, r => r.ReadAsync(cancel.Token), cancel.Token, read));
        await TenantQueries.KillAsync(server, read);
        Assert.Equal(0L, await TenantQueries.CountAsync(server, $"SELECT count() FROM system.tables WHERE database = '{database}' AND name LIKE 'telltail_row_policy_probe%'"));
    }
}

internal static class TenantQueries
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A tenant's store with a table to read slowly from: a minute of work, half a second a row.</summary>
    public static async Task<(string Database, string ConnectionString, string Slow)> SlowTableAsync(TenantUserClickHouseBackend backend)
    {
        var (database, connectionString) = backend.NewTenantStore();
        using var admin = backend.Client(database);
        await admin.ExecuteNonQueryAsync("CREATE TABLE slow (x UInt64) ENGINE = MergeTree ORDER BY x SETTINGS index_granularity = 1", null, null, Ct);
        await admin.ExecuteNonQueryAsync("INSERT INTO slow SELECT number FROM numbers(120)", null, null, Ct);
        return (database, connectionString, "SELECT sleepEachRow(0.5) FROM slow SETTINGS max_block_size = 1, max_threads = 1");
    }

    public static async Task<bool> RunningAsync(ClickHouseClient client, string queryId) =>
        Convert.ToInt64(await client.ExecuteScalarAsync($"SELECT count() FROM system.processes WHERE query_id = '{queryId}'", null, null, Ct), CultureInfo.InvariantCulture) > 0;

    public static async Task<long> CountAsync(ClickHouseClient client, string sql) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, null, null, Ct), CultureInfo.InvariantCulture);

    public static Task KillAsync(ClickHouseClient server, string queryId) =>
        server.ExecuteNonQueryAsync($"KILL QUERY WHERE query_id = '{queryId}' SYNC", null, new QueryOptions { UseSession = false }, Ct);

    /// <summary>A tenant's user's row policy leaves other users (the server's, without one) seeing its queries.</summary>
    public static async Task OthersSeeAsync(TenantUserClickHouseBackend backend)
    {
        var (_, connectionString, slow) = await SlowTableAsync(backend);
        using var tenant = new ClickHouseClient(connectionString);
        using var server = backend.Client("default");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var queryId = Guid.NewGuid().ToString();
        var running = tenant.ExecuteScalarAsync(slow, null, new QueryOptions { QueryId = queryId }, stop.Token);
        try
        {
            await Tenancy.EventuallyAsync(() => RunningAsync(server, queryId), "the tenant's query to show for the server's user");
            Assert.Equal(0L, await CountAsync(server, "SELECT count() FROM system.tables WHERE name LIKE 'telltail_row_policy_probe%'"));
        }
        finally
        {
            await KillAsync(server, queryId);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => running);
        }
    }
}
