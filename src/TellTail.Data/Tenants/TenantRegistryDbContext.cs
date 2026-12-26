using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TellTail.Data.Audit;

namespace TellTail.Data.Tenants;

/// <summary>
/// The tenant registry: which tenants there are, the super-admins who manage them, and what they did. A store of its own,
/// beside the default tenant's metadata, so nothing a tenant's Admin can change (a user, a restored backup) reaches it.
/// </summary>
public abstract class TenantRegistryDbContext(DbContextOptions options) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<SuperAdmin> SuperAdmins => Set<SuperAdmin>();

    public DbSet<SuperAdminToken> Tokens => Set<SuperAdminToken>();

    public DbSet<SuperAdminRecoveryCode> RecoveryCodes => Set<SuperAdminRecoveryCode>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    /// <summary>The super-admins' console's Data Protection keys, which every node shares; no tenant's.</summary>
    public DbSet<ConsoleProtectionKey> ConsoleKeys => Set<ConsoleProtectionKey>();

    /// <summary>The SAML messages the console's single sign-on has used, so none is used twice; no tenant's.</summary>
    public DbSet<ConsoleSamlMessage> ConsoleSamlMessages => Set<ConsoleSamlMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var tenant = modelBuilder.Entity<Tenant>();
        tenant.Property(t => t.Slug).HasMaxLength(Tenant.MaxSlugLength);
        tenant.HasIndex(t => t.Slug).IsUnique();
        tenant.Property(t => t.Name).HasMaxLength(Tenant.MaxNameLength);
        tenant.Property(t => t.State).HasConversion<string>().HasMaxLength(16);
        tenant.Property(t => t.StorageName).HasMaxLength(Tenant.MaxStorageNameLength);
        tenant.HasIndex(t => t.StorageName).IsUnique();
        tenant.Property(t => t.StorageProvider).HasMaxLength(16);
        tenant.Property(t => t.MetadataProvider).HasMaxLength(16);
        tenant.Ignore(t => t.DatabaseName);

        var admin = modelBuilder.Entity<SuperAdmin>();
        admin.Property(a => a.UserName).HasMaxLength(SuperAdmin.MaxNameLength);
        admin.Property(a => a.NormalizedName).HasMaxLength(SuperAdmin.MaxNameLength);
        admin.HasIndex(a => a.NormalizedName).IsUnique();
        admin.Property(a => a.PasswordHash).HasMaxLength(256);
        admin.Ignore(a => a.External);
        admin.Property(a => a.ExternalIssuer).HasMaxLength(SuperAdmin.MaxExternalLength);
        admin.Property(a => a.ExternalSubject).HasMaxLength(SuperAdmin.MaxExternalLength);
        admin.HasIndex(a => new { a.ExternalIssuer, a.ExternalSubject }).IsUnique();
        admin.Ignore(a => a.TwoFactor);
        admin.Property(a => a.TwoFactorSecret).HasMaxLength(SuperAdmin.MaxTwoFactorSecretLength);

        var recovery = modelBuilder.Entity<SuperAdminRecoveryCode>();
        recovery.HasOne<SuperAdmin>().WithMany().HasForeignKey(c => c.SuperAdminId).OnDelete(DeleteBehavior.Cascade);
        recovery.Property(c => c.CodeHash).HasMaxLength(64);
        recovery.HasIndex(c => new { c.SuperAdminId, c.CodeHash }).IsUnique();

        var token = modelBuilder.Entity<SuperAdminToken>();
        token.HasOne(t => t.SuperAdmin).WithMany().HasForeignKey(t => t.SuperAdminId).OnDelete(DeleteBehavior.Cascade);
        token.Property(t => t.Kind).HasConversion<string>().HasMaxLength(16);
        token.Property(t => t.Name).HasMaxLength(SuperAdminToken.MaxNameLength);
        token.Property(t => t.TokenHash).HasMaxLength(64);
        token.HasIndex(t => t.TokenHash).IsUnique();
        token.Property(t => t.TokenPrefix).HasMaxLength(16);

        var audit = modelBuilder.Entity<AuditEntry>();
        audit.Property(e => e.ActorType).HasConversion<string>().HasMaxLength(16);
        audit.Property(e => e.ActorId).HasMaxLength(AuditEntry.MaxNameLength);
        audit.Property(e => e.ActorName).HasMaxLength(AuditEntry.MaxNameLength);
        audit.Property(e => e.Action).HasMaxLength(AuditEntry.MaxActionLength);
        audit.Property(e => e.TargetType).HasMaxLength(32);
        audit.Property(e => e.TargetId).HasMaxLength(AuditEntry.MaxNameLength);
        audit.Property(e => e.TargetName).HasMaxLength(AuditEntry.MaxNameLength);
        audit.Property(e => e.Outcome).HasConversion<string>().HasMaxLength(16);
        audit.Property(e => e.Details).HasMaxLength(AuditEntry.MaxDetailsLength);
        audit.Property(e => e.IpAddress).HasMaxLength(AuditEntry.MaxIpLength);
        audit.Property(e => e.UserAgent).HasMaxLength(AuditEntry.MaxUserAgentLength);
        audit.HasIndex(e => e.Timestamp);

        var key = modelBuilder.Entity<ConsoleProtectionKey>();
        key.Property(k => k.FriendlyName).HasMaxLength(ConsoleProtectionKey.MaxNameLength);

        var saml = modelBuilder.Entity<ConsoleSamlMessage>();
        saml.Property(m => m.Id).HasMaxLength(ConsoleSamlMessage.IdLength);
        saml.HasIndex(m => m.ExpiresAt);
    }
}

