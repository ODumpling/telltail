namespace TellTail.Data.Audit;

public enum AuditActorType
{
    /// <summary>No signed-in user, e.g. a failed sign-in for an unknown user name, or sign-in turned off.</summary>
    Anonymous,

    User,

    ApiKey,

    /// <summary>The server itself, e.g. an OIDC role mapping applied at sign-in.</summary>
    System,
}

public enum AuditOutcome
{
    Success,
    Failure,
}

/// <summary>
/// One security-relevant action: who (a snapshot, so it survives renames and deletes), what, when, from where, and
/// whether it worked. Append-only: nothing in the API changes or deletes entries; retention prunes old ones.
/// Never holds secrets (passwords, tokens, key hashes).
/// </summary>
public sealed class AuditEntry
{
    public const int MaxNameLength = 256;
    public const int MaxActionLength = 64;
    public const int MaxDetailsLength = 2000;
    public const int MaxIpLength = 64;
    public const int MaxUserAgentLength = 512;

    public long Id { get; set; }

    public DateTimeOffset Timestamp { get; set; }

    public AuditActorType ActorType { get; set; }

    /// <summary>User id or API key id.</summary>
    public string? ActorId { get; set; }

    /// <summary>User name or API key title at the time; for a failed sign-in, the user name that was tried.</summary>
    public string? ActorName { get; set; }

    /// <summary>One of <see cref="AuditActions"/>, e.g. <c>user.create</c>.</summary>
    public required string Action { get; set; }

    public string? TargetType { get; set; }

    public string? TargetId { get; set; }

    public string? TargetName { get; set; }

    public AuditOutcome Outcome { get; set; }

    /// <summary>Short human-readable summary, e.g. <c>Role: Viewer → Editor</c> or why it failed.</summary>
    public string? Details { get; set; }

    public string? IpAddress { get; set; }

    public string? UserAgent { get; set; }

    /// <summary>This entry, in UTC, with what is longer than its column cut.</summary>
    public AuditEntry Truncated()
    {
        Timestamp = Timestamp.ToUniversalTime();
        ActorId = Truncate(ActorId, MaxNameLength);
        ActorName = Truncate(ActorName, MaxNameLength);
        TargetId = Truncate(TargetId, MaxNameLength);
        TargetName = Truncate(TargetName, MaxNameLength);
        Details = Truncate(Details, MaxDetailsLength);
        IpAddress = Truncate(IpAddress, MaxIpLength);
        UserAgent = Truncate(UserAgent, MaxUserAgentLength);
        return this;
    }

    private static string? Truncate(string? value, int max) => value is { } v && v.Length > max ? v[..max] : value;
}

