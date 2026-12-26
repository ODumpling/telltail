using System.Globalization;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using Microsoft.Data.Sqlite;
using Npgsql;
using TellTail.Core.Storage;
using TellTail.Data;
using TellTail.Data.Tenants;
using TellTail.Migration.Events;
using TellTail.Storage.ClickHouse;

namespace TellTail.Server;

/// <summary>
/// Where one tenant's data is. The connection strings are null for the stores that are in <see cref="DataPath"/>;
/// <see cref="Redis"/> is the tenant's own <c>Cluster:Redis</c> (<see cref="TenantRedisUsers"/>), null for the server's.
/// </summary>
internal sealed record TenantStores(Tenant Tenant, string DataPath, string? ClickHouse, string? Postgres, string? Redis = null)
{
    /// <summary>Whether something that can't be lost is in <see cref="DataPath"/> (and not only this node's queues).</summary>
    public bool KeptInFolder => ClickHouse is null || Postgres is null;
}

/// <summary>A tenant's storage isn't as it must be; the message is for super-admins.</summary>
internal sealed class TenantStorageException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Creates, checks and removes tenants' stores: a data folder each, and where the server keeps its own data on a database
/// server, a database each there. Every store is named after the tenant's id (<see cref="Tenant.StorageName"/>) and marked
/// with it; a store that is missing, or marked as another's, is never opened, created again or removed. One that isn't
/// marked is removed only if there is nothing in it: a creation or removal was cut off before, or after, its marker.
/// </summary>
internal sealed partial class TenantStorage
{
    public const string FolderName = "tenants";
    public const string OwnerFileName = "tenant.json";

    // Until it is complete.
    private const string NewOwnerFileName = OwnerFileName + ".tmp";

    /// <summary>The table in a tenant's ClickHouse database that holds its id.</summary>
    public const string OwnerTable = "telltail_tenant";

    public const string PostgresProvider = "Postgres";

    public const string SqliteProvider = "Sqlite";

    private const string CommentPrefix = "TellTail tenant ";

    /// <summary>Most connections a tenant's pool opens to Postgres: each tenant has a pool, and the server's limit is shared.</summary>
    public const int MaxPoolSize = 10;

    private readonly string? _clickHouse;
    private readonly string? _postgres;
    private readonly TenantDatabaseUserOptions _users;

