using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using TellTail.Core.Storage;
using TellTail.Data;
using TellTail.Data.Audit;
using TellTail.Data.Tenants;
using TellTail.Migration.Events;
using TellTail.Storage.Embedded;

namespace TellTail.Server;

/// <summary>
/// <c>TellTail.Server tenants super-admin add|set-password &lt;name&gt;</c>: adds a super-admin (the first one can't be added
/// any other way: it takes access to the server), or gives one a new password, and with <c>--reset-two-factor</c> ends their
/// two-factor sign-in too (the way back in for one who lost their app and recovery codes). <c>tenants adopt &lt;slug&gt;</c>: makes a
/// separate install a tenant of this one, by moving its data in. Both work while this server runs, and before
/// <c>Tenants:Enabled</c> is set.
/// </summary>
public static class TenantCommand
{
    public const string PasswordVariable = "TELLTAIL_PASSWORD";

    /// <summary>Where in the data folder an install to adopt may be put: on the same disk, and writable for the server's user.</summary>
    private const string IncomingFolderName = "adopt";

    // Its cookie keys meanwhile, until nothing can be undone any more.
    private const string OldKeysSuffix = ".before-adoption";

    public const string Usage =
        $"""
        Usage: TellTail.Server tenants super-admin add <name> [--password-file <file>]
               TellTail.Server tenants super-admin set-password <name> [--password-file <file>] [--reset-two-factor]
               TellTail.Server tenants adopt <slug> [--name <name>] [--data <folder>]
                                      [--metadata-database <database>] [--events-database <database>]

        The password is read from --password-file, the variable {PasswordVariable}, or standard input.
        --reset-two-factor also ends their two-factor sign-in, with its recovery codes.
        """;

    public static bool Matches(string[] args) => args is ["tenants", ..];

