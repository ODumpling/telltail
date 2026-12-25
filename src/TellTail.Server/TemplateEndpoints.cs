using System.Text;
using TellTail.Core.Templates;

namespace TellTail.Server;

/// <summary>
/// Config as code: <c>/api/templates</c>. Editors export signals, dashboards, notification channels, alert rules and
/// rollups and scheduled reports as a template bundle (no secrets, references by name), and import templates: create
/// or update by name, all or nothing, with a dry run that shows the plan. Startup apply: <see cref="TemplateStartup"/>.
/// </summary>
public static class TemplateEndpoints
{
    public static IHostApplicationBuilder AddTemplates(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<TemplateOptions>().BindConfiguration(TemplateOptions.SectionName);
        builder.Services.AddSingleton<TemplateGate>();
        builder.Services.AddScoped<TemplateService>();
        // The first hosted service to start: the background jobs (alert evaluation, HTTP checks, forwarding) start with
        // the templates applied, and a strict apply that fails stops the server before any of them has started (a host
        // that fails to start doesn't stop the ones it already started: they could still be using the data folder while
        // the server is torn down). It also starts before the telemetry services (OpenTelemetry's tracer and meter
        // providers are hosted services too), so the startup apply's own traces and metrics aren't recorded; its log
        // lines are.
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IHostedService, TemplateStartup>());
        return builder;
    }

    public static RouteGroupBuilder MapTemplateEndpoints(this RouteGroupBuilder api)
    {
        // Editors: channel settings (URLs, recipients) are only shown to Editors, and importing changes Editor resources.
        var templates = api.MapGroup("/templates").RequireAuthorization(UserAuthentication.EditorPolicy).WithDataAccess(DataAccess.Scoped);
        templates.MapGet("/export", Export).WithName("ExportTemplates");
        templates.MapPost("/import", Import).WithName("ImportTemplates");
        return api;
    }

    /// <summary>
    /// A bundle of <c>kinds</c> (comma-separated <c>signals</c>, <c>dashboards</c>, <c>channels</c>, <c>alerts</c>,
    /// <c>rollups</c>, <c>reports</c>; default all), sorted by name. 409 if two objects of a kind share a name (an
    /// import couldn't tell them apart).
    /// </summary>
    private static async Task<IResult> Export(string? kinds, TemplateService templates, AlertAccess alerts, CancellationToken cancellationToken)
    {
        if (ParseKinds(kinds) is not { } parsed)
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["kinds"] = ["List signals, dashboards, channels, alerts, rollups or reports, comma-separated."] },
                title: "Invalid export");
        }

        var (bundle, duplicates) = await templates.ExportAsync(parsed, alerts, cancellationToken);
        if (bundle is null)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Templates match objects by name, and some share one: rename them, then export again.",
                detail: string.Join(", ", duplicates));
        }

        return TypedResults.Text(TemplateDocuments.Serialize(bundle), "application/json", Encoding.UTF8);
    }

    /// <summary>
    /// Imports the body: one template document (a bundle or a single object) or a JSON array of them. 400 if the body
    /// isn't valid templates (errors by document and path); else the plan (<c>dryRun=true</c>) or the outcome (200), or
    /// 422 with it if any object is invalid (nothing is saved). <c>createOnly=true</c> skips objects that exist. The
    /// reports it creates or updates read as the caller, as a save makes them.
    /// </summary>
    private static async Task<IResult> Import(
        HttpRequest request, bool? dryRun, bool? createOnly, TemplateService templates, AlertAccess alerts, CancellationToken cancellationToken)
    {
        if (await ReadBodyAsync(request, cancellationToken) is not { } body)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: $"Templates of at most {TemplateDocuments.MaxDocumentBytes / (1024 * 1024)} MB can be imported at once.");
        }

        var errors = new List<TemplateError>();
        var bundle = TemplateDocuments.Parse(body, "", errors);
        if (bundle is null)
        {
            return TypedResults.ValidationProblem(
                errors.GroupBy(e => $"{e.Source} {e.Path ?? "$"}".Trim()).ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray()),
                title: "Invalid template");
        }

        if (bundle.Count > TemplateDocuments.MaxObjects)
        {
            return TypedResults.ValidationProblem(
                new Dictionary<string, string[]> { ["$"] = [$"Import at most {TemplateDocuments.MaxObjects} objects at once."] },
                title: "Invalid template");
        }

        var result = await templates.ImportAsync(
            bundle,
            new TemplateImportOptions(DryRun: dryRun ?? false, CreateOnly: createOnly ?? false, Alerts: alerts, Owner: ReportEndpoints.Owner(request.HttpContext.User)),
            cancellationToken);
        return result.Valid ? TypedResults.Ok(result) : TypedResults.UnprocessableEntity(result);
    }

    /// <summary>The body as text; null if it is larger than <see cref="TemplateDocuments.MaxDocumentBytes"/>.</summary>
    private static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > TemplateDocuments.MaxDocumentBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > TemplateDocuments.MaxDocumentBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>The kinds named; all if none; null if one isn't a kind.</summary>
    public static TemplateKinds? ParseKinds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TemplateKinds.All;
        }

        var kinds = TemplateKinds.None;
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "signals":
                    kinds |= TemplateKinds.Signals;
                    break;
                case "dashboards":
                    kinds |= TemplateKinds.Dashboards;
                    break;
                case "channels":
                    kinds |= TemplateKinds.Channels;
                    break;
                case "alerts":
                    kinds |= TemplateKinds.Alerts;
                    break;
                case "rollups":
                    kinds |= TemplateKinds.Rollups;
                    break;
                case "reports":
                    kinds |= TemplateKinds.Reports;
                    break;
                default:
                    return null;
            }
        }

        return kinds == TemplateKinds.None ? null : kinds;
    }
}
