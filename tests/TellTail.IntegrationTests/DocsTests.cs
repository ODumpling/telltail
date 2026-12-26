using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Docs;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// The docs site's reference pages match the server: <c>reference/api.md</c> lists exactly the mapped endpoints, and
/// <c>reference/configuration.md</c> lists every options setting with its default.
/// </summary>
public sealed partial class DocsTests : IAsyncDisposable
{
    private const string ApiPage = "reference/api.md";
    private const string ConfigPage = "reference/configuration.md";

    /// <summary>Settings read directly from configuration (<c>PropertyCatalogCache</c>) rather than bound to an options class.</summary>
    private static readonly Dictionary<string, string?> Unbound = new()
    {
        ["Query:Properties:SampleSize"] = EventSearch.MaxLimit.ToString(CultureInfo.InvariantCulture),
        ["Query:Properties:CacheDuration"] = Format(PropertyCatalogCache.DefaultCacheDuration),
    };

    // OIDC (the console's too), SAML and Windows sign-in on, so their conditionally mapped endpoints are in the route table (the providers are
    // never contacted).
    private readonly TellTailFactory _server = TellTailFactory.With(new Dictionary<string, string>
    {
        ["Auth:Oidc:Authority"] = FakeOidcProvider.Issuer,
        ["Auth:Oidc:ClientId"] = FakeOidcProvider.ClientId,
        ["Auth:Saml:IdpEntityId"] = FakeSamlIdp.EntityId,
        ["Auth:Saml:IdpSsoUrl"] = FakeSamlIdp.SsoUrl,
        ["Auth:Saml:IdpCertificate"] = FakeSamlIdp.CreateCertificate("idp.test").ExportCertificatePem(),
        ["Auth:Saml:BaseUrl"] = FakeSamlIdp.BaseUrl,
        ["Auth:Windows:Enabled"] = "true",
        ["Auth:Windows:Realms:0"] = "CORP.EXAMPLE.COM",
        // Tenants on, so there is a console, whose endpoints are documented too.
        ["Tenants:Enabled"] = "true",
        ["Tenants:BaseDomain"] = Tenancy.Domain,
        ["Tenants:Console:Oidc:Authority"] = FakeOidcProvider.Issuer,
        ["Tenants:Console:Oidc:ClientId"] = FakeOidcProvider.ClientId,
        ["Tenants:Console:Oidc:SuperAdminGroups:0"] = "super-admins",
        ["Tenants:Console:Saml:IdpEntityId"] = FakeSamlIdp.EntityId,
        ["Tenants:Console:Saml:IdpSsoUrl"] = FakeSamlIdp.SsoUrl,
        ["Tenants:Console:Saml:IdpCertificate"] = FakeSamlIdp.CreateCertificate("idp.test").ExportCertificatePem(),
        ["Tenants:Console:Saml:SuperAdminGroups:0"] = "super-admins",
    });

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Fact]
    public async Task Api_reference_lists_exactly_the_mapped_endpoints()
    {
        await _server.ConsoleAsync();
        var console = _server.Services.GetRequiredService<TenantSupervisor>().Console!.Services;
        var endpoints = new[] { _server.Services, console }.SelectMany(s => s.GetRequiredService<EndpointDataSource>().Endpoints)
            .OfType<RouteEndpoint>()
            // The SPA fallback and gRPC's catch-alls for unknown services/methods aren't API.
            .Where(e => !e.RoutePattern.RawText!.Contains('*') && !e.RoutePattern.RawText.Contains("unimplemented", StringComparison.OrdinalIgnoreCase))
            .Select(e => (Methods: e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods, Path: Normalize(e.RoutePattern.RawText!)))
            .ToList();
        var mapped = endpoints.Where(e => e.Methods is not null).SelectMany(e => e.Methods!.Select(m => $"{m} {e.Path}")).ToHashSet();
        // Endpoints without method metadata (health checks, gRPC and hub plumbing) answer any method: document one or more.
        var anyMethod = endpoints.Where(e => e.Methods is null).Select(e => e.Path).ToHashSet();

        var documented = DocsSite.TableRows(DocsSite.Read(ApiPage))
            .Where(r => r.Length >= 3 && r[1].StartsWith("`/", StringComparison.Ordinal))
            .SelectMany(r => DocsSite.CodeSpans(r[0]).Select(m => $"{m} {DocsSite.CodeSpans(r[1])[0]}"))
            .ToHashSet();
        var documentedPaths = documented.Select(d => d[(d.IndexOf(' ') + 1)..]).ToHashSet();

        var missing = mapped.Except(documented).Concat(anyMethod.Except(documentedPaths).Select(p => $"(any method) {p}")).Order().ToList();
        var stale = documented.Except(mapped).Where(d => !anyMethod.Contains(d[(d.IndexOf(' ') + 1)..])).Order().ToList();
        Assert.True(missing.Count == 0, $"{ApiPage}: endpoints not documented:\n{string.Join('\n', missing)}");
        Assert.True(stale.Count == 0, $"{ApiPage}: documented endpoints that don't exist:\n{string.Join('\n', stale)}");
    }

    [Fact]
    public void Configuration_reference_lists_every_setting_with_its_default()
    {
        var expected = OptionsTypes().SelectMany(t => Settings(t.Section, t.Type, Activator.CreateInstance(t.Type)))
            .Concat(Unbound.Select(u => (u.Key, Default: u.Value)))
            .ToDictionary(s => s.Key, s => s.Default);
        var documented = DocsSite.TableRows(DocsSite.Read(ConfigPage))
            .Where(r => r.Length == 3 && DocsSite.CodeSpans(r[0]) is [var key] && key.Contains(':'))
            .ToDictionary(r => DocsSite.CodeSpans(r[0])[0], r => DocsSite.CodeSpans(r[1]) is [var value] ? value : null);

        var problems = new List<string>();
        foreach (var (key, value) in expected)
        {
            if (!documented.TryGetValue(key, out var shown))
            {
                problems.Add($"missing: | `{key}` | {(value is null ? "—" : $"`{value}`")} | ... |");
            }
            else if (shown != value)
            {
                problems.Add($"wrong default for {key}: documented {shown ?? "—"}, code {value ?? "—"}");
            }
        }

        problems.AddRange(documented.Keys.Where(k => !expected.ContainsKey(k)).Select(k => $"no such setting: {k}"));
        Assert.True(problems.Count == 0, $"{ConfigPage}:\n{string.Join('\n', problems)}");
    }

    // /api/alerts/{id:int} → /api/alerts/{id}; /api/alerts/ (a group root) → /api/alerts
    private static string Normalize(string pattern) => "/" + RouteConstraint().Replace(pattern.Trim('/'), "}");

    /// <summary>Every setting there is, as <c>Section:Key</c> (an item of a list as <c>&lt;n&gt;</c>).</summary>
    internal static IReadOnlyList<string> SettingKeys() =>
        [.. OptionsTypes().SelectMany(t => Settings(t.Section, t.Type, Activator.CreateInstance(t.Type))).Select(s => s.Key).Concat(Unbound.Keys).Distinct()];

    /// <summary>Every public class in a TellTail assembly with a <c>SectionName</c> constant is bound from configuration.</summary>
    private static IEnumerable<(string Section, Type Type)> OptionsTypes()
    {
        var assemblies = new Dictionary<string, Assembly>();
        var pending = new Stack<Assembly>([typeof(Program).Assembly]);
        while (pending.TryPop(out var assembly))
        {
            if (assemblies.TryAdd(assembly.GetName().Name!, assembly))
            {
                foreach (var reference in assembly.GetReferencedAssemblies().Where(a => a.Name!.StartsWith("TellTail.", StringComparison.Ordinal)))
                {
                    pending.Push(Assembly.Load(reference));
                }
            }
        }

        return assemblies.Values.SelectMany(a => a.GetExportedTypes())
            .Select(t => (Type: t, Field: t.GetField("SectionName", BindingFlags.Public | BindingFlags.Static)))
            .Where(t => t.Type.IsClass && t.Field is { IsLiteral: true })
            .Select(t => ((string)t.Field!.GetRawConstantValue()!, t.Type));
    }

    /// <summary>Settable public properties as <c>Section:Key</c> → default, walking into nested options objects.</summary>
    private static IEnumerable<(string Key, string? Default)> Settings(string prefix, Type type, object? instance)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.SetMethod?.IsPublic == true))
        {
            var key = $"{prefix}:{property.Name}";
            var value = property.GetValue(instance);
            var t = property.PropertyType;
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                yield return ($"{key}:<{Singular(property.Name)}>", null);
            }
            else if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>) && t.GetGenericArguments()[0] is { IsClass: true } item
                && item != typeof(string))
            {
                // A list of options objects (Ingest:Syslog:Listeners:<n>:Port): each item's settings, with an item's defaults.
                foreach (var nested in Settings($"{key}:<n>", item, Activator.CreateInstance(item)))
                {
                    yield return nested;
                }
            }
            else if (t.IsClass && t != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(t))
            {
                foreach (var nested in Settings(key, t, value))
                {
                    yield return nested;
                }
            }
            else
            {
                yield return (key, Format(value));
            }
        }
    }

    // Roles → Role, Properties → Property.
    private static string Singular(string name) =>
        name.EndsWith("ies", StringComparison.Ordinal) ? name[..^3] + "y" : name.EndsWith('s') ? name[..^1] : name;

    private static string? Format(object? value) => value switch
    {
        null or "" => null,
        bool b => b ? "true" : "false",
        TimeSpan span => span.ToString("c", CultureInfo.InvariantCulture) is var c && c.Contains('.', StringComparison.Ordinal) && c.LastIndexOf('.') > c.LastIndexOf(':') ? c.TrimEnd('0') : c,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    [GeneratedRegex(@":[^}]*\}")]
    private static partial Regex RouteConstraint();
}
