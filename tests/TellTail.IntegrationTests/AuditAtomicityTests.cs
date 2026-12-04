using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Audit;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>
/// A dashboard, alert or signal change and its audit entry commit together: when the entry can't be written, the change
/// isn't saved either.
/// </summary>
public sealed class AuditAtomicityTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FailingAuditLog _audit = new();

    private readonly TellTailFactory _server;

    public AuditAtomicityTests() =>
        _server = TellTailFactory.With(
            new Dictionary<string, string> { ["Alerts:Enabled"] = "false" },
            services => services.AddSingleton<IAuditLog>(_audit));

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Theory]
    [InlineData("/api/dashboards")]
    [InlineData("/api/alerts")]
    [InlineData("/api/signals")]
    [InlineData("/api/alerts/channels")]
    public async Task A_change_whose_audit_entry_fails_is_not_saved(string path)
    {
        var client = _server.CreateAuthenticatedClient();
        object Body(string title) => path switch
        {
            "/api/dashboards" => new
            {
                title,
                panels = new[] { new { title = "Errors", query = "select count(*) group by time(5m)", visualization = "chart", width = 12, height = 2 } },
            },
            // A new URL also resets the rules' delivery state for it, in the same transaction.
            "/api/alerts/channels" => new { name = title, kind = "webhook", url = $"https://hooks.example.com/{title}" },
            "/api/alerts" => new { title, query = "@Level = 'Error'", @operator = ">", threshold = 3, window = "1m", interval = "10s", suppressFor = "5m" },
            _ => new { title, filter = "@Level = 'Error'" },
        };

        var created = await client.PostAsJsonAsync(path, Body("Kept"), Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();

        using (_audit.Fail())
        {
            Assert.Equal(HttpStatusCode.InternalServerError, await StatusOf(() => client.PostAsJsonAsync(path, Body("Lost"), Ct)));
            Assert.Equal(HttpStatusCode.InternalServerError, await StatusOf(() => client.PutAsJsonAsync($"{path}/{id}", Body("Renamed"), Ct)));
            if (path == "/api/alerts")
            {
                Assert.Equal(HttpStatusCode.InternalServerError, await StatusOf(() => client.PutAsJsonAsync($"{path}/{id}/muted", new { muted = true }, Ct)));
            }

            Assert.Equal(HttpStatusCode.InternalServerError, await StatusOf(() => client.DeleteAsync($"{path}/{id}", Ct)));
        }

        var list = await client.GetFromJsonAsync<List<JsonElement>>(path, Ct);
        var only = Assert.Single(list!);
        Assert.Equal(id, only.GetProperty("id").GetInt32());
        Assert.Equal("Kept", only.GetProperty(path == "/api/alerts/channels" ? "name" : "title").GetString());
        if (path == "/api/alerts")
        {
            Assert.False(only.GetProperty("muted").GetBoolean());
        }
    }

    /// <summary>The response status; an exception the test server rethrows counts as a 500.</summary>
    private static async Task<HttpStatusCode> StatusOf(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            return (await send()).StatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HttpStatusCode.InternalServerError;
        }
    }

    /// <summary>Accepts entries, or (inside <see cref="Fail"/>) throws as a lost database connection would.</summary>
    private sealed class FailingAuditLog : IAuditLog
    {
        private volatile bool _failing;

        public IDisposable Fail()
        {
            _failing = true;
            return new Restore(this);
        }

        public Task RecordAsync(
            string action,
            AuditTarget? target = null,
            string? details = null,
            AuditOutcome outcome = AuditOutcome.Success,
            AuditActor? actor = null,
            CancellationToken cancellationToken = default) =>
            _failing ? throw new InvalidOperationException($"Audit store unavailable ({action}).") : Task.CompletedTask;

        private sealed class Restore(FailingAuditLog log) : IDisposable
        {
            public void Dispose() => log._failing = false;
        }
    }
}
