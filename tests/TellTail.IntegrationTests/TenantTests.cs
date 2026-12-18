using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Tenants' lives (<c>Tenants:Enabled</c>): created, served, disabled, enabled and deleted by super-admins, on the embedded stores.</summary>
public sealed class TenantTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = TellTailFactory.With(Tenancy.Settings());

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    [Fact]
    public async Task A_tenant_is_created_with_an_admin_and_serves_its_own_data()
    {
        var root = await _server.SuperAdminAsync();
        var acme = await _server.CreateTenantAsync(root, "acme", "Acme Inc.");
        var key = await Tenancy.ApiKeyAsync(acme);

        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(_server.Tenant("acme"), key, "hello from acme"));
        Assert.Equal(["hello from acme"], await Tenancy.MessagesAsync(acme));
        Assert.Empty(await Tenancy.MessagesAsync(_server.CreateAuthenticatedClient()));

        var list = await root.GetFromJsonAsync<JsonElement>("/api/tenants", Ct);
        var tenant = Assert.Single(list.GetProperty("tenants").EnumerateArray());
        Assert.Equal("acme", tenant.GetProperty("slug").GetString());
        Assert.Equal("running", tenant.GetProperty("status").GetString());
    }
}
