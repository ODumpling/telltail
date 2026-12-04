using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data;
using TellTail.Data.QueryHistory;
using TellTail.Data.Users;
using static TellTail.Server.QueryHistoryEndpoints;

namespace TellTail.IntegrationTests;

/// <summary>
/// Query history (<c>/api/query-history</c>): each user's recently run queries per kind (events, aggregates, traces),
/// newest first, deduplicated and capped; only valid TQL is kept; clearing is audited; deleting a user deletes theirs.
/// </summary>
public sealed class QueryHistoryTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TellTailFactory _server = new();

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Each_user_recalls_their_own_queries_newest_first_by_kind()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        await RecordAsync(admin, "events", "@Level = 'Error'");
        await RecordAsync(admin, "aggregates", "select count(*) group by time(5m)");
        await RecordAsync(admin, "traces", "@Duration > 500");
        await RecordAsync(admin, "events", "  'timeout'  ");
        await RecordAsync(viewer, "events", "@Service = 'checkout'");

        // Running a query again moves it to the top without a second copy, with its new run time.
        var first = (await ListAsync(admin)).Single(e => e.Query == "@Level = 'Error'");
        var again = await RecordAsync(admin, "events", "@Level = 'Error'");
        Assert.Equal("events", again.Kind);
        Assert.Equal("@Level = 'Error'", again.Query);
        Assert.True(again.RanAt >= first.RanAt);
        Assert.Equal(again.RanAt, (await ListAsync(admin))[0].RanAt);

        Assert.Equal(
            ["events: @Level = 'Error'", "events: 'timeout'", "traces: @Duration > 500", "aggregates: select count(*) group by time(5m)"],
            Describe(await ListAsync(admin)));
        Assert.Equal(
            ["events: @Level = 'Error'", "events: 'timeout'", "aggregates: select count(*) group by time(5m)"],
            Describe(await ListAsync(admin, "?kind=events&kind=aggregates")));
        Assert.Equal(["traces: @Duration > 500"], Describe(await ListAsync(admin, "?kind=traces")));
        Assert.Equal(["events: @Service = 'checkout'"], Describe(await ListAsync(viewer)));
    }

    [Fact]
    public async Task Only_valid_queries_of_their_kind_are_kept()
    {
        var admin = _server.CreateAuthenticatedClient();

        await AssertInvalidAsync(admin, new { kind = "logs", query = "'x'" }, "kind");
        await AssertInvalidAsync(admin, new { kind = "events", query = "   " }, "query");
        await AssertInvalidAsync(admin, new { kind = "events", query = "@Level = " }, "query");
        await AssertInvalidAsync(admin, new { kind = "events", query = "select count(*)" }, "query");
        await AssertInvalidAsync(admin, new { kind = "aggregates", query = "@Level = 'Error'" }, "query");
        await AssertInvalidAsync(admin, new { kind = "events", query = "'" + new string('a', 4100) + "'" }, "query");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/query-history?kind=logs", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync("/api/query-history?kind=logs", Ct)).StatusCode);

        Assert.Empty(await ListAsync(admin));
    }

    [Fact]
    public void The_stored_query_column_holds_the_longest_query_the_parser_accepts() =>
        Assert.Equal(TellTail.Query.TqlParser.MaxLength, QueryHistoryEntry.MaxQueryLength);

    [Fact]
    public async Task Each_kind_keeps_only_the_most_recent_queries()
    {
        var admin = _server.CreateAuthenticatedClient();
        await RecordAsync(admin, "traces", "@Status = 'Error'");
        for (var i = 0; i < QueryHistoryEntry.MaxPerKind + 5; i++)
        {
            await RecordAsync(admin, "events", $"n = {i}");
        }

        var events = await ListAsync(admin, "?kind=events");
        Assert.Equal(QueryHistoryEntry.MaxPerKind, events.Count);
        Assert.Equal($"n = {QueryHistoryEntry.MaxPerKind + 4}", events[0].Query);
        Assert.Equal("n = 5", events[^1].Query);
        Assert.Equal(["traces: @Status = 'Error'"], Describe(await ListAsync(admin, "?kind=traces")));

        // Concurrent runs can leave a duplicate or a row past the cap until the next run: each is listed once, within the cap.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var userId = await db.Users.Where(u => u.UserName == TellTailFactory.AdminUserName).Select(u => u.Id).SingleAsync(Ct);
            db.QueryHistory.AddRange(
                new QueryHistoryEntry { UserId = userId, Kind = QueryKind.Events, Query = "extra", RanAt = DateTimeOffset.UtcNow },
                new QueryHistoryEntry { UserId = userId, Kind = QueryKind.Events, Query = "extra", RanAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        events = await ListAsync(admin, "?kind=events");
        Assert.Equal(QueryHistoryEntry.MaxPerKind, events.Count);
        Assert.Equal(["extra", $"n = {QueryHistoryEntry.MaxPerKind + 4}"], events.Take(2).Select(e => e.Query));
        Assert.Equal("n = 6", events[^1].Query);

        // The next run trims storage back to the newest 50 distinct queries; the duplicate doesn't cost a distinct one.
        await RecordAsync(admin, "events", "next = 1");
        events = await ListAsync(admin, "?kind=events");
        Assert.Equal(["next = 1", "extra"], events.Take(2).Select(e => e.Query));
        Assert.Equal("n = 7", events[^1].Query);
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            Assert.Equal(QueryHistoryEntry.MaxPerKind, await db.QueryHistory.CountAsync(q => q.Kind == QueryKind.Events, Ct));
        }
    }

    [Fact]
    public async Task Clearing_deletes_the_callers_queries_of_the_given_kinds_and_is_audited()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer, "vera");
        await RecordAsync(admin, "events", "'a'");
        await RecordAsync(admin, "aggregates", "select count(*)");
        await RecordAsync(admin, "traces", "'b'");
        await RecordAsync(viewer, "events", "'mine'");
        await RecordAsync(viewer, "traces", "'also mine'");

        Assert.Equal(HttpStatusCode.NoContent, (await viewer.DeleteAsync("/api/query-history?kind=events&kind=aggregates", Ct)).StatusCode);
        Assert.Equal(["traces: 'also mine'"], Describe(await ListAsync(viewer)));
        Assert.Equal(3, (await ListAsync(admin)).Count);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/query-history", Ct)).StatusCode);
        Assert.Empty(await ListAsync(admin));
        Assert.Single(await ListAsync(viewer));

        var audit = (await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=query_history", Ct)).GetProperty("entries").EnumerateArray()
            .Select(e => (Actor: e.GetProperty("actor").GetProperty("name").GetString(), Details: e.GetProperty("details").GetString()))
            .ToList();
        Assert.Contains(("vera", "1 query (events, aggregates)"), audit);
        Assert.Contains(("admin", "3 queries (all kinds)"), audit);
    }

    [Fact]
    public async Task Deleting_a_user_deletes_their_history()
    {
        var admin = _server.CreateAuthenticatedClient();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer, "gone");
        await RecordAsync(viewer, "events", "'x'");
        await RecordAsync(admin, "events", "'kept'");
        var users = (await admin.GetFromJsonAsync<JsonElement>("/api/users", Ct)).EnumerateArray();
        var id = users.Single(u => u.GetProperty("userName").GetString() == "gone").GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/users/{id}", Ct)).StatusCode);

        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
        Assert.Equal(["'kept'"], await db.QueryHistory.Select(q => q.Query).ToListAsync(Ct));
    }

    [Fact]
    public async Task With_sign_in_off_everyone_shares_one_history()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
        var first = server.CreateClient();
        first.DefaultRequestHeaders.Add(TellTail.Server.UserAuthentication.CsrfHeader, "1");
        var second = server.CreateClient();

        await RecordAsync(first, "events", "'shared'");

        Assert.Equal(["events: 'shared'"], Describe(await ListAsync(second)));
    }

    [Fact]
    public async Task With_sign_in_turned_off_a_leftover_sign_in_cookie_uses_the_shared_history()
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        try
        {
            string cookie;
            await using (var first = TellTailFactory.WithDataPath(dataPath))
            {
                cookie = await first.SignInCookieAsync(Role.Viewer, "kept");
                await RecordAsync(WithCookie(first, cookie), "events", "'private'");
            }

            SqliteConnection.ClearAllPools();
            await using var server = TellTailFactory.WithDataPath(dataPath, new Dictionary<string, string> { ["Auth:Enabled"] = "false" });
            var client = WithCookie(server, cookie);

            Assert.Empty(await ListAsync(client));
            await RecordAsync(client, "events", "'shared'");
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/query-history", Ct)).StatusCode);

            await using var scope = server.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            Assert.Equal(["'private'"], await db.QueryHistory.Select(q => q.Query).ToListAsync(Ct));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dataPath, recursive: true);
        }
    }

    private static HttpClient WithCookie(TellTailFactory server, string cookie)
    {
        var client = server.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        client.DefaultRequestHeaders.Add(TellTail.Server.UserAuthentication.CsrfHeader, "1");
        return client;
    }

    private static async Task<QueryHistoryDto> RecordAsync(HttpClient client, string kind, string query)
    {
        var response = await client.PostAsJsonAsync("/api/query-history", new { kind, query }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<QueryHistoryDto>(Ct))!;
    }

    private static async Task<List<QueryHistoryDto>> ListAsync(HttpClient client, string query = "") =>
        (await client.GetFromJsonAsync<List<QueryHistoryDto>>($"/api/query-history{query}", Ct))!;

    private static string[] Describe(IEnumerable<QueryHistoryDto> entries) => [.. entries.Select(e => $"{e.Kind}: {e.Query}")];

    private static async Task AssertInvalidAsync(HttpClient client, object body, string field)
    {
        var response = await client.PostAsJsonAsync("/api/query-history", body, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _), field);
    }
}
