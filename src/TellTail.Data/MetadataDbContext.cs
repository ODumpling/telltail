using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using TellTail.Data.Alerts;
using TellTail.Data.ApiKeys;
using TellTail.Data.Audit;
using TellTail.Data.Dashboards;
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

    public DbSet<AlertRule> AlertRules => Set<AlertRule>();

    public DbSet<AlertHistoryEntry> AlertHistory => Set<AlertHistoryEntry>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    public DbSet<Dashboard> Dashboards => Set<Dashboard>();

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

        var rule = modelBuilder.Entity<AlertRule>();
        rule.Property(r => r.Title).HasMaxLength(AlertRule.MaxTitleLength);
        rule.Property(r => r.WebhookUrl).HasMaxLength(AlertRule.MaxUrlLength);
        rule.Property(r => r.WebhookSecret).HasMaxLength(AlertRule.MaxSecretLength);
        rule.Property(r => r.Operator).HasConversion<string>().HasMaxLength(32);
        rule.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);

        var history = modelBuilder.Entity<AlertHistoryEntry>();
        history.Property(h => h.Kind).HasConversion<string>().HasMaxLength(16);
        history.Property(h => h.Delivery).HasConversion<string>().HasMaxLength(16);
        history.HasIndex(h => new { h.RuleId, h.Id });
        history.HasOne<AlertRule>().WithMany().HasForeignKey(h => h.RuleId).OnDelete(DeleteBehavior.Cascade);

        var dashboard = modelBuilder.Entity<Dashboard>();
        dashboard.Property(d => d.Title).HasMaxLength(Dashboard.MaxTitleLength);
        dashboard.Property(d => d.TimeRange).HasMaxLength(16);
        dashboard.Property(d => d.RefreshInterval).HasMaxLength(16);
        dashboard.OwnsMany(d => d.Panels, panel =>
        {
            panel.ToJson();
            panel.Property(p => p.Visualization).HasConversion<string>();
        });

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
        audit.HasIndex(e => e.Action);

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
