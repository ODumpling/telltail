using ClickHouse.Driver.ADO;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TellTail.Core.Storage;
using TellTail.Data;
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
/// <see cref="RunEventsAsync"/>.
/// </summary>
public static class MigrateCommand
{
    public const string Usage =
        """
        Usage: telltail migrate metadata --to postgres [--connection <connection string>] [--overwrite]
               telltail migrate events --to clickhouse [--connection <connection string>] [--cutover] [--unknown-frames placeholder]
        """;

    public static bool Matches(string[] args) => args is ["migrate", ..];

    /// <returns>0 on success, 1 if the copy failed or was refused, 2 for bad arguments.</returns>
    public static async Task<int> RunAsync(
        string[] args, IConfiguration configuration, string contentRoot, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!TryParse(args, out var what, out var connection, out var flag, out var unknownFrames, out var problem))
        {
            await error.WriteLineAsync(problem);
            await error.WriteLineAsync(Usage);
            return 2;
        }

        var dataPath = Path.GetFullPath(configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.DataPath)}"] ?? new StorageOptions().DataPath, contentRoot);
        return what == "events"
            ? await RunEventsAsync(
                dataPath, connection ?? configuration[$"{ClickHouseOptions.SectionName}:{nameof(ClickHouseOptions.ConnectionString)}"], flag, unknownFrames, output, error,
                cancellationToken)
            : await RunMetadataAsync(dataPath, connection ?? configuration[$"{MetadataOptions.SectionName}:{nameof(MetadataOptions.ConnectionString)}"], flag, output, error, cancellationToken);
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
    /// </summary>
    private static async Task<int> RunEventsAsync(
        string dataPath, string? connection, bool cutover, UnknownFrameNames unknownFrames, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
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
                store = DuckDbEventStore.Open(dataPath);
            }
            catch (Exception e) when (e is DuckDBException or DataFolderInUseException)
            {
                await error.WriteLineAsync("Can't open the embedded store; stop the server before --cutover.");
                return 1;
            }

            IReadOnlyList<DayCount> days;
            using (store)
            {
                // How far the retention of the server a snapshot restored here came from may have deleted events stays in
                // this store until the server takes it into its metadata (a rollup pass, or a cutover it runs): copied
                // without it, ClickHouse would build late events into the rollups' buckets of the events it deleted.
                if ((await store.ListRestoredRetentionAsync(cancellationToken)).Count > 0 && (await store.ListRollupsAsync(cancellationToken)).Count > 0)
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

            await output.WriteLineAsync(
                $"Verified and switched: the server uses ClickHouse from its next start (unless Storage:Provider says otherwise). "
                + $"The embedded data ({DuckDbEventStore.FileName}, segments/) is kept as it was and no longer read or written; delete it when no longer needed.");
            return 0;
        }
        catch (VerificationFailedException e)
        {
            await WriteDaysAsync(error, e.Days);
            await error.WriteLineAsync($"{e.Summary} {e.Recovery}");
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

    private static bool TryParse(
        string[] args, out string what, out string? connection, out bool flag, out UnknownFrameNames unknownFrames, out string problem)
    {
        what = "";
        connection = null;
        flag = false;
        unknownFrames = UnknownFrameNames.Fail;
        problem = "";
        if (args is not ["migrate", "metadata" or "events", .. var rest])
        {
            // Don't echo arguments: one may be a connection string.
            problem = args is ["migrate", _, ..] ? "Only 'migrate metadata' and 'migrate events' are supported." : "What to migrate is missing.";
            return false;
        }

        what = args[1];
        var (target, flagName) = what == "events" ? ("clickhouse", "--cutover") : ("postgres", "--overwrite");
        string? to = null;
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--to" when i + 1 < rest.Length:
                    to = rest[++i];
                    break;
                case "--connection" when i + 1 < rest.Length:
                    connection = rest[++i];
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

        return true;
    }

    /// <summary>Reports on the calling thread (<see cref="Progress{T}"/> posts to the thread pool, out of order).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
