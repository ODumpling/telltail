using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Npgsql;
using TellTail.Data.Tenants;
using TellTail.Storage.ClickHouse;

namespace TellTail.Server;

/// <summary>A tenant's user on a database server: named as its database, with a password derived from the secret.</summary>
internal sealed record DatabaseUser(string Name, string Password)
{
    public override string ToString() => Name;
}

// Tenants' database users (Tenants:DatabaseUsers): each opens its databases as a user of its own that can use only them.
// Made by the server's user, which therefore needs the right to (PostgreSQL CREATEROLE; ClickHouse access_management, and its
// own rights WITH GRANT OPTION). Passwords are derived, not kept: HMAC-SHA256 of the tenant's id under the secret.
internal sealed partial class TenantStorage
{
    private const string PostgresPurpose = "postgres";
    private const string ClickHousePurpose = "clickhouse";
    private const string RedisPurpose = "redis";

    // The first key of the advisory lock nodes take turns with to make a tenant's users; the second is the user's name.
    private const int UsersLock = 0x7e11_7a11;

    private const string CreateRole = "the CREATEROLE right (ALTER ROLE <its name> CREATEROLE)";

    // ClickHouse's errors: ACCESS_DENIED, UNKNOWN_USER, WRONG_PASSWORD, AUTHENTICATION_FAILED.
    private const int AccessDenied = 497;
    private static readonly int[] BadCredentials = [192, 193, 516];
    private const int UnknownUser = 192;
    private const int UnknownRole = 511;

    /// <summary>The system tables a tenant's ClickHouse store reads (ClickHouseEventStore): granted, should the server require it.</summary>
    internal static readonly string[] ClickHouseSystemTables = ["tables", "parts", "mutations", "settings", "server_settings"];

    // How long a probe of the ClickHouse server's users_without_row_policies_can_read_rows is taken as known, in ms.
    private const long RowPolicyProbeLifetime = 5 * 60 * 1000;

    // A tenant's user's name: its database's (Tenant.DatabaseName), telltail_<slug>_<8 hex digits>.
    private const string TenantUserPattern = "^telltail_[a-z0-9_]+_[0-9a-f]{8}$";

    // A reference, read and written whole by tenants starting at once.
    private RowPolicyProbe? _rowPoliciesLeaveOthers;

    private sealed record RowPolicyProbe(bool LeaveOthers, long At);

    /// <summary>The tenant's user on a database server: <paramref name="purpose"/> is the server's kind, so each has its own password.</summary>
    private DatabaseUser UserOf(Tenant tenant, string purpose)
    {
        if (_users.Secret is not { Length: >= TenantDatabaseUserOptions.MinSecretLength } secret)
        {
            throw new TenantStorageException(
                $"Tenants:DatabaseUsers:Secret must be set, at least {TenantDatabaseUserOptions.MinSecretLength} characters, while Tenants:DatabaseUsers:Enabled is.");
        }

        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{Id(tenant)}:{purpose}"));
        return new(tenant.DatabaseName, Base64Url.EncodeToString(hash));
    }

    /// <summary>The password of the tenant's Redis user (<see cref="TenantRedisUsers"/>), derived as its database users' are.</summary>
    internal string RedisPasswordOf(Tenant tenant) => UserOf(tenant, RedisPurpose).Password;

    /// <summary>
    /// With <see cref="TenantDatabaseUserOptions.Enabled"/>, makes the tenant's users on the database servers its stores are
    /// on, or brings them to how they must be: they own its databases (PostgreSQL) or have every right on them (ClickHouse),
    /// and sign in with the password the secret gives. Run on its creation and before every start, so tenants made before
    /// the setting was on are converted on their next start. Nodes may do it at once.
    /// </summary>
    /// <exception cref="TenantStorageException">The server's user lacks a right it needs, or a user can't sign in.</exception>
    public async Task EnsureUsersAsync(TenantStores stores, CancellationToken cancellationToken)
    {
        if (!_users.Enabled)
        {
            return;
        }

        if (stores.Postgres is not null)
        {
            await EnsurePostgresUserAsync(stores, cancellationToken);
        }

        if (stores.ClickHouse is not null)
        {
            await EnsureClickHouseUserAsync(stores, cancellationToken);
        }
    }

