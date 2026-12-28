using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TellTail.Alerts;
using TellTail.Core.Access;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Data.Access;
using TellTail.Query;

namespace TellTail.Server;

/// <summary>How an endpoint reads stored telemetry, for access policies (#181); every endpoint a non-Admin can call declares one.</summary>
public enum DataAccess
{
    /// <summary>
    /// Reads events or spans only through the caller's scope: the scoped read services (<see cref="IEventQuery"/>, ...),
    /// or <see cref="RequestAccessScope"/> where it reads otherwise (pins, live tail, alert rules).
    /// </summary>
    Scoped,

    /// <summary>
    /// Reads data a row filter narrows only by where it was sent from (profiles): narrowed by a filter that reads only
    /// that (<see cref="AccessScope.ResourceFilter"/>), refused (403) to a caller whose filter reads anything else.
    /// </summary>
    Resources,

    /// <summary>Reads what a row filter can't narrow (HTTP checks): refused (403) to a caller whose policy filters rows.</summary>
    Unfiltered,

    /// <summary>
    /// Reads what neither a row filter nor hidden names can be applied to (storage totals: everything stored, less the
    /// metric points a caller can count, would count those in the series a hidden name leaves out): refused (403) to any
    /// caller a policy restricts.
    /// </summary>
    Unrestricted,

    /// <summary>
    /// Reads data a row filter narrows only by whole series (metrics): narrowed by the policies' metric filters, or by a
    /// filter that reads only service, environment and resource attributes (<see cref="AccessScope.SeriesFilter"/>),
    /// without the series carrying a hidden name; refused (403) to a caller whose filter reads anything else and whose
    /// policy has no metric filter.
    /// </summary>
    Series,

    /// <summary>Returns no stored telemetry: settings, definitions (signals, dashboards, alert rules' text), the caller's own things.</summary>
    None,
}

/// <summary>
/// An endpoint's <see cref="DataAccess"/>, and the attributes what it returns is made from (<paramref name="Sources"/>):
/// refused too when the caller's scope hides one, for a <see cref="DataAccess.Scoped"/> endpoint as for any other.
/// </summary>
public sealed record DataAccessMetadata(DataAccess Access, IReadOnlyList<string>? Sources = null);

/// <summary>
/// Access policies at request time (#181): the caller's <see cref="AccessScope"/> (<see cref="RequestAccessScope"/>), the
/// scoped read services every endpoint gets for the read interfaces, and the middleware that refuses what an endpoint's
/// <see cref="DataAccess"/> can't serve a restricted caller and turns a refused read into a 403 (and a query error from a
/// read into a 400).
/// </summary>
public static class AccessControl
{
    /// <summary>
    /// The reads an access policy may refuse, by the name the web app gates its pages on (<c>UserAccessDto.Refused</c>),
    /// with what each needs of the caller's scope and the attributes it is made from (refused too when the scope hides
    /// one): error groups, the service map, service performance, profiles, HTTP checks (their results are events), the
    /// storage overview and metrics. As their endpoints declare (<see cref="DataAccessMetadata"/>).
    /// </summary>
    public static readonly IReadOnlyList<(string Name, AccessNeed Need, IReadOnlyList<string> Sources)> NamedReads =
    [
        ("errors", AccessNeed.Scoped, AccessScope.ErrorGroupSources),
        ("serviceMap", AccessNeed.Scoped, ScopedTraceQuery.ServiceMapAttributes),
        ("servicePerformance", AccessNeed.Scoped, []),
        ("profiles", AccessNeed.Resources, []),
        ("httpChecks", AccessNeed.Unfiltered, HttpCheckRunner.EventAttributes),
        ("storage", AccessNeed.Unrestricted, []),
        ("metrics", AccessNeed.Series, []),
    ];

    /// <summary>The <see cref="NamedReads"/> <paramref name="scope"/> refuses, by name.</summary>
    public static IReadOnlyList<string> Refused(AccessScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return [.. NamedReads.Where(r => !scope.Permits(r.Need, r.Sources)).Select(r => r.Name)];
    }