    /// <param name="configuration">The process's: tenants' stores are where its own are configured to be.</param>
    /// <param name="dataPath">The process's data folder.</param>
    public TenantStorage(IConfiguration configuration, string dataPath)
    {
        DataPath = dataPath;
        Root = Path.Combine(dataPath, FolderName);

        // Only what is configured: a default tenant that was moved to ClickHouse by the wizard (its migration state, with no
        // Storage:Provider set) says where its own data went, not where others' should.
        var provider = configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.Provider)}"] ?? StorageOptions.EmbeddedProvider;
        StorageProvider = provider.Equals(StorageOptions.ClickHouseProvider, StringComparison.OrdinalIgnoreCase)
            ? StorageOptions.ClickHouseProvider
            : StorageOptions.EmbeddedProvider;
        _clickHouse = StorageProvider == StorageOptions.ClickHouseProvider
            ? configuration[$"{ClickHouseOptions.SectionName}:{nameof(ClickHouseOptions.ConnectionString)}"]
            : null;

        var metadata = configuration.GetSection(MetadataOptions.SectionName).Get<MetadataOptions>() ?? new();
        _postgres = metadata.IsPostgres ? metadata.ConnectionString : null;
        MetadataProvider = metadata.IsPostgres ? PostgresProvider : SqliteProvider;
        _users = TenantOptions.From(configuration).DatabaseUsers;
    }

    /// <summary>The process's data folder.</summary>
    public string DataPath { get; }

    /// <summary>The folder tenants' data folders (and, without Postgres, the registry) are in.</summary>
    public string Root { get; }

    /// <summary>Where new tenants' events go.</summary>
    public string StorageProvider { get; }

    /// <summary>Where new tenants' metadata goes.</summary>
    public string MetadataProvider { get; }

    public bool Embedded => StorageProvider == StorageOptions.EmbeddedProvider;

    /// <summary>Whether tenants open their databases as their own users (<see cref="TenantDatabaseUserOptions.Enabled"/>).</summary>
    public bool DatabaseUsers => _users.Enabled;

    /// <summary>Whether tenants sign in to Redis as their own users too, where it has them (<see cref="TenantDatabaseUserOptions.Redis"/>).</summary>
    public bool RedisUsers => _users.Enabled && _users.Redis;

    /// <summary>The default tenant's Postgres database, which the registry is in too; null with SQLite.</summary>
    public string? Postgres => _postgres;

    /// <summary>The default tenant's ClickHouse database; null with embedded storage.</summary>
    public string? ClickHouse => _clickHouse;

    /// <summary>Where the tenant's stores are; its databases opened as its own users, with <see cref="TenantDatabaseUserOptions.Enabled"/>.</summary>
    public TenantStores Of(Tenant tenant) => new(
        tenant,
        Path.Combine(Root, tenant.StorageName),
        _clickHouse is null ? null : ClickHouseDatabase(tenant.DatabaseName, _users.Enabled ? UserOf(tenant, ClickHousePurpose) : null),
        _postgres is null ? null : PostgresDatabase(tenant.DatabaseName, _users.Enabled ? UserOf(tenant, PostgresPurpose) : null));

    private string ClickHouseDatabase(string database, DatabaseUser? user = null)
    {
        var builder = new ClickHouseConnectionStringBuilder(_clickHouse) { Database = database };
        if (user is not null)
        {
            builder.Username = user.Name;
            builder.Password = user.Password;
        }

        return builder.ConnectionString;
    }

    private string PostgresDatabase(string database, DatabaseUser? user = null)
    {
        var builder = new NpgsqlConnectionStringBuilder(_postgres) { Database = database };
        builder.MaxPoolSize = Math.Min(builder.MaxPoolSize, MaxPoolSize);
        builder.MinPoolSize = Math.Min(builder.MinPoolSize, builder.MaxPoolSize);
        if (user is not null)
        {
            builder.Username = user.Name;
            builder.Password = user.Password;
            builder.Passfile = null;
        }

        return builder.ConnectionString;
    }

    /// <summary>Makes the stores of a new tenant, none of which may exist yet. After a failure, <see cref="DropAsync"/> removes what was made.</summary>
    public async Task CreateAsync(TenantStores stores, CancellationToken cancellationToken)
    {
        if (Directory.Exists(stores.DataPath))
        {
            throw new TenantStorageException($"The folder {stores.DataPath} exists already.");
        }

        Directory.CreateDirectory(stores.DataPath);
        WriteOwner(stores);
        if (stores.Postgres is not null)
        {
            await CreatePostgresAsync(stores.Tenant, cancellationToken);
        }

        if (stores.ClickHouse is not null)
        {
            await CreateClickHouseAsync(stores.Tenant, cancellationToken);
        }

        await EnsureUsersAsync(stores, cancellationToken);
    }

    /// <summary>
    /// Checks that the stores are there and this tenant's, before they are opened. With nothing but queues in the folder
    /// (a new node of a cluster has none yet), a missing folder is made.
    /// </summary>
    public async Task CheckAsync(TenantStores stores, CancellationToken cancellationToken)
    {
        var tenant = stores.Tenant;
        if (tenant.StorageProvider != StorageProvider || tenant.MetadataProvider != MetadataProvider)
        {
            throw new TenantStorageException(
                $"This tenant keeps its events in {tenant.StorageProvider} and its metadata in {tenant.MetadataProvider}, and the server is now configured for "
                + $"{StorageProvider} and {MetadataProvider}. "
                + (MoveCommands(tenant) is [_, ..] commands
                    ? $"Move its data with {string.Join(", then ", commands)} (with the server's settings), or change the settings back."
                    : "Moving a tenant's data that way isn't supported: change the settings back"
                        + (OutOfReach(tenant) is null ? ", or delete the tenant." : " (to delete the tenant too).")));
        }

        // A move to ClickHouse that didn't finish (only those leave this file in a tenant's folder: a tenant has no migration of
        // its own). Started on the embedded store, the tenant would write to ClickHouse too and stop compacting, and after a
        // cutover, events stored here would be missing there.
        if (Embedded && File.Exists(EventMigrationState.PathIn(stores.DataPath)))
        {
            throw new TenantStorageException(
                (CutOver(stores.DataPath)
                    ? "Its events were copied to ClickHouse by a move that stopped before it was recorded. "
                    : "A move of its events to ClickHouse was started and didn't finish. ")
                + $"Finish it with TellTail.Server migrate events --to clickhouse --tenant {tenant.Slug} (with the server's settings for ClickHouse); or, to keep it "
                + $"on the embedded store, delete {EventMigrationState.PathIn(stores.DataPath)} and drop its ClickHouse database {tenant.DatabaseName}.");
        }

        if (!stores.KeptInFolder && !File.Exists(Path.Combine(stores.DataPath, OwnerFileName)))
        {
            Directory.CreateDirectory(stores.DataPath);
            WriteOwner(stores);
        }

        Require(tenant, OwnerOfFolder(stores.DataPath), $"folder {stores.DataPath}");
        if (stores.Postgres is not null)
        {
            Require(tenant, (await OwnerOfPostgresAsync(tenant.DatabaseName, cancellationToken)).Owner, $"Postgres database {tenant.DatabaseName}");
        }

        if (stores.ClickHouse is not null)
        {
            Require(tenant, (await OwnerOfClickHouseAsync(tenant.DatabaseName, cancellationToken)).Owner, $"ClickHouse database {tenant.DatabaseName}");
        }
    }

    /// <summary>Whether a move of the events in the folder to ClickHouse cut over; an unreadable state file says it didn't.</summary>
    private static bool CutOver(string dataPath)
    {
        try
        {
            return EventMigrationState.Read(dataPath) is { Phase: EventMigrationPhase.CutOver };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The server commands (<see cref="MigrateCommand"/>) that move the tenant's data to where the server keeps it now, in
    /// that order; none when it is there already, or when some of it would have to move the other way, which isn't supported.
    /// </summary>
    public IReadOnlyList<string> MoveCommands(Tenant tenant)
    {
        bool? events = tenant.StorageProvider == StorageProvider ? null : tenant.StorageProvider == StorageOptions.EmbeddedProvider && !Embedded;
        bool? metadata = tenant.MetadataProvider == MetadataProvider ? null : tenant.MetadataProvider == SqliteProvider && MetadataProvider == PostgresProvider;
        if (events == false || metadata == false)
        {
            return [];
        }

        var commands = new List<string>();
        if (events == true)
        {
            commands.Add($"TellTail.Server migrate events --to clickhouse --tenant {tenant.Slug}");
        }

        if (metadata == true)
        {
            commands.Add($"TellTail.Server migrate metadata --to postgres --tenant {tenant.Slug}");
        }

        return commands;
    }

    /// <summary>Why the tenant's data can't be removed with the settings the server has now, or null.</summary>
    public string? OutOfReach(Tenant tenant)
    {
        var (setting, what) = (tenant.StorageProvider == StorageOptions.ClickHouseProvider && _clickHouse is null, tenant.MetadataProvider == PostgresProvider && _postgres is null) switch
        {
            (true, _) => ("Storage:Provider", "ClickHouse"),
            (_, true) => ("Metadata:Provider", "Postgres"),
            _ => (null, null),
        };
        return setting is null
            ? null
            : $"Data of it is in the {what} database {tenant.DatabaseName}, and the server isn't set to use {what} any more. Set {setting} (and its connection string) back, then delete the tenant.";
    }

    /// <summary>Whether any store of the tenant's name is there.</summary>
    public async Task<bool> AnyExistsAsync(TenantStores stores, CancellationToken cancellationToken) =>
        Directory.Exists(stores.DataPath)
        || (stores.Postgres is not null && (await OwnerOfPostgresAsync(stores.Tenant.DatabaseName, cancellationToken)).Exists)
        || (stores.ClickHouse is not null && (await OwnerOfClickHouseAsync(stores.Tenant.DatabaseName, cancellationToken)).Exists);

    /// <summary>
    /// Removes the stores that are there, databases first, after checking that each is this tenant's. Nothing may have them
    /// open in this process. Cut off at any point, it can be done again.
    /// </summary>
    public async Task DropAsync(TenantStores stores, CancellationToken cancellationToken)
    {
        var tenant = stores.Tenant;
        if (OutOfReach(tenant) is { } outOfReach)
        {
            throw new TenantStorageException(outOfReach);
        }

        if (stores.ClickHouse is not null && await OwnerOfClickHouseAsync(tenant.DatabaseName, cancellationToken) is { Exists: true } events)
        {
            using var client = ClickHouseServer();
            var tables = await ClickHouseTablesAsync(client, tenant.DatabaseName, cancellationToken);
            if (events.Owner is not null || tables.Count > 0)
            {
                RequireToDrop(tenant, events.Owner, $"ClickHouse database {tenant.DatabaseName}");
            }

            // The server's guard against dropping large tables by mistake: this was asked for by name.
            var settings = new QueryOptions { CustomSettings = new Dictionary<string, object> { ["max_table_size_to_drop"] = 0 } };

            // The marker goes last.
            foreach (var table in tables)
            {
                await client.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {tenant.DatabaseName}.{QuoteClickHouse(table)} SYNC", null, settings, cancellationToken);
            }

            await client.ExecuteNonQueryAsync($"DROP DATABASE IF EXISTS {tenant.DatabaseName} SYNC", null, settings, cancellationToken);
        }

        // Also of one that is gone already (a removal cut off before), and with the setting off now.
        if (stores.ClickHouse is not null)
        {
            await DropClickHouseUserAsync(tenant, cancellationToken);
        }

        if (stores.Postgres is not null && await OwnerOfPostgresAsync(tenant.DatabaseName, cancellationToken) is { Exists: true } metadata)
        {
            if (metadata.Owner is not null || await HasTablesAsync(tenant.DatabaseName, cancellationToken))
            {
                RequireToDrop(tenant, metadata.Owner, $"Postgres database {tenant.DatabaseName}");
            }

            // Another node may still be closing its connections.
            await ExecutePostgresAsync($"DROP DATABASE IF EXISTS {tenant.DatabaseName} WITH (FORCE)", cancellationToken);
        }

        if (stores.Postgres is not null)
        {
            await DropPostgresUserAsync(tenant, cancellationToken);
        }

        DropFolder(stores);
    }

    /// <summary>Removes the folder alone: this node's queues of a tenant another node deleted.</summary>
    public static void DropFolder(TenantStores stores)
    {
        if (!Directory.Exists(stores.DataPath))
        {
            return;
        }

        var contents = new DirectoryInfo(stores.DataPath).EnumerateFileSystemInfos().Where(e => e.Name is not (OwnerFileName or NewOwnerFileName)).ToList();
        if (OwnerOfFolder(stores.DataPath) is var owner && (owner is not null || contents.Count > 0))
        {
            RequireToDrop(stores.Tenant, owner, $"folder {stores.DataPath}");
        }

        ReleaseFiles(stores);

        // The marker goes last: a removal cut off halfway can be taken up again.
        foreach (var entry in contents)
        {
            if (entry is DirectoryInfo { LinkTarget: null } folder)
            {
                folder.Delete(recursive: true);
            }
            else
            {
                entry.Delete();
            }
        }

        Directory.Delete(stores.DataPath, recursive: true);
    }

    /// <summary>Closes what the connection pools keep open of a tenant that stopped: its files and databases.</summary>
    public static void ReleaseFiles(TenantStores stores)
    {
        if (stores.Postgres is { } postgres)
        {
            using var connection = new NpgsqlConnection(postgres);
            NpgsqlConnection.ClearPool(connection);
        }
        else
        {
            using var connection = new SqliteConnection(SqliteMetadataDbContext.ConnectionString(stores.DataPath));
            SqliteConnection.ClearPool(connection);
        }
    }

    // Moving an existing install's stores in (TenantCommand): they are renamed, then marked. Each returns what undoes it, or
    // null for one renamed already, by a run that was cut off: that is only marked, and stays.

    public async Task<Func<Task>?> AdoptPostgresAsync(string database, Tenant tenant, CancellationToken cancellationToken)
    {
        if ((await OwnerOfPostgresAsync(tenant.DatabaseName, cancellationToken)).Exists)
        {
            RequireGone((await OwnerOfPostgresAsync(database, cancellationToken)).Exists, $"Postgres database {database}", tenant);
            await MarkPostgresAsync(tenant, cancellationToken);
            return null;
        }

        if (new NpgsqlConnectionStringBuilder(_postgres).Database == database)
        {
            throw new TenantStorageException($"The Postgres database {database} is this server's own (the default tenant's).");
        }

        var (exists, owner) = await OwnerOfPostgresAsync(database, cancellationToken);
        if (!exists || owner is not null)
        {
            throw new TenantStorageException(exists ? $"The Postgres database {database} is a tenant's already." : $"There is no Postgres database {database}.");
        }

        if (await HasTenantsAsync(database, cancellationToken))
        {
            throw new TenantStorageException($"The install with the Postgres database {database} has tenants of its own.");
        }

        // Postgres refuses to rename a database that has connections: its server must be stopped.
        await ExecutePostgresAsync($"ALTER DATABASE {QuotePostgres(database)} RENAME TO {tenant.DatabaseName}", cancellationToken);
        try
        {
            await MarkPostgresAsync(tenant, cancellationToken);
        }
        catch
        {
            await UndoAsync();
            throw;
        }

        return UndoAsync;

        async Task UndoAsync()
        {
            await ExecutePostgresAsync($"COMMENT ON DATABASE {tenant.DatabaseName} IS NULL", CancellationToken.None);
            await ExecutePostgresAsync($"ALTER DATABASE {tenant.DatabaseName} RENAME TO {QuotePostgres(database)}", CancellationToken.None);
        }
    }

    /// <summary>Whether the database has a registry with tenants in it.</summary>
    private async Task<bool> HasTenantsAsync(string database, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(Cluster.Unpooled(PostgresDatabase(database)));
        await connection.OpenAsync(cancellationToken);
        await using var exists = new NpgsqlCommand($"""SELECT to_regclass('{PostgresTenantRegistryDbContext.Schema}."Tenants"') IS NOT NULL""", connection);
        if (await exists.ExecuteScalarAsync(cancellationToken) is not true)
        {
            return false;
        }

        await using var any = new NpgsqlCommand($"""SELECT EXISTS (SELECT 1 FROM {PostgresTenantRegistryDbContext.Schema}."Tenants")""", connection);
        return await any.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>Of a rename that was done before, only the new name is there. With both, another database was named than then.</summary>
    private static void RequireGone(bool exists, string what, Tenant tenant)
    {
        if (exists)
        {
            throw new TenantStorageException(
                $"An earlier run moved a database to {tenant.DatabaseName} already, and there is a {what} too. Name the one that run was given; if it was made again since, remove it first.");
        }
    }

    public async Task<Func<Task>?> AdoptClickHouseAsync(string database, Tenant tenant, CancellationToken cancellationToken)
    {
        using var client = ClickHouseServer();
        if (await OwnerOfClickHouseAsync(tenant.DatabaseName, cancellationToken) is { Exists: true } moved)
        {
            RequireGone((await OwnerOfClickHouseAsync(database, cancellationToken)).Exists, $"ClickHouse database {database}", tenant);
            if (moved.Owner is null)
            {
                await MarkClickHouseAsync(client, tenant, cancellationToken);
            }

            return null;
        }

        if (new ClickHouseClientSettings(_clickHouse!).Database == database)
        {
            throw new TenantStorageException($"The ClickHouse database {database} is this server's own (the default tenant's).");
        }

        var (exists, owner) = await OwnerOfClickHouseAsync(database, cancellationToken);
        if (!exists || owner is not null)
        {
            throw new TenantStorageException(exists ? $"The ClickHouse database {database} is a tenant's already." : $"There is no ClickHouse database {database}.");
        }

        await client.ExecuteNonQueryAsync($"RENAME DATABASE {QuoteClickHouse(database)} TO {tenant.DatabaseName}", null, null, cancellationToken);
        try
        {
            await MarkClickHouseAsync(client, tenant, cancellationToken);
        }
        catch
        {
            await UndoAsync();
            throw;
        }

        return UndoAsync;

        async Task UndoAsync()
        {
            using var undo = ClickHouseServer();
            await undo.ExecuteNonQueryAsync($"DROP TABLE IF EXISTS {tenant.DatabaseName}.{OwnerTable} SYNC", null, null, CancellationToken.None);
            await undo.ExecuteNonQueryAsync($"RENAME DATABASE {tenant.DatabaseName} TO {QuoteClickHouse(database)}", null, null, CancellationToken.None);
        }
    }

    // Moving a tenant's data to where the server keeps it now (MigrateCommand): its database there is made and marked, or,
    // made by a run that was cut off, taken up again. Each returns whether it was there already, as this tenant's.

    /// <summary>
    /// The tenant's stores opened as the server's own user, whatever <see cref="TenantDatabaseUserOptions.Enabled"/> says, for
    /// moving its data in (MigrateCommand): its user may not be there yet (it is made when the tenant starts, which it can't
    /// before the move), and the copy's checks read columns of <c>system.processes</c> it may not. What the copy makes is
    /// handed to its user afterwards (<see cref="EnsureUsersAsync"/>), as for a tenant made before the setting was on.
    /// </summary>
    public TenantStores AsServer(Tenant tenant) => new(
        tenant,
        Path.Combine(Root, tenant.StorageName),
        _clickHouse is null ? null : ClickHouseDatabase(tenant.DatabaseName),
        _postgres is null ? null : PostgresDatabase(tenant.DatabaseName));

    public async Task<bool> PreparePostgresAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        var (exists, owner) = await OwnerOfPostgresAsync(tenant.DatabaseName, cancellationToken);
        if (!exists)
        {
            await CreatePostgresAsync(tenant, cancellationToken);
            return false;
        }

        // A creation cut off before its marker.
        if (owner is null && !await HasTablesAsync(tenant.DatabaseName, cancellationToken))
        {
            await MarkPostgresAsync(tenant, cancellationToken);
            return false;
        }

        RequireToMoveInto(tenant, owner, $"Postgres database {tenant.DatabaseName}");
        return true;
    }

    public async Task<bool> PrepareClickHouseAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        var (exists, owner) = await OwnerOfClickHouseAsync(tenant.DatabaseName, cancellationToken);
        if (!exists)
        {
            await CreateClickHouseAsync(tenant, cancellationToken);
            return false;
        }

        using var client = ClickHouseServer();
        if (owner is null && (await ClickHouseTablesAsync(client, tenant.DatabaseName, cancellationToken)).Count == 0)
        {
            await MarkClickHouseAsync(client, tenant, cancellationToken);
            return false;
        }

        RequireToMoveInto(tenant, owner, $"ClickHouse database {tenant.DatabaseName}");
        return true;
    }

    /// <summary>
    /// Whether the tenant's ClickHouse database is there, and whose its mark says it is: its own (true), nobody's (null) or
    /// another tenant's (false).
    /// </summary>
    public async Task<(bool Exists, bool? Own)> ClickHouseMarkAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        var (exists, owner) = await OwnerOfClickHouseAsync(tenant.DatabaseName, cancellationToken);
        return (exists, owner is null ? null : owner == Id(tenant));
    }

    private static void RequireToMoveInto(Tenant tenant, string? owner, string what)
    {
        if (owner != Id(tenant))
        {
            throw new TenantStorageException(owner is null
                ? $"There is a {what}, which holds data but isn't marked as this tenant's, so nothing is copied into it. If it is left from an earlier move of this tenant, remove it, then run this again."
                : $"The {what} belongs to another tenant ({owner}).");
        }
    }

    /// <summary>Marks the folder as the tenant's, in one go: there is never half a marker.</summary>
    public static void WriteOwner(TenantStores stores)
    {
        var temporary = Path.Combine(stores.DataPath, NewOwnerFileName);
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(file, new Owner(stores.Tenant.Id, stores.Tenant.Slug), JsonSerializerOptions.Web);
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, Path.Combine(stores.DataPath, OwnerFileName), overwrite: true);
    }

    /// <summary>The id in the folder's marker, or null when there is none to read.</summary>
    public static string? OwnerOfFolder(string folder)
    {
        try
        {
            return JsonSerializer.Deserialize<Owner>(File.ReadAllText(Path.Combine(folder, OwnerFileName)), JsonSerializerOptions.Web) is { } owner
                ? owner.Id.ToString("N", CultureInfo.InvariantCulture)
                : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return null;
        }
    }

    private static string Id(Tenant tenant) => tenant.Id.ToString("N", CultureInfo.InvariantCulture);

    private static void Require(Tenant tenant, string? owner, string what)
    {
        if (owner != Id(tenant))
        {
            throw new TenantStorageException(owner is null
                ? $"The {what} of this tenant isn't there, or isn't marked as its own. Nothing is created in its place: restore it, or delete the tenant."
                : $"The {what} belongs to another tenant ({owner}).");
        }
    }

    private static void RequireToDrop(Tenant tenant, string? owner, string what)
    {
        if (owner is null)
        {
            throw new TenantStorageException(
                $"The {what} holds data but isn't marked as this tenant's, so it isn't removed. If it is this tenant's, remove it yourself, then delete the tenant again.");
        }

        Require(tenant, owner, what);
    }

    /// <summary>Whether anything was made in the database.</summary>
    private async Task<bool> HasTablesAsync(string database, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(Cluster.Unpooled(PostgresDatabase(database)));
        await connection.OpenAsync(cancellationToken);
        await using var any = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\\_%')",
            connection);
        return await any.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>The database's tables and views, but for its marker.</summary>
    private static async Task<List<string>> ClickHouseTablesAsync(ClickHouseClient client, string database, CancellationToken cancellationToken)
    {
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("database", database);
        parameters.AddParameter("marker", OwnerTable);
        using var reader = await client.ExecuteReaderAsync(
            "SELECT name FROM system.tables WHERE database = {database:String} AND name != {marker:String} ORDER BY name", parameters, null, cancellationToken);
        var tables = new List<string>();
        while (reader.Read())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private async Task CreatePostgresAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        await ExecutePostgresAsync($"CREATE DATABASE {tenant.DatabaseName}", cancellationToken);
        try
        {
            await MarkPostgresAsync(tenant, cancellationToken);
        }
        catch
        {
            await ExecutePostgresAsync($"DROP DATABASE {tenant.DatabaseName}", CancellationToken.None);
            throw;
        }
    }

    private Task MarkPostgresAsync(Tenant tenant, CancellationToken cancellationToken) =>
        ExecutePostgresAsync($"COMMENT ON DATABASE {tenant.DatabaseName} IS '{CommentPrefix}{Id(tenant)}'", cancellationToken);

    private async Task CreateClickHouseAsync(Tenant tenant, CancellationToken cancellationToken)
    {
        using var client = ClickHouseServer();
        await client.ExecuteNonQueryAsync($"CREATE DATABASE {tenant.DatabaseName}", null, null, cancellationToken);
        try
        {
            await MarkClickHouseAsync(client, tenant, cancellationToken);
        }
        catch
        {
            await client.ExecuteNonQueryAsync($"DROP DATABASE {tenant.DatabaseName} SYNC", null, null, CancellationToken.None);
            throw;
        }
    }

    private static async Task MarkClickHouseAsync(ClickHouseClient client, Tenant tenant, CancellationToken cancellationToken)
    {
        await client.ExecuteNonQueryAsync($"CREATE TABLE IF NOT EXISTS {tenant.DatabaseName}.{OwnerTable} (id String) ENGINE = MergeTree ORDER BY id", null, null, cancellationToken);
        await client.ExecuteNonQueryAsync($"INSERT INTO {tenant.DatabaseName}.{OwnerTable} (id) VALUES ('{Id(tenant)}')", null, null, cancellationToken);
    }

    private async Task<(bool Exists, string? Owner)> OwnerOfPostgresAsync(string database, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(Cluster.Unpooled(_postgres!));
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT shobj_description(oid, 'pg_database') FROM pg_database WHERE datname = @name", connection);
        command.Parameters.AddWithValue("name", database);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (false, null);
        }

        var comment = await reader.IsDBNullAsync(0, cancellationToken) ? "" : reader.GetString(0);
        return (true, comment.StartsWith(CommentPrefix, StringComparison.Ordinal) ? comment[CommentPrefix.Length..] : null);
    }

    private async Task ExecutePostgresAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(Cluster.Unpooled(_postgres!));
        await connection.OpenAsync(cancellationToken);
        // Built from names of our own or quoted ones: statements on databases take no parameters.
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<(bool Exists, string? Owner)> OwnerOfClickHouseAsync(string database, CancellationToken cancellationToken)
    {
        using var client = ClickHouseServer();
        var parameters = new ClickHouseParameterCollection();
        parameters.AddParameter("database", database);
        parameters.AddParameter("table", OwnerTable);
        if (await CountAsync(client, "SELECT count() FROM system.databases WHERE name = {database:String}", parameters, cancellationToken) == 0)
        {
            return (false, null);
        }

        if (await CountAsync(client, "SELECT count() FROM system.tables WHERE database = {database:String} AND name = {table:String}", parameters, cancellationToken) == 0)
        {
            return (true, null);
        }

        var owner = await client.ExecuteScalarAsync($"SELECT any(id) FROM {QuoteClickHouse(database)}.{OwnerTable}", null, null, cancellationToken) as string;
        return (true, string.IsNullOrEmpty(owner) ? null : owner);
    }

    private static async Task<long> CountAsync(ClickHouseClient client, string sql, ClickHouseParameterCollection parameters, CancellationToken cancellationToken) =>
        Convert.ToInt64(await client.ExecuteScalarAsync(sql, parameters, null, cancellationToken), CultureInfo.InvariantCulture);

    private ClickHouseClient ClickHouseServer() =>
        new(new ClickHouseClientSettings(ClickHouseConnections.Settings(_clickHouse!)) { Database = "default", Timeout = TimeSpan.FromMinutes(2) });

    private static string QuotePostgres(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string QuoteClickHouse(string name) =>
        "`" + name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal) + "`";

    private sealed record Owner(Guid Id, string Slug);
}
