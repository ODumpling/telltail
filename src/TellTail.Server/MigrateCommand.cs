using ClickHouse.Driver.ADO;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TellTail.Core.Storage;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;
using TellTail.Migration;
using TellTail.Migration.Events;
using TellTail.Storage.ClickHouse;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// <c>telltail migrate metadata --to postgres [--connection &lt;cs&gt;] [--overwrite]</c>: copies the SQLite metadata store
/// (<c>&lt;Storage:DataPath&gt;/telltail.db</c>) into PostgreSQL. The connection string may come from
/// <c>Metadata:ConnectionString</c> (e.g. an environment variable) instead of the command line; it is never printed.
/// <c>telltail migrate events --to clickhouse [--connection &lt;cs&gt;] [--cutover] [--unknown-frames placeholder]</c>: see
/// <see cref="RunEventsAsync"/>. With <c>--tenant &lt;name&gt;</c> or <c>--all-tenants</c>, either moves tenants' data
/// instead (<see cref="RunTenantsAsync"/>); <c>migrate registry --to postgres [--overwrite]</c> moves the tenant registry
/// (<see cref="RunRegistryAsync"/>).
/// </summary>
public static class MigrateCommand
{
    public const string Usage =
        """
        Usage: telltail migrate metadata --to postgres [--connection <connection string>] [--overwrite]
               telltail migrate events --to clickhouse [--connection <connection string>] [--cutover] [--unknown-frames placeholder]
               telltail migrate metadata --to postgres (--tenant <name> | --all-tenants)
               telltail migrate events --to clickhouse (--tenant <name> | --all-tenants) [--unknown-frames placeholder]
               telltail migrate registry --to postgres [--overwrite]
        """;

    /// <summary>One run at a time of the commands that move tenants' data or the registry, in the folder of tenants' data.</summary>
    internal const string LockFileName = "migrate.lock";

    /// <summary>Where the registry in SQLite goes once copied into Postgres, so the server on Postgres starts.</summary>
    internal const string MovedRegistrySuffix = ".migrated";

    public static bool Matches(string[] args) => args is ["migrate", ..];

    /// <returns>0 on success, 1 if the copy failed or was refused, 2 for bad arguments.</returns>
    public static async Task<int> RunAsync(
        string[] args, IConfiguration configuration, string contentRoot, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!TryParse(args, out var arguments, out var problem))
        {
            await error.WriteLineAsync(problem);
            await error.WriteLineAsync(Usage);
            return 2;
        }

