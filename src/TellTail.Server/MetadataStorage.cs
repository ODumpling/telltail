using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TellTail.Data;
using TellTail.Data.ApiKeys;
using TellTail.Data.Audit;
using TellTail.Data.IngestFilters;
using TellTail.Data.LookupTables;
using TellTail.Data.Pipelines;
using TellTail.Data.Redaction;
using TellTail.Data.Retention;
using TellTail.Data.Users;

namespace TellTail.Server;

public static class MetadataStorage
{
    /// <summary>
    /// Registers the metadata store (<c>Metadata:Provider</c>: SQLite at <c>&lt;data&gt;/telltail.db</c> by default, or
    /// Postgres at <c>Metadata:ConnectionString</c>) and the API key, retention settings and audit log services.
    /// </summary>
    public static IHostApplicationBuilder AddMetadataStorage(this IHostApplicationBuilder builder)
    {
        builder.AddStorageOptions();
        var metadata = builder.Configuration.GetSection(MetadataOptions.SectionName).Get<MetadataOptions>() ?? new();
        if (metadata.IsPostgres)
        {
            var connectionString = metadata.ConnectionString is { Length: > 0 } cs
                ? cs
                : throw new InvalidOperationException("Metadata:Provider is Postgres but Metadata:ConnectionString is not set.");
            builder.Services.AddDbContext<MetadataDbContext, PostgresMetadataDbContext>(options => options.UseNpgsql(connectionString));
        }
        else if (metadata.IsSqlite)
        {
            builder.Services.AddDbContext<MetadataDbContext, SqliteMetadataDbContext>((sp, options) =>
                options.UseSqlite(SqliteMetadataDbContext.ConnectionString(EventStorage.ResolveDataPath(sp))));
        }
        else
        {
            throw new InvalidOperationException($"Unknown Metadata:Provider '{metadata.Provider}'; use Sqlite or Postgres.");
        }

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddScoped<ApiKeyService>();
        builder.Services.AddScoped<RetentionSettingsService>();
        builder.Services.AddScoped<RedactionSettingsService>();
        builder.Services.AddScoped<IngestFilterService>();
        builder.Services.AddScoped<PipelineService>();
        builder.Services.AddScoped<LookupTableService>();
        builder.Services.AddScoped<AuditLogStore>();
        builder.Services.AddScoped<DashboardService>();
        builder.Services.AddScoped<SignalService>();
        builder.Services.AddScoped<ComputedFieldService>();
        builder.Services.AddScoped<WorkspaceService>();
        builder.Services.AddScoped<PinService>();
        builder.Services.AddSingleton<PinVerdicts>();
        builder.Services.AddScoped<QueryHistoryService>();
        builder.Services.AddScoped<UserAccessTokenService>();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IAuditLog, AuditLog>();
        return builder;
    }

    /// <summary>Creates the metadata database if needed and applies pending migrations.</summary>
    public static WebApplication MigrateMetadataStorage(this WebApplication app)
    {
        Directory.CreateDirectory(EventStorage.ResolveDataPath(app.Services));
        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<MetadataDbContext>().Database.Migrate();
        return app;
    }
}

/// <summary><c>Metadata:*</c>: where users, keys, alerts, dashboards, ... are stored.</summary>
public sealed class MetadataOptions
{
    public const string SectionName = "Metadata";

    /// <summary><c>Sqlite</c> (default, <c>&lt;data&gt;/telltail.db</c>) or <c>Postgres</c>.</summary>
    public string Provider { get; set; } = "Sqlite";

    /// <summary>Npgsql connection string, for <c>Postgres</c>. Never logged.</summary>
    public string? ConnectionString { get; set; }

    internal bool IsSqlite => Provider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase);

    internal bool IsPostgres => Provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase)
        || Provider.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase);
}
