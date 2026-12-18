using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TellTail.Data.Audit;
using TellTail.Data.Errors;
using TellTail.Data.Reports;
using TellTail.Data.Users;

namespace TellTail.Data;

/// <summary>SQLite metadata store at <c>&lt;data&gt;/telltail.db</c>; migrations in <c>Migrations/Sqlite</c>.</summary>
public sealed class SqliteMetadataDbContext(DbContextOptions<SqliteMetadataDbContext> options) : MetadataDbContext(options)
{
    public const string FileName = "telltail.db";

    public static string ConnectionString(string dataPath) =>
        new SqliteConnectionStringBuilder { DataSource = Path.Combine(dataPath, FileName) }.ToString();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // SQLite can't compare or order DateTimeOffset text; audit times are filtered by range, so store them as integers
        // (always UTC, so they sort correctly).
        modelBuilder.Entity<AuditEntry>().Property(e => e.Timestamp).HasConversion(new DateTimeOffsetToBinaryConverter());

        // Expired SAML messages are deleted by time.
        modelBuilder.Entity<UsedSamlMessage>().Property(m => m.ExpiresAt).HasConversion(new DateTimeOffsetToBinaryConverter());

        // Error groups are found by when their row was made or their status last changed (new-or-regressed alert rules,
        // and each node's refresh of resolved groups).
        var errorGroup = modelBuilder.Entity<ErrorGroup>();
        errorGroup.Property(g => g.CreatedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        errorGroup.Property(g => g.StatusChangedAt).HasConversion(new DateTimeOffsetToBinaryConverter());

        // The report scheduler claims a slot by comparing it with the last one, and finds runs left behind by their start.
        var report = modelBuilder.Entity<Report>();
        report.Property(r => r.LastSlot).HasConversion(new DateTimeOffsetToBinaryConverter());
        report.Property(r => r.RunningSince).HasConversion(new DateTimeOffsetToBinaryConverter());
        report.Property(r => r.SendingSince).HasConversion(new DateTimeOffsetToBinaryConverter());
    }
}

/// <summary>Lets <c>dotnet ef migrations add</c> build the SQLite context without the server.</summary>
internal sealed class SqliteMetadataDbContextFactory : IDesignTimeDbContextFactory<SqliteMetadataDbContext>
{
    public SqliteMetadataDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteMetadataDbContext>().UseSqlite(SqliteMetadataDbContext.ConnectionString(".")).Options);
}
