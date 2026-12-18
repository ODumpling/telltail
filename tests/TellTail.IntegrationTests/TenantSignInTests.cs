using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Single sign-on is a tenant's own: set up for it, on its host, for its users.</summary>
public sealed class TenantSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Single_sign_on_is_set_up_tenant_by_tenant_and_a_sign_in_ends_where_it_began()
    {
        var provider = new FakeOidcProvider();
        var settings = Tenancy.Settings();
        foreach (var slug in new[] { "acme", "globex" })
        {
            var prefix = $"Tenants:Settings:{slug}:Auth:Oidc:";
            settings[$"{prefix}Authority"] = FakeOidcProvider.Issuer;
            settings[$"{prefix}ClientId"] = FakeOidcProvider.ClientId;
            settings[$"{prefix}ClientSecret"] = FakeOidcProvider.ClientSecret;
            settings[$"{prefix}DisplayName"] = $"{slug} SSO";
            settings[$"{prefix}AutoProvision"] = "true";
        }

        await using var server = TellTailFactory.With(settings);
        server.Services.GetRequiredService<TenantApps>().ConfigureServices = (services, _) =>
            services.Configure<OpenIdConnectOptions>(OidcAuthentication.Scheme, o => o.BackchannelHttpHandler = provider);
        var root = await server.SuperAdminAsync();
        var admins = new Dictionary<string, HttpClient>();
        foreach (var slug in new[] { "acme", "globex", "umbrella" })
        {
            admins[slug] = await server.CreateTenantAsync(root, slug);
        }

        // Offered where it is set up, and nowhere else: not by another tenant, the default one or the console.
        Assert.Equal("acme SSO", await Offered(server.Tenant("acme")));
        Assert.Equal("globex SSO", await Offered(server.Tenant("globex")));
        foreach (var client in new[] { server.Tenant("umbrella"), server.CreateClient() })
        {
            Assert.Null(await Offered(client));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/auth/oidc/login", Ct)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await server.At(Tenancy.ConsoleHost).GetAsync("/api/auth/oidc/login", Ct)).StatusCode);

        // A sign-in begun at acme, finished at globex with the very cookies: refused, and nobody is made there.
        var (browser, callback) = await BeginAsync("acme");
        var stolen = server.Tenant("globex", cookies: false);
        stolen.DefaultRequestHeaders.Add("Cookie", browser.Cookies);
        Assert.Equal("/login?error=failed", (await stolen.GetAsync(callback, Ct)).Headers.Location!.OriginalString);
        Assert.Equal([TellTailFactory.AdminUserName], await UsersAsync("globex"));

        // Where it began, it works, for that tenant.
        (browser, callback) = await BeginAsync("acme");
        Assert.Equal("/events", (await browser.Client.GetAsync(callback, Ct)).Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await browser.Client.GetAsync("/api/events", Ct)).StatusCode);
        Assert.Equal([TellTailFactory.AdminUserName, "dana"], await UsersAsync("acme"));
        Assert.Equal([TellTailFactory.AdminUserName], await UsersAsync("globex"));
        Assert.Equal([TellTailFactory.AdminUserName], await UsersAsync("umbrella"));

        async Task<((HttpClient Client, string Cookies) Browser, string Callback)> BeginAsync(string slug)
        {
            var client = server.Tenant(slug);
            var start = await client.GetAsync("/api/auth/oidc/login?redirect=/events", Ct);
            var authorize = HttpUtility.ParseQueryString(start.Headers.Location!.Query);
            Assert.Equal($"http://{slug}.{Tenancy.Domain}/api/auth/oidc/callback", authorize["redirect_uri"]);
            var identity = new Dictionary<string, object> { ["sub"] = "u1", ["email"] = "dana@corp.test", ["email_verified"] = false, ["preferred_username"] = "dana" };
            var code = provider.IssueCode(identity, authorize["nonce"]!, authorize["code_challenge"]!);
            return (
                (client, string.Join("; ", start.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]))),
                $"/api/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(authorize["state"]!)}");
        }

        async Task<List<string>> UsersAsync(string slug) =>
            [.. (await admins[slug].GetFromJsonAsync<JsonElement>("/api/users", Ct)).EnumerateArray().Select(u => u.GetProperty("userName").GetString()!).Order()];

        static async Task<string?> Offered(HttpClient client) =>
            (await client.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).TryGetProperty("oidc", out var oidc) && oidc.ValueKind == JsonValueKind.Object
                ? oidc.GetProperty("displayName").GetString()
                : null;
    }
}
