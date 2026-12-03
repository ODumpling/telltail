using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using DotNet.Testcontainers.Builders;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Testcontainers.Keycloak;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// OIDC sign-in against a real Keycloak container (realm from <c>telltail-realm.json</c>): the test client plays the
/// browser, filling in Keycloak's login form. Skipped when Docker isn't available.
/// </summary>
public sealed partial class KeycloakTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private KeycloakContainer? _keycloak;

    private TellTailFactory? _server;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (_keycloak is not null)
        {
            await _keycloak.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Signs_in_with_keycloak_and_maps_the_group_to_a_role()
    {
        try
        {
            _keycloak = new KeycloakBuilder("quay.io/keycloak/keycloak:26.4")
                .WithRealm(Path.Combine(AppContext.BaseDirectory, "telltail-realm.json"))
                .Build();
            await _keycloak.StartAsync(Ct);
        }
        catch (DockerUnavailableException)
        {
            Assert.Skip("Docker is not available.");
        }

        _server = TellTailFactory.With(new Dictionary<string, string>
        {
            ["Auth:Oidc:Authority"] = new Uri(new Uri(_keycloak.GetBaseAddress()), "realms/telltail").ToString(),
            ["Auth:Oidc:ClientId"] = "telltail",
            ["Auth:Oidc:ClientSecret"] = "keycloak-test-secret",
            ["Auth:Oidc:RequireHttpsMetadata"] = "false",
            ["Auth:Oidc:AutoProvision"] = "true",
            ["Auth:Oidc:Roles:Editor:0"] = "telltail-editors",
        });
        _server.CreateAuthenticatedClient();
        var browser = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var keycloak = new HttpClient(new BrowserCookies(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }));

        var start = await browser.GetAsync("/api/auth/oidc/login?redirect=/traces", Ct);
        var page = await keycloak.GetAsync(start.Headers.Location, Ct);
        while (page.StatusCode == HttpStatusCode.Found)
        {
            page = await keycloak.GetAsync(page.Headers.Location, Ct);
        }

        var loginPage = await page.EnsureSuccessStatusCode().Content.ReadAsStringAsync(Ct);
        var action = WebUtility.HtmlDecode(LoginFormAction().Match(loginPage).Groups[1].Value);
        var submitted = await keycloak.PostAsync(
            action,
            new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = "dana", ["password"] = "dana-password-1" }),
            Ct);
        Assert.Equal(HttpStatusCode.Found, submitted.StatusCode);
        var callback = submitted.Headers.Location!;
        Assert.Equal("/api/auth/oidc/callback", callback.AbsolutePath);

        var signedIn = await browser.GetAsync(callback.PathAndQuery, Ct);

        Assert.Equal("/traces", signedIn.Headers.Location!.OriginalString);
        var state = await browser.GetFromJsonAsync<AuthStateDto>("/api/auth/state", Ct);
        Assert.Equal(new UserDto("dana@example.test", "Editor"), state!.User);
    }

    /// <summary>
    /// Keeps cookies like a browser on <c>http://localhost</c>, where <c>Secure</c> cookies still work (Keycloak marks
    /// its login session cookies Secure; <see cref="CookieContainer"/> would never send them over HTTP).
    /// </summary>
    private sealed class BrowserCookies(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly Dictionary<string, string> _cookies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_cookies.Count > 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
            }

            var response = await base.SendAsync(request, cancellationToken);
            foreach (var header in response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [])
            {
                var pair = header.Split(';', 2)[0].Split('=', 2);
                _cookies[pair[0].Trim()] = pair[1];
            }

            return response;
        }
    }

    [GeneratedRegex("<form[^>]*id=\"kc-form-login\"[^>]*action=\"([^\"]+)\"")]
    private static partial Regex LoginFormAction();

    private sealed record AuthStateDto(bool Enabled, bool SetupRequired, UserDto? User);

    private sealed record UserDto(string UserName, string? Role);
}