    /// <summary>
    /// Declares how the endpoint (or every endpoint of the group) reads stored telemetry, and the attributes what it
    /// returns is made from (<paramref name="sources"/>), refused to a caller whose scope hides one.
    /// </summary>
    public static TBuilder WithDataAccess<TBuilder>(this TBuilder builder, DataAccess access, IReadOnlyList<string>? sources = null)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new DataAccessMetadata(access, sources));

    /// <summary>
    /// Registers the access policies and the read services: the store's own as <see cref="StoreReads"/> (registered by
    /// the storage), and <see cref="IEventQuery"/>, <see cref="ITraceQuery"/>, <see cref="IMetricQuery"/>,
    /// <see cref="IProfileQuery"/>, <see cref="IServicePerformanceQuery"/> and <see cref="IErrorGroupQuery"/> per request,
    /// through the caller's scope.
    /// </summary>
    public static IHostApplicationBuilder AddAccessControl(this IHostApplicationBuilder builder)
    {
        builder.Services.TryAddScoped<AccessPolicyService>();
        builder.Services.AddScoped<RequestAccessScope>();
        builder.Services.AddSingleton(sp =>
        {
            var events = sp.GetRequiredService<StoreReads>().Events;
            return new CaseMappingSource(events.CaseMappingAsync, events.CaseMappingNowAsync);
        });
        builder.Services.AddScoped<AlertAccess>();
        builder.Services.AddScoped<ReportAccess>();
        builder.Services.AddOptions<AlertRunAsOptions>().Configure<IOptions<AuthOptions>>((runAs, auth) => runAs.Enforced = auth.Value.Enabled);
        builder.Services.AddScoped<IEventQuery>(sp => new ScopedEventQuery(sp.GetRequiredService<StoreReads>().Events, sp.GetRequiredService<RequestAccessScope>()));
        builder.Services.AddScoped<ITraceQuery>(sp => new ScopedTraceQuery(sp.GetRequiredService<StoreReads>().Traces, sp.GetRequiredService<RequestAccessScope>()));
        builder.Services.AddScoped<IMetricQuery>(sp => new ScopedMetricQuery(sp.GetRequiredService<StoreReads>().Metrics, sp.GetRequiredService<RequestAccessScope>()));
        builder.Services.AddScoped<IProfileQuery>(sp => new ScopedProfileQuery(sp.GetRequiredService<StoreReads>().Profiles, sp.GetRequiredService<RequestAccessScope>()));
        builder.Services.AddScoped<IServicePerformanceQuery>(sp =>
            new ScopedServicePerformanceQuery(sp.GetRequiredService<StoreReads>().ServicePerformance, sp.GetRequiredService<RequestAccessScope>()));
        builder.Services.AddScoped<IErrorGroupQuery>(sp =>
            new ScopedErrorGroupQuery(sp.GetRequiredService<StoreReads>().ErrorGroups, sp.GetRequiredService<RequestAccessScope>()));
        return builder;
    }

    /// <summary>
    /// Refuses (403) a request to a <see cref="DataAccess.Resources"/>, <see cref="DataAccess.Series"/>,
    /// <see cref="DataAccess.Unfiltered"/> or <see cref="DataAccess.Unrestricted"/> endpoint the caller's scope can't be applied to, or to one made from an attribute the scope hides (its
    /// <see cref="DataAccessMetadata.Sources"/>, <see cref="DataAccess.Scoped"/> ones too), before it runs; answers a
    /// read a scoped service refused (<see cref="AccessDeniedException"/>) with a 403, and a query a read refused
    /// (<see cref="TqlException"/>: a hidden attribute) with a 400 saying where. After authorization: the caller is known.
    /// </summary>
    public static WebApplication UseAccessControl(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var metadata = http.GetEndpoint()?.Metadata.GetMetadata<DataAccessMetadata>();
            try
            {
                if (metadata?.Access is DataAccess.Resources or DataAccess.Series or DataAccess.Unfiltered or DataAccess.Unrestricted || metadata is { Access: DataAccess.Scoped, Sources.Count: > 0 })
                {
                    var scope = await http.RequestServices.GetRequiredService<RequestAccessScope>().GetAsync(http.RequestAborted);
                    var need = metadata.Access switch
                    {
                        DataAccess.Resources => AccessNeed.Resources,
                        DataAccess.Unfiltered => AccessNeed.Unfiltered,
                        DataAccess.Series => AccessNeed.Series,
                        DataAccess.Unrestricted => AccessNeed.Unrestricted,
                        _ => AccessNeed.Scoped,
                    };
                    scope.Demand(need, metadata.Sources ?? []);
                }

                await next(http);
            }
            catch (AccessDeniedException ex) when (!http.Response.HasStarted)
            {
                await Denied(ex.Message).ExecuteAsync(http);
            }
            catch (TqlException ex) when (!http.Response.HasStarted)
            {
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Invalid query",
                    detail: ex.Message,
                    extensions: new Dictionary<string, object?> { ["position"] = ex.Span.Start, ["length"] = ex.Span.Length }).ExecuteAsync(http);
            }
        });
        return app;
    }

    /// <summary>The 403 a refused read answers.</summary>
    public static IResult Denied(string? message = null) =>
        TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: message ?? AccessScope.DeniedMessage, extensions: new Dictionary<string, object?> { ["code"] = DeniedCode });

    /// <summary>The <c>code</c> of a refused read's problem.</summary>
    public const string DeniedCode = "access_policy";

    /// <summary>
    /// The scope of <paramref name="user"/>: a signed-in user's (by id and role; an Admin's is unrestricted), else a read
    /// API key's; everything with sign-in off. A caller that is neither reads nothing (403). With
    /// <paramref name="storedRole"/>, a user's role is read from the store rather than from <paramref name="user"/>: for
    /// a principal kept longer than a request (a live tail connection's), whose role may have changed since (refused
    /// when the user is now disabled, gone or without a role). A request's principal has it as stored: its sign-in is
    /// checked again, roles and all, on every request.
    /// </summary>
    public static async Task<AccessScope> ResolveAsync(
        ClaimsPrincipal user, AccessPolicyService policies, bool signInOn, CancellationToken cancellationToken, bool storedRole = false)
    {
        if (!signInOn)
        {
            return AccessScope.Unrestricted;
        }

        if (user.GetRole() is { } role)
        {
            var id = user.GetUserId()
                ?? throw new AccessDeniedException("Sign in again: your session doesn't say who you are.");
            return storedRole
                ? await policies.ScopeForStoredUserAsync(id, cancellationToken: cancellationToken)
                    ?? throw new AccessDeniedException("Sign in again: your account is disabled or has no role.")
                : await policies.ScopeForUserAsync(id, role, cancellationToken);
        }

        if (ApiKeyAuthentication.GetApiKeyId(user) is { } keyId)
        {
            return await policies.ScopeForApiKeyAsync(keyId, cancellationToken);
        }

        throw new AccessDeniedException("Sign in, or send an API key that can read.");
    }
}

/// <summary>
/// The caller's <see cref="AccessScope"/>, worked out once per request (when first needed) from the policies as stored
/// now. Only within a request: what reads on its own behalf uses <see cref="StoreReads"/> and applies a scope itself.
/// </summary>
public sealed class RequestAccessScope(IHttpContextAccessor accessor, AccessPolicyService policies, IOptions<AuthOptions> auth) : IAccessScopeSource
{
    private AccessScope? _scope;

    public async ValueTask<AccessScope> GetAsync(CancellationToken cancellationToken)
    {
        if (_scope is not null)
        {
            return _scope;
        }

        var http = accessor.HttpContext
            ?? throw new InvalidOperationException("The scoped read services serve requests: read through StoreReads, with a scope, elsewhere.");
        return _scope = await AccessControl.ResolveAsync(http.User, policies, auth.Value.Enabled, cancellationToken);
    }
}
