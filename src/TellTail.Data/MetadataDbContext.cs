using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TellTail.Core.Access;
using TellTail.Core.Filters;
using TellTail.Core.Pipelines;
using TellTail.Core.Redaction;
using TellTail.Data.Access;
using TellTail.Data.Alerts;
using TellTail.Data.ApiKeys;
using TellTail.Data.Assistant;
using TellTail.Data.Audit;
using TellTail.Data.Computed;
using TellTail.Data.Dashboards;
using TellTail.Data.Errors;
using TellTail.Data.Forwarding;
using TellTail.Data.HttpChecks;
using TellTail.Data.IngestFilters;
using TellTail.Data.Inputs;
using TellTail.Data.LookupTables;
using TellTail.Data.Pins;
using TellTail.Data.Pipelines;
using TellTail.Data.Plugins;
using TellTail.Data.QueryHistory;
using TellTail.Data.Redaction;
using TellTail.Data.Reports;
using TellTail.Data.Retention;
using TellTail.Data.Rollups;
using TellTail.Data.Signals;
using TellTail.Data.Users;
using TellTail.Data.Workspaces;

namespace TellTail.Data;

/// <summary>
/// Metadata store (users, API keys, signals, alerts, ...). Provider-neutral model;
/// each database provider has a derived context that owns its own migration set.
/// Users and roles are the standard ASP.NET Core Identity tables; the roles in <see cref="Role.All"/> are seeded.
/// </summary>
public abstract class MetadataDbContext(DbContextOptions options) : IdentityDbContext<TellTailUser>(options), IDataProtectionKeyContext
{
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<AccessPolicy> AccessPolicies => Set<AccessPolicy>();

    public DbSet<RetentionSettings> RetentionSettings => Set<RetentionSettings>();

    public DbSet<RedactionSettings> RedactionSettings => Set<RedactionSettings>();

    public DbSet<IngestFilterSettings> IngestFilterSettings => Set<IngestFilterSettings>();

    public DbSet<PipelineSettings> PipelineSettings => Set<PipelineSettings>();

    public DbSet<AssistantSettings> AssistantSettings => Set<AssistantSettings>();

    public DbSet<LookupTable> LookupTables => Set<LookupTable>();

    public DbSet<ForwardingOutput> ForwardingOutputs => Set<ForwardingOutput>();

    public DbSet<HttpCheck> HttpChecks => Set<HttpCheck>();

    public DbSet<PluginInstance> PluginInstances => Set<PluginInstance>();

    public DbSet<AlertRule> AlertRules => Set<AlertRule>();

    public DbSet<NotificationChannel> NotificationChannels => Set<NotificationChannel>();

    public DbSet<AlertHistoryEntry> AlertHistory => Set<AlertHistoryEntry>();

    public DbSet<AlertGroupState> AlertGroups => Set<AlertGroupState>();

    public DbSet<AlertBaseline> AlertBaselines => Set<AlertBaseline>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    public DbSet<Dashboard> Dashboards => Set<Dashboard>();

    public DbSet<Report> Reports => Set<Report>();

    public DbSet<Signal> Signals => Set<Signal>();

    public DbSet<PinnedEvent> PinnedEvents => Set<PinnedEvent>();

    public DbSet<ErrorGroup> ErrorGroups => Set<ErrorGroup>();

    public DbSet<ComputedField> ComputedFields => Set<ComputedField>();

    public DbSet<RollupDefinition> Rollups => Set<RollupDefinition>();

    public DbSet<RollupLateHour> RollupLateHours => Set<RollupLateHour>();

    public DbSet<QueryHistoryEntry> QueryHistory => Set<QueryHistoryEntry>();

    public DbSet<Workspace> Workspaces => Set<Workspace>();

    public DbSet<WorkspaceDefault> WorkspaceDefaults => Set<WorkspaceDefault>();

    public DbSet<UserAccessToken> UserAccessTokens => Set<UserAccessToken>();

    /// <summary>The object storage inputs the leader has started reading (never backed up).</summary>
    public DbSet<S3InputState> S3Inputs => Set<S3InputState>();

    /// <summary>The objects those inputs have read, or are part-way through (never backed up).</summary>
    public DbSet<S3InputObject> S3InputObjects => Set<S3InputObject>();

    /// <summary>SAML assertions and sign-in requests already used, until they expire (replay protection).</summary>
    public DbSet<UsedSamlMessage> UsedSamlMessages => Set<UsedSamlMessage>();

    /// <summary>Cookie/CSRF signing keys shared by all nodes in scaled mode (one node keeps them in the data folder).</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        var user = modelBuilder.Entity<TellTailUser>();
        user.Property(u => u.Groups).HasConversion(StringListConverter, StringListComparer).HasDefaultValue(new List<string>());
        user.Property(u => u.GroupsProvider).HasMaxLength(32);