/// <summary>The registry at <c>&lt;data&gt;/tenants/registry.db</c>; migrations in <c>Migrations/SqliteTenants</c>.</summary>
public sealed class SqliteTenantRegistryDbContext(DbContextOptions<SqliteTenantRegistryDbContext> options) : TenantRegistryDbContext(options)
{
    public const string FileName = "registry.db";

    public static DbContextOptions<SqliteTenantRegistryDbContext> OptionsFor(string folder) =>
        new DbContextOptionsBuilder<SqliteTenantRegistryDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, FileName) }.ToString())
            .Options;

    // SQLite can't compare DateTimeOffset text.
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();

    private sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
}

/// <summary>
/// The registry in the schema <see cref="Schema"/> of the default tenant's Postgres database, with a migrations history of its
/// own there; migrations in <c>Migrations/PostgresTenants</c>.
/// </summary>
public sealed class PostgresTenantRegistryDbContext(DbContextOptions<PostgresTenantRegistryDbContext> options) : TenantRegistryDbContext(options)
{
    public const string Schema = "telltail_tenants";

    public static DbContextOptions<PostgresTenantRegistryDbContext> OptionsFor(string connectionString) =>
        new DbContextOptionsBuilder<PostgresTenantRegistryDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", Schema))
            .Options;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        base.OnModelCreating(modelBuilder);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcConverter>();

    private sealed class UtcConverter() : ValueConverter<DateTimeOffset, DateTimeOffset>(v => v.ToUniversalTime(), v => v);
}

/// <summary>Lets <c>dotnet ef migrations add</c> build the SQLite registry without the server.</summary>
internal sealed class SqliteTenantRegistryDbContextFactory : IDesignTimeDbContextFactory<SqliteTenantRegistryDbContext>
{
    public SqliteTenantRegistryDbContext CreateDbContext(string[] args) => new(SqliteTenantRegistryDbContext.OptionsFor("."));
}

/// <summary>Lets <c>dotnet ef migrations add</c> build the Postgres registry without the server (no connection is made).</summary>
internal sealed class PostgresTenantRegistryDbContextFactory : IDesignTimeDbContextFactory<PostgresTenantRegistryDbContext>
{
    public PostgresTenantRegistryDbContext CreateDbContext(string[] args) =>
        new(PostgresTenantRegistryDbContext.OptionsFor("Host=localhost;Database=telltail"));
}
