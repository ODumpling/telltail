using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
            new { userName = $"admin{i}", password = TellTailFactory.AdminPassword },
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

    [Fact]
    public async Task A_user_change_waits_for_another_node_holding_the_gate_longer_than_the_command_timeout()
    {
        // Commands time out after 5 s here; the change waits for the gate however long another node holds it, and the
        // commands it runs once in keep the 5 s limit.
        var connection = new NpgsqlConnectionStringBuilder(NewDatabase()) { CommandTimeout = 5 }.ToString();
        var commands = new CommandTimeouts();
        await using var server = TellTailFactory.With(
            Settings(connection),
            services => services.ConfigureDbContext<PostgresMetadataDbContext>(o => o.AddInterceptors(commands)));
        var client = server.CreateAuthenticatedClient();

        await using var other = new NpgsqlConnection(connection);
        await other.OpenAsync(Ct);
        await using var transaction = await other.BeginTransactionAsync(Ct);
        await HoldGateAsync(other, transaction);

        commands.Clear();
        var create = client.PostAsJsonAsync("/api/users", new { userName = "waited", password = TellTailFactory.AdminPassword, role = "Viewer" }, Ct);
        if (await Task.WhenAny(create, Task.Delay(TimeSpan.FromSeconds(8), Ct)) == create)
        {
            var outcome = create.IsCompletedSuccessfully
                ? $"answered {(int)(await create).StatusCode}"
                : $"ended {create.Status}: {create.Exception?.GetBaseException()}";
            Assert.Fail($"The change {outcome} while another node held the gate.");
        }

        await transaction.CommitAsync(Ct);
        var response = await create.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, await CountAsync(server, db => db.Users.Where(u => u.UserName == "waited")));

        // The gate's transaction: the lock without a timeout, then the change's commands with the 5 s one again.
        var locked = Assert.Single(commands.Snapshot(), c => c.Text.Contains("pg_advisory_xact_lock", StringComparison.Ordinal));
        Assert.Equal(0, locked.Timeout);
        var inGate = commands.Snapshot().Where(c => c.Transaction is not null && ReferenceEquals(c.Transaction, locked.Transaction)).ToList();
        var after = inGate.Skip(inGate.IndexOf(locked) + 1).ToList();
        Assert.NotEmpty(after);
        Assert.All(after, c => Assert.Equal(5, c.Timeout));
    }

    [Fact]
    public async Task A_user_change_waiting_for_the_gate_stops_when_the_request_is_cancelled()
    {
        var connection = NewDatabase();

        // One gate for the node: a cancelled wait must release it, or the next change would wait forever.
        await using var server = TellTailFactory.With(Settings(connection));
        var client = server.CreateAuthenticatedClient();

        await using var other = new NpgsqlConnection(connection);
        await other.OpenAsync(Ct);
        await using var transaction = await other.BeginTransactionAsync(Ct);
        await HoldGateAsync(other, transaction);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var create = client.PostAsJsonAsync("/api/users", new { userName = "cancelled", password = TellTailFactory.AdminPassword, role = "Viewer" }, cancel.Token);
        await WaitForAsync(() => GateWaitersAsync(connection), waiters => waiters == 1);

        // Postgres cancels the waiting statement: nothing waits for the lock any more.
        await cancel.CancelAsync();
        // Bounded: a wait the cancellation doesn't end fails with a TimeoutException rather than hanging.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => create.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        await WaitForAsync(() => GateWaitersAsync(connection), waiters => waiters == 0);

        await transaction.CommitAsync(Ct);
        var next = await client.PostAsJsonAsync("/api/users", new { userName = "next", password = TellTailFactory.AdminPassword, role = "Viewer" }, Ct);
        Assert.Equal(HttpStatusCode.Created, next.StatusCode);
        Assert.Equal(0, await CountAsync(server, db => db.Users.Where(u => u.UserName == "cancelled")));
    }

    [Fact]
    public async Task The_lock_wait_runs_without_the_command_timeout_and_restores_it()
    {
        await using var server = new TellTailFactory();
        await using var scope = server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        db.Database.SetCommandTimeout(30);

        int? inside = null;
        await db.Database.WithoutCommandTimeoutAsync(() =>
        {
            inside = db.Database.GetCommandTimeout();
            return Task.CompletedTask;
        });
        Assert.Equal(0, inside);
        Assert.Equal(30, db.Database.GetCommandTimeout());

        // None set (null: the provider's default) is restored as it was.
        db.Database.SetCommandTimeout(null);
        var unset = db.Database.GetCommandTimeout();
        await db.Database.WithoutCommandTimeoutAsync(() =>
        {
            inside = db.Database.GetCommandTimeout();
            return Task.CompletedTask;
        });
        Assert.Equal(0, inside);
        Assert.Equal(unset, db.Database.GetCommandTimeout());
        db.Database.SetCommandTimeout(30);

        // Also when the wait fails (cancelled, or the connection lost).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.Database.WithoutCommandTimeoutAsync(
            () => Task.FromCanceled(new CancellationToken(canceled: true))));
        Assert.Equal(30, db.Database.GetCommandTimeout());

        // Not Postgres: no advisory lock, and the timeout is left alone.
        await db.Database.WaitForTransactionLockAsync(UserAuthentication.UserGate.LockKey, Ct);
        Assert.Equal(30, db.Database.GetCommandTimeout());
    }

    private string NewDatabase()
    {
        if (!postgres.Available)
        {
            Assert.Skip("Docker is not available.");
        }

        return postgres.NewDatabase();
    }

    private static Dictionary<string, string> Settings(string connection) => new()
    {
        ["Metadata:Provider"] = "Postgres",
        ["Metadata:ConnectionString"] = connection,
    };

    private TellTailFactory Server(string provider) => TellTailFactory.With(
        provider == "Postgres" ? Settings(NewDatabase()) : [],
        services => services.AddTransient<UserAuthentication.UserGate>());

    /// <summary>Takes the gate's lock in <paramref name="transaction"/>, as another node's user change does.</summary>
    private static async Task HoldGateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction);
        command.Parameters.AddWithValue("key", UserAuthentication.UserGate.LockKey);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Sessions waiting for (not holding) the gate's lock.</summary>
    private static async Task<long> GateWaitersAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT count(*) FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1 AND ((classid::bigint << 32) | objid::bigint) = @key
            """, connection);
        command.Parameters.AddWithValue("key", UserAuthentication.UserGate.LockKey);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task WaitForAsync(Func<Task<long>> read, Func<long, bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        long value;
        while (!done(value = await read()))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Still {value} after 10 s.");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>The text and timeout of every command the metadata contexts run, in order.</summary>
    private sealed class CommandTimeouts : DbCommandInterceptor
    {
        private readonly List<(string Text, int Timeout, DbTransaction? Transaction)> _seen = [];

        public void Clear()
        {
            lock (_seen)
            {
                _seen.Clear();
            }
        }

        public List<(string Text, int Timeout, DbTransaction? Transaction)> Snapshot()
        {
            lock (_seen)
            {
                return [.. _seen];
            }
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command)
        {
            lock (_seen)
            {
                _seen.Add((command.CommandText, command.CommandTimeout, command.Transaction));
            }
        }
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