    /// <returns>0 on success, 1 when it was refused or failed, 2 for bad arguments.</returns>
    public static async Task<int> RunAsync(
        string[] args, IConfiguration configuration, string contentRoot, Func<string, string?> readSecret, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        if (!TryParse(args, out var command, out var problem))
        {
            await error.WriteLineAsync(problem);
            await error.WriteLineAsync(Usage);
            return 2;
        }

        var options = TenantOptions.From(configuration);
        var dataPath = configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.DataPath)}"] ?? new StorageOptions().DataPath;
        var storage = new TenantStorage(configuration, Path.GetFullPath(dataPath, contentRoot));
        var registry = new TenantRegistry(storage, TimeProvider.System);
        try
        {
            await registry.InitializeAsync(cancellationToken);
            if (!await (command.What switch
            {
                What.Adopt => AdoptAsync(command, options, storage, registry, output, error, cancellationToken),
                _ => SuperAdminAsync(command, registry, readSecret, output, error, cancellationToken),
            }))
            {
                return 1;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await error.WriteLineAsync(e.GetBaseException().Message);
            return 1;
        }

        if (!options.Enabled)
        {
            await output.WriteLineAsync("Tenants are off here: set Tenants:Enabled and Tenants:BaseDomain, then restart the server.");
        }

        return 0;
    }

    private static async Task<bool> SuperAdminAsync(
        Command command, TenantRegistry registry, Func<string, string?> readSecret, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var password = command.PasswordFile is { } file ? FirstLine(await File.ReadAllTextAsync(file, cancellationToken))
            : Environment.GetEnvironmentVariable(PasswordVariable) is { Length: > 0 } set ? set
            : readSecret($"Password for {command.Name}: ");
        if (TenantRegistry.CheckCredentials(command.Name, password) is { } invalid)
        {
            await error.WriteLineAsync(invalid);
            return false;
        }

        SuperAdmin? admin;
        var reset = false;
        if (command.What == What.AddSuperAdmin)
        {
            admin = await registry.AddSuperAdminAsync(command.Name, password!, cancellationToken);
            if (admin is null)
            {
                await error.WriteLineAsync($"There is a super-admin {command.Name} already (set-password gives them a new password).");
                return false;
            }
        }
        else
        {
            var id = (await registry.ListSuperAdminsAsync(cancellationToken)).FirstOrDefault(a => a.NormalizedName == SuperAdmin.Normalize(command.Name))?.Id;
            var (changed, external, twoFactorReset) = id is null
                ? (null, false, false)
                : await registry.SetPasswordAsync(id.Value, password!, cancellationToken, resetTwoFactor: command.ResetTwoFactor);
            if (external)
            {
                await error.WriteLineAsync($"{command.Name} signs in with single sign-on, and has no password here. For a password, add another super-admin.");
                return false;
            }

            admin = changed;
            if (admin is null)
            {
                await error.WriteLineAsync($"There is no super-admin {command.Name}.");
                return false;
            }

            // Together with the password, at once: an interrupted reset doesn't leave a new password behind a lost app.
            if (twoFactorReset)
            {
                await AuditAsync(registry, TenantAuditActions.SuperAdminTwoFactorReset, TenantConsole.TargetOf(admin), "Their recovery codes no longer work", cancellationToken);
                reset = true;
            }
        }

        await AuditAsync(
            registry, command.What == What.AddSuperAdmin ? TenantAuditActions.SuperAdminCreate : TenantAuditActions.SuperAdminPasswordReset, TenantConsole.TargetOf(admin), null,
            cancellationToken);
        await output.WriteLineAsync(command.What == What.AddSuperAdmin
            ? $"Added the super-admin {admin.UserName}."
            : $"{admin.UserName} has a new password; their sessions and access tokens ended."
                + (reset ? " Their two-factor sign-in was reset." : command.ResetTwoFactor ? " They had no two-factor sign-in." : ""));
        return true;

        static string FirstLine(string text) => text.Split('\n', 2)[0].TrimEnd('\r');
    }

    private static async Task<bool> AdoptAsync(
        Command command, TenantOptions options, TenantStorage storage, TenantRegistry registry, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!Tenant.IsValidSlug(command.Name) || (options.BaseDomain is { } domain && options.IsDefaultHost($"{command.Name}.{TenantOptions.NormalizeHost(domain)}")))
        {
            await error.WriteLineAsync($"'{command.Name}' can't be a tenant's name: use 1 to {Tenant.MaxSlugLength} of a-z, 0-9 and, not first or last, -.");
            return false;
        }

        if (Missing(command, storage) is { } missing)
        {
            await error.WriteLineAsync(missing);
            return false;
        }

        // One run at a time with this data folder. The system frees the file when the process ends, however it does: unlike the
        // time below, which also covers runs on other machines, it holds for one that was suspended.
        FileStream only;
        try
        {
            only = new FileStream(Path.Combine(storage.Root, "adopt.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            await error.WriteLineAsync($"Another tenants adopt is running on this server. {e.Message}");
            return false;
        }

        await using var held = only;

        // One that was cut off (a crash) is taken up where it stopped. Its entry stays until it is certain that nothing was moved:
        // without it nobody would find the data.
        var tenant = await registry.FindAsync(command.Name, cancellationToken);
        var moved = false;
        var begun = false;
        if (tenant is { State: TenantState.Adopting })
        {
            if (Until(tenant) is var until && until > TimeProvider.System.GetUtcNow())
            {
                await error.WriteLineAsync($"{tenant.Slug} is being adopted. If that was cut off, run this again after {until.ToLocalTime():t}.");
                return false;
            }

            if ((tenant.StorageProvider, tenant.MetadataProvider) != (storage.StorageProvider, storage.MetadataProvider))
            {
                await error.WriteLineAsync(
                    $"The adoption of {tenant.Slug} was begun with events in {tenant.StorageProvider} and metadata in {tenant.MetadataProvider}. "
                    + "Set Storage:Provider and Metadata:Provider (and their connection strings) as they were then, and run this again.");
                return false;
            }

            moved = Directory.Exists(storage.Of(tenant).DataPath);
            begun = await storage.AnyExistsAsync(storage.Of(tenant), cancellationToken);
        }
        else if (tenant is not null)
        {
            await error.WriteLineAsync($"There is a tenant {command.Name} already.");
            return false;
        }

        var folder = command.Data is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(command.Data));
        if (folder is not null && (moved ? RefuseAnother(folder) : await RefuseAsync(folder, storage, cancellationToken)) is { } refused)
        {
            await error.WriteLineAsync(refused);
            return false;
        }

        // From here on it is this run's, for as long as a run can take.
        var added = tenant is null;
        tenant = tenant is null
            ? await registry.AddAsync(command.Name, command.DisplayName ?? command.Name, cancellationToken, TenantState.Adopting)
            : await registry.SetStateAsync(tenant.Id, [TenantState.Adopting], TenantState.Adopting, cancellationToken, since: tenant.StateChangedAt);
        if (tenant is null)
        {
            await error.WriteLineAsync($"There is a tenant {command.Name} already, or it is being adopted.");
            return false;
        }

        if (command.DisplayName is { } name && name != tenant.Name)
        {
            await registry.RenameAsync(tenant.Id, name, CancellationToken.None);
            tenant.Name = name;
        }

        // From here it isn't interrupted: the stores are moved and the tenant is there, or everything is as it was.
        var stores = storage.Of(tenant);
        var sources = new List<string>();
        var undo = new Stack<(string What, Func<Task> Run)>();
        void OnFailure(string what, Action run) => undo.Push((what, () => Task.Run(run)));
        try
        {
            if (command.MetadataDatabase is { } metadata && await storage.AdoptPostgresAsync(metadata, tenant, CancellationToken.None) is { } undoMetadata)
            {
                sources.Add($"Postgres database {metadata}");
                undo.Push(($"the Postgres database {tenant.DatabaseName} (was {metadata})", undoMetadata));
            }

            if (command.EventsDatabase is { } events && await storage.AdoptClickHouseAsync(events, tenant, CancellationToken.None) is { } undoEvents)
            {
                sources.Add($"ClickHouse database {events}");
                undo.Push(($"the ClickHouse database {tenant.DatabaseName} (was {events})", undoEvents));
            }

            if (folder is not null && !moved)
            {
                MoveIn(folder, stores.DataPath);
                sources.Insert(0, folder);
                OnFailure($"the folder {stores.DataPath} (was {folder})", () =>
                {
                    File.Delete(Path.Combine(stores.DataPath, TenantStorage.OwnerFileName));
                    Directory.Move(stores.DataPath, folder);
                });
            }
            else if (!moved)
            {
                Directory.CreateDirectory(stores.DataPath);
                OnFailure($"the folder {stores.DataPath}", () => Directory.Delete(stores.DataPath, recursive: true));
            }

            TenantStorage.WriteOwner(stores);

            // Sign-ins to it as an install of its own end here (nothing else is encrypted with its keys), unless all is undone.
            var keys = Path.Combine(stores.DataPath, "keys");
            if (Directory.Exists(keys))
            {
                Directory.Move(keys, keys + OldKeysSuffix);
                OnFailure($"the folder {keys} (is {keys + OldKeysSuffix})", () => Directory.Move(keys + OldKeysSuffix, keys));
            }

            if (begun)
            {
                sources.Add("what an earlier run moved");
            }

            await storage.CheckAsync(stores, CancellationToken.None);
            await AuditAsync(registry, TenantAuditActions.TenantAdopt, TenantConsole.TargetOf(tenant), string.Join(", ", sources), CancellationToken.None);
            if (await registry.SetStateAsync(tenant.Id, [TenantState.Adopting], TenantState.Active, CancellationToken.None, since: tenant.StateChangedAt) is null)
            {
                throw new TenantStorageException("The entry of the tenant was changed meanwhile.");
            }
        }
        catch (Exception e)
        {
            var whose = await HeldAsync(registry, tenant);
            if (whose == Held.ByAnother)
            {
                // This one took so long that another run went on with it: what was moved is that one's now.
                await error.WriteLineAsync($"Another run of this command went on with the adoption of {tenant.Slug}. This one leaves everything to it.");
                return false;
            }

            if (whose != Held.Done)
            {
                await error.WriteLineAsync($"Not adopted: {e.GetBaseException().Message}");
                var undone = whose is Held.ByThis or Held.GivenUp;
                while (whose is Held.ByThis or Held.GivenUp && undo.TryPop(out var step))
                {
                    try
                    {
                        await step.Run();
                    }
                    catch (Exception failed)
                    {
                        undone = false;
                        await error.WriteLineAsync($"Couldn't put back {step.What}. {failed.GetBaseException().Message}");
                    }
                }

                // Not an entry that was there before: what its run moved may be where this one's settings don't look.
                var nothingLeft = undone && await NothingLeftAsync(storage, stores);
                if (nothingLeft && (added || whose == Held.GivenUp))
                {
                    await registry.RemoveAsync(tenant.Id, CancellationToken.None);
                    if (whose == Held.GivenUp)
                    {
                        await error.WriteLineAsync($"The adoption of {tenant.Slug} was given up in the console meanwhile. What this run moved is back where it was.");
                    }
                }
                else
                {
                    var kept = nothingLeft || await KeptAsync(registry, tenant, entryGone: whose == Held.GivenUp);
                    await error.WriteLineAsync(
                        $"Part of it is moved, or may be: to the folder {stores.DataPath} or the database {tenant.DatabaseName}. "
                        + (kept
                            ? $"Solve the problem, then run the same command again after {Until(tenant).ToLocalTime():t}: it goes on from there."
                            : $"The adoption was given up in the console meanwhile, and its entry can't be put back (there may be another tenant {tenant.Slug} now), so running this again doesn't go on from there: give them back their old names by hand, then adopt it again."));
                }

                return false;
            }

            if (sources.Count == 0)
            {
                sources.Add("what another run moved");
            }
        }

        if (Path.Combine(stores.DataPath, "keys" + OldKeysSuffix) is var old && Directory.Exists(old))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await output.WriteLineAsync($"Its old cookie keys, which nothing reads any more, couldn't be removed: delete {old}. {e.Message}");
            }
        }

        await output.WriteLineAsync(
            $"Now the tenant {tenant.Slug}, with its users, keys, dashboards and alerts: {string.Join(", ", sources)}. A running server starts it within seconds.");
        if (options.Limit(storage.Embedded) is { } limit && (await registry.ListAsync(CancellationToken.None)).Count is var count && count > limit)
        {
            await output.WriteLineAsync($"There are {count} tenants now, more than the {limit} this server allows (Tenants:MaxTenants, or what fits in its memory).");
        }

        return true;
    }

    private enum Held
    {
        /// <summary>The entry is still this run's: what it did can be undone.</summary>
        ByThis,

        /// <summary>The entry is gone, deleted in the console (another one may have the name): what this run did can be undone.</summary>
        GivenUp,

        /// <summary>Another run went on with the adoption.</summary>
        ByAnother,

        /// <summary>The tenant is active, or was and is disabled by now: the last step was done, and only its answer didn't get here.</summary>
        Done,

        /// <summary>The registry can't be read, so any of these.</summary>
        Unknown,
    }

    private static async Task<Held> HeldAsync(TenantRegistry registry, Tenant tenant)
    {
        try
        {
            return await registry.FindAsync(tenant.Slug, CancellationToken.None) is not { } entry || entry.Id != tenant.Id ? Held.GivenUp
                : entry.State != TenantState.Adopting ? Held.Done
                : entry.StateChangedAt == tenant.StateChangedAt ? Held.ByThis : Held.ByAnother;
        }
        catch (Exception)
        {
            return Held.Unknown;
        }
    }

    /// <summary>
    /// Makes sure that the registry says where what is moved went, also if the adoption was given up in the console meanwhile,
    /// while it had moved nothing. False when it doesn't: another tenant has its name by now, or the entry, which is gone
    /// (<paramref name="entryGone"/>), can't be written.
    /// </summary>
    private static async Task<bool> KeptAsync(TenantRegistry registry, Tenant tenant, bool entryGone)
    {
        try
        {
            return await registry.KeepAsync(tenant, CancellationToken.None);
        }
        catch (Exception)
        {
            // The registry can't be reached now. The entry was there when last seen, unless it is known to be gone.
            return !entryGone;
        }
    }

    /// <summary>When an adoption that isn't finished counts as cut off.</summary>
    private static DateTimeOffset Until(Tenant tenant) => tenant.StateChangedAt + TenantSupervisor.CreateTimeout;

    /// <summary>Whether no store has the tenant's name; false when that can't be told (a rename whose answer was lost may have been done).</summary>
    private static async Task<bool> NothingLeftAsync(TenantStorage storage, TenantStores stores)
    {
        try
        {
            return !await storage.AnyExistsAsync(stores, CancellationToken.None);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void MoveIn(string folder, string target)
    {
        try
        {
            Directory.Move(folder, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new TenantStorageException(
                $"{folder} can't be moved to {target}: {e.Message.TrimEnd('.')}. Both must be on the same disk (in containers, the same mount), and this user must be able to write to the folder it is in. "
                + $"{Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(target))!, IncomingFolderName)} is a good place for it.");
        }
    }

    /// <summary>Why <paramref name="folder"/> can't be the one an earlier run moved, or null.</summary>
    private static string? RefuseAnother(string folder) =>
        Directory.Exists(folder)
            ? $"An earlier run moved the data folder in already, and there is a folder {folder} too. Name the one that run was given; if it was made again since, move it away first."
            : null;

    /// <summary>What has to be given depends on where this server keeps tenants' data: null when it is all there and nothing more is.</summary>
    private static string? Missing(Command command, TenantStorage storage)
    {
        if (!storage.Embedded && string.IsNullOrWhiteSpace(storage.ClickHouse))
        {
            return "This server keeps events in ClickHouse, but Storage:ClickHouse:ConnectionString isn't set: run this with all of the server's settings.";
        }

        var postgres = storage.Postgres is not null;
        return (storage.Embedded || !postgres, command.Data) switch
        {
            (true, null) => "Say where its data folder is: --data <folder>.",
            (false, not null) => "--data: this server keeps events in ClickHouse and metadata in Postgres, so nothing of a data folder would be used.",
            _ => (postgres, command.MetadataDatabase, storage.Embedded, command.EventsDatabase) switch
            {
                (true, null, _, _) => "This server keeps metadata in Postgres: name the database of the other install there with --metadata-database.",
                (false, not null, _, _) => "--metadata-database: this server keeps metadata in SQLite, and moving metadata between them isn't part of this (see migrate metadata).",
                (_, _, false, null) => "This server keeps events in ClickHouse: name the database of the other install there with --events-database.",
                (_, _, true, not null) => "--events-database: this server keeps events in the embedded store, and can't take them over from ClickHouse.",
                _ => null,
            },
        };
    }

    /// <summary>Why the folder can't be moved in, or null.</summary>
    private static async Task<string?> RefuseAsync(string folder, TenantStorage storage, CancellationToken cancellationToken)
    {
        var own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storage.DataPath));
        var incoming = Path.Combine(own, IncomingFolderName);
        if (!Directory.Exists(folder))
        {
            return $"There is no folder {folder}.";
        }

        if (Within(own, folder) || (Within(folder, own) && !(Within(folder, incoming) && !Within(incoming, folder))))
        {
            return $"{folder} is this server's own data folder, or one around or in it. The install to adopt must be another one (put it in {incoming}, if you like).";
        }

        if (TenantStorage.OwnerOfFolder(folder) is not null)
        {
            return $"{folder} is a tenant's folder.";
        }

        // Only a registry, with no tenant in it, is what is left of trying tenants out, or just of adding a super-admin.
        var tenants = Path.Combine(folder, TenantStorage.FolderName);
        if (Directory.Exists(tenants) && (Directory.EnumerateDirectories(tenants).Any() || await TenantRegistry.CountInAsync(tenants, cancellationToken) > 0))
        {
            return $"The install in {folder} has tenants of its own.";
        }

        if (storage.Postgres is null && !File.Exists(Path.Combine(folder, SqliteMetadataDbContext.FileName)))
        {
            return $"{folder} isn't a TellTail data folder: it has no {SqliteMetadataDbContext.FileName}.";
        }

        if (File.Exists(Path.Combine(folder, EventMigrationState.FileName)))
        {
            return $"{folder} is (or was) being moved to ClickHouse ({EventMigrationState.FileName}): which of the two stores its events are in isn't clear. "
                + "Finish the move and delete that file, or adopt its ClickHouse database.";
        }

        if (storage.Embedded)
        {
            if (!File.Exists(Path.Combine(folder, DuckDbEventStore.FileName)))
            {
                return $"{folder} has no event store ({DuckDbEventStore.FileName}).";
            }

            try
            {
                using var store = DuckDbEventStore.Open(folder);
                if (store.ArchivedTotals.Segments > 0)
                {
                    return $"{store.ArchivedTotals.Segments} of its segments are in object storage (Storage:Archive), where a tenant has a prefix of its own. "
                        + "Moving them isn't supported.";
                }
            }
            catch (DataFolderInUseException)
            {
                return $"{folder} is in use: stop its server first.";
            }
        }

        if (storage.Postgres is null && InUse(Path.Combine(folder, SqliteMetadataDbContext.FileName)))
        {
            return $"{folder} is in use: stop its server first.";
        }

        // So the SQLite files can be moved (Windows).
        SqliteConnection.ClearAllPools();
        return null;
    }

    /// <summary>
    /// Whether something has the SQLite database open: every connection to one with a write-ahead log holds a lock that this
    /// one, to be the only one, can't share. On Windows the folder couldn't be moved then; on Linux it could, with the server
    /// still writing to it.
    /// </summary>
    internal static bool InUse(string database)
    {
        using var connection = OpenExclusive(database);
        return connection is null;
    }

    /// <summary>
    /// A connection to the SQLite database that is the only one until it is closed (unpooled): in exclusive locking mode it
    /// never lets go of the lock its first write takes, so nothing else writes meanwhile. Null when something has it open.
    /// </summary>
    internal static SqliteConnection? OpenExclusive(string database)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = 2;

            // One by one: of several at once, only the first one with a result is sure to run.
            foreach (var sql in new[] { "PRAGMA locking_mode = EXCLUSIVE", "BEGIN IMMEDIATE", "ROLLBACK" })
            {
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            return connection;
        }
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6) // BUSY, LOCKED
        {
            connection.Dispose();
            return null;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static bool Within(string path, string folder)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return path.Equals(folder, comparison) || path.StartsWith(folder + Path.DirectorySeparatorChar, comparison);
    }

    internal static Task AuditAsync(
        TenantRegistry registry, string action, AuditTarget target, string? details, CancellationToken cancellationToken, AuditOutcome outcome = AuditOutcome.Success) =>
        registry.AppendAsync(
            new AuditEntry
            {
                Timestamp = TimeProvider.System.GetUtcNow(),
                ActorType = AuditActorType.System,
                ActorName = "server command",
                Action = action,
                TargetType = target.Type,
                TargetId = target.Id,
                TargetName = target.Name,
                Outcome = outcome,
                Details = details,
            },
            cancellationToken);

    /// <summary>Asks at the terminal without showing what is typed; a line of standard input when that isn't one.</summary>
    internal static string? ReadSecret(string prompt)
    {
        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine();
        }

        Console.Error.Write(prompt);
        var typed = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                typed.Length = Math.Max(0, typed.Length - 1);
            }
            else if (key.KeyChar != '\0')
            {
                typed.Append(key.KeyChar);
            }
        }

        Console.Error.WriteLine();
        return typed.ToString();
    }

    private static bool TryParse(string[] args, out Command command, out string problem)
    {
        command = new(What.Adopt, "");
        problem = "";
        IEnumerable<string> rest;
        switch (args)
        {
            case ["tenants", "super-admin", "add", var name, .. var more] when !name.StartsWith('-'):
                command = new(What.AddSuperAdmin, name);
                rest = more;
                break;
            case ["tenants", "super-admin", "set-password", var name, .. var more] when !name.StartsWith('-'):
                command = new(What.SetPassword, name);
                rest = more;
                break;
            case ["tenants", "adopt", var slug, .. var more] when !slug.StartsWith('-'):
                command = new(What.Adopt, slug);
                rest = more;
                break;
            default:
                problem = "Say what to do: tenants super-admin add, tenants super-admin set-password, or tenants adopt.";
                return false;
        }

        var arguments = rest.ToList();
        for (var i = 0; i < arguments.Count; i++)
        {
            // --name value or --name=value.
            var equals = arguments[i].IndexOf('=', StringComparison.Ordinal);
            var option = equals < 0 ? arguments[i] : arguments[i][..equals];
            if (option == "--reset-two-factor" && equals < 0 && command.What == What.SetPassword)
            {
                command = command with { ResetTwoFactor = true };
                continue;
            }

            var value = equals >= 0 ? arguments[i][(equals + 1)..] : i + 1 < arguments.Count ? arguments[i + 1] : null;
            i += equals >= 0 ? 0 : 1;

            // Settings given on the command line (--Storage:DataPath=…) are read by the configuration.
            if (option.StartsWith("--", StringComparison.Ordinal) && option.Contains(':', StringComparison.Ordinal))
            {
                continue;
            }

            var adopt = command.What == What.Adopt;
            var next = (option, adopt) switch
            {
                (_, _) when value is null => null,
                ("--password-file", false) => command with { PasswordFile = value },
                ("--name", true) => command with { DisplayName = value },
                ("--data", true) => command with { Data = value },
                ("--metadata-database", true) => command with { MetadataDatabase = value },
                ("--events-database", true) => command with { EventsDatabase = value },
                _ => null,
            };
            if (next is null)
            {
                problem = string.Create(CultureInfo.InvariantCulture, $"Unknown argument, or one without its value: {option}");
                return false;
            }

            command = next;
        }

        if (command.DisplayName is { } display && (string.IsNullOrWhiteSpace(display) || display.Trim().Length > Tenant.MaxNameLength))
        {
            problem = $"--name: use 1 to {Tenant.MaxNameLength} characters.";
            return false;
        }

        command = command with { DisplayName = command.DisplayName?.Trim() };
        return true;
    }

    private enum What
    {
        AddSuperAdmin,
        SetPassword,
        Adopt,
    }

    private sealed record Command(What What, string Name)
    {
        public string? PasswordFile { get; init; }

        public bool ResetTwoFactor { get; init; }

        public string? DisplayName { get; init; }

        public string? Data { get; init; }

        public string? MetadataDatabase { get; init; }

        public string? EventsDatabase { get; init; }
    }
}
