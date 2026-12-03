using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TellTail.Core.Storage;
using TellTail.Data;
using TellTail.Migration;

namespace TellTail.Server;

/// <summary>
/// <c>telltail migrate metadata --to postgres [--connection &lt;cs&gt;] [--overwrite]</c>: copies the SQLite metadata store
/// (<c>&lt;Storage:DataPath&gt;/telltail.db</c>) into PostgreSQL. The connection string may come from
/// <c>Metadata:ConnectionString</c> (e.g. an environment variable) instead of the command line; it is never printed.
/// </summary>
public static class MigrateCommand
{
    public const string Usage = "Usage: telltail migrate metadata --to postgres [--connection <connection string>] [--overwrite]";

    public static bool Matches(string[] args) => args is ["migrate", ..];

    /// <returns>0 on success, 1 if the copy failed or was refused, 2 for bad arguments.</returns>
    public static async Task<int> RunAsync(
        string[] args, IConfiguration configuration, string contentRoot, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (!TryParse(args, out var connection, out var overwrite, out var problem))
        {
            await error.WriteLineAsync(problem);
            await error.WriteLineAsync(Usage);
            return 2;
        }

        connection ??= configuration[$"{MetadataOptions.SectionName}:{nameof(MetadataOptions.ConnectionString)}"];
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

        var dataPath = Path.GetFullPath(configuration[$"{StorageOptions.SectionName}:{nameof(StorageOptions.DataPath)}"] ?? new StorageOptions().DataPath, contentRoot);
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

    private static bool TryParse(string[] args, out string? connection, out bool overwrite, out string problem)
    {
        connection = null;
        overwrite = false;
        problem = "";
        if (args is not ["migrate", "metadata", .. var rest])
        {
            // Don't echo arguments: one may be a connection string.
            problem = args is ["migrate", _, ..] ? "Only 'migrate metadata' is supported." : "What to migrate is missing.";
            return false;
        }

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
                case "--overwrite":
                    overwrite = true;
                    break;
                case ['-', '-', ..] when rest[i].Contains('=', StringComparison.Ordinal):
                    // A configuration override (e.g. --Storage:DataPath=/data); the host's configuration has it.
                    break;
                default:
                    problem = "Unknown or incomplete option.";
                    return false;
            }
        }

        if (!string.Equals(to, "postgres", StringComparison.OrdinalIgnoreCase))
        {
            problem = to is null ? "--to is missing." : "Only --to postgres is supported.";
            return false;
        }

        return true;
    }
}
