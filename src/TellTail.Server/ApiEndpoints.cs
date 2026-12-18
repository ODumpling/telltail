using TellTail.Core;

namespace TellTail.Server;

public static class ApiEndpoints
{
    public const string Prefix = "/api";

    private static readonly BuildInfo Build = BuildInfo.FromAssembly(typeof(ApiEndpoints).Assembly);

    public static WebApplication MapApi(this WebApplication app)
    {
        var api = app.MapGroup(Prefix);

        api.MapGet("/version", () => TypedResults.Ok(Build))
            .WithName("GetVersion")
            .AllowAnonymous();

        app.MapAuthEndpoints();
        app.MapAccessTokenEndpoints();
        api.MapEventEndpoints();
        api.MapPatternEndpoints();
        api.MapTraceEndpoints();
        api.MapServicePerformanceEndpoints();
        api.MapQueryEndpoints();
        api.MapMetricEndpoints();
        api.MapProfileEndpoints();
        api.MapPropertyEndpoints();
        api.MapRateChangeEndpoints();
        api.MapApiKeyEndpoints();
        api.MapStorageAdminEndpoints();
        api.MapStorageMigrationEndpoints();
        api.MapBackupEndpoints();
        api.MapSnapshotEndpoints();
        api.MapRetentionEndpoints();
        api.MapRedactionEndpoints();
        api.MapIngestFilterEndpoints();
        api.MapPipelineEndpoints();
        api.MapLookupTableEndpoints();
        api.MapForwardingEndpoints();
        api.MapUserEndpoints();
        api.MapAccessPolicyEndpoints();
        api.MapAlertEndpoints();
        api.MapHttpCheckEndpoints();
        api.MapReportEndpoints();
        api.MapPluginEndpoints();
        api.MapDashboardEndpoints();
        api.MapSignalEndpoints();
        api.MapComputedFieldEndpoints();
        api.MapRollupEndpoints();
        api.MapTemplateEndpoints();
        api.MapWorkspaceEndpoints();
        api.MapPinEndpoints();
        api.MapErrorEndpoints();
        api.MapQueryHistoryEndpoints();
        api.MapAuditEndpoints();
        api.MapAssistantEndpoints();
        app.MapClefIngest();
        app.MapGelfIngest();
        app.MapOtlpHttp();
        app.MapPprofIngest();
        app.MapOtlpGrpc();

        return app;
    }
}
