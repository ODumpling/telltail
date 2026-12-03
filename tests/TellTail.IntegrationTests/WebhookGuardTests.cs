using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TellTail.Alerts;
using TellTail.Alerts.Webhooks;

namespace TellTail.IntegrationTests;

/// <summary>
/// HTTP channels (webhook, Slack, Teams) can't be pointed at the server's own host or cloud metadata (SSRF), with
/// default settings.
/// </summary>
public sealed class WebhookGuardTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(AlertTests.Settings(allowLoopback: false));
    private WebhookReceiver _receiver = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _receiver = await WebhookReceiver.StartAsync();
        _client = _server.CreateAuthenticatedClient();
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    private static object Channel(string url, string kind = "webhook") => new { name = "x", kind, url };

    [Theory]
    [InlineData("http://127.0.0.1:9/hook", "loopback")]
    [InlineData("http://[::1]:9/hook", "loopback", "slack")]
    [InlineData("http://169.254.169.254/latest/meta-data", "link-local", "teams")]
    [InlineData("http://[::ffff:169.254.169.254]/", "link-local")]
    [InlineData("http://0.0.0.0/", "link-local")]
    [InlineData("file:///etc/passwd", "http://")]
    [InlineData("gopher://example.com/", "http://", "slack")]
    [InlineData("/relative", "http://")]
    public async Task Blocked_urls_are_rejected_on_save(string url, string reason, string kind = "webhook")
    {
        var response = await _client.PostAsJsonAsync("/api/alerts/channels", Channel(url, kind), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(reason, problem.GetProperty("errors").GetProperty("url")[0].GetString());
    }

    [Theory]
    [InlineData("webhook")]
    [InlineData("slack")]
    [InlineData("teams")]
    public async Task Names_resolving_to_blocked_addresses_are_refused_at_connect_time(string kind)
    {
        var port = new Uri(_receiver.Url).Port;
        var created = await _client.PostAsJsonAsync("/api/alerts/channels", Channel($"http://localhost:{port}/hook", kind), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        var result = await (await _client.PostAsync($"/api/alerts/channels/{id}/test", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.False(result.GetProperty("delivered").GetBoolean());
        Assert.Contains("loopback", result.GetProperty("error").GetString());
        Assert.Empty(_receiver.Deliveries);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("fd12::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.100.100.200", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("fd20:ce::254", false)]
    [InlineData("fe80::1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("64:ff9b::a9fe:a9fe", false)]
    [InlineData("2002:a9fe:a9fe::1", false)]
    public void Default_policy(string address, bool allowed) =>
        Assert.Equal(allowed, new WebhookAddressPolicy(new WebhookOptions()).Check(IPAddress.Parse(address)) is null);

    [Fact]
    public void Policy_switches_and_network_lists()
    {
        var strict = new WebhookAddressPolicy(new WebhookOptions { AllowPrivateNetworks = false, DeniedNetworks = ["8.8.8.0/24"] });
        Assert.Contains("private", strict.Check(IPAddress.Parse("10.0.0.1")));
        Assert.Contains("DeniedNetworks", strict.Check(IPAddress.Parse("8.8.8.8")));
        Assert.Null(strict.Check(IPAddress.Parse("8.8.4.4")));

        var loose = new WebhookAddressPolicy(new WebhookOptions { AllowLoopback = true, AllowedNetworks = ["169.254.10.0/24"] });
        Assert.Null(loose.Check(IPAddress.Parse("127.0.0.1")));
        Assert.Null(loose.Check(IPAddress.Parse("169.254.10.5")));
        Assert.NotNull(loose.Check(IPAddress.Parse("169.254.169.254")));

        var nat64 = new WebhookAddressPolicy(new WebhookOptions { DeniedNetworks = ["64:ff9b::/96"] });
        Assert.NotNull(nat64.Check(IPAddress.Parse("64:ff9b::808:808")));

        Assert.Throws<InvalidOperationException>(() => new WebhookAddressPolicy(new WebhookOptions { AllowedNetworks = ["nope"] }));
    }
}