        var dataPath = Path.GetFullPath(configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.DataPath)}"] ?? new StorageOptions().DataPath, contentRoot);
        if (arguments.What == "registry")
        {
            return await RunRegistryAsync(configuration, dataPath, arguments.Flag, output, error, cancellationToken);
        }

        if (arguments.Tenant is not null || arguments.AllTenants)
        {
            return await RunTenantsAsync(arguments, configuration, dataPath, output, error, cancellationToken);
        }

        return arguments.What == "events"
            ? await RunEventsAsync(
                dataPath, arguments.Connection ?? configuration[$"{ClickHouseOptions.SectionName}:{nameof(ClickHouseOptions.ConnectionString)}"], arguments.Flag,
                arguments.UnknownFrames, output, error, cancellationToken)
            : await RunMetadataAsync(
                dataPath, arguments.Connection ?? configuration[$"{MetadataOptions.SectionName}:{nameof(MetadataOptions.ConnectionString)}"], arguments.Flag, output, error,
                cancellationToken);
    }

    /// <summary>
    /// Moves the events or metadata of one tenant, or of each in turn, to where the server is configured to keep them now
    /// (the settings it runs with after the move, as for <c>tenants adopt</c>): into the tenant's own database there, named
    /// after it and marked as its own (<see cref="TenantStorage"/>), made if it isn't there yet. Only once that is
    /// done does the registry record it (compared and set: <see cref="TenantRegistry.SetProviderAsync"/>), and a running
    /// server starts the tenant. Until then the tenant doesn't run (<see cref="TenantStorage.CheckAsync"/>), so the
    /// server may run meanwhile, on its new settings. A run that was cut off is done again: metadata copied again, events
    /// resumed from the migration's state in the tenant's folder. What was copied from stays; the command says what can
    /// be deleted. <c>--all-tenants</c> goes on past a tenant that fails, and fails at the end.
    /// </summary>
    private static async Task<int> RunTenantsAsync(
        Arguments arguments, IConfiguration configuration, string dataPath, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var events = arguments.What == "events";
        var storage = new TenantStorage(configuration, dataPath);
        if (events ? storage.ClickHouse is null : storage.Postgres is null)
        {
            await error.WriteLineAsync(events
                ? "Run this with the server's new settings: Storage:Provider=ClickHouse and Storage:ClickHouse:ConnectionString. Each tenant's events go to a database of its own there."
                : "Run this with the server's new settings: Metadata:Provider=Postgres and Metadata:ConnectionString. Each tenant's metadata goes to a database of its own there.");
            return 2;
        }

        // Each tenant's are made from these (TenantStorage.Of). The messages may quote them; don't echo them.
        if (storage.ClickHouse is not null && !Valid(() => new ClickHouseClientSettings(storage.ClickHouse)))
        {
            await error.WriteLineAsync("Storage:ClickHouse:ConnectionString is not a valid ClickHouse connection string.");
            return 2;
        }

        if (storage.Postgres is not null && !Valid(() => new NpgsqlConnectionStringBuilder(storage.Postgres)))
        {
            await error.WriteLineAsync("Metadata:ConnectionString is not a valid PostgreSQL connection string.");
            return 2;
        }

        if (!Directory.Exists(dataPath))
        {
            await error.WriteLineAsync($"No data folder at {dataPath}; set Storage:DataPath to the server's data folder.");
            return 1;
        }

        // Not made here, where tenants were never set up (only the registry in Postgres is made by anything that asks).
        if (storage.Postgres is null && !File.Exists(Path.Combine(storage.Root, SqliteTenantRegistryDbContext.FileName)))
        {
            await (arguments.Tenant is { } none ? error.WriteLineAsync($"There is no tenant {none}: this server has no tenants.") : output.WriteLineAsync("There are no tenants."));
            return arguments.Tenant is null ? 0 : 1;
        }

        await using var held = await LockAsync(storage, error);
        if (held is null)
        {
            return 1;
        }

        var registry = new TenantRegistry(storage, TimeProvider.System);
        IReadOnlyList<Tenant> tenants;
        try
        {
            await registry.InitializeAsync(cancellationToken);
            tenants = arguments.Tenant is { } slug
                ? await registry.FindAsync(slug, cancellationToken) is { } tenant ? [tenant] : []
                : await registry.ListAsync(cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync(e.GetBaseException().Message);
            return 1;
        }

        if (tenants.Count == 0)
        {
            await (arguments.Tenant is { } missing ? error.WriteLineAsync($"There is no tenant {missing}.") : output.WriteLineAsync("There are no tenants."));
            return arguments.Tenant is null ? 0 : 1;
        }

        var results = new List<(Tenant Tenant, Moved Result)>();
        foreach (var tenant in tenants)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            results.Add((tenant, await MoveTenantAsync(tenant, events, arguments.Tenant is not null, storage, registry, arguments.UnknownFrames, output, error, cancellationToken)));
        }

        if (arguments.AllTenants)
        {
            var moved = results.Where(r => r.Result == Moved.Done).Select(r => r.Tenant.Slug).ToList();
            var there = results.Where(r => r.Result == Moved.AlreadyThere).Select(r => r.Tenant.Slug).ToList();
            var failed = results.Where(r => r.Result == Moved.Failed).Select(r => r.Tenant.Slug).ToList();
            var unfinished = results.Where(r => r.Result == Moved.Unfinished).Select(r => r.Tenant.Slug).ToList();
            var left = tenants.Skip(results.Count).Select(t => t.Slug).ToList();
            await output.WriteLineAsync();
            await output.WriteLineAsync(
                $"Moved: {List(moved)}. There already: {List(there)}. Failed: {List(failed)}."
                + (unfinished.Count > 0 ? $" Moved or there, with something left to do: {List(unfinished)}." : "")
                + (left.Count > 0 ? $" Not done (interrupted): {List(left)}." : ""));
            if (failed.Count + unfinished.Count + left.Count > 0)
            {
                await error.WriteLineAsync(
                    "Solve the problems above, then run this again: what was cut off goes on, and of what is there already only what a move left is finished. An enabled tenant's database users are made by the server as it starts it, not by running this again.");
            }

            return failed.Count + unfinished.Count + left.Count > 0 ? 1 : 0;
        }

        // One that is there already is refused: it was named, so something isn't as its caller thinks.
        return results is [(_, Moved.Done)] ? 0 : 1;

        static string List(List<string> slugs) => slugs.Count == 0 ? "none" : string.Join(", ", slugs);

        static bool Valid(Func<object> parse)
        {
            try
            {
                parse();
                return true;
            }
            catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException)
            {
                return false;
            }
        }
    }

    private enum Moved
    {
        Done,
        AlreadyThere,
        Failed,

        /// <summary>Moved, or there already, with something left to do that it says.</summary>
        Unfinished,
    }

    private static async Task<Moved> MoveTenantAsync(
        Tenant tenant, bool events, bool named, TenantStorage storage, TenantRegistry registry, UnknownFrameNames unknownFrames, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        var (what, data) = events ? ("events", TenantData.Events) : ("metadata", TenantData.Metadata);
        var (from, to) = events ? (tenant.StorageProvider, storage.StorageProvider) : (tenant.MetadataProvider, storage.MetadataProvider);
        await output.WriteLineAsync($"{tenant.Slug}:");
        if (from == to)
        {
            // Named, it is refused: something isn't as its caller thinks.
            await (named ? error : output).WriteLineAsync($"  Its {what} {(events ? "are" : "is")} in {to} already.");

            // What a run cut off after recording its move left. Its database users are the server's to make as it starts it,
            // which it doesn't while it is disabled: for a disabled one, here (as a move does).
            var (deleted, handedOver, left) = tenant.State is TenantState.Active or TenantState.Disabled
                ? await FollowUpAsync(tenant, storage, handOver: tenant.State == TenantState.Disabled)
                : (false, false, null);
            if (deleted)
            {
                await (named ? error : output).WriteLineAsync("  What its move left (its state file) is deleted now.");
            }

            // Checked on every run, as on every start: said, and audited only where the audit log has it left to do (a start
            // doesn't audit it either; it seldom changes anything).
            if (handedOver)
            {
                await (named ? error : output).WriteLineAsync("  Its databases are checked to be its users' (Tenants:DatabaseUsers).");
            }

            var usersLeft = false;
            if (handedOver)
            {
                try
                {
                    usersLeft = (await registry.LastAuditAsync(TenantAuditActions.TenantMigrate, tenant, CancellationToken.None))?.Details is { } last
                        && last.Contains("; left to do: ", StringComparison.Ordinal) && last.Contains(UsersNotMade, StringComparison.Ordinal);
                }
                catch (Exception e)
                {
                    await error.WriteLineAsync($"  The console's audit log couldn't be read: {e.GetBaseException().Message}");
                }
            }

            // In the console's audit log, where the move said what it left.
            if (deleted || usersLeft || left is not null)
            {
                try
                {
                    await TenantCommand.AuditAsync(
                        registry, TenantAuditActions.TenantMigrate, TenantConsole.TargetOf(tenant),
                        $"{what} → {to}: there already"
                            + (deleted ? "; its state file deleted" : "")
                            + (usersLeft ? "; its databases handed to its users" : "")
                            + (left is null ? "" : $"; left to do: {left}"),
                        CancellationToken.None, left is null ? AuditOutcome.Success : AuditOutcome.Failure);
                }
                catch (Exception e)
                {
                    await error.WriteLineAsync($"  This couldn't be recorded in the console's audit log: {e.GetBaseException().Message}");
                }
            }

            if (left is not null)
            {
                await error.WriteLineAsync($"  But {left}");
                return Moved.Unfinished;
            }

            return Moved.AlreadyThere;
        }

        TenantStores stores = null!;
        Failure? failed = null;
        if (from != (events ? StorageOptions.EmbeddedProvider : TenantStorage.SqliteProvider))
        {
            failed = new($"Its {what} {(events ? "are" : "is")} in {from}: moving {(events ? "them" : "it")} to {to} isn't supported.", Final: true);
        }
        else if (tenant.State is not (TenantState.Active or TenantState.Disabled))
        {
            failed = new(tenant.State switch
            {
                TenantState.Adopting => "It is being adopted: run the same tenants adopt command again to finish that first.",
                TenantState.Deleting => "It is being deleted: delete it again in the console to finish that.",
                _ => "It is left from a creation that was cut off: delete it in the console.",
            }, Final: true);
        }
        else
        {
            // One tenant's unreadable folder doesn't stop the others (--all-tenants).
            try
            {
                stores = storage.AsServer(tenant);
                if (TenantStorage.OwnerOfFolder(stores.DataPath) != tenant.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture))
                {
                    failed = new($"Its folder {stores.DataPath} isn't there, or isn't marked as its own ({TenantStorage.OwnerFileName}).", Final: true);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failed = new(e.GetBaseException().Message);
            }
        }

        if (failed is null)
        {
            // Recorded while the source is still held: a server on the old settings can't start the tenant before the registry
            // says where its data is now, after which it can't start it at all.
            async Task<Failure?> RecordAsync() =>
                await registry.SetProviderAsync(tenant.Id, data, from, to, CancellationToken.None)
                    ? null
                    : new($"Copied, but its entry in the registry was changed meanwhile (it is being deleted, or is gone), so it isn't recorded as moved. If it is gone, drop the database {stores.Tenant.DatabaseName} this made.", Final: true);
            try
            {
                failed = events
                    ? await MoveEventsAsync(stores, storage, unknownFrames, RecordAsync, output, error, cancellationToken)
                    : await MoveMetadataAsync(stores, storage, RecordAsync, output, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                failed = new("Interrupted.");
            }
            catch (Exception e)
            {
                failed = new(e.GetBaseException().Message);
            }
        }

        var failure = failed?.Why;
        if (failed is not null)
        {
            await error.WriteLineAsync(
                failed.Shown ? "  Not moved."
                : failed.Final ? $"  Not moved: {failed.Why}"
                : $"  Not moved: {failed.Why} Run the same command again once that is solved: it goes on from there.");
        }

        // Recorded: what follows, before the audit entry, which says what is left of it.
        var (moved, unfinished) = failure is null ? await FinishAsync(tenant, storage, registry) : (null, null);
        try
        {
            await TenantCommand.AuditAsync(
                registry, TenantAuditActions.TenantMigrate, TenantConsole.TargetOf(tenant),
                $"{what} → {to}" + (failure is null ? "" : $": {failure}") + (unfinished is null ? "" : $"; left to do: {unfinished}"), CancellationToken.None,
                failure is null ? AuditOutcome.Success : AuditOutcome.Failure);
        }
        catch (Exception e)
        {
            await error.WriteLineAsync($"  This couldn't be recorded in the console's audit log: {e.GetBaseException().Message}");
        }

        if (failure is not null)
        {
            return Moved.Failed;
        }

        if (unfinished is not null)
        {
            await error.WriteLineAsync($"  Moved, but {unfinished}");
            return Moved.Unfinished;
        }

        await output.WriteLineAsync(
            moved is null ? "  Moved."
            : storage.MoveCommands(moved) is [_, ..] rest ? $"  Moved. It starts once the rest of its data is moved too: {string.Join(", then ", rest)}."
            : moved.StorageProvider != storage.StorageProvider || moved.MetadataProvider != storage.MetadataProvider
                ? $"  Moved. It doesn't start with the server's settings, though: the rest of its data would have to move the other way, which isn't supported (its events are in {moved.StorageProvider}, its metadata in {moved.MetadataProvider})."
            : moved.State == TenantState.Active ? "  Moved. A running server starts it within seconds." : "  Moved. It starts once it is enabled.");
        return Moved.Done;
    }

    /// <summary>
    /// What follows a recorded move, for the same tenant only (its id, active or disabled): the move's state file is deleted
    /// (<see cref="DeleteState"/>), and where all its data is where the server keeps it, its database users
    /// (Tenants:DatabaseUsers) take its new databases over now rather than at its next start: one moved while disabled would
    /// leave them open to any user meanwhile, and a right the server's user lacks is told to who can give it (nodes starting
    /// it meanwhile take turns, EnsureUsersAsync). Returns its entry now (null if it isn't that any more, or can't be read)
    /// and what is left undone, or null. Nothing escapes: a tenant's failure doesn't stop the others.
    /// </summary>
    private static async Task<(Tenant? Tenant, string? Unfinished)> FinishAsync(Tenant tenant, TenantStorage storage, TenantRegistry registry)
    {
        Tenant? now;
        try
        {
            now = await registry.FindAsync(tenant.Slug, CancellationToken.None);
        }
        catch (Exception e)
        {
            return (null, $"its entry in the registry couldn't be read again ({e.GetBaseException().Message}). Run the same command again: it deletes what the move left.");
        }

        if (now is null || now.Id != tenant.Id || now.State is not (TenantState.Active or TenantState.Disabled))
        {
            return (null, null);
        }

        return (now, (await FollowUpAsync(now, storage, handOver: true)).Left);
    }

    /// <summary>How what is left says its database users weren't made; the audit log is searched for it.</summary>
    private const string UsersNotMade = "its database users couldn't be made";

    /// <summary>
    /// What a recorded move leaves to do, each tried whatever the other did: deleting its state file
    /// (<see cref="DeleteState"/>), and, with <paramref name="handOver"/> and all its data where the server keeps it, handing
    /// its databases to its users (EnsureUsersAsync, with Tenants:DatabaseUsers). Returns whether a state file was deleted,
    /// whether its databases were handed over, and what is left, or null.
    /// </summary>
    private static async Task<(bool Deleted, bool HandedOver, string? Left)> FollowUpAsync(Tenant tenant, TenantStorage storage, bool handOver)
    {
        var (deleted, left) = DeleteState(tenant, storage);
        var handedOver = false;
        if (handOver && storage.DatabaseUsers && tenant.StorageProvider == storage.StorageProvider && tenant.MetadataProvider == storage.MetadataProvider)
        {
            try
            {
                // Only its own databases, as a start does: the settings may name another server since.
                var stores = storage.Of(tenant);
                await storage.CheckAsync(stores, CancellationToken.None);
                await storage.EnsureUsersAsync(stores, CancellationToken.None);
                handedOver = true;
            }
            catch (Exception e)
            {
                var users = $"{UsersNotMade}: "
                    + (e is TenantStorageException ? e.Message : e.GetBaseException().Message)
                    + (tenant.State == TenantState.Active
                        ? " The server makes them as it starts it, once that is solved; until then the console says why it doesn't start."
                        : " The server makes them as it starts it once it is enabled, or run the same command again once that is solved.");
                left = left is null ? users : $"{left} And {users}";
            }
        }

        return (deleted, handedOver, left);
    }

    /// <summary>
    /// Deletes what a recorded move of the tenant's events left in its folder: the move's state file, no longer read, which
    /// holds the server's ClickHouse credentials. Returns whether it deleted one, and what to do when that can't be done.
    /// </summary>
    private static (bool Deleted, string? Left) DeleteState(Tenant tenant, TenantStorage storage)
    {
        if (tenant.StorageProvider != StorageOptions.ClickHouseProvider)
        {
            return (false, null);
        }

        var state = "migration/clickhouse.json";
        try
        {
            var folder = storage.AsServer(tenant).DataPath;
            state = EventMigrationState.PathIn(folder);

            // Not File.Exists, which says no also when it can't tell.
            try
            {
                File.GetAttributes(state);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return (false, null);
            }

            if (TenantStorage.OwnerOfFolder(folder) != tenant.Id.ToString("N", System.Globalization.CultureInfo.InvariantCulture))
            {
                return (false, $"{state} is left in a folder that isn't marked as its own ({TenantStorage.OwnerFileName}). Delete it yourself: it holds the server's ClickHouse credentials.");
            }

            File.Delete(state);
            return (true, null);
        }
        catch (Exception e)
        {
            return (false, $"{state} couldn't be deleted ({e.Message}). Delete it yourself, or run the same command again: it is no longer read, and holds the server's ClickHouse credentials.");
        }
    }

    /// <summary>Why a tenant's data wasn't moved.</summary>
    /// <param name="Shown">Printed already, with what to do.</param>
    /// <param name="Final">Says what to do; running the same command again isn't it.</param>
    private sealed record Failure(string Why, bool Shown = false, bool Final = false);

    /// <summary>Copies the tenant's metadata into its Postgres database, then <paramref name="record"/>s it; null when done, or why not.</summary>
    private static async Task<Failure?> MoveMetadataAsync(
        TenantStores stores, TenantStorage storage, Func<Task<Failure?>> record, TextWriter output, CancellationToken cancellationToken)
    {
        var file = Path.Combine(stores.DataPath, SqliteMetadataDbContext.FileName);
        if (!File.Exists(file))
        {
            return new($"There is no metadata database at {file}.");
        }

        // The server may run while this does, on its new settings, where the tenant doesn't start; on its old ones it does. Held
        // until the move is recorded: nothing else writes to the file meanwhile (a server on its old settings starting the tenant).
        var held = TenantCommand.OpenExclusive(file);
        if (held is null)
        {
            return new($"{file} is in use: is the server still running with Metadata:Provider=Sqlite? Stop it, or start it with its new settings, first.");
        }

        try
        {
            var again = await storage.PreparePostgresAsync(stores.Tenant, cancellationToken);
            await output.WriteLineAsync($"  Copying its metadata from {file} to the Postgres database {stores.Tenant.DatabaseName}{(again ? ", again (an earlier run didn't finish)" : "")} ...");
            await using var source = new SqliteMetadataDbContext(new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(held).Options);
            await using var postgres = new PostgresMetadataDbContext(
                new DbContextOptionsBuilder<PostgresMetadataDbContext>().UseNpgsql(stores.Postgres).Options);

            // Into its own database, which nothing uses until the registry says so: what an earlier run copied is replaced.
            foreach (var table in await MetadataMigrator.CopyToPostgresAsync(source, postgres, overwrite: true, cancellationToken))
            {
                await output.WriteLineAsync($"    {table.Table}: {table.Rows} rows");
            }

            if (await record() is { } failed)
            {
                return failed;
            }
        }
        finally
        {
            await held.DisposeAsync();
            TenantStorage.ReleaseFiles(stores);
        }

        await output.WriteLineAsync($"  {file} is no longer read: delete it (and its -wal and -shm files, if any) when you no longer need it.");
        return null;
    }

    /// <summary>
    /// Moves the tenant's events into its ClickHouse database in one go, with its embedded store held open meanwhile, so
    /// nothing else can write to it: copy, verify and cut over (<see cref="RunEventsAsync"/>). Null when done, or why not.
    /// </summary>
    private static async Task<Failure?> MoveEventsAsync(
        TenantStores stores, TenantStorage storage, UnknownFrameNames unknownFrames, Func<Task<Failure?>> record, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        // Held until the move is recorded, also when an earlier run copied everything: nothing else writes to the store meanwhile.
        DuckDbEventStore store;
        try
        {
            store = DuckDbEventStore.Open(stores.DataPath);
        }
        catch (Exception e) when (e is DuckDBException or DataFolderInUseException)
        {
            return new($"Its embedded store in {stores.DataPath} is in use: is the server still running with Storage:Provider=Embedded? Stop it, or start it with its new settings, first.");
        }

        using (store)
        {
            // Left by an earlier run. Its database made first, then the file (PrepareClickHouseAsync, then OpenAsync): what it
            // copied is there only while that database is, on the server the file names. Checked before anything is made.
            EventMigrationState? state;
            bool sameServer;
            try
            {
                state = EventMigrationState.Read(stores.DataPath);
                // Neither written by anything (only by hand): a parser would take a missing server for its defaults.
                if (state is null ? File.Exists(EventMigrationState.PathIn(stores.DataPath)) : string.IsNullOrWhiteSpace(state.ConnectionString))
                {
                    throw new System.Text.Json.JsonException("null");
                }

                sameServer = state is null || ClickHouseMigration.SameTarget(state.ConnectionString, stores.ClickHouse!);
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException)
            {
                // Not e.Message: a connection string's parser may quote it.
                return new(
                    $"{EventMigrationState.PathIn(stores.DataPath)}, left by an earlier run, can't be read. To start its move over, drop its ClickHouse database "
                    + $"{stores.Tenant.DatabaseName}, if it is there, and delete that file, then run this again.",
                    Final: true);
            }

            if (state is not null)
            {
                if (!sameServer)
                {
                    var began = ServerOf(state.ConnectionString);
                    return new(
                        $"An earlier run moved its events to another ClickHouse server ({began}; {EventMigrationState.FileName} in its folder) than the server's settings "
                        + $"name now. Set Storage:ClickHouse:ConnectionString back to {began} and run this again; or, to start over, drop its database "
                        + $"{stores.Tenant.DatabaseName} there and delete that file.",
                        Final: true);
                }

                var copied = $"An earlier run copied its events to the ClickHouse database {stores.Tenant.DatabaseName} ({EventMigrationState.FileName} in its folder), ";
                switch (await storage.ClickHouseMarkAsync(stores.Tenant, cancellationToken))
                {
                    case (false, _):
                        return new(copied + "and that database isn't there any more. To copy them again, delete that file, then run this again.", Final: true);
                    case (true, null):
                        return new(
                            copied + $"and that database isn't marked as its own any more ({TenantStorage.OwnerTable}). If nothing but this move put data there, drop "
                            + "it and delete that file, then run this again.",
                            Final: true);
                    case (true, false):
                        // Not dropped on our word: it may hold another tenant's data.
                        return new(
                            copied + "and that database is marked as another tenant's. Nothing is done: check whether the host Storage:ClickHouse:ConnectionString "
                            + "names still leads to the server this move began on, and how that database came to be another tenant's, before dropping anything.",
                            Final: true);
                }

                // Cut over by a run that stopped before the registry recorded it. A server on the old settings doesn't start it
                // since (TenantStorage.CheckAsync), so nothing was written to the store after.
                if (state.Phase == EventMigrationPhase.CutOver)
                {
                    await output.WriteLineAsync($"  Its events were copied and verified by an earlier run, which stopped before recording it.");
                    return await RecordAsync();
                }
            }

            if (store.ArchivedTotals.Segments > 0)
            {
                return new($"{store.ArchivedTotals.Segments} of its segments are in object storage (Storage:Archive): moving them isn't supported.", Final: true);
            }

            // How far the retention of the server a snapshot restored here came from may have deleted events stays in this store
            // until the tenant takes it into its metadata: copied without it, ClickHouse would build late events into the rollups'
            // buckets of the events it deleted. Refused before anything is made for the move, which would keep the tenant from
            // starting on the embedded store (TenantStorage.CheckAsync).
            if (state is null
                && (await store.ListRestoredRetentionAsync(cancellationToken)).Count > 0 && (await store.ListRollupsAsync(cancellationToken)).Count > 0)
            {
                return new(
                    "Its embedded store holds how far the retention of the server its snapshot was restored from may have deleted events, which it hasn't taken "
                    + $"into its metadata yet: run it with Storage:Provider=Embedded (and Metadata:Provider={stores.Tenant.MetadataProvider}) and Rollups:Enabled=true "
                    + "until a rollup pass has run (Rollups:Interval), then run this again.",
                    Final: true);
            }

            var again = await storage.PrepareClickHouseAsync(stores.Tenant, cancellationToken);
            if (again)
            {
                await output.WriteLineAsync("  An earlier run didn't finish: this one goes on from there.");
            }

            // What it says last on failure is why, and what to do: the audit log has that too.
            var said = new LastLine(error);
            return await RunEventsAsync(stores.DataPath, stores.ClickHouse, cutover: true, unknownFrames, output, said, cancellationToken, store) == 0
                ? await RecordAsync()
                : new(said.Text ?? "The copy didn't finish.", Shown: said.Text is not null);
        }

        // Only once recorded: until then, keeping the tenant on the embedded store is still a way back.
        async Task<Failure?> RecordAsync()
        {
            if (await record() is { } failed)
            {
                return failed;
            }

            // Its state file is deleted after (FinishAsync).
            await output.WriteLineAsync(
                $"  Its embedded data ({DuckDbEventStore.FileName}, segments/ in {stores.DataPath}) is kept as it was and no longer read or written: "
                + "delete it when you no longer need it.");
            return null;
        }
    }

    /// <summary>Host and port of a ClickHouse connection string (one parsed already), which say nothing secret.</summary>
    private static string ServerOf(string connection)
    {
        var settings = new ClickHouseClientSettings(connection);
        return $"{settings.Host}:{settings.Port}";
    }

    /// <summary>Writes on to <paramref name="inner"/>, and keeps the last line that wasn't empty.</summary>
    private sealed class LastLine(TextWriter inner) : TextWriter
    {
        private readonly System.Text.StringBuilder _line = new();

        public string? Text { get; private set; }

        public override System.Text.Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            inner.Write(value);
            Keep(value);
        }

        public override void Write(string? value)
        {
            inner.Write(value);
            foreach (var c in value ?? "")
            {
                Keep(c);
            }
        }

        private void Keep(char value)
        {
            if (value == '\n')
            {
                if (_line.ToString().Trim() is { Length: > 0 } line)
                {
                    Text = line;
                }

                _line.Clear();
            }
            else
            {
                _line.Append(value);
            }
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            Write(CoreNewLine);
        }

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }

        public override Task WriteAsync(string? value)
        {
            Write(value);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Copies the tenant registry from SQLite (<c>&lt;data&gt;/tenants/registry.db</c>) into the schema
    /// <c>telltail_tenants</c> of the server's Postgres database (<see cref="MetadataMigrator.CopyRegistryToPostgresAsync"/>),
    /// then renames the file (<see cref="MovedRegistrySuffix"/>), after which the server on Postgres starts with it. Run with
    /// the server stopped and its new settings; the tenants' own data stays where it is, for <see cref="RunTenantsAsync"/>.
    /// </summary>
    private static async Task<int> RunRegistryAsync(
        IConfiguration configuration, string dataPath, bool overwrite, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var storage = new TenantStorage(configuration, dataPath);
        if (storage.Postgres is null)
        {
            await error.WriteLineAsync("Run this with the server's new settings: Metadata:Provider=Postgres and Metadata:ConnectionString. The registry goes to that database.");
            return 2;
        }

        string target;
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(storage.Postgres);
            target = $"{builder.Host}:{builder.Port}/{builder.Database}";
        }
        catch (ArgumentException)
        {
            // The message may quote the connection string; don't echo it.
            await error.WriteLineAsync("Metadata:ConnectionString is not a valid PostgreSQL connection string.");
            return 2;
        }

        var file = Path.Combine(storage.Root, SqliteTenantRegistryDbContext.FileName);
        var moved = file + MovedRegistrySuffix;
        if (!File.Exists(file))
        {
            await error.WriteLineAsync(File.Exists(moved)
                ? $"The registry was moved already ({moved} is what is left of it)."
                : $"There is no registry at {file}; set Storage:DataPath to the server's data folder.");
            return 1;
        }

        if (File.Exists(moved))
        {
            await error.WriteLineAsync($"There is a {moved} from an earlier move: move it away first.");
            return 1;
        }

        await using var held = await LockAsync(storage, error);
        if (held is null)
        {
            return 1;
        }

        // Held through the copy, so a server started meanwhile can't change what is being copied.
        var registry = TenantCommand.OpenExclusive(file);
        if (registry is null)
        {
            await error.WriteLineAsync($"{file} is in use: stop the server first.");
            return 1;
        }

        await output.WriteLineAsync($"Copying the tenant registry from {file} to PostgreSQL {target} (schema {PostgresTenantRegistryDbContext.Schema}) ...");
        try
        {
            await using var source = new SqliteTenantRegistryDbContext(
                new DbContextOptionsBuilder<SqliteTenantRegistryDbContext>().UseSqlite(registry).Options);
            await using var postgres = new PostgresTenantRegistryDbContext(PostgresTenantRegistryDbContext.OptionsFor(storage.Postgres));
            foreach (var table in await MetadataMigrator.CopyRegistryToPostgresAsync(source, postgres, overwrite, cancellationToken))
            {
                await output.WriteLineAsync($"  {table.Table}: {table.Rows} rows");
            }

            // The copy migrated the source first: it has the column now.
            var twoFactor = await source.SuperAdmins.Where(a => a.TwoFactorSecret != null)
                .Select(a => new { a.UserName, CodesLeft = source.RecoveryCodes.Count(c => c.SuperAdminId == a.Id) })
                .ToListAsync(cancellationToken);

            // Their apps' keys are encrypted with the console's key ring, which stays behind; their recovery codes come along.
            if (twoFactor.Where(a => a.CodesLeft > 0).Select(a => a.UserName).ToList() is [_, ..] withCodes)
            {
                await output.WriteLineAsync(
                    $"Two-factor sign-in must be set up again by {string.Join(", ", withCodes)}: they sign in with their password and one of their recovery codes, and set it up before anything else.");
            }

            if (twoFactor.Where(a => a.CodesLeft == 0).Select(a => a.UserName).ToList() is [_, ..] withoutCodes)
            {
                await output.WriteLineAsync(
                    $"{string.Join(", ", withoutCodes)} had two-factor sign-in but no recovery codes left: another super-admin resets theirs, or run `tenants super-admin set-password <name> --reset-two-factor`.");
            }
        }
        catch (TargetNotEmptyException)
        {
            await error.WriteLineAsync(
                "The registry in PostgreSQL lists tenants already. If an earlier run of this command copied them and was cut off before it renamed "
                + $"{file}, pass --overwrite to replace them; otherwise check which of the two registries is the one to keep.");
            return 1;
        }
        catch (SourceValueTooLongException e)
        {
            await error.WriteLineAsync($"{e.Message} Nothing was changed in the target.");
            return 1;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Migration failed, nothing was changed in the target: {e.GetBaseException().Message}");
            return 1;
        }
        finally
        {
            await registry.DisposeAsync();
            SqliteConnection.ClearAllPools();
        }

        // Last, so the server on Postgres starts (TenantRegistry.InitializeAsync refuses while this file lists tenants). With
        // its log, should a connection have left one. A server started meanwhile has the file open: copied already, it is left
        // to rename by hand.
        var renamed = !TenantCommand.InUse(file);
        try
        {
            foreach (var suffix in renamed ? ["", "-wal", "-shm"] : Array.Empty<string>())
            {
                if (File.Exists(file + suffix))
                {
                    File.Move(file + suffix, moved + suffix);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            renamed = false;
        }

        if (!renamed)
        {
            await error.WriteLineAsync(
                $"Copied, but {file} couldn't be renamed: it is in use. Stop the server, then rename it (and its -wal and -shm files, if any) to {moved} "
                + "yourself, or run this again with --overwrite.");
            return 1;
        }

        await output.WriteLineAsync(
            $"Done. The registry is in PostgreSQL now; super-admins sign in again. {moved} is no longer read: delete it when you no longer need it. "
            + "Now move each tenant's metadata: migrate metadata --to postgres --all-tenants.");
        return 0;
    }

    /// <summary>Takes <see cref="LockFileName"/>: the system frees it when the process ends, however it does.</summary>
    private static async Task<FileStream?> LockAsync(TenantStorage storage, TextWriter error)
    {
        Directory.CreateDirectory(storage.Root);
        try
        {
            return new FileStream(Path.Combine(storage.Root, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            await error.WriteLineAsync($"Another migrate command for tenants or the registry is running on this server. {e.Message}");
            return null;
        }
    }

    private static async Task<int> RunMetadataAsync(
        string dataPath, string? connection, bool overwrite, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connection))
        {
            await error.WriteLineAsync("No connection string: pass --connection or set Metadata:ConnectionString.");
            return 2;
        }

        string target;
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connection);
            target = $"{builder.Host}:{builder.Port}/{builder.Database}";
        }
        catch (ArgumentException)
        {
            // The message may quote the connection string; don't echo it.
            await error.WriteLineAsync("The connection string is not a valid PostgreSQL connection string.");
            return 2;
        }

        var file = Path.Combine(dataPath, SqliteMetadataDbContext.FileName);
        if (!File.Exists(file))
        {
            await error.WriteLineAsync($"No metadata database at {file}; set Storage:DataPath to the server's data folder.");
            return 1;
        }

        await output.WriteLineAsync($"Copying metadata from {file} to PostgreSQL {target} ...");
        try
        {
            await using var source = new SqliteMetadataDbContext(
                new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(SqliteMetadataDbContext.ConnectionString(dataPath)).Options);
            await using var postgres = new PostgresMetadataDbContext(
                new DbContextOptionsBuilder<PostgresMetadataDbContext>().UseNpgsql(connection).Options);
            var tables = await MetadataMigrator.CopyToPostgresAsync(source, postgres, overwrite, cancellationToken);
            foreach (var table in tables)
            {
                await output.WriteLineAsync($"  {table.Table}: {table.Rows} rows");
            }

            await output.WriteLineAsync("Done. To use it, set Metadata:Provider=Postgres and Metadata:ConnectionString, then restart the server.");
            return 0;
        }
        catch (TargetNotEmptyException e)
        {
            await error.WriteLineAsync($"{e.Message} Pass --overwrite to replace it.");
            return 1;
        }
        catch (SourceValueTooLongException e)
        {
            await error.WriteLineAsync($"{e.Message} Nothing was changed in the target.");
            return 1;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync($"Migration failed, nothing was changed in the target: {e.GetBaseException().Message}");
            return 1;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>
    /// Moves events and spans to ClickHouse (<see cref="ClickHouseMigration"/>). Without <c>--cutover</c> it may run
    /// while the server does: it starts (or resumes) the migration, after which the server also writes new data to
    /// ClickHouse, and copies the segments sealed before it started. <c>--cutover</c> needs the server stopped: it
    /// seals and copies the rest, verifies, and switches the server to ClickHouse. Interrupted runs resume where
    /// they stopped. The connection string may come from <c>Storage:ClickHouse:ConnectionString</c>, or, when
    /// resuming, from the migration's state; it is never printed. <c>--unknown-frames placeholder</c> copies a profile
    /// segment whose frames file is lost, and whose frame ids no other frames file names, with those frames as
    /// <c>&lt;unknown frame …&gt;</c> (<see cref="UnknownFrameNames.Placeholder"/>); without it the copy stops at it.
    /// A tenant's (<see cref="MoveEventsAsync"/>) is moved offline in one go: its <paramref name="tenantStore"/>, open
    /// from before the copy, is cut over, and the registry, not this, says where its events are.
    /// </summary>
    private static async Task<int> RunEventsAsync(
        string dataPath, string? connection, bool cutover, UnknownFrameNames unknownFrames, TextWriter output, TextWriter error,
        CancellationToken cancellationToken, DuckDbEventStore? tenantStore = null)
    {
        string? target = null;
        if (!string.IsNullOrWhiteSpace(connection))
        {
            try
            {
                var settings = new ClickHouseClientSettings(connection);
                target = $"{settings.Host}:{settings.Port}/{settings.Database}";
            }
            catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException)
            {
                // The message may quote the connection string; don't echo it.
                await error.WriteLineAsync("The connection string is not a valid ClickHouse connection string.");
                return 2;
            }
        }
        else if (EventMigrationState.Read(dataPath) is null)
        {
            await error.WriteLineAsync("No connection string: pass --connection or set Storage:ClickHouse:ConnectionString.");
            return 2;
        }

        if (!Directory.Exists(dataPath))
        {
            await error.WriteLineAsync($"No data folder at {dataPath}; set Storage:DataPath to the server's data folder.");
            return 1;
        }

        await output.WriteLineAsync($"Migrating events and spans in {dataPath} to ClickHouse {target ?? "(the migration in progress)"} ...");
        var progress = new SyncProgress<EventMigrationProgress>(p => output.WriteLine(
            $"  [{p.Done}/{p.Total}] {p.Path}: {p.Rows} rows ({p.Rows - p.Inserted} already there)"
            + (p.UnknownFrames > 0 ? $", {p.UnknownFrames} lost frame names copied as <unknown frame …>" : "")));
        try
        {
            using var migration = await ClickHouseMigration.OpenAsync(dataPath, string.IsNullOrWhiteSpace(connection) ? null : connection, cancellationToken);
            migration.UnknownFrames = unknownFrames;
            var copied = await migration.BackfillAsync(progress, cancellationToken);
            await output.WriteLineAsync($"Copied {copied} segment(s) sealed before the migration started.");
            if (!cutover)
            {
                // While the server runs, so the cutover (server stopped) needn't.
                if (await migration.FingerprintAsync(cancellationToken) is > 0 and var fingerprinted)
                {
                    await output.WriteLineAsync($"Fingerprinted {fingerprinted} segment(s) copied by an earlier version, for the cutover's check.");
                }

                // ClickHouse's rows per day as of now, so the cutover counts again only the days of segments sealed since.
                var counted = await migration.SaveBaselineAsync(cancellationToken);
                await output.WriteLineAsync($"Counted ClickHouse's rows on {counted} day(s), for the cutover.");

                await output.WriteLineAsync(
                    "While the migration is in progress the server writes new events and spans to ClickHouse too. To finish: stop the server, "
                    + "run this again with --cutover, then start it.");
                return 0;
            }

            DuckDbEventStore store;
            try
            {
                store = tenantStore ?? DuckDbEventStore.Open(dataPath);
            }
            catch (Exception e) when (e is DuckDBException or DataFolderInUseException)
            {
                await error.WriteLineAsync("Can't open the embedded store; stop the server before --cutover.");
                return 1;
            }

            IReadOnlyList<DayCount> days;
            using (tenantStore is null ? store : null)
            {
                // How far the retention of the server a snapshot restored here came from may have deleted events stays in
                // this store until the server takes it into its metadata (a rollup pass, or a cutover it runs): copied
                // without it, ClickHouse would build late events into the rollups' buckets of the events it deleted.
                // A tenant's is checked before its move starts (MoveEventsAsync).
                if (tenantStore is null
                    && (await store.ListRestoredRetentionAsync(cancellationToken)).Count > 0 && (await store.ListRollupsAsync(cancellationToken)).Count > 0)
                {
                    await error.WriteLineAsync(
                        "The embedded store holds how far the retention of the server its snapshot was restored from may have deleted events, which the server hasn't "
                        + "taken into its metadata yet: start the server with Rollups:Enabled=true until a rollup pass has run (Rollups:Interval), "
                        + "then run this again; or cut over from the server's UI instead.");
                    return 1;
                }

                days = await migration.CutOverAsync(store, progress, cancellationToken, migration.SavedBaseline);
            }

            await WriteDaysAsync(output, days);
            if (migration.State.Rollups.Count > 0)
            {
                var kept = migration.State.Rollups.Count - migration.RollupsCopied;
                await output.WriteLineAsync(
                    $"Copied the buckets and progress of {migration.RollupsCopied} rollup(s)" + (kept > 0 ? $" ({kept} more copied by an earlier run, unchanged since)." : "."));
            }

            // A tenant's embedded data is no longer read once its move is recorded, which MoveEventsAsync says.
            await output.WriteLineAsync(tenantStore is null
                ? "Verified and switched: the server uses ClickHouse from its next start (unless Storage:Provider says otherwise). "
                  + $"The embedded data ({DuckDbEventStore.FileName}, segments/ in {dataPath}) is kept as it was and no longer read or written; delete it when no longer needed."
                : "Verified.");
            return 0;
        }
        catch (VerificationFailedException e)
        {
            await WriteDaysAsync(error, e.Days);
            await error.WriteLineAsync($"{e.Summary} " + (tenantStore is null ? e.Recovery
                : e.Retryable ? "Run the same command again: the check copies rows ClickHouse lacks."
                : "Rows stored twice or differently in ClickHouse aren't fixed by a retry. Either way, drop its ClickHouse database and delete "
                  + $"{EventMigrationState.FileName} in its folder first; then run this again to start its move over, or run the server with Storage:Provider=Embedded "
                  + "(and Metadata:Provider where its metadata is now) to keep it there."));
            return 1;
        }
        catch (EventMigrationException e)
        {
            await error.WriteLineAsync(e.Message);
            return 1;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("Interrupted. Run the same command again to resume.");
            return 1;
        }
        catch (Exception e)
        {
            await error.WriteLineAsync($"Migration failed: {e.GetBaseException().Message} Run the same command again to resume.");
            return 1;
        }
    }

    private static async Task WriteDaysAsync(TextWriter writer, IReadOnlyList<DayCount> days)
    {
        await writer.WriteLineAsync("Rows per day (embedded / ClickHouse):");
        foreach (var day in days)
        {
            var notes = new List<string>();
            if (day.Missing > 0 || day.ClickHouse < day.Embedded)
            {
                notes.Add(day.Missing > 0 ? $"{day.Missing} MISSING" : "MISSING");
            }

            if (day.Changed > 0)
            {
                notes.Add($"{day.Changed} stored differently (ClickHouse has other rows with their ids and ingest time)");
            }

            if (day.Duplicates > 0)
            {
                notes.Add($"{day.Duplicates} stored twice");
            }

            if (day.Inserted > 0)
            {
                notes.Add($"{day.Inserted} copied by the cutover's check");
            }

            if (day.MoreInClickHouse)
            {
                notes.Add($"{day.Deleted} more in ClickHouse (deleted from the embedded store since copied, e.g. by retention)");
            }

            await writer.WriteLineAsync($"  {day.Signal} {day.Day:yyyy-MM-dd}: {day.Embedded} / {day.ClickHouse}{(notes.Count > 0 ? "  " + string.Join("; ", notes) : "")}");
            foreach (var sample in (day.Failed || day.Inserted > 0 ? day.Samples : null) ?? [])
            {
                await writer.WriteLineAsync($"    e.g. {sample}");
            }
        }
    }

    /// <param name="What"><c>metadata</c>, <c>events</c> or <c>registry</c>.</param>
    /// <param name="Flag"><c>--cutover</c> for events, <c>--overwrite</c> for the others; implied for a tenant.</param>
    private sealed record Arguments(string What, string? Connection, bool Flag, UnknownFrameNames UnknownFrames, string? Tenant, bool AllTenants);

    private static bool TryParse(string[] args, out Arguments arguments, out string problem)
    {
        arguments = new("", null, false, UnknownFrameNames.Fail, null, false);
        problem = "";
        if (args is not ["migrate", "metadata" or "events" or "registry", .. var rest])
        {
            // Don't echo arguments: one may be a connection string.
            problem = args is ["migrate", _, ..] ? "Only 'migrate metadata', 'migrate events' and 'migrate registry' are supported." : "What to migrate is missing.";
            return false;
        }

        var what = args[1];
        var (target, flagName) = what == "events" ? ("clickhouse", "--cutover") : ("postgres", "--overwrite");
        var registry = what == "registry";
        string? to = null;
        string? connection = null;
        string? tenant = null;
        var (flag, allTenants, unknownFrames) = (false, false, UnknownFrameNames.Fail);
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--to" when i + 1 < rest.Length:
                    to = rest[++i];
                    break;
                case "--connection" when !registry && i + 1 < rest.Length:
                    connection = rest[++i];
                    break;
                case "--tenant" when !registry && i + 1 < rest.Length && !rest[i + 1].StartsWith('-'):
                    tenant = rest[++i];
                    break;
                case "--all-tenants" when !registry:
                    allTenants = true;
                    break;
                case var option when option == flagName:
                    flag = true;
                    break;
                case "--unknown-frames" when what == "events" && i + 1 < rest.Length:
                    var value = rest[++i];
                    if (string.Equals(value, "placeholder", StringComparison.OrdinalIgnoreCase))
                    {
                        unknownFrames = UnknownFrameNames.Placeholder;
                    }
                    else if (!string.Equals(value, "fail", StringComparison.OrdinalIgnoreCase))
                    {
                        problem = "--unknown-frames takes fail (the default) or placeholder.";
                        return false;
                    }

                    break;
                case ['-', '-', ..] when rest[i].Contains('=', StringComparison.Ordinal):
                    // A configuration override (e.g. --Storage:DataPath=/data); the host's configuration has it.
                    break;
                default:
                    problem = "Unknown or incomplete option.";
                    return false;
            }
        }

        if (!string.Equals(to, target, StringComparison.OrdinalIgnoreCase))
        {
            problem = to is null ? "--to is missing." : $"Only --to {target} is supported for {what}.";
            return false;
        }

        if (tenant is not null && allTenants)
        {
            problem = "Give --tenant or --all-tenants, not both.";
            return false;
        }

        if (connection is not null && (tenant is not null || allTenants))
        {
            problem = "--connection doesn't go with --tenant or --all-tenants: a tenant's data goes to a database of its own, on the server the settings name.";
            return false;
        }

        arguments = new(what, connection, flag, unknownFrames, tenant, allTenants);
        return true;
    }

    /// <summary>Reports on the calling thread (<see cref="Progress{T}"/> posts to the thread pool, out of order).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
