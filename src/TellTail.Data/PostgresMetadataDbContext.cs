using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace TellTail.Data;

/// <summary>PostgreSQL metadata store (<c>Metadata:Provider=Postgres</c>); migrations in <c>Migrations/Postgres</c>.</summary>
public sealed class PostgresMetadataDbContext(DbContextOptions<PostgresMetadataDbContext> options) : MetadataDbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);

        // timestamptz only takes UTC values; normalize every DateTimeOffset (also query parameters, e.g. an audit
        // range with a +10:00 offset) instead of failing on a non-zero offset.
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcConverter>();
    }

    private sealed class UtcConverter() : ValueConverter<DateTimeOffset, DateTimeOffset>(v => v.ToUniversalTime(), v => v);
}

/// <summary>Lets <c>dotnet ef migrations add</c> build the Postgres context without the server (no connection is made).</summary>
internal sealed class PostgresMetadataDbContextFactory : IDesignTimeDbContextFactory<PostgresMetadataDbContext>
{
    public PostgresMetadataDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PostgresMetadataDbContext>().UseNpgsql("Host=localhost;Database=telltail").Options);
}
