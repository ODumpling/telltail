using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TellTail.Data;
using TellTail.Data.ApiKeys;
using TellTail.Data.Retention;

namespace TellTail.Server;

public static class MetadataStorage
{
    /// <summary>Registers the SQLite metadata store (<c>&lt;data&gt;/telltail.db</c>) API key and retention settings services.</summary>
    public static IHostApplicationBuilder AddMetadataStorage(this IHostApplicationBuilder builder)
    {
        builder.AddStorageOptions();
        builder.Services.AddDbContext<MetadataDbContext, SqliteMetadataDbContext>((sp, options) =>
            options.UseSqlite(SqliteMetadataDbContext.ConnectionString(EventStorage.ResolveDataPath(sp))));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddScoped<ApiKeyService>();
        builder.Services.AddScoped<RetentionSettingsService>();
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