        var retention = modelBuilder.Entity<RetentionSettings>();
        retention.Property(r => r.Id).ValueGeneratedNever();
        retention.Property(r => r.EventRules).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<List<EventRetentionRule>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<List<EventRetentionRule>>(
                (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, rule) => HashCode.Combine(hash, rule)), v => new List<EventRetentionRule>(v)))
            .HasDefaultValue(new List<EventRetentionRule>());
        retention.Property(r => r.DeletedBefore).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<List<RetentionBoundary>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<List<RetentionBoundary>>(
                (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, b) => HashCode.Combine(hash, b)), v => new List<RetentionBoundary>(v)))
            .HasDefaultValue(new List<RetentionBoundary>());
        retention.HasData(new RetentionSettings());

        var redaction = modelBuilder.Entity<RedactionSettings>();
        redaction.Property(r => r.Id).ValueGeneratedNever();
        redaction.Property(r => r.Rules).HasConversion(RulesConverter, RulesComparer);
        redaction.HasData(new RedactionSettings { Rules = [.. RedactionRule.Defaults] });

        var filters = modelBuilder.Entity<IngestFilterSettings>();
        filters.Property(f => f.Id).ValueGeneratedNever();
        filters.Property(f => f.Filters).HasConversion(FiltersConverter, FiltersComparer);
        filters.HasData(new IngestFilterSettings());

        var pipelines = modelBuilder.Entity<PipelineSettings>();
        pipelines.Property(p => p.Id).ValueGeneratedNever();
        pipelines.Property(p => p.Processors).HasConversion(PipelineConverter, PipelineComparer);
        pipelines.HasData(new PipelineSettings());

        var assistant = modelBuilder.Entity<AssistantSettings>();
        assistant.Property(a => a.Id).ValueGeneratedNever();
        assistant.Property(a => a.BaseUrl).HasMaxLength(Assistant.AssistantSettings.MaxUrlLength);
        assistant.Property(a => a.Model).HasMaxLength(Assistant.AssistantSettings.MaxModelLength);
        assistant.Property(a => a.ApiKey).HasMaxLength(Assistant.AssistantSettings.MaxApiKeyLength);
        assistant.Property(a => a.Version).IsConcurrencyToken();
        assistant.HasData(new AssistantSettings());

        var lookup = modelBuilder.Entity<LookupTable>();
        lookup.Property(t => t.Name).HasMaxLength(Core.Pipelines.LookupTables.MaxNameLength);
        lookup.HasIndex(t => t.Name).IsUnique();
        lookup.Property(t => t.Columns).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<List<string>>(
                (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, s) => HashCode.Combine(hash, s)), v => v.ToList()));

        var output = modelBuilder.Entity<ForwardingOutput>();
        output.Property(o => o.Name).HasMaxLength(ForwardingOutput.MaxNameLength);
        output.HasIndex(o => o.Name).IsUnique();
        output.Property(o => o.Kind).HasConversion<string>().HasMaxLength(16);
        output.Property(o => o.Url).HasMaxLength(ForwardingOutput.MaxUrlLength);
        output.Property(o => o.ApiKey).HasMaxLength(ForwardingOutput.MaxApiKeyLength);
        output.Property(o => o.ApiKeyHeader).HasMaxLength(ForwardingOutput.MaxHeaderLength);
        output.Property(o => o.Filter).HasMaxLength(ForwardingOutput.MaxFilterLength);
        output.HasOne<PluginInstance>().WithMany().HasForeignKey(o => o.PluginInstanceId).OnDelete(DeleteBehavior.Restrict);

        var plugin = modelBuilder.Entity<PluginInstance>();
        plugin.Property(p => p.Name).HasMaxLength(PluginInstance.MaxNameLength);
        plugin.HasIndex(p => p.Name).IsUnique();
        plugin.Property(p => p.PluginId).HasMaxLength(PluginInstance.MaxPluginIdLength);
        plugin.Property(p => p.Settings).HasMaxLength(PluginInstance.MaxSettingsLength);

        var check = modelBuilder.Entity<HttpCheck>();
        check.Property(c => c.Name).HasMaxLength(HttpCheck.MaxNameLength);
        check.HasIndex(c => c.Name).IsUnique();
        check.Property(c => c.Url).HasMaxLength(HttpCheck.MaxUrlLength);
        check.Property(c => c.Method).HasMaxLength(16);
        check.Property(c => c.Headers).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<List<HttpCheckHeader>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<List<HttpCheckHeader>>(
                (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, header) => HashCode.Combine(hash, header)), v => new List<HttpCheckHeader>(v)));
        check.Property(c => c.Body).HasMaxLength(HttpCheck.MaxBodyLength);
        check.Property(c => c.ContentType).HasMaxLength(HttpCheck.MaxContentTypeLength);
        check.Property(c => c.ExpectedStatus).HasMaxLength(HttpCheck.MaxExpectedStatusLength);
        check.Property(c => c.ExpectedBody).HasMaxLength(HttpCheck.MaxExpectedBodyLength);
        check.Property(c => c.Properties).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<Dictionary<string, string>>(
                (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
                v => v.Aggregate(0, (hash, kv) => HashCode.Combine(hash, kv.Key, kv.Value)),
                v => new Dictionary<string, string>(v)));
        check.Property(c => c.Version).IsConcurrencyToken();
        check.Property(c => c.LastOutcome).HasMaxLength(16);
        check.Property(c => c.LastError).HasMaxLength(HttpCheck.MaxErrorLength);

        modelBuilder.Entity<IdentityRole>().HasData(Role.All.Select(role => new IdentityRole(role)
        {
            Id = Role.Id(role),
            NormalizedName = role.ToUpperInvariant(),
            ConcurrencyStamp = Role.Id(role),
        }));

        var rule = modelBuilder.Entity<AlertRule>();
        rule.Property(r => r.Title).HasMaxLength(AlertRule.MaxTitleLength);
        rule.Property(r => r.Operator).HasConversion<string>().HasMaxLength(32);
        rule.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
        rule.Property(r => r.Condition).HasConversion<string>().HasMaxLength(16);
        rule.Property(r => r.AnomalyDirection).HasConversion<string>().HasMaxLength(16);
        rule.Property(r => r.BaselineBasis).HasMaxLength(AlertBaseline.BasisLength);
        rule.Property(r => r.BaselineError).HasMaxLength(AlertRule.MaxErrorLength);
        rule.Property(r => r.Kind).HasConversion<string>().HasMaxLength(16);
        rule.Property(r => r.ErrorGroupService).HasMaxLength(AlertRule.MaxErrorGroupFilterLength);
        rule.Property(r => r.ErrorGroupEnvironment).HasMaxLength(AlertRule.MaxErrorGroupFilterLength);
        rule.Property(r => r.RunAsUserId).HasMaxLength(450);
        rule.Property(r => r.RunScopeKey).HasMaxLength(AccessScope.KeyLength);

        // Rule ↔ channel links (with each channel's delivery state): deleting a rule drops its links; a channel still
        // linked to a rule can't be deleted.
        rule.HasMany(r => r.Channels).WithMany(c => c.Rules).UsingEntity<AlertRuleChannel>(
            l => l.HasOne<NotificationChannel>().WithMany().HasForeignKey(x => x.ChannelId).OnDelete(DeleteBehavior.Restrict),
            r => r.HasOne<AlertRule>().WithMany(x => x.ChannelStates).HasForeignKey(x => x.RuleId).OnDelete(DeleteBehavior.Cascade),
            j =>
            {
                j.ToTable("AlertRuleChannels");
                j.HasKey(x => new { x.ChannelId, x.RuleId });
                j.Property(x => x.NotificationError).HasMaxLength(AlertRule.MaxErrorLength);
                j.Property(x => x.NotificationErrorScopeKey).HasMaxLength(AccessScope.KeyLength);
                j.Property(x => x.ChangedByUserId).HasMaxLength(450);
                j.Property(x => x.ChangedUnderPolicies).HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<List<string>>(v!, (JsonSerializerOptions?)null),
                    new ValueComparer<List<string>?>(
                        (a, b) => a == null ? b == null : b != null && a.SequenceEqual(b),
                        v => v == null ? 0 : v.Aggregate(0, (hash, key) => HashCode.Combine(hash, key)),
                        v => v == null ? null : v.ToList()));
            });

        // Rule ↔ signal links (the signals narrowing its query): deleting a rule drops its links; a signal still linked
        // to a rule can't be deleted (the rule would silently broaden).
        rule.HasMany(r => r.Signals).WithMany().UsingEntity(
            "AlertRuleSignals",
            l => l.HasOne(typeof(Signal)).WithMany().HasForeignKey("SignalId").OnDelete(DeleteBehavior.Restrict),
            r => r.HasOne(typeof(AlertRule)).WithMany().HasForeignKey("RuleId").OnDelete(DeleteBehavior.Cascade),
            j => j.HasKey("RuleId", "SignalId"));

        var channel = modelBuilder.Entity<NotificationChannel>();
        channel.Property(c => c.Name).HasMaxLength(NotificationChannel.MaxNameLength);
        channel.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
        channel.Property(c => c.Url).HasMaxLength(NotificationChannel.MaxUrlLength);
        channel.Property(c => c.Secret).HasMaxLength(NotificationChannel.MaxSecretLength);
        channel.Property(c => c.Recipients).HasMaxLength(NotificationChannel.MaxRecipientsLength);
        channel.Property(c => c.Token).HasMaxLength(NotificationChannel.MaxTokenLength);
        channel.Property(c => c.Severity).HasMaxLength(NotificationChannel.MaxSeverityLength);
        channel.Property(c => c.Project).HasMaxLength(NotificationChannel.MaxProjectLength);
        channel.Property(c => c.IssueType).HasMaxLength(NotificationChannel.MaxIssueTypeLength);
        channel.Property(c => c.Labels).HasMaxLength(NotificationChannel.MaxLabelsLength);
        channel.Property(c => c.Username).HasMaxLength(NotificationChannel.MaxUsernameLength);
        channel.Property(c => c.TitleTemplate).HasMaxLength(NotificationChannel.MaxTitleTemplateLength);
        channel.Property(c => c.BodyTemplate).HasMaxLength(NotificationChannel.MaxBodyTemplateLength);
        channel.HasOne<PluginInstance>().WithMany().HasForeignKey(c => c.PluginInstanceId).OnDelete(DeleteBehavior.Restrict);

        // A grouped rule's groups: deleting the rule drops them.
        var group = modelBuilder.Entity<AlertGroupState>();
        group.ToTable("AlertGroups");
        group.HasKey(g => new { g.RuleId, g.Id });
        group.HasOne<AlertRule>().WithMany(r => r.Groups).HasForeignKey(g => g.RuleId).OnDelete(DeleteBehavior.Cascade);
        group.Property(g => g.Id).HasMaxLength(AlertGroupState.IdLength);
        group.Property(g => g.Name).HasMaxLength(AlertGroupState.MaxNameLength);
        group.Property(g => g.Values).HasMaxLength(AlertGroupState.MaxValuesLength);
        group.Property(g => g.Status).HasConversion<string>().HasMaxLength(16);
        group.Property(g => g.ScopeKey).HasMaxLength(AccessScope.KeyLength);
        group.Property(g => g.Shortened).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<List<string>>(
                (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, s) => HashCode.Combine(hash, s)), v => v.ToList()));
        group.Property(g => g.Channels).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<List<AlertGroupChannel>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<List<AlertGroupChannel>>(
                (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, c) => HashCode.Combine(hash, c)), v => v.Select(c => new AlertGroupChannel { ChannelId = c.ChannelId, Revision = c.Revision, FiringNotified = c.FiringNotified, LastNotifiedAt = c.LastNotifiedAt, FiringSince = c.FiringSince, ResolveDueSince = c.ResolveDueSince, ResolveReason = c.ResolveReason }).ToList()));

        // An anomaly rule's baselines (one per series): deleting the rule drops them.
        var baseline = modelBuilder.Entity<AlertBaseline>();
        baseline.ToTable("AlertBaselines");
        baseline.HasKey(b => new { b.RuleId, b.SeriesId });
        baseline.HasOne<AlertRule>().WithMany().HasForeignKey(b => b.RuleId).OnDelete(DeleteBehavior.Cascade);
        baseline.Property(b => b.SeriesId).HasMaxLength(AlertGroupState.IdLength);
        baseline.Property(b => b.Name).HasMaxLength(AlertGroupState.MaxNameLength);
        baseline.Property(b => b.Values).HasMaxLength(AlertGroupState.MaxValuesLength);
        baseline.Property(b => b.Basis).HasMaxLength(AlertBaseline.BasisLength);
        baseline.Property(b => b.Slots).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<BaselineSlots>(v, (JsonSerializerOptions?)null)!,
            new ValueComparer<BaselineSlots>(
                (a, b) => JsonSerializer.Serialize(a, (JsonSerializerOptions?)null) == JsonSerializer.Serialize(b, (JsonSerializerOptions?)null),
                v => v.Sources.GetHashCode(StringComparison.Ordinal),
                v => new BaselineSlots(v.Expected.ToArray(), v.Spread.ToArray(), v.Sources, v.ShiftedAt, v.StoppedAt, v.OutageSince)));

        var history = modelBuilder.Entity<AlertHistoryEntry>();
        history.Property(h => h.Kind).HasConversion<string>().HasMaxLength(16);
        history.Property(h => h.Delivery).HasConversion<string>().HasMaxLength(16);
        history.Property(h => h.GroupId).HasMaxLength(AlertGroupState.IdLength);
        history.Property(h => h.GroupName).HasMaxLength(AlertGroupState.MaxNameLength);
        history.Property(h => h.ScopeKey).HasMaxLength(AccessScope.KeyLength);
        history.HasIndex(h => new { h.RuleId, h.Id });
        history.HasOne<AlertRule>().WithMany().HasForeignKey(h => h.RuleId).OnDelete(DeleteBehavior.Cascade);

        var dashboard = modelBuilder.Entity<Dashboard>();
        dashboard.Property(d => d.Title).HasMaxLength(Dashboard.MaxTitleLength);
        dashboard.Property(d => d.TimeRange).HasMaxLength(16);
        dashboard.Property(d => d.RefreshInterval).HasMaxLength(16);
        dashboard.Property(d => d.Version).IsConcurrencyToken();
        dashboard.OwnsMany(d => d.Panels, panel =>
        {
            panel.ToJson();
            panel.Property(p => p.Visualization).HasConversion<string>();
            panel.OwnsOne(p => p.Options, options =>
            {
                options.Property(o => o.Orientation).HasConversion<string>();
                options.OwnsMany(o => o.Thresholds);
            });
        });
        dashboard.OwnsMany(d => d.Variables, variable =>
        {
            variable.ToJson();
            variable.Property(v => v.Kind).HasConversion<string>();
        });

        var report = modelBuilder.Entity<Report>();
        report.Property(r => r.Title).HasMaxLength(Report.MaxTitleLength);
        report.Property(r => r.Kind).HasConversion<string>().HasMaxLength(16);
        report.Property(r => r.Format).HasConversion<string>().HasMaxLength(16);
        report.Property(r => r.Query).HasMaxLength(TellTail.Query.TqlParser.MaxLength);
        report.Property(r => r.Cron).HasMaxLength(Report.MaxCronLength);
        report.Property(r => r.TimeZone).HasMaxLength(Report.MaxTimeZoneLength);
        report.Property(r => r.TimeRange).HasMaxLength(Report.MaxTimeRangeLength);
        report.Property(r => r.Recipients).HasMaxLength(Report.MaxRecipientsLength);
        report.Property(r => r.OwnerId).HasMaxLength(450);
        report.Property(r => r.OwnerName).HasMaxLength(Report.MaxOwnerNameLength);
        report.Property(r => r.Version).IsConcurrencyToken();
        report.Property(r => r.LastStatus).HasConversion<string>().HasMaxLength(16);
        report.Property(r => r.LastError).HasMaxLength(Report.MaxErrorLength);
        report.Property(r => r.LastScopeKey).HasMaxLength(AccessScope.KeyLength);
        report.Property(r => r.Variables).HasConversion(
            v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
            v => JsonSerializer.Deserialize<Dictionary<string, List<string>>>(v, (JsonSerializerOptions?)null) ?? new(),
            new ValueComparer<Dictionary<string, List<string>>>(
                (a, b) => a!.Count == b!.Count && a.All(kv => b.ContainsKey(kv.Key) && b[kv.Key].SequenceEqual(kv.Value)),
                v => v.Aggregate(0, (hash, kv) => HashCode.Combine(hash, kv.Key, kv.Value.Count)),
                v => v.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value))));

        // A dashboard, channel or signal a report uses can't be deleted (the report would stop, or silently broaden);
        // deleting a report drops its links.
        report.HasOne(r => r.Dashboard).WithMany().HasForeignKey(r => r.DashboardId).OnDelete(DeleteBehavior.Restrict);
        report.HasMany(r => r.Channels).WithMany().UsingEntity(
            "ReportChannels",
            l => l.HasOne(typeof(NotificationChannel)).WithMany().HasForeignKey("ChannelId").OnDelete(DeleteBehavior.Restrict),
            r => r.HasOne(typeof(Report)).WithMany().HasForeignKey("ReportId").OnDelete(DeleteBehavior.Cascade),
            j => j.HasKey("ReportId", "ChannelId"));
        report.HasMany(r => r.Signals).WithMany().UsingEntity(
            "ReportSignals",
            l => l.HasOne(typeof(Signal)).WithMany().HasForeignKey("SignalId").OnDelete(DeleteBehavior.Restrict),
            r => r.HasOne(typeof(Report)).WithMany().HasForeignKey("ReportId").OnDelete(DeleteBehavior.Cascade),
            j => j.HasKey("ReportId", "SignalId"));

        var signal = modelBuilder.Entity<Signal>();
        signal.Property(s => s.Title).HasMaxLength(Signal.MaxTitleLength);
        signal.Property(s => s.Filter).HasMaxLength(Signal.MaxFilterLength);
        signal.Property(s => s.Group).HasMaxLength(Signal.MaxGroupLength);

        var computed = modelBuilder.Entity<ComputedField>();
        computed.Property(c => c.Name).HasMaxLength(TellTail.Query.ComputedFields.MaxNameLength);
        computed.Property(c => c.NormalizedName).HasMaxLength(TellTail.Query.ComputedFields.MaxNameLength);
        computed.HasIndex(c => c.NormalizedName).IsUnique();
        computed.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
        computed.Property(c => c.Source).HasMaxLength(TellTail.Query.ComputedFields.MaxDefinitionLength);
        computed.Property(c => c.Pattern).HasMaxLength(TellTail.Query.ComputedFields.MaxDefinitionLength);
        computed.Property(c => c.Expression).HasMaxLength(TellTail.Query.ComputedFields.MaxDefinitionLength);
        computed.Property(c => c.Description).HasMaxLength(ComputedField.MaxDescriptionLength);
        computed.Ignore(c => c.Definition);

        var rollup = modelBuilder.Entity<RollupDefinition>();
        rollup.ToTable("Rollups");
        rollup.Property(r => r.Name).HasMaxLength(RollupDefinition.MaxNameLength);
        rollup.Property(r => r.NormalizedName).HasMaxLength(RollupDefinition.MaxNameLength);
        rollup.HasIndex(r => r.NormalizedName).IsUnique();
        rollup.Property(r => r.Description).HasMaxLength(RollupDefinition.MaxDescriptionLength);
        rollup.Property(r => r.Query).HasMaxLength(TellTail.Query.TqlParser.MaxLength);
        rollup.Property(r => r.BuildError).HasMaxLength(RollupDefinition.MaxBuildErrorLength);
        rollup.Property(r => r.ManagedBy).HasMaxLength(RollupDefinition.MaxManagedByLength);

        // Every save and every leader pass looks notes up by hour.
        modelBuilder.Entity<RollupLateHour>().ToTable("RollupLateHours").HasIndex(h => h.Hour);

        var pin = modelBuilder.Entity<PinnedEvent>();
        pin.HasKey(p => p.EventId);
        pin.Property(p => p.EventId).ValueGeneratedNever();
        pin.Property(p => p.Level).HasMaxLength(16);
        pin.Property(p => p.Summary).HasMaxLength(PinnedEvent.MaxSummaryLength);
        pin.Property(p => p.Service).HasMaxLength(PinnedEvent.MaxNameLength);
        pin.Property(p => p.Note).HasMaxLength(PinnedEvent.MaxNoteLength);
        pin.Property(p => p.PinnedById).HasMaxLength(PinnedEvent.MaxNameLength);
        pin.Property(p => p.PinnedByName).HasMaxLength(PinnedEvent.MaxNameLength);

        var errorGroup = modelBuilder.Entity<ErrorGroup>();
        errorGroup.HasKey(g => g.Fingerprint);
        errorGroup.Property(g => g.Fingerprint).HasMaxLength(ErrorGroup.FingerprintLength).ValueGeneratedNever();
        errorGroup.Property(g => g.Source).HasConversion<string>().HasMaxLength(16);
        errorGroup.Property(g => g.Status).HasConversion<string>().HasMaxLength(16);
        errorGroup.Property(g => g.Title).HasMaxLength(ErrorGroup.MaxTitleLength);
        errorGroup.Property(g => g.Type).HasMaxLength(ErrorGroup.MaxTypeLength);
        errorGroup.Property(g => g.Culprit).HasMaxLength(ErrorGroup.MaxCulpritLength);
        errorGroup.Property(g => g.StatusChangedBy).HasMaxLength(ErrorGroup.MaxNameLength);
        errorGroup.HasIndex(g => g.Status);
        errorGroup.HasIndex(g => g.CreatedAt);
        errorGroup.HasIndex(g => g.StatusChangedAt);

        // Deleting a user deletes their query history.
        var queryHistory = modelBuilder.Entity<QueryHistoryEntry>();
        queryHistory.ToTable("QueryHistory");
        queryHistory.Property(q => q.Kind).HasConversion<string>().HasMaxLength(16);
        queryHistory.Property(q => q.Query).HasMaxLength(QueryHistoryEntry.MaxQueryLength);
        queryHistory.HasIndex(q => new { q.UserId, q.Kind, q.Id });
        queryHistory.HasOne<TellTailUser>().WithMany().HasForeignKey(q => q.UserId).OnDelete(DeleteBehavior.Cascade);

        // A workspace's signals and dashboards: deleting either side drops the link. Deleting the owner deletes a
        // personal workspace; deleting the user or the workspace deletes a default.
        var workspace = modelBuilder.Entity<Workspace>();
        workspace.Property(w => w.Title).HasMaxLength(Workspace.MaxTitleLength);
        workspace.Property(w => w.Version).IsConcurrencyToken();
        workspace.HasIndex(w => w.OwnerId);
        workspace.HasOne<TellTailUser>().WithMany().HasForeignKey(w => w.OwnerId).OnDelete(DeleteBehavior.Cascade);
        workspace.HasMany(w => w.Signals).WithMany().UsingEntity(
            "WorkspaceSignals",
            l => l.HasOne(typeof(Signal)).WithMany().HasForeignKey("SignalId").OnDelete(DeleteBehavior.Cascade),
            r => r.HasOne(typeof(Workspace)).WithMany().HasForeignKey("WorkspaceId").OnDelete(DeleteBehavior.Cascade),
            j => j.HasKey("WorkspaceId", "SignalId"));
        workspace.HasMany(w => w.Dashboards).WithMany().UsingEntity(
            "WorkspaceDashboards",
            l => l.HasOne(typeof(Dashboard)).WithMany().HasForeignKey("DashboardId").OnDelete(DeleteBehavior.Cascade),
            r => r.HasOne(typeof(Workspace)).WithMany().HasForeignKey("WorkspaceId").OnDelete(DeleteBehavior.Cascade),
            j => j.HasKey("WorkspaceId", "DashboardId"));
        workspace.OwnsMany(w => w.Queries, query =>
        {
            query.ToJson();
            query.Property(q => q.Kind).HasConversion<string>();
        });

        var workspaceDefault = modelBuilder.Entity<WorkspaceDefault>();
        workspaceDefault.HasKey(d => d.UserId);
        workspaceDefault.HasOne<TellTailUser>().WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Cascade);
        workspaceDefault.HasOne<Workspace>().WithMany().HasForeignKey(d => d.WorkspaceId).OnDelete(DeleteBehavior.Cascade);

        // Deleting a user deletes their access tokens.
        var accessToken = modelBuilder.Entity<UserAccessToken>();
        accessToken.Property(t => t.Name).HasMaxLength(UserAccessToken.MaxNameLength);
        accessToken.Property(t => t.TokenHash).HasMaxLength(64);
        accessToken.HasIndex(t => t.TokenHash).IsUnique();
        accessToken.Property(t => t.TokenPrefix).HasMaxLength(16);
        accessToken.HasIndex(t => t.UserId);
        accessToken.HasOne<TellTailUser>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);

        var s3Input = modelBuilder.Entity<S3InputState>();
        s3Input.ToTable("S3Inputs");
        s3Input.HasKey(i => i.Name);
        s3Input.Property(i => i.Name).HasMaxLength(S3InputState.MaxNameLength);
        s3Input.Property(i => i.Bucket).HasMaxLength(S3InputState.MaxBucketLength);
        s3Input.Property(i => i.Prefix).HasMaxLength(S3InputState.MaxPrefixLength);
        s3Input.Property(i => i.Endpoint).HasMaxLength(S3InputState.MaxEndpointLength);

        // Starting an input over (another bucket, prefix or endpoint) deletes its objects.
        var s3Object = modelBuilder.Entity<S3InputObject>();
        s3Object.HasKey(o => new { o.Input, o.Key });
        s3Object.Property(o => o.Input).HasMaxLength(S3InputState.MaxNameLength);
        s3Object.Property(o => o.Key).HasMaxLength(S3InputObject.MaxKeyLength);
        s3Object.Property(o => o.ETag).HasMaxLength(S3InputObject.MaxETagLength);
        s3Object.Property(o => o.Error).HasMaxLength(S3InputObject.MaxErrorLength);
        s3Object.HasOne<S3InputState>().WithMany().HasForeignKey(o => o.Input).OnDelete(DeleteBehavior.Cascade);

        var usedSaml = modelBuilder.Entity<UsedSamlMessage>();
        usedSaml.Property(m => m.Id).HasMaxLength(UsedSamlMessage.IdLength);
        usedSaml.HasIndex(m => m.ExpiresAt);
        usedSaml.Property(m => m.Groups).HasConversion((ValueConverter)StringListConverter, StringListComparer);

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

        var policy = modelBuilder.Entity<AccessPolicy>();
        policy.Property(p => p.Name).HasMaxLength(AccessPolicy.MaxNameLength);
        policy.HasIndex(p => p.Name).IsUnique();
        policy.Property(p => p.Description).HasMaxLength(AccessPolicy.MaxDescriptionLength);
        policy.Property(p => p.Filter).HasMaxLength(TellTail.Query.TqlParser.MaxLength);
        policy.Property(p => p.MetricFilter).HasMaxLength(TellTail.Query.TqlParser.MaxLength);
        policy.Property(p => p.Version).IsConcurrencyToken();
        policy.Property(p => p.HiddenAttributes).HasConversion(StringListConverter, StringListComparer);
        policy.Property(p => p.Roles).HasConversion(StringListConverter, StringListComparer);
        policy.Property(p => p.UserIds).HasConversion(StringListConverter, StringListComparer);
        policy.Property(p => p.Groups).HasConversion(StringListConverter, StringListComparer).HasDefaultValue(new List<string>());
        policy.Property(p => p.GroupNames).HasConversion(StringMapConverter, StringMapComparer).HasDefaultValue(new Dictionary<string, string>());
        policy.Property(p => p.ApiKeyIds).HasConversion(IntListConverter, IntListComparer);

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
        apiKey.Property(k => k.RedactionRules).HasConversion(RulesConverter, RulesComparer).HasDefaultValue(new List<RedactionRule>());
        apiKey.Property(k => k.IngestFilters).HasConversion(FiltersConverter, FiltersComparer).HasDefaultValue(new List<IngestFilter>());
        apiKey.Property(k => k.Pipeline).HasConversion(PipelineConverter, PipelineComparer).HasDefaultValue(new List<PipelineProcessor>());
        apiKey.Property(k => k.AllowedOrigins)
            .HasConversion(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new(),
                new ValueComparer<List<string>>(
                    (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, s) => HashCode.Combine(hash, s)), v => v.ToList()))
            .HasDefaultValue(new List<string>());
    }

    // A list of strings as one JSON text column: ["a","b"].
    private static readonly ValueConverter<List<string>, string> StringListConverter = new(
        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
        v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new());

    private static readonly ValueComparer<List<string>> StringListComparer = new(
        (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, s) => HashCode.Combine(hash, s)), v => v.ToList());

    // A map of strings as one JSON text column: {"a":"b"}.
    private static readonly ValueConverter<Dictionary<string, string>, string> StringMapConverter = new(
        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
        v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, (JsonSerializerOptions?)null) ?? new());

    private static readonly ValueComparer<Dictionary<string, string>> StringMapComparer = new(
        (a, b) => a!.Count == b!.Count && !a.Except(b).Any(),
        v => v.Aggregate(0, (hash, kv) => HashCode.Combine(hash, kv.Key, kv.Value)),
        v => new Dictionary<string, string>(v));

    private static readonly ValueConverter<List<int>, string> IntListConverter = new(
        v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
        v => JsonSerializer.Deserialize<List<int>>(v, (JsonSerializerOptions?)null) ?? new());

    private static readonly ValueComparer<List<int>> IntListComparer = new(
        (a, b) => a!.SequenceEqual(b!), v => v.Aggregate(0, (hash, i) => HashCode.Combine(hash, i)), v => v.ToList());

    // Rule lists are stored as one JSON text column: [{"Pattern":"*password*","Action":"Mask"}, ...].
    private static readonly JsonSerializerOptions RulesJson = new() { Converters = { new JsonStringEnumConverter() } };

    private static readonly ValueConverter<List<RedactionRule>, string> RulesConverter = new(
        v => JsonSerializer.Serialize(v, RulesJson),
        v => JsonSerializer.Deserialize<List<RedactionRule>>(v, RulesJson) ?? new());

    private static readonly ValueComparer<List<RedactionRule>> RulesComparer = new(
        (a, b) => a!.SequenceEqual(b!),
        v => v.Aggregate(0, (hash, rule) => HashCode.Combine(hash, rule)),
        v => new List<RedactionRule>(v));

    // Filter lists likewise: [{"Filter":"RequestPath = '/health'","Mode":"Drop"}, ...].
    private static readonly ValueConverter<List<IngestFilter>, string> FiltersConverter = new(
        v => JsonSerializer.Serialize(v, RulesJson),
        v => JsonSerializer.Deserialize<List<IngestFilter>>(v, RulesJson) ?? new());

    private static readonly ValueComparer<List<IngestFilter>> FiltersComparer = new(
        (a, b) => a!.SequenceEqual(b!),
        v => v.Aggregate(0, (hash, filter) => HashCode.Combine(hash, filter)),
        v => new List<IngestFilter>(v));

    // Pipelines in their own JSON form (Pipeline.Json): [{"type":"extract","field":"@Message","pattern":"..."}, ...].
    private static readonly ValueConverter<List<PipelineProcessor>, string> PipelineConverter = new(
        v => Pipeline.Serialize(v),
        v => Pipeline.Deserialize(v));

    // Processors hold lists (compared by reference), so pipelines compare by their JSON.
    private static readonly ValueComparer<List<PipelineProcessor>> PipelineComparer = new(
        (a, b) => Pipeline.SameAs(a!, b!),
        v => Pipeline.Serialize(v).GetHashCode(StringComparison.Ordinal),
        v => Pipeline.Deserialize(Pipeline.Serialize(v)));
}