/// <summary>Audited action names: <c>&lt;area&gt;.&lt;verb&gt;</c>; filtering by an area (e.g. <c>user</c>) matches all of its actions.</summary>
public static class AuditActions
{
    public const string Setup = "auth.setup";
    public const string Login = "auth.login";
    public const string Logout = "auth.logout";
    public const string UserCreate = "user.create";
    public const string UserRoleChange = "user.role_change";
    public const string UserDisable = "user.disable";
    public const string UserEnable = "user.enable";
    public const string UserPasswordReset = "user.password_reset";
    public const string UserDelete = "user.delete";
    public const string UserLink = "user.link";
    public const string UserGroupsChange = "user.groups_change";
    public const string ApiKeyCreate = "apikey.create";
    public const string ApiKeyRevoke = "apikey.revoke";
    public const string AccessTokenCreate = "access_token.create";
    public const string AccessTokenRevoke = "access_token.revoke";
    public const string ApiKeyRedactionUpdate = "apikey.redaction_update";
    public const string RedactionUpdate = "redaction.update";
    public const string ApiKeyIngestFilterUpdate = "apikey.ingest_filter_update";
    public const string IngestFilterUpdate = "ingest_filter.update";
    public const string ApiKeyPipelineUpdate = "apikey.pipeline_update";
    public const string ApiKeyBrowserUpdate = "apikey.browser_update";
    public const string PipelineUpdate = "pipeline.update";
    public const string LookupTableCreate = "lookup_table.create";
    public const string LookupTableUpdate = "lookup_table.update";
    public const string LookupTableDelete = "lookup_table.delete";
    public const string AccessPolicyCreate = "access_policy.create";
    public const string AccessPolicyUpdate = "access_policy.update";
    public const string AccessPolicyDelete = "access_policy.delete";
    public const string RetentionUpdate = "retention.update";
    public const string RetentionRun = "retention.run";
    public const string AlertCreate = "alert.create";
    public const string AlertUpdate = "alert.update";
    public const string AlertMute = "alert.mute";
    public const string AlertUnmute = "alert.unmute";
    public const string AlertGroupMute = "alert.group_mute";
    public const string AlertGroupUnmute = "alert.group_unmute";
    public const string AlertGroupDelete = "alert.group_delete";
    public const string AlertDelete = "alert.delete";
    public const string AlertTest = "alert.test";
    public const string DashboardCreate = "dashboard.create";
    public const string DashboardUpdate = "dashboard.update";
    public const string DashboardDelete = "dashboard.delete";
    public const string SignalCreate = "signal.create";
    public const string SignalUpdate = "signal.update";
    public const string SignalDelete = "signal.delete";
    public const string ComputedFieldCreate = "computed_field.create";
    public const string ComputedFieldUpdate = "computed_field.update";
    public const string ComputedFieldDelete = "computed_field.delete";
    public const string RollupCreate = "rollup.create";
    public const string RollupUpdate = "rollup.update";
    public const string RollupDelete = "rollup.delete";
    public const string RollupRebuild = "rollup.rebuild";
    public const string TemplateImport = "template.import";
    public const string WorkspaceCreate = "workspace.create";
    public const string WorkspaceUpdate = "workspace.update";
    public const string WorkspaceDelete = "workspace.delete";
    public const string WorkspaceSetDefault = "workspace.set_default";
    public const string EventPin = "event.pin";
    public const string EventUnpin = "event.unpin";
    public const string ErrorGroupStatus = "error_group.status";
    public const string QueryHistoryClear = "query_history.clear";
    public const string ChannelCreate = "channel.create";
    public const string ChannelUpdate = "channel.update";
    public const string ChannelDelete = "channel.delete";
    public const string ChannelTest = "channel.test";
    public const string StorageMigrationTest = "storage.migration_test";
    public const string StorageMigrationStart = "storage.migration_start";
    public const string StorageMigrationPause = "storage.migration_pause";
    public const string StorageMigrationResume = "storage.migration_resume";
    public const string StorageCutOver = "storage.cutover";
    public const string ForwardingCreate = "forwarding.create";
    public const string ForwardingUpdate = "forwarding.update";
    public const string ForwardingDelete = "forwarding.delete";
    public const string ForwardingTest = "forwarding.test";
    public const string HttpCheckCreate = "http_check.create";
    public const string HttpCheckUpdate = "http_check.update";
    public const string HttpCheckDelete = "http_check.delete";
    public const string HttpCheckRun = "http_check.run";
    public const string ReportCreate = "report.create";
    public const string ReportUpdate = "report.update";
    public const string ReportDelete = "report.delete";
    public const string ReportSend = "report.send";
    public const string PluginInstanceCreate = "plugin_instance.create";
    public const string PluginInstanceUpdate = "plugin_instance.update";
    public const string PluginInstanceDelete = "plugin_instance.delete";
    public const string PluginInstanceRestart = "plugin_instance.restart";
    public const string BackupCreate = "backup.create";
    public const string BackupRestore = "backup.restore";
    public const string SnapshotCreate = "snapshot.create";
    public const string AssistantUpdate = "assistant.update";
    public const string AssistantExplain = "assistant.explain";
}

/// <summary>Action names in the tenant registry's own audit log (what super-admins did); in a tenant's, they use <see cref="AuditActions"/>.</summary>
public static class TenantAuditActions
{
    public const string SignIn = "super_admin.login";
    public const string SignOut = "super_admin.logout";
    public const string SuperAdminCreate = "super_admin.create";
    public const string SuperAdminDelete = "super_admin.delete";
    public const string SuperAdminPasswordReset = "super_admin.password_reset";
    public const string SuperAdminTwoFactorEnable = "super_admin.two_factor_enable";
    public const string SuperAdminTwoFactorDisable = "super_admin.two_factor_disable";
    public const string SuperAdminTwoFactorReset = "super_admin.two_factor_reset";
    public const string SuperAdminRecoveryCodes = "super_admin.recovery_codes";
    public const string TokenCreate = "super_admin_token.create";
    public const string TokenRevoke = "super_admin_token.revoke";
    public const string TenantCreate = "tenant.create";
    public const string TenantAdopt = "tenant.adopt";
    public const string TenantMigrate = "tenant.migrate";
    public const string TenantRename = "tenant.rename";
    public const string TenantDisable = "tenant.disable";
    public const string TenantEnable = "tenant.enable";
    public const string TenantDelete = "tenant.delete";
    public const string TenantAdminCreate = "tenant.admin_create";
}

public static class AuditTargets
{
    public const string User = "user";
    public const string ApiKey = "apikey";
    public const string AccessToken = "access_token";
    public const string Settings = "settings";
    public const string Alert = "alert";
    public const string Dashboard = "dashboard";
    public const string Signal = "signal";
    public const string ComputedField = "computed_field";
    public const string Rollup = "rollup";
    public const string Templates = "templates";
    public const string Workspace = "workspace";
    public const string Event = "event";
    public const string ErrorGroup = "error_group";
    public const string Channel = "channel";
    public const string Storage = "storage";
    public const string ForwardingOutput = "forwarding_output";
    public const string HttpCheck = "http_check";
    public const string Report = "report";
    public const string PluginInstance = "plugin_instance";
    public const string LookupTable = "lookup_table";
    public const string AccessPolicy = "access_policy";
    public const string Metadata = "metadata";
    public const string Trace = "trace";
    public const string Tenant = "tenant";
    public const string SuperAdmin = "super_admin";
}
