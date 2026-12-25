using Microsoft.Extensions.DependencyInjection.Extensions;
using TellTail.Alerts;
using TellTail.Core;

namespace TellTail.Server;

/// <summary>
/// What a TellTail server is made of, in the order it needs: its services (<see cref="AddTellTail"/>) and its request
/// pipeline (<see cref="UseTellTail"/>). The process has one (<c>Program</c>); with tenants on (<see cref="TenantHosting"/>)
/// each tenant is one more, over its own stores and configuration, marked by a <see cref="TenantContext"/>.
/// </summary>
public static class TellTailApp
{
    public static WebApplicationBuilder AddTellTail(this WebApplicationBuilder builder)
    {
        // OpenTelemetry's providers listen to the whole process, so the process's own export covers its tenants too.
        builder.AddServiceDefaults(telemetry: builder.Tenant() is null);
        builder.AddCluster();
        builder.AddPlugins();
        builder.AddEventStorage();
        builder.AddIngestPipeline();
        builder.AddSyslogIngest();
        builder.AddGelfIngest();
        builder.AddKafkaIngest();
        builder.AddS3Ingest();
        builder.AddOtlpGrpc();
        builder.AddLiveTail();
        builder.AddMetadataStorage();
        builder.Services.AddAlerts();
        builder.Services.TryAddSingleton<FailureText>();
        builder.AddHttpChecks();
        builder.AddReports();
        builder.AddRollups();
        builder.AddAssistant();
        builder.AddTemplates();
        builder.AddMetadataBackups();
        builder.AddApiKeyAuthentication();
        builder.AddBrowserIngest();
        builder.AddUserAuthentication();
        builder.AddHttpsRequirement();
        return builder;
    }

    /// <summary>Brings the metadata store up to date, then builds the request pipeline.</summary>
    public static WebApplication UseTellTail(this WebApplication app, CancellationToken cancellationToken = default)
    {
        app.InitializeMetadata(cancellationToken);
        app.SecureKeyStorage();

        app.UseHttpsRequirement();
        app.MapDefaultEndpoints();
        app.UseSpaFiles();
        app.UseBrowserIngestPreflight();
        app.UseCsrfProtection();
        app.UseAuthentication();
        // Ends requests no endpoint serves (404, 405) before authorization, so nothing after it sees them: the public key
        // and rate-limit middleware below only act on endpoints. Move it if one of them starts handling such requests.
        app.UseUnservedPaths();
        app.UseAuthorization();
        app.UsePublicApiKeys();
        app.UseRateLimiter();
        app.UseIngestRateLimits();
        app.UseAccessControl();
        app.MapApi();
        app.MapLiveTail();
        app.MapSpa();
        return app;
    }

    /// <summary>
    /// Exports the meter <paramref name="name"/> with the process's metrics. Nothing in a tenant: its meters have the same
    /// names, which the process's own registration listens to (<see cref="TenantMeterFactory"/> tags them).
    /// </summary>
    internal static void ExportMeter(this IHostApplicationBuilder builder, string name)
    {
        if (builder.Tenant() is null)
        {
            builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(name));
        }
    }
}