    private async Task EnsurePostgresUserAsync(TenantStores stores, CancellationToken cancellationToken)
    {
        var tenant = stores.Tenant;
        var user = UserOf(tenant, PostgresPurpose);
        var database = tenant.DatabaseName;
        await using var server = new NpgsqlConnection(Cluster.Unpooled(_postgres!));
        await server.OpenAsync(cancellationToken);

        // Held until the end (closing the connection releases it): another node starting the tenant waits, and finds it done.
        await using (var turn = new NpgsqlCommand("SELECT pg_advisory_lock(@key, hashtext(@name))", server) { CommandTimeout = 120 })
        {
            turn.Parameters.AddWithValue("key", UsersLock);
            turn.Parameters.AddWithValue("name", user.Name);
            await turn.ExecuteNonQueryAsync(cancellationToken);
        }

        await PostgresRightAsync(CreateRole, async () =>
        {
            if (!await ScalarAsync(server, "SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @name)", user.Name, cancellationToken))
            {
                try
                {
                    await ExecuteAsync(server, $"CREATE ROLE {user.Name} LOGIN PASSWORD '{ScramVerifier(user.Password)}'", cancellationToken);
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateObject)
                {
                    // Made by another node meanwhile (one without the lock: an older version).
                }
            }
        });

        // So that the server's user can still connect to, mark and drop the database the tenant's user owns: on PostgreSQL
        // 16 and later, making a role no longer makes its maker a member that has its rights, and a NOINHERIT maker
        // wouldn't have them without INHERIT TRUE.
        await PostgresRightAsync(
            $"ADMIN OPTION on the role {user.Name}, which the user that made it has (give another one it with GRANT {user.Name} TO <it> WITH ADMIN OPTION)",
            async () =>
            {
                var options = await VersionAsync(server, cancellationToken) >= 160000 ? " WITH INHERIT TRUE, SET TRUE" : "";
                await ExecuteAsync(server, $"GRANT {user.Name} TO CURRENT_USER{options}", cancellationToken);
            });

        await PostgresRightAsync($"the CREATEDB right, and to own the database {database} (or be a member of its owner)", async () =>
        {
            if (!await ScalarAsync(server, "SELECT EXISTS (SELECT 1 FROM pg_database d JOIN pg_roles r ON r.oid = d.datdba WHERE d.datname = @name AND r.rolname = @name)", database, cancellationToken))
            {
                await ExecuteAsync(server, $"ALTER DATABASE {database} OWNER TO {user.Name}", cancellationToken);
            }

            await ExecuteAsync(server, $"REVOKE CONNECT ON DATABASE {database} FROM PUBLIC", cancellationToken);
        });

        await TakeOverPostgresObjectsAsync(database, user, cancellationToken);

        // A password that doesn't match (the secret was changed, or the server's data restored) is set again, once.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var connection = new NpgsqlConnection(Cluster.Unpooled(stores.Postgres!));
                await connection.OpenAsync(cancellationToken);
                return;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidPassword && attempt == 0)
            {
                await PostgresRightAsync(CreateRole, () => ExecuteAsync(server, $"ALTER ROLE {user.Name} PASSWORD '{ScramVerifier(user.Password)}'", cancellationToken));
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification)
            {
                throw new TenantStorageException(
                    $"The tenant's PostgreSQL user {user.Name} can't sign in to its database ({ex.MessageText}). Allow it in pg_hba.conf (and in a pool's user "
                    + "list, if there is one), and set Tenants:DatabaseUsers:Secret the same on every node.",
                    ex);
            }
        }

        // Runs a step that needs the server's user to have a right; without it the tenant doesn't start, and says why.
        async Task PostgresRightAsync(string needed, Func<Task> step)
        {
            try
            {
                await step();
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new TenantStorageException(
                    $"The server's PostgreSQL user can't make the tenant's own user {user.Name} (Tenants:DatabaseUsers:Enabled): it needs {needed} "
                    + $"({ex.MessageText}). Grant it, or turn Tenants:DatabaseUsers:Enabled off.",
                    ex);
            }
        }
    }

    /// <summary>
    /// Gives the tenant's user what is in its database (a tenant made before the setting was on): its tables, views and
    /// sequences, which the server's user made. Never <c>REASSIGN OWNED</c>, which would also give it every other database
    /// the server's user owns.
    /// </summary>
    private async Task TakeOverPostgresObjectsAsync(string database, DatabaseUser user, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(Cluster.Unpooled(PostgresDatabase(database)));
        await connection.OpenAsync(cancellationToken);

        // Sequences of a column (serial, identity) go with their table, and can't be given on their own.
        var objects = new List<(string Kind, string Name)>();
        await using (var list = new NpgsqlCommand(
            """
            SELECT CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' WHEN 'S' THEN 'SEQUENCE' WHEN 'f' THEN 'FOREIGN TABLE' ELSE 'TABLE' END,
                   c.oid::regclass::text
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f')
              AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%'
              AND NOT pg_has_role(@name, c.relowner, 'USAGE')
              AND NOT (c.relkind = 'S' AND EXISTS (
                  SELECT 1 FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype IN ('a', 'i')))
            ORDER BY c.relkind = 'S', 2
            """,
            connection))
        {
            list.Parameters.AddWithValue("name", user.Name);
            await using var reader = await list.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                objects.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        // What the server's user makes in it from here on is the tenant's user's to use too: a node that still runs it with the
        // server's credentials (the setting isn't on there yet) may add tables, which the next start then gives it.
        await ExecuteAsync(connection, $"ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT ALL ON TABLES TO {user.Name}", cancellationToken);
        await ExecuteAsync(connection, $"ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT ALL ON SEQUENCES TO {user.Name}", cancellationToken);

        foreach (var (kind, name) in objects)
        {
            try
            {
                await ExecuteAsync(connection, $"ALTER {kind} {name} OWNER TO {user.Name}", cancellationToken);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                throw new TenantStorageException(
                    $"The {kind.ToLowerInvariant()} {name} in the PostgreSQL database {database} isn't the server's user's, so it can't be given to the tenant's "
                    + $"own user ({ex.MessageText}). Have its owner run ALTER {kind} {name} OWNER TO {user.Name}, or turn Tenants:DatabaseUsers:Enabled off.",
                    ex);
            }
        }
    }

    private async Task EnsureClickHouseUserAsync(TenantStores stores, CancellationToken cancellationToken)
    {
        var tenant = stores.Tenant;
        var user = UserOf(tenant, ClickHousePurpose);
        var database = tenant.DatabaseName;
        using var server = ClickHouseServer();
        await ClickHouseRightAsync(MakeAsync);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var client = new ClickHouseClient(new ClickHouseClientSettings(ClickHouseConnections.Settings(stores.ClickHouse!)) { Timeout = TimeSpan.FromMinutes(2) });
                await client.ExecuteScalarAsync("SELECT 1", null, null, cancellationToken);
                return;
            }
            catch (ClickHouseServerException ex) when (BadCredentials.Contains(ex.ErrorCode) && attempt == 0)
            {
                try
                {
                    await ClickHouseRightAsync(async () =>
                    {
                        await MakeAsync();
                        await server.ExecuteNonQueryAsync($"ALTER USER {user.Name} IDENTIFIED WITH sha256_password BY '{user.Password}'", null, null, cancellationToken);
                    });
                }
                catch (ClickHouseServerException missing) when (BadCredentials.Contains(missing.ErrorCode))
                {
                    throw NotSignedIn(missing);
                }
            }
            catch (ClickHouseServerException ex) when (BadCredentials.Contains(ex.ErrorCode))
            {
                throw NotSignedIn(ex);
            }
        }

        // Nodes may race: IF NOT EXISTS, and grants that are there already are no change.
        async Task MakeAsync()
        {
            await server.ExecuteNonQueryAsync(
                $"CREATE USER IF NOT EXISTS {user.Name} IDENTIFIED WITH sha256_password BY '{user.Password}' DEFAULT DATABASE {database}", null, null, cancellationToken);

            await server.ExecuteNonQueryAsync($"GRANT ALL ON {database}.* TO {user.Name}", null, null, cancellationToken);

            // Dictionaries can read other databases as a user of their own; the store has none.
            await server.ExecuteNonQueryAsync($"REVOKE CREATE DICTIONARY, dictGet ON {database}.* FROM {user.Name}", null, null, cancellationToken);
            foreach (var table in ClickHouseSystemTables)
            {
                await server.ExecuteNonQueryAsync($"GRANT SELECT ON system.{table} TO {user.Name}", null, null, cancellationToken);
            }

            // KILL QUERY, with which the store stops a cancelled query, reads these. Everyone's queries are listed there: the row
            // policy keeps the user to its own (restrictive, so the user's other rights can't widen it). But with the server's
            // users_without_row_policies_can_read_rows off, any policy on a table hides its rows from users without one, the
            // server's own: then the tenant's user gets neither, and its cancelled queries run to their end.
            if (await RowPoliciesLeaveOthersAsync())
            {
                await server.ExecuteNonQueryAsync(
                    $"CREATE ROW POLICY IF NOT EXISTS {user.Name} ON system.processes AS RESTRICTIVE FOR SELECT USING user = currentUser() TO {user.Name}", null, null, cancellationToken);
                await server.ExecuteNonQueryAsync($"GRANT SELECT(query_id, user, query) ON system.processes TO {user.Name}", null, null, cancellationToken);

                // A node that found the setting off just now may have dropped the policy before the grant: then no grant either,
                // as without a policy on the table it shows every query. The next start probes again.
                if (!await ClickHouseHasAsync(
                    server, "SELECT count() FROM system.row_policies WHERE short_name = {name:String} AND database = 'system' AND table = 'processes'", tenant, cancellationToken))
                {
                    await server.ExecuteNonQueryAsync($"REVOKE SELECT ON system.processes FROM {user.Name}", null, null, cancellationToken);
                    _rowPoliciesLeaveOthers = null;
                }
            }
            else
            {
                // Grants and policies made while it was on: all tenants' users' go, not only this one's, and the grants first, as
                // without a policy on the table a grant shows every query. Only tenants' users: named as databases, with no
                // more than the store's own policy. The grants once more after: a node that still took the setting for on may
                // have granted meanwhile, its policy dropped here (it checks for its policy after its grant, so one of the two
                // takes the grant back). With replicated access storage reached on different replicas, a short lag is left.
                await RevokeTenantsProcessesAsync();
                foreach (var name in await ClickHouseNamesAsync(
                    server,
                    $"SELECT short_name FROM system.row_policies WHERE database = 'system' AND table = 'processes' AND match(short_name, '{TenantUserPattern}') AND apply_to_list = [short_name]",
                    cancellationToken))
                {
                    await server.ExecuteNonQueryAsync($"DROP ROW POLICY IF EXISTS {QuoteClickHouse(name)} ON system.processes", null, null, cancellationToken);
                }

                await RevokeTenantsProcessesAsync();
            }
        }

        async Task RevokeTenantsProcessesAsync()
        {
            foreach (var name in await ClickHouseNamesAsync(
                server, $"SELECT DISTINCT user_name FROM system.grants WHERE database = 'system' AND table = 'processes' AND match(user_name, '{TenantUserPattern}')", cancellationToken))
            {
                try
                {
                    await server.ExecuteNonQueryAsync($"REVOKE SELECT ON system.processes FROM {QuoteClickHouse(name)}", null, null, cancellationToken);
                }
                catch (ClickHouseServerException ex) when (ex.ErrorCode is UnknownUser or UnknownRole)
                {
                    // Its tenant was deleted meanwhile, on another node (a name that is no user is looked up as a role).
                }
            }
        }

        // The server doesn't show the setting: a policy for the tenant's user on a one-row table of the tenant's tells, by whether
        // the server's user still reads the row. A table of its own for each call, as nodes may race; made as the marker table
        // is (an engine the server's user may use, rows on every replica); the WHERE keeps count() from reading part metadata
        // past the policy. Known for a few minutes, as nodes start many tenants at once: a change of the setting (with a
        // ClickHouse config reload) is seen as tenants start after that.
        async Task<bool> RowPoliciesLeaveOthersAsync()
        {
            if (_rowPoliciesLeaveOthers is { } known && Environment.TickCount64 - known.At < RowPolicyProbeLifetime)
            {
                return known.LeaveOthers;
            }

            var probe = $"{database}.telltail_row_policy_probe_{Guid.NewGuid():N}";
            try
            {
                await server.ExecuteNonQueryAsync($"CREATE TABLE {probe} (x UInt8) ENGINE = MergeTree ORDER BY tuple()", null, null, cancellationToken);
                await server.ExecuteNonQueryAsync($"INSERT INTO {probe} VALUES (1)", null, null, cancellationToken);
                await server.ExecuteNonQueryAsync($"CREATE ROW POLICY {user.Name} ON {probe} AS RESTRICTIVE FOR SELECT USING 1 TO {user.Name}", null, null, cancellationToken);
                var leaveOthers = await CountAsync(server, $"SELECT count() FROM {probe} WHERE x = 1", new(), cancellationToken) > 0;
                _rowPoliciesLeaveOthers = new(leaveOthers, Environment.TickCount64);
                return leaveOthers;
            }
            finally
            {
                // Best effort, keeping the probe's own error: a policy left over goes with the user, a table with the database.
                await DropProbeAsync($"DROP ROW POLICY IF EXISTS {user.Name} ON {probe}");
                await DropProbeAsync($"DROP TABLE IF EXISTS {probe}");
            }
        }

        async Task DropProbeAsync(string sql)
        {
            try
            {
                await server.ExecuteNonQueryAsync(sql, null, null, CancellationToken.None);
            }
            catch (Exception ex) when (ex is ClickHouseServerException or HttpRequestException or TaskCanceledException)
            {
            }
        }

        TenantStorageException NotSignedIn(ClickHouseServerException ex) => new(
            $"The tenant's ClickHouse user {user.Name} can't sign in ({FirstLine(ex.Message)}). With replicas, users must be on each one (keep them in "
            + "replicated access storage); set Tenants:DatabaseUsers:Secret the same on every node.",
            ex);

        async Task ClickHouseRightAsync(Func<Task> step)
        {
            try
            {
                await step();
            }
            catch (ClickHouseServerException ex) when (ex.ErrorCode == AccessDenied)
            {
                throw new TenantStorageException(
                    $"The server's ClickHouse user can't make the tenant's own user {user.Name} (Tenants:DatabaseUsers:Enabled): it needs access_management, "
                    + $"and WITH GRANT OPTION its rights on databases and SELECT on the system tables it grants ({string.Join(", ", ClickHouseSystemTables)}, processes), and to make row policies on system.processes "
                    + $"({FirstLine(ex.Message)}). Grant them, or turn Tenants:DatabaseUsers:Enabled off.",
                    ex);
            }
        }
    }

    /// <summary>Drops the tenant's PostgreSQL user, if there is one; after its database, whatever the setting is now.</summary>
    private async Task DropPostgresUserAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        await using var server = new NpgsqlConnection(Cluster.Unpooled(_postgres!));
        await server.OpenAsync(cancellationToken);

        // Asked first: without CREATEROLE even DROP ROLE IF EXISTS is refused, and a server that never made users needn't have it.
        if (await ScalarAsync(server, "SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = @name)", tenant.DatabaseName, cancellationToken))
        {
            await ExecuteAsync(server, $"DROP ROLE IF EXISTS {tenant.DatabaseName}", cancellationToken);
        }
    }

    /// <summary>Drops the tenant's ClickHouse user, if there is one; after its database, whatever the setting is now.</summary>
    private async Task DropClickHouseUserAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        using var server = ClickHouseServer();

        // The policies first, and also without their user (dropped by hand, say): on system.processes, and any a probe left. A
        // server's user that may not see users or policies can't have made any (nor drop one): then there are none of its making.
        var policies = new ClickHouseParameterCollection();
        policies.AddParameter("name", tenant.DatabaseName);
        IReadOnlyList<(string Database, string Table)> tables;
        try
        {
            tables = await ClickHouseRowsAsync(
                server, "SELECT database, table FROM system.row_policies WHERE short_name = {name:String}", policies, r => (r.GetString(0), r.GetString(1)), cancellationToken);
        }
        catch (ClickHouseServerException ex) when (ex.ErrorCode == AccessDenied)
        {
            tables = [];
        }

        foreach (var (database, table) in tables)
        {
            await DropAsync($"DROP ROW POLICY IF EXISTS {tenant.DatabaseName} ON {QuoteClickHouse(database)}.{QuoteClickHouse(table)}");
        }

        if (await ClickHouseHasAsync(server, "SELECT count() FROM system.users WHERE name = {name:String}", tenant, cancellationToken))
        {
            await DropAsync($"DROP USER IF EXISTS {tenant.DatabaseName}");
        }

        async Task DropAsync(string sql)
        {
            try
            {
                await server.ExecuteNonQueryAsync(sql, null, null, cancellationToken);
            }
            catch (ClickHouseServerException ex) when (ex.ErrorCode == AccessDenied)
            {
                throw new TenantStorageException(
                    $"The server's ClickHouse user can't drop the tenant's user {tenant.DatabaseName} and its row policy: it needs access_management ({FirstLine(ex.Message)}).",
                    ex);
            }
        }
    }

    private static async Task<IReadOnlyList<string>> ClickHouseNamesAsync(ClickHouseClient server, string sql, CancellationToken cancellationToken) =>
        await ClickHouseRowsAsync(server, sql, new(), r => r.GetString(0), cancellationToken);

    private static async Task<IReadOnlyList<T>> ClickHouseRowsAsync<T>(
        ClickHouseClient server, string sql, ClickHouseParameterCollection parameters, Func<System.Data.Common.DbDataReader, T> row, CancellationToken cancellationToken)
    {
        var rows = new List<T>();
        using var reader = await server.ExecuteReaderAsync(sql, parameters, null, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(row(reader));
        }

        return rows;
    }

    /// <summary>Whether the query, given the tenant's user's name, counts any; false when the server's user may not look.</summary>
    private static async Task<bool> ClickHouseHasAsync(ClickHouseClient server, string sql, Tenant tenant, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("name", tenant.DatabaseName);
        try
        {
            return await CountAsync(server, sql, parameters, cancellationToken) > 0;
        }
        catch (ClickHouseServerException ex) when (ex.ErrorCode == AccessDenied)
        {
            return false;
        }
    }

    private static async Task<bool> ScalarAsync(NpgsqlConnection connection, string sql, string name, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken)
    {
        // Built from names of our own and derived passwords (letters, digits, - and _): these statements take no parameters.
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The SCRAM-SHA-256 verifier PostgreSQL keeps of <paramref name="password"/> (RFC 7677; PostgreSQL's own format), so that
    /// statements setting a password never carry it: logs and <c>pg_stat_statements</c> keep their text. A new salt each time.
    /// </summary>
    internal static string ScramVerifier(string password)
    {
        const int iterations = 4096;
        var salt = RandomNumberGenerator.GetBytes(16);
        var salted = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        var storedKey = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
        var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"SCRAM-SHA-256${iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}");
    }

    /// <summary>The PostgreSQL server's version, as <c>server_version_num</c> has it (160000 for 16.0).</summary>
    private static async Task<int> VersionAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SHOW server_version_num", connection);
        return int.Parse((string)(await command.ExecuteScalarAsync(cancellationToken))!, CultureInfo.InvariantCulture);
    }

    private static string FirstLine(string message) => message.Split('\n', 2)[0].Trim();
}
