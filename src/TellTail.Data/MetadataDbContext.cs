using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using TellTail.Data.ApiKeys;
using TellTail.Data.Retention;
using TellTail.Data.Users;

namespace TellTail.Data;

/// <summary>
/// Metadata store (users, API keys, later signals, alerts, ...). Provider-neutral model;
/// each database provider has a derived context that owns its own migration set.
/// Users and roles are the standard ASP.NET Core Identity tables; the roles in <see cref="Role.All"/> are seeded.
/// </summary>
public abstract class MetadataDbContext(DbContextOptions options) : IdentityDbContext<TellTailUser>(options)
{
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<RetentionSettings> RetentionSettings => Set<RetentionSettings>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var retention = modelBuilder.Entity<RetentionSettings>();
        retention.Property(r => r.Id).ValueGeneratedNever();
        retention.HasData(new RetentionSettings());

        modelBuilder.Entity<IdentityRole>().HasData(Role.All.Select(role => new IdentityRole(role)
        {
            Id = Role.Id(role),
            NormalizedName = role.ToUpperInvariant(),
            ConcurrencyStamp = Role.Id(role),
        }));

        var apiKey = modelBuilder.Entity<ApiKey>();
        apiKey.Property(k => k.Title).HasMaxLength(ApiKey.MaxTitleLength);
        apiKey.Property(k => k.TokenHash).HasMaxLength(64);
        apiKey.HasIndex(k => k.TokenHash).IsUnique();
        apiKey.Property(k => k.TokenPrefix).HasMaxLength(16);
        apiKey.Property(k => k.MinimumLevel).HasMaxLength(16);
        apiKey.Property(k => k.AppliedProperties)
            .HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, (JsonSerializerOptions?)null) ?? new(),
                new ValueComparer<Dictionary<string, string>>(
                    (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                    v => v.Aggregate(0, (hash, kv) => HashCode.Combine(hash, kv.Key, kv.Value)),
                    v => new Dictionary<string, string>(v)));
    }
}
