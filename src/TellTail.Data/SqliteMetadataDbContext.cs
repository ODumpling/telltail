using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TellTail.Data;

/// <summary>SQLite metadata store at <c>&lt;data&gt;/telltail.db</c>; migrations in <c>Migrations/Sqlite</c>.</summary>
public sealed class SqliteMetadataDbContext(DbContextOptions<SqliteMetadataDbContext> options) : MetadataDbContext(options)
{
    public const string FileName = "telltail.db";

    public static string ConnectionString(string dataPath) =>
        new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataPath, FileName) }.ToString();
}

/// <summary>Lets <c>dotnet ef migrations add</c> build the SQLite context without the server.</summary>
internal sealed class SqliteMetadataDbContextFactory : IDesignTimeDbContextFactory<SqliteMetadataDbContext>
{
    public SqliteMetadataDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(SqliteMetadataDbContext.ConnectionString(".")).Options);
}
