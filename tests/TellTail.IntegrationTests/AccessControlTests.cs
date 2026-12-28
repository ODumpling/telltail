using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Alerts;
using TellTail.Alerts.Anomaly;
using TellTail.Core.Access;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Traces;
using TellTail.Data;
using TellTail.Data.Access;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Access policies (#181) over HTTP: managing them, and each read path a restricted user or read API key has, narrowed
/// to the rows its policies allow and without the attributes they hide. How the stores apply a scope is in
/// <see cref="StorageConformanceTests{TBackend}"/> (Access), on every store.
/// </summary>
public sealed partial class AccessControlTests : IAsyncDisposable
{
    private const string Password = TellTailFactory.AdminPassword;
    private const string Range = "from=2026-12-03T09:00:00Z&to=2026-12-03T11:00:00Z";
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PolicyReads _policyReads = new();
    private readonly TellTailFactory _server;
    private readonly HttpClient _admin;

    public AccessControlTests()
    {
        _server = TellTailFactory.With(
            AlertTests.Settings(),
            services =>
            {
                services.ConfigureDbContext<SqliteMetadataDbContext>(o => o.AddInterceptors(_policyReads));
                // The embedded store, saying it changes case as _storeCase does, and now as _storeCaseNow does (when set),
                // or later (_storeCasePending; AccessControlTests.StoreKey).
                services.ReadEventsWith(sp => new StoreCase(
                    sp.GetRequiredService<DuckDbEventStore>(),
                    now => _storeCasePending?.Task ?? Task.FromResult(
                        _storeCaseFails ? throw new InvalidOperationException("The store couldn't say how it changes case.") : now ? StoreCaseNow() : _storeCase)));
            });
        _admin = _server.CreateAuthenticatedClient();
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }

    // Tenants a and b; an Email on most, a host on the api ones.
    private const string Sample =
        """
        [
          { "timestamp": "2026-12-03T10:00:00Z", "level": "Information", "message": "order placed", "service": "api", "Tenant": "a", "Email": "a1@example.com", "resource": { "host.name": "h1" } },
          { "timestamp": "2026-12-03T10:00:01Z", "level": "Error", "message": "order failed", "service": "api", "Tenant": "b", "Email": "b1@example.com", "resource": { "host.name": "h2" } },
          { "timestamp": "2026-12-03T10:00:02Z", "level": "Information", "message": "page viewed", "service": "web", "Tenant": "a", "Email": "a2@example.com" },
          { "timestamp": "2026-12-03T10:00:03Z", "level": "Error", "message": "secret b", "service": "web", "Tenant": "b" }
        ]
        """;

    private static object TenantA(string[]? roles = null, string[]? users = null, int[]? keys = null) => new
    {
        name = "Tenant A",
        description = "Only tenant a, without emails or hosts",
        filter = "Tenant = 'a'",
        hiddenAttributes = new[] { "Email", "@Resource.host.name" },
        roles = roles ?? [Role.Viewer],
        userIds = users ?? [],
        apiKeyIds = keys ?? [],
    };

    [Fact]
    public async Task Admin_creates_validates_changes_and_deletes_policies()
    {
        var viewer = await CreateUserAsync("vic", Role.Viewer);
        var key = await CreateKeyAsync(["read"]);
        var browserKey = (await (await _admin.PostAsJsonAsync("/api/apikeys", new { title = "shop", @public = true, allowedOrigins = new[] { "https://shop.example.com" } }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("apiKey").GetProperty("id").GetInt32();

        await AssertInvalidAsync(new { name = "" }, "name");
        await AssertInvalidAsync(new { name = "x", filter = "Tenant = " }, "filter");
        await AssertInvalidAsync(new { name = "x", filter = "select count(*)" }, "filter");
        await AssertInvalidAsync(new { name = "x", filter = "Tenant = 'a' | stats count(*)" }, "filter");
        await AssertInvalidAsync(new { name = "x", filter = "$kb > 1" }, "filter");
        // Spans have no message template: a filter must suit both.
        await AssertInvalidAsync(new { name = "x", filter = "@MessageTemplate = 'x'" }, "filter");
        // What a policy lets through doesn't change with time, nor with the engine that reads it.
        await AssertInvalidAsync(new { name = "x", filter = "@Timestamp >= now() - 1h" }, "filter", "now()");
        await AssertInvalidAsync(new { name = "x", filter = "Tenant = 'a' or not (@Timestamp < now())" }, "filter", "now()");
        await AssertInvalidAsync(new { name = "x", filter = @"Tenant matches '^\p{L}+$'" }, "filter", "(?i)");
        await AssertInvalidAsync(new { name = "x", filter = "extract(Tenant, '(?i)(é)') = 'é'" }, "filter", "(?i)");
        await AssertInvalidAsync(new { name = "x", hiddenAttributes = new[] { "user.email" } }, "hiddenAttributes", "`user.email`");
        await AssertInvalidAsync(new { name = "x", hiddenAttributes = new[] { "@Service" } }, "hiddenAttributes");
        await AssertInvalidAsync(new { name = "x", hiddenAttributes = new[] { "Email = 'x'" } }, "hiddenAttributes");
        await AssertInvalidAsync(new { name = "x", roles = new[] { "Admin" } }, "roles", "never restricted");
        await AssertInvalidAsync(new { name = "x", userIds = new[] { "no such user" } }, "userIds");
        await AssertInvalidAsync(new { name = "x", apiKeyIds = new[] { 9999 } }, "apiKeyIds");
        await AssertInvalidAsync(new { name = "x", apiKeyIds = new[] { browserKey } }, "apiKeyIds");

        var created = await _admin.PostAsJsonAsync("/api/access-policies", new
        {
            name = "  Tenant A ",
            filter = "Tenant = 'a'",
            hiddenAttributes = new[] { "Email", " `user.email` ", "Email", "@Resource.host.name" },
            roles = new[] { "viewer", "Editor" },
            userIds = new[] { viewer },
            apiKeyIds = new[] { key.Id },
        }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var policy = (await created.Content.ReadFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>(Ct))!;
        Assert.Equal(("Tenant A", "Tenant = 'a'", 1, (string?)null), (policy.Name, policy.Filter, policy.Version, policy.Problem));
        Assert.Equal(["Email", "`user.email`", "@Resource.host.name"], policy.HiddenAttributes);
        Assert.Equal([Role.Editor, Role.Viewer], policy.Roles);
        Assert.Equal([viewer], policy.UserIds);
        Assert.Equal([key.Id], policy.ApiKeyIds);
        Assert.Equal($"/api/access-policies/{policy.Id}", created.Headers.Location!.OriginalString);

        // Names are unique.
        await AssertInvalidAsync(new { name = "Tenant A" }, "name");

        var listed = await _admin.GetFromJsonAsync<List<AccessPolicyEndpoints.AccessPolicyDto>>("/api/access-policies", Ct);
        Assert.Equal(policy.Id, Assert.Single(listed!).Id);

        var updated = await _admin.PutAsJsonAsync($"/api/access-policies/{policy.Id}", new { name = "Tenant A", filter = "Tenant = 'b'", roles = new[] { "Viewer" }, version = 1 }, Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var after = (await updated.Content.ReadFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>(Ct))!;
        Assert.Equal(("Tenant = 'b'", 2), (after.Filter, after.Version));
        Assert.Empty(after.HiddenAttributes);

        // An update from a version read before that one: someone else's change isn't overwritten.
        var stale = await _admin.PutAsJsonAsync($"/api/access-policies/{policy.Id}", new { name = "Tenant A", version = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PutAsJsonAsync("/api/access-policies/9999", new { name = "y" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/access-policies/{policy.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/access-policies/{policy.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.DeleteAsync($"/api/access-policies/{policy.Id}", Ct)).StatusCode);

        // Only Admins manage them.
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync("/api/access-policies", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsJsonAsync("/api/access-policies", new { name = "mine" }, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_restricted_viewer_reads_only_allowed_events_without_hidden_attributes()
    {
        await SeedAsync();
        await PolicyAsync(TenantA());
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        // Search, by time and by relevance; the admin is never restricted.
        Assert.Equal(["secret b", "page viewed", "order failed", "order placed"], Messages(await EventsAsync(_admin)));
        var events = await EventsAsync(viewer);
        Assert.Equal(["page viewed", "order placed"], Messages(events));
        Assert.All(events, e => Assert.False(e.GetProperty("attributes").TryGetProperty("Email", out _)));
        Assert.All(events, e => Assert.False(e.GetProperty("resource").TryGetProperty("host.name", out _)));
        Assert.Equal(["order placed"], Messages(await EventsAsync(viewer, "'order'", order: "relevance")));
        Assert.Empty(await EventsAsync(viewer, "Tenant = 'b' or @Level = 'Error'"));
        Assert.Empty(await EventsAsync(viewer, "'secret'"));

        // Reading a hidden attribute is refused where it is written, rather than treated as missing (which would tell values apart).
        await AssertRefusedAsync(viewer.GetAsync($"/api/events?{Range}&filter={Uri.EscapeDataString("Email = 'b1@example.com'")}", Ct), "filter");
        await AssertRefusedAsync(viewer.GetAsync($"/api/events?{Range}&filter={Uri.EscapeDataString("has(@Resource.host.name)")}", Ct), "filter");

        // One event, its context and its computed fields.
        var all = await EventsAsync(_admin);
        var placed = all.Single(e => Message(e) == "order placed").GetProperty("id").GetString();
        var failed = all.Single(e => Message(e) == "order failed").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/events/{failed}", Ct)).StatusCode);
        var one = await viewer.GetFromJsonAsync<JsonElement>($"/api/events/{placed}", Ct);
        Assert.False(one.GetProperty("attributes").TryGetProperty("Email", out _));
        Assert.Equal("a", one.GetProperty("attributes").GetProperty("Tenant").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/events/{failed}/context", Ct)).StatusCode);
        var context = await viewer.GetFromJsonAsync<JsonElement>($"/api/events/{placed}/context", Ct);
        var around = context.GetProperty("older").GetProperty("events").EnumerateArray().Concat(context.GetProperty("newer").GetProperty("events").EnumerateArray()).ToList();
        Assert.Equal(["page viewed"], Messages(around));
        Assert.All(around, e => Assert.False(e.GetProperty("attributes").TryGetProperty("Email", out _)));

        // Exports.
        var csv = await viewer.GetStringAsync($"/api/events/export?format=csv&{Range}", Ct);
        Assert.Contains("order placed", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("order failed", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("@example.com", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("h1", csv, StringComparison.Ordinal);
        var json = await viewer.GetStringAsync($"/api/events/export?format=json&{Range}", Ct);
        Assert.DoesNotContain("secret b", json, StringComparison.Ordinal);
        Assert.DoesNotContain("@example.com", json, StringComparison.Ordinal);

        // Autocomplete: no hidden names, no values of rows outside the scope.
        var properties = await viewer.GetFromJsonAsync<JsonElement>("/api/properties", Ct);
        var text = properties.GetRawText();
        Assert.Contains("Tenant", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Email", text, StringComparison.Ordinal);
        Assert.DoesNotContain("host.name", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"b\"", text, StringComparison.Ordinal);
        Assert.Contains("Email", (await _admin.GetFromJsonAsync<JsonElement>("/api/properties", Ct)).GetRawText(), StringComparison.Ordinal);

        // Patterns and rate changes count only the allowed rows.
        var patterns = await viewer.GetFromJsonAsync<JsonElement>($"/api/events/patterns?{Range}", Ct);
        Assert.Equal(2, patterns.GetProperty("total").GetInt64());
        Assert.DoesNotContain("secret", patterns.GetRawText(), StringComparison.Ordinal);
        var rate = await viewer.GetAsync($"/api/events/rate-change?from=2026-12-03T10:00:00Z&to=2026-12-03T10:00:04Z", Ct);
        Assert.Equal(HttpStatusCode.OK, rate.StatusCode);
        Assert.DoesNotContain("secret", await rate.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rate_change_is_counted_and_explained_from_the_allowed_rows_only()
    {
        // Tenant a: 10 an hour, then 40 (30 of them errors of web); tenant b: 10 then 500 errors of "secret".
        var spike = T0.AddHours(1);
        IEnumerable<object> Of(string tenant, string service, string level, int count, DateTimeOffset from) =>
            Enumerable.Range(0, count).Select(i => (object)new { timestamp = from.AddSeconds(i), level, message = "request", service, Tenant = tenant });
        // With its names as they are (not camel case).
        object[] events =
        [
            .. Of("a", "api", "Information", 10, T0), .. Of("b", "api", "Information", 10, T0),
            .. Of("a", "api", "Information", 10, spike), .. Of("a", "web", "Error", 30, spike), .. Of("b", "secret", "Error", 500, spike),
        ];
        (await _admin.PostAsJsonAsync("/api/ingest/json", events, JsonSerializerOptions.Default, Ct)).EnsureSuccessStatusCode();
        await PolicyAsync(TenantA());
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var url = $"/api/events/rate-change?from={Uri.EscapeDataString(spike.ToString("O"))}&to={Uri.EscapeDataString(spike.AddHours(1).ToString("O"))}";
        var change = await viewer.GetFromJsonAsync<JsonElement>(url, Ct);

        Assert.Equal((40, 10), (change.GetProperty("events").GetInt64(), change.GetProperty("baselineEvents").GetInt64()));
        Assert.Contains("web", change.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", change.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"b\"", change.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("secret", await _admin.GetStringAsync(url, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Http_checks_dont_show_or_take_the_properties_a_policy_hides()
    {
        var id = (await (await _admin.PostAsJsonAsync("/api/http-checks", new { name = "Shop", url = "https://shop.example.com/", enabled = false, properties = new Dictionary<string, string> { ["Team"] = "core", ["Owner"] = "ann" } }, Ct))
            .Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await PolicyAsync(new { name = "No owners", hiddenAttributes = new[] { "Owner" }, roles = new[] { Role.Viewer, Role.Editor } });
        var editor = _server.CreateAuthenticatedClient(Role.Editor);

        Assert.DoesNotContain("ann", await _server.CreateAuthenticatedClient(Role.Viewer).GetStringAsync("/api/http-checks", Ct), StringComparison.Ordinal);
        Assert.DoesNotContain("ann", await editor.GetStringAsync($"/api/http-checks/{id}", Ct), StringComparison.Ordinal);

        // Saved by someone who doesn't see it: kept. Setting it: refused.
        var saved = await editor.PutAsJsonAsync($"/api/http-checks/{id}", new { name = "Shop", url = "https://shop.example.com/", enabled = false, properties = new Dictionary<string, string> { ["Team"] = "web" } }, Ct);
        Assert.DoesNotContain("ann", await saved.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var properties = (await _admin.GetFromJsonAsync<JsonElement>($"/api/http-checks/{id}", Ct)).GetProperty("properties");
        Assert.Equal(("web", "ann"), (properties.GetProperty("Team").GetString(), properties.GetProperty("Owner").GetString()));
        var refused = await editor.PutAsJsonAsync($"/api/http-checks/{id}", new { name = "Shop", url = "https://shop.example.com/", properties = new Dictionary<string, string> { ["Owner"] = "bob" } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("hidden from you", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Where rows are filtered, not to be seen or run at all.
        await PolicyAsync(TenantA(roles: [Role.Editor]));
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.GetAsync($"/api/http-checks/{id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editor.PostAsync($"/api/http-checks/{id}/run", null, Ct)).StatusCode);
    }

    [Theory]
    [InlineData("select count(*)", "2")]
    [InlineData("select count(*) group by Tenant", "a|2")]
    [InlineData("select count(*) where Tenant = 'b' or @Level = 'Error' group by @Service", "")]
    [InlineData("| stats count(*) as n by Tenant", "a|2")]
    [InlineData("@Level = 'Information' or Tenant = 'b' | eval t = Tenant | stats count(*) by t", "a|2")]
    [InlineData("| parse @Message '(\\w+) (\\w+)' as first, second | stats count(*) by first | sort first", "order|1;page|1")]
    public async Task Queries_count_only_allowed_rows(string query, string expected)
    {
        await SeedAsync();
        await PolicyAsync(TenantA());
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        Assert.Equal(expected, await QueryAsync(viewer, query));
    }

    [Theory]
    [InlineData("select count(*) group by Email")]
    [InlineData("select count(distinct Email)")]
    [InlineData("select count(*) group by @Resource.host.name")]
    [InlineData("| eval e = Email | stats count(*) by e")]
    [InlineData("| sort Email | limit 1")]
    [InlineData("| fields Email")]
    public async Task Queries_reading_hidden_attributes_are_refused(string query)
    {
        await SeedAsync();
        await PolicyAsync(TenantA());
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var response = await viewer.PostAsJsonAsync("/api/query", new { query, from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains("hidden from you by an access policy", problem.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ad_hoc_filters_signals_and_computed_fields_cant_read_hidden_attributes()
    {
        await SeedAsync();
        await PolicyAsync(TenantA());
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var signal = await SignalTests.CreateAsync(_admin, "Emails", "Email like '%@example.com'");
        (await _admin.PostAsJsonAsync("/api/computed-fields", new { name = "mail", kind = "expression", expression = "Email" }, Ct)).EnsureSuccessStatusCode();

        var filtered = await viewer.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = T0.AddHours(-1), to = T0.AddHours(1), filters = new[] { new { property = "Email", @operator = "=", value = "x" } } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, filtered.StatusCode);
        var withSignal = await viewer.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = T0.AddHours(-1), to = T0.AddHours(1), signals = new[] { signal.Id } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, withSignal.StatusCode);
        await AssertRefusedAsync(viewer.GetAsync($"/api/events?{Range}&signals={signal.Id}", Ct), "signals");
        await AssertRefusedAsync(viewer.GetAsync($"/api/events?{Range}&filter={Uri.EscapeDataString("$mail = 'a1@example.com'")}", Ct), "filter");

        // A computed field over a hidden attribute shows as an error, not its value.
        var placed = (await EventsAsync(viewer)).Single(e => Message(e) == "order placed").GetProperty("id").GetString();
        var failed = (await EventsAsync(_admin)).Single(e => Message(e) == "order failed").GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/events/{failed}/computed", Ct)).StatusCode);
        var computed = await viewer.GetStringAsync($"/api/events/{placed}/computed", Ct);
        Assert.DoesNotContain("a1@example.com", computed, StringComparison.Ordinal);
        Assert.Contains("a1@example.com", await _admin.GetStringAsync($"/api/events/{placed}/computed", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_api_key_reads_through_its_policies()
    {
        await SeedAsync();
        var restricted = await CreateKeyAsync(["read"]);
        var open = await CreateKeyAsync(["read"]);
        await PolicyAsync(TenantA(roles: [], keys: [restricted.Id]));

        Assert.Equal(["page viewed", "order placed"], Messages(await EventsAsync(Bearer(restricted.Token))));
        Assert.Equal(4, (await EventsAsync(Bearer(open.Token))).Count);
        Assert.Equal("2", await QueryAsync(Bearer(restricted.Token), "select count(*)"));
        // The Viewer role isn't listed this time.
        Assert.Equal(4, (await EventsAsync(_server.CreateAuthenticatedClient(Role.Viewer))).Count);
    }

    [Fact]
    public async Task Policies_apply_at_once_combine_and_never_restrict_an_admin()
    {
        await SeedAsync();
        var vic = await CreateUserAsync("vic", Role.Viewer);
        var client = await SignInAsync("vic");
        Assert.Equal(4, (await EventsAsync(client)).Count);

        // Listed by user: applies though the role isn't listed.
        var tenant = await PolicyAsync(TenantA(roles: [], users: [vic]));
        Assert.Equal(["page viewed", "order placed"], Messages(await EventsAsync(client)));

        // Two policies: both filters, every hidden attribute.
        await PolicyAsync(new { name = "Web", filter = "@Service = 'web'", hiddenAttributes = new[] { "Tenant" }, roles = new[] { Role.Viewer } });
        var both = await EventsAsync(client);
        Assert.Equal(["page viewed"], Messages(both));
        Assert.False(both[0].GetProperty("attributes").TryGetProperty("Tenant", out _));

        var state = await client.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
        var access = state.GetProperty("user").GetProperty("access");
        Assert.Equal(["Tenant A", "Web"], access.GetProperty("policies").EnumerateArray().Select(p => p.GetString()).Order(StringComparer.Ordinal));
        Assert.True(access.GetProperty("filtersRows").GetBoolean());
        Assert.Equal(["@Resource.host.name", "Email", "Tenant"], access.GetProperty("hidden").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(
            ["profiles", "httpChecks", "storage", "metrics"],
            access.GetProperty("refused").EnumerateArray().Select(p => p.GetString()));

        // An Admin listed by user, or by a role they get later, reads everything.
        await PolicyAsync(new { name = "Admins too", filter = "Tenant = 'none'", userIds = new[] { await AdminIdAsync() } });
        Assert.Equal(4, (await EventsAsync(_admin)).Count);
        Assert.Equal(JsonValueKind.Null, ((await _admin.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct)).GetProperty("user").TryGetProperty("access", out var none) ? none.ValueKind : JsonValueKind.Null));

        // Gone: back to everything, at once.
        (await _admin.DeleteAsync($"/api/access-policies/{tenant}", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(["secret b", "page viewed"], Messages(await EventsAsync(client)));
    }

    [Fact]
    public async Task Reads_a_row_filter_cant_narrow_are_refused()
    {
        await SeedAsync();
        await PolicyAsync(TenantA());
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        foreach (var path in new[]
        {
            "/api/profiles/types", "/api/admin/storage", "/api/metrics", "/api/metrics/attributes?metric=x",
            "/api/http-checks", "/api/http-checks/1",
        })
        {
            var response = await viewer.GetAsync(path, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{path}: {response.StatusCode}");
            Assert.Equal(AccessControl.DeniedCode, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString());
        }

        // Error groups it narrows.
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/errors", Ct)).StatusCode);
    }

    /// <summary>
    /// What sign-in tells the UI is refused (<see cref="AccessControl.NamedReads"/>) is what the endpoints refuse, whatever
    /// a policy filters or hides: the names and the endpoints' declarations can't drift apart.
    /// </summary>
    [Fact]
    public async Task What_sign_in_says_is_refused_is_what_the_endpoints_refuse()
    {
        await SeedAsync();
        var routes = new Dictionary<string, string>
        {
            ["errors"] = "/api/errors",
            ["serviceMap"] = "/api/traces/service-map",
            ["servicePerformance"] = "/api/traces/services",
            ["profiles"] = "/api/profiles/types",
            ["httpChecks"] = "/api/http-checks",
            ["storage"] = "/api/admin/storage",
            ["metrics"] = "/api/metrics",
        };
        Assert.Equal(routes.Keys.Order(StringComparer.Ordinal), AccessControl.NamedReads.Select(r => r.Name).Order(StringComparer.Ordinal));

        // The last can't be applied (its filter no longer parses, as an upgrade could leave one): everything is refused.
        // #428: a metric filter serves metrics whatever the filter reads (#433: the time too), and a broken one refuses everything.
        var policies = new (string Filter, string Hidden, bool Broken, string? Metric)[]
        {
            ("Tenant = 'a'", "Email", false, null), ("", "`peer.service`", false, null), ("", "`exception.type`", false, null), ("", "CheckName", false, null),
            ("", "Email", false, null), ("@Service = 'web'", "Email", false, null),
            ("@Resource.host.name = 'h1' and @Environment = 'prod'", "Tenant", false, null), ("@Service = 'web' and @Timestamp >= '2026-01-01T00:00:00Z'", "Email", false, null),
            ("Tenant = 'a'", "Email", false, "tenant = 'a'"), ("", "Email", false, "@Name like 'http.%'"),
            ("Tenant = 'a'", "Email", false, "tenant = 'a' and hour_of_day(@Timestamp) < 12"), ("Tenant = 'a'", "Email", true, null), ("", "Email", true, "tenant = 'a'"),
        };
        for (var i = 0; i < policies.Length; i++)
        {
            var user = await CreateUserAsync($"user{i}", Role.Viewer);
            var (filter, hidden, broken, metric) = policies[i];
            var id = await PolicyAsync(new { name = $"Policy {i}", filter, metricFilter = metric, hiddenAttributes = new[] { hidden }, roles = Array.Empty<string>(), userIds = new[] { user } });
            if (broken)
            {
                await using var scope = _server.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
                var stored = await db.AccessPolicies.SingleAsync(p => p.Id == id, Ct);
                if (metric is null)
                {
                    stored.Filter = "Tenant = ";
                }
                else
                {
                    // A metric filter reading the time other than over whole intervals (#433) can't be saved; one written into the
                    // store is a broken policy.
                    stored.MetricFilter = "tenant = 'a' and (if @Timestamp < '2026-01-01T00:00:00Z' then 1 else 0) = 1";
                }

                await db.SaveChangesAsync(Ct);
            }

            var client = await SignInAsync($"user{i}");

            var state = await client.GetFromJsonAsync<JsonElement>("/api/auth/state", Ct);
            var said = state.GetProperty("user").GetProperty("access").GetProperty("refused").EnumerateArray().Select(r => r.GetString()!).ToList();
            var refused = new List<string>();
            foreach (var (name, path) in routes)
            {
                var status = (await client.GetAsync(path, Ct)).StatusCode;
                Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Forbidden, $"{filter} / {hidden}: {path} {status}");
                if (status == HttpStatusCode.Forbidden)
                {
                    refused.Add(name);
                }
            }

            Assert.True(
                said.Order(StringComparer.Ordinal).SequenceEqual(refused.Order(StringComparer.Ordinal)),
                $"{filter} / {hidden}: sign-in says {string.Join(", ", said)}; the endpoints refuse {string.Join(", ", refused)}");
            if (broken)
            {
                Assert.Equal(routes.Count, refused.Count);
            }
        }
    }

    [Fact]
    public async Task A_policy_that_only_hides_attributes_keeps_unfiltered_reads_and_metrics_but_not_storage_totals()
    {
        await SeedAsync();
        await PolicyAsync(new { name = "No emails", hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Viewer } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        Assert.Equal(4, (await EventsAsync(viewer)).Count);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/errors", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/traces/services", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/http-checks", Ct)).StatusCode);
        // Storage totals, less the metric points the caller can count, would count those of the series a hidden name
        // leaves out (council r1).
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/admin/storage", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/metrics", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_policy_that_cant_be_applied_lets_nothing_be_read()
    {
        await SeedAsync();
        var id = await PolicyAsync(TenantA());
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            // As an upgrade could leave one: its filter no longer parses.
            var db = scope.ServiceProvider.GetRequiredService<MetadataDbContext>();
            var policy = await db.AccessPolicies.SingleAsync(p => p.Id == id, Ct);
            policy.Filter = "Tenant = ";
            await db.SaveChangesAsync(Ct);
        }

        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var refused = await viewer.GetAsync($"/api/events?{Range}", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains("'Tenant A' can't be applied", problem.GetProperty("title").GetString(), StringComparison.Ordinal);
        // The caller isn't told the filter; the Admin is told what's wrong.
        Assert.DoesNotContain("Tenant =", problem.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/query", new { query = "select count(*)" }, Ct)).StatusCode);
        var stored = await _admin.GetFromJsonAsync<AccessPolicyEndpoints.AccessPolicyDto>($"/api/access-policies/{id}", Ct);
        Assert.StartsWith("Its filter no longer parses", stored!.Problem, StringComparison.Ordinal);
        Assert.Equal(4, (await EventsAsync(_admin)).Count);
    }

    [Fact]
    public async Task Trace_reads_see_only_allowed_spans_without_hidden_attributes()
    {
        var traceId = OtlpTraceTests.NewTraceId();
        (await _server.CreateClient().PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).EnsureSuccessStatusCode();
        var noRoute = await PolicyAsync(new { name = "No routes", hiddenAttributes = new[] { "`http.route`" }, roles = new[] { Role.Viewer } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        var trace = await viewer.GetFromJsonAsync<JsonElement>($"/api/traces/{traceId}", Ct);
        var spans = trace.GetProperty("spans").EnumerateArray().ToList();
        Assert.Equal(2, spans.Count);
        Assert.All(spans, s => Assert.False(s.GetProperty("attributes").TryGetProperty("http.route", out _)));
        Assert.Contains("http.route", await _admin.GetStringAsync($"/api/traces/{traceId}", Ct), StringComparison.Ordinal);
        await AssertRefusedAsync(viewer.GetAsync($"/api/traces?filter={Uri.EscapeDataString("`http.route` = '/orders/{id}'")}", Ct), "filter");

        // A row filter the spans don't match: no trace to list or open.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{noRoute}", new { name = "No routes", filter = "@Service = 'billing'", roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        var listed = await viewer.GetFromJsonAsync<JsonElement>($"/api/traces?filter={Uri.EscapeDataString($"@TraceId = '{traceId}'")}", Ct);
        Assert.DoesNotContain(traceId, listed.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/traces/{traceId}", Ct)).StatusCode);
        Assert.Contains(traceId, (await _admin.GetFromJsonAsync<JsonElement>($"/api/traces?filter={Uri.EscapeDataString($"@TraceId = '{traceId}'")}", Ct)).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_performance_counts_only_the_requests_a_policy_allows()
    {
        // checkout's GET /orders/{id} (a server span, failed) over a client span, at 12:00.
        var traceId = OtlpTraceTests.NewTraceId();
        (await _server.CreateClient().PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).EnsureSuccessStatusCode();
        var policy = await PolicyAsync(new { name = "Orders", filter = "`http.route` = '/orders/{id}'", roles = new[] { Role.Viewer } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        const string Window = "from=2026-12-03T11:30:00Z&to=2026-12-03T12:30:00Z";

        async Task<string> ServicesAsync(HttpClient client)
        {
            var services = await client.GetFromJsonAsync<ServicePerformanceEndpoints.ServicesDto>($"/api/traces/services?{Window}", Ct);
            return string.Join(", ", services!.Services.Select(s => $"{s.Name} {s.Current.Requests}/{s.Current.Errors}"));
        }

        Assert.Equal("checkout 1/1", await ServicesAsync(viewer));
        var series = await viewer.GetFromJsonAsync<ServicePerformanceEndpoints.SeriesDto>($"/api/traces/services/checkout/series?{Window}", Ct);
        Assert.Equal(1, series!.Points.Sum(p => p.Stats.Requests));

        // A filter the request doesn't match: nothing counted, though the admin sees it.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "Orders", filter = "`http.route` = '/other'", roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("", await ServicesAsync(viewer));
        var operations = await viewer.GetFromJsonAsync<ServicePerformanceEndpoints.OperationsDto>($"/api/traces/services/checkout/operations?{Window}", Ct);
        Assert.Equal((0L, 0), (operations!.Total.Current.Requests, operations.Operations.Count));
        var latency = await viewer.GetFromJsonAsync<ServicePerformanceEndpoints.LatencyDto>($"/api/traces/services/checkout/latency?{Window}", Ct);
        Assert.Empty(latency!.Buckets);
        Assert.Equal("checkout 1/1", await ServicesAsync(_admin));
    }

    [Fact]
    public async Task The_service_map_shows_only_the_spans_a_policy_allows()
    {
        // checkout's GET /orders/{id} (a server span, failed) over a client span, at 12:00.
        var traceId = OtlpTraceTests.NewTraceId();
        (await _server.CreateClient().PostAsync("/v1/traces", OtlpTraceTests.Protobuf(OtlpTraceTests.Request(traceId)), Ct)).EnsureSuccessStatusCode();
        var policy = await PolicyAsync(new { name = "Orders", filter = "`http.route` = '/orders/{id}'", roles = new[] { Role.Viewer } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        const string Window = "/api/traces/service-map?from=2026-12-03T11:30:00Z&to=2026-12-03T12:30:00Z";

        // Each node: its requests/errors.
        static string Nodes(JsonElement map) =>
            string.Join(", ", map.GetProperty("nodes").EnumerateArray().Select(n =>
                $"{n.GetProperty("name").GetString()} {n.GetProperty("stats").GetProperty("requests").GetInt64()}/{n.GetProperty("stats").GetProperty("errors").GetInt64()}"));

        Assert.Equal("checkout 1/1", Nodes(await _admin.GetFromJsonAsync<JsonElement>(Window, Ct)));
        Assert.Equal("checkout 1/1", Nodes(await viewer.GetFromJsonAsync<JsonElement>(Window, Ct)));

        // Only the client span: it is the entry (its failed parent isn't read), so checkout has a request without an error.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "Orders", filter = "not has(`http.route`)", roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("checkout 1/0", Nodes(await viewer.GetFromJsonAsync<JsonElement>(Window, Ct)));

        // A filter none of its spans match: an empty map, though the admin sees it.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "Orders", filter = "`http.route` = '/other'", roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("", Nodes(await viewer.GetFromJsonAsync<JsonElement>(Window, Ct)));
        Assert.Equal("checkout 1/1", Nodes(await _admin.GetFromJsonAsync<JsonElement>(Window, Ct)));

        // Hiding an attribute the map is named by refuses it, row filter or not.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "Orders", filter = "`http.route` = '/orders/{id}'", hiddenAttributes = new[] { "`server.address`" }, roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(Window, Ct)).StatusCode);
        // Refused before the endpoint runs (the endpoint's sources), not only by the read: a range it would reject is a 403 too.
        const string Backwards = "/api/traces/service-map?from=2026-12-03T12:30:00Z&to=2026-12-03T11:30:00Z";
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.GetAsync(Backwards, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(Backwards, Ct)).StatusCode);
    }

    [Fact]
    public async Task Pins_of_events_outside_the_scope_are_not_seen()
    {
        await SeedAsync();
        var all = await EventsAsync(_admin);
        var placed = all.Single(e => Message(e) == "order placed").GetProperty("id").GetString();
        var failed = all.Single(e => Message(e) == "order failed").GetProperty("id").GetString();
        (await _admin.PostAsJsonAsync("/api/pins", new { eventId = placed }, Ct)).EnsureSuccessStatusCode();
        (await _admin.PostAsJsonAsync("/api/pins", new { eventId = failed }, Ct)).EnsureSuccessStatusCode();
        await PolicyAsync(TenantA(roles: [Role.Viewer, Role.Editor]));
        var editor = _server.CreateAuthenticatedClient(Role.Editor);

        var pins = await editor.GetFromJsonAsync<JsonElement>("/api/pins", Ct);
        Assert.Contains("order placed", pins.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("order failed", pins.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("@example.com", pins.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.GetAsync($"/api/pins/{failed}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await editor.GetAsync($"/api/pins/{placed}", Ct)).StatusCode);

        // Pinning it (already pinned or not) doesn't say it exists.
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PostAsJsonAsync("/api/pins", new { eventId = failed }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.DeleteAsync($"/api/pins/{failed}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Alert_rules_run_as_the_restricted_user_who_saved_them()
    {
        await SeedAsync();
        await PolicyAsync(TenantA(roles: [Role.Editor]));
        await PolicyAsync(new { name = "Tenant B", filter = "Tenant = 'b'", roles = new[] { Role.Viewer } });
        await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var other = _server.CreateAuthenticatedClient(Role.Viewer);
        var runner = _server.Services.GetRequiredService<AlertRunner>();
        var rule = new { title = "Api", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() };

        var mine = await CreateAlertAsync(ed, rule);
        var admins = await CreateAlertAsync(_admin, rule);
        await runner.EvaluateAsync(mine, T0.AddSeconds(30), Ct);
        await runner.EvaluateAsync(admins, T0.AddSeconds(30), Ct);

        Assert.Equal(1, (await AlertStateAsync(_admin, mine)).GetProperty("lastValue").GetDouble());
        Assert.Equal(2, (await AlertStateAsync(_admin, admins)).GetProperty("lastValue").GetDouble());

        // A restricted reader sees a rule only when it runs within their own policies.
        Assert.Equal([mine], (await ed.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray().Select(a => a.GetProperty("id").GetInt32()));
        Assert.Equal(HttpStatusCode.NotFound, (await ed.GetAsync($"/api/alerts/{admins}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ed.GetAsync($"/api/alerts/{admins}/history", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ed.DeleteAsync($"/api/alerts/{admins}", Ct)).StatusCode);
        Assert.Empty((await other.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/alerts/{mine}", Ct)).StatusCode);
        Assert.Equal(2, (await _admin.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).GetArrayLength());

        // What a restricted user can't save: hidden attributes, metrics, error groups.
        await AssertAlertRefusedAsync(ed, rule with { query = "Email = 'x'" }, "hidden from you by an access policy");
        await AssertAlertRefusedAsync(ed, rule with { query = "metric rate(http.server.requests)" }, AlertRuleService.MetricsDenied);
        var errorGroups = await ed.PostAsJsonAsync("/api/alerts", new { title = "New errors", kind = "errorGroups", interval = "1m", channelIds = Array.Empty<int>() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, errorGroups.StatusCode);
        Assert.Contains(AlertRuleService.ErrorGroupsDenied, await errorGroups.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Saved again by the Admin: it runs unrestricted.
        (await _admin.PutAsJsonAsync($"/api/alerts/{mine}", rule, Ct)).EnsureSuccessStatusCode();
        await runner.EvaluateAsync(mine, T0.AddSeconds(50), Ct);
        Assert.Equal(2, (await AlertStateAsync(_admin, mine)).GetProperty("lastValue").GetDouble());
    }

    [Fact]
    public async Task Live_tail_sends_only_allowed_events_without_hidden_attributes()
    {
        await PolicyAsync(TenantA());
        await using var hub = LiveTailTests.Hub(_server, await _server.SignInCookieAsync(Role.Viewer, "tailer"));
        await hub.StartAsync(Ct);
        var batches = await LiveTailTests.TailAsync(hub, Ct);

        (await _server.CreateClient().PostAsync("/api/ingest/json", new StringContent(Sample, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();

        var seen = new List<LogEvent>();
        while (seen.Count < 2)
        {
            seen.AddRange((await batches.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)).Events);
        }

        Assert.Equal(["order placed", "page viewed"], seen.Select(e => e.Message));
        Assert.All(seen, e => Assert.False(e.Attributes.ContainsKey("Email")));
        Assert.All(seen, e => Assert.False(e.Resource.ContainsKey("host.name")));

        // The stream ends with the hub's error (the client wraps it).
        var refused = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var reader = await hub.StreamAsChannelAsync<LiveTailBatch>("Tail", "Email = 'x'", null, Ct);
            await reader.ReadAsync(Ct);
        });
        Assert.Contains("hidden from you by an access policy", (refused.InnerException ?? refused).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rule_reads_as_who_saved_it_also_once_they_are_restricted_and_shows_only_results_read_so()
    {
        await SeedAsync();
        var edId = await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var runner = _server.Services.GetRequiredService<AlertRunner>();
        var rule = new { title = "Api", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() };
        var id = await CreateAlertAsync(ed, rule);
        await runner.EvaluateAsync(id, T0.AddSeconds(30), Ct);
        Assert.Equal(2, (await AlertStateAsync(_admin, id)).GetProperty("lastValue").GetDouble());

        // Ed (unrestricted when saving it) and the Viewers come under Tenant A.
        await PolicyAsync(TenantA(users: [edId]));
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        // Until it runs through Ed's scope now, what it holds was read more widely: kept from them.
        var before = await AlertStateAsync(viewer, id);
        Assert.Equal(("ok", JsonValueKind.Null, JsonValueKind.Null), (before.GetProperty("status").GetString(), before.GetProperty("lastValue").ValueKind, before.GetProperty("lastEvaluatedAt").ValueKind));
        Assert.Empty(await HistoryAsync(viewer, id));

        await runner.EvaluateAsync(id, T0.AddSeconds(40), Ct);
        Assert.Equal(1, (await AlertStateAsync(viewer, id)).GetProperty("lastValue").GetDouble());
        // Nothing new happened since (it goes on firing): the entry of before is the Admin's alone.
        Assert.Empty(await HistoryAsync(viewer, id));
        Assert.Equal(2, Assert.Single(await HistoryAsync(_admin, id)).Value);

        // What happens from now on was read through the policy.
        await runner.EvaluateAsync(id, T0.AddMinutes(10), Ct);
        Assert.Equal("resolved", Assert.Single(await HistoryAsync(viewer, id)).Kind);
    }

    [Fact]
    public async Task A_restricted_editor_cant_change_a_channel_that_notifies_rules_they_cant_see()
    {
        await PolicyAsync(TenantA(roles: [Role.Editor]));
        await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var shared = await AlertTests.CreateChannel(_admin, "Shared", "webhook", "http://127.0.0.1:9/shared");
        var own = await AlertTests.CreateChannel(ed, "Own", "webhook", "http://127.0.0.1:9/own");
        var rule = new { title = "Api", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = new[] { shared } };
        var admins = await CreateAlertAsync(_admin, rule);
        var mine = await CreateAlertAsync(ed, rule with { title = "Mine", channelIds = new[] { shared, own } });

        // Listed with only the rules they see.
        var channels = (await ed.GetFromJsonAsync<JsonElement>("/api/alerts/channels", Ct)).EnumerateArray().ToList();
        Assert.Equal([mine], channels.Single(c => c.GetProperty("id").GetInt32() == shared).GetProperty("ruleIds").EnumerateArray().Select(r => r.GetInt32()));
        var everyRule = (await _admin.GetFromJsonAsync<JsonElement>("/api/alerts/channels", Ct)).EnumerateArray().Single(c => c.GetProperty("id").GetInt32() == shared);
        Assert.Equal([admins, mine], everyRule.GetProperty("ruleIds").EnumerateArray().Select(r => r.GetInt32()));

        // Not pointed somewhere else, deleted, or changed by a template: the Admin's rule notifies it.
        var moved = await ed.PutAsJsonAsync($"/api/alerts/channels/{shared}", new { name = "Shared", kind = "webhook", url = "http://127.0.0.1:9/mine" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, moved.StatusCode);
        Assert.Contains(AlertAccess.ChannelDenied, await moved.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await ed.DeleteAsync($"/api/alerts/channels/{shared}", Ct)).StatusCode);
        var imported = await ed.PostAsync(
            "/api/templates/import",
            new StringContent("""{"kind":"Channel","version":1,"spec":{"name":"Shared","kind":"webhook","secrets":["url"]}}""", Encoding.UTF8, "application/json"),
            Ct);
        Assert.Contains("notifies alert rules an access policy keeps from you", await imported.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal("http://127.0.0.1:9/shared", (await _admin.GetFromJsonAsync<JsonElement>("/api/alerts/channels", Ct)).EnumerateArray()
            .Single(c => c.GetProperty("id").GetInt32() == shared).GetProperty("url").GetString());

        // One only their rules notify: theirs to change.
        (await ed.PutAsJsonAsync($"/api/alerts/channels/{own}", new { name = "Own", kind = "webhook", url = "http://127.0.0.1:9/elsewhere" }, Ct)).EnsureSuccessStatusCode();
        (await _admin.DeleteAsync($"/api/alerts/{admins}", Ct)).EnsureSuccessStatusCode();
        (await ed.PutAsJsonAsync($"/api/alerts/channels/{shared}", new { name = "Shared", kind = "webhook", url = "http://127.0.0.1:9/mine" }, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Error_groups_are_refused_when_a_policy_hides_what_they_are_made_from()
    {
        await PolicyAsync(new { name = "No exception messages", hiddenAttributes = new[] { "`exception.message`" }, roles = new[] { Role.Viewer, Role.Editor } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/errors", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/errors/0123456789abcdef", Ct)).StatusCode);
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        var errorGroups = await editor.PostAsJsonAsync("/api/alerts", new { title = "New errors", kind = "errorGroups", interval = "1m", channelIds = Array.Empty<int>() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, errorGroups.StatusCode);
        Assert.Contains(AlertRuleService.ErrorGroupsDenied, await errorGroups.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Hiding another attribute leaves them readable.
        var id = (await _admin.GetFromJsonAsync<List<AccessPolicyEndpoints.AccessPolicyDto>>("/api/access-policies", Ct))!.Single().Id;
        (await _admin.PutAsJsonAsync($"/api/access-policies/{id}", new { name = "No emails", hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/errors", Ct)).StatusCode);
    }

    [Fact]
    public async Task Error_groups_count_and_name_only_what_a_policy_allows()
    {
        // One group thrown for tenant b first (its stored title names a customer), then twice for tenant a; another only for b.
        const string Frames =
            """

               at Orders.OrderService.PlaceAsync() in /src/Orders/OrderService.cs:line 40
               at Orders.Program.Main(String[] args) in /src/Orders/Program.cs:line 12
            """;
        var now = DateTimeOffset.UtcNow;
        object Failure(string tenant, string exception, int minutesAgo) =>
            new Dictionary<string, object> { ["message"] = "Placing failed", ["level"] = "Error", ["exception"] = exception, ["timestamp"] = now.AddMinutes(-minutesAgo), ["service"] = "orders", ["Tenant"] = tenant };
        var tracker = _server.Services.GetRequiredService<ErrorGroupTracker>();
        async Task IngestAsync(params object[] events)
        {
            var observed = tracker.Observed;
            (await _admin.PostAsJsonAsync("/api/ingest/json", events, Ct)).EnsureSuccessStatusCode();
            await tracker.WhenObservedAsync(observed + events.Length, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }

        // Tenant b's first, on its own: the group's row is made from it.
        await IngestAsync(Failure("b", "System.InvalidOperationException: Order for acme-secret has no lines" + Frames, 50));
        await IngestAsync(
            Failure("a", "System.InvalidOperationException: Order 7 has no lines" + Frames, 30),
            Failure("b", "System.TimeoutException: Vault acme-vault timed out", 20),
            Failure("a", "System.InvalidOperationException: Order 8 has no lines" + Frames, 10));
        await PolicyAsync(TenantA(roles: [Role.Viewer, Role.Editor]));
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);
        var editor = _server.CreateAuthenticatedClient(Role.Editor);
        static async Task<ErrorEndpoints.ErrorGroupPage> ListAsync(HttpClient client, string query = "") =>
            (await client.GetFromJsonAsync<ErrorEndpoints.ErrorGroupPage>("/api/errors?status=all" + query, Ct))!;

        var all = await ListAsync(_admin);
        Assert.Equal(2, all.Total);
        var placing = all.Groups.Single(g => g.Type == "System.InvalidOperationException");
        var timeout = all.Groups.Single(g => g.Type == "System.TimeoutException");
        Assert.Equal(("System.InvalidOperationException: Order for acme-secret has no lines", 3L), (placing.Title, placing.Count));

        // Tenant a's: counted from its occurrences, named and first seen by them.
        var mine = Assert.Single((await ListAsync(viewer)).Groups);
        Assert.Equal(placing.Fingerprint, mine.Fingerprint);
        Assert.Equal(("System.InvalidOperationException: Order <n> has no lines", 2L, 2L), (mine.Title, mine.Count, mine.Trend.Sum()));
        Assert.Equal(now.AddMinutes(-30), mine.FirstSeen, TimeSpan.FromMilliseconds(1));
        Assert.Equal(["orders"], mine.Services);

        // The stored title is no probe: a search matches what the caller is shown, and the fingerprint.
        Assert.Equal(2, (await ListAsync(_admin, "&q=acme")).Total);
        Assert.Equal(0, (await ListAsync(viewer, "&q=acme")).Total);
        Assert.Equal(0, (await ListAsync(viewer, "&q=vault")).Total);
        Assert.Equal(1, (await ListAsync(viewer, "&q=has%20no%20lines")).Total);
        Assert.Equal(1, (await ListAsync(viewer, "&q=" + placing.Fingerprint)).Total);

        // A group without an occurrence the caller may read isn't there for them, to read or to change.
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync($"/api/errors/{timeout.Fingerprint}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.GetAsync($"/api/errors/{timeout.Fingerprint}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await editor.PutAsJsonAsync($"/api/errors/{timeout.Fingerprint}/status", new { status = "resolved" }, Ct)).StatusCode);
        var detail = await viewer.GetFromJsonAsync<JsonElement>($"/api/errors/{placing.Fingerprint}", Ct);
        Assert.Equal("System.InvalidOperationException: Order <n> has no lines", detail.GetProperty("group").GetProperty("title").GetString());
        Assert.Equal(2, detail.GetProperty("group").GetProperty("count").GetInt64());
        Assert.Contains("Order 8", detail.GetProperty("sampleEvent").GetProperty("exception").GetString(), StringComparison.Ordinal);

        // Its status is everyone's: one Editor resolves it for all.
        Assert.Equal((1, 0), ((await ListAsync(viewer)).Counts["unresolved"], (await ListAsync(viewer)).Counts["resolved"]));
        (await editor.PutAsJsonAsync($"/api/errors/{placing.Fingerprint}/status", new { status = "resolved" }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal("resolved", (await ListAsync(_admin)).Groups.Single(g => g.Fingerprint == placing.Fingerprint).Status);
        Assert.Equal("resolved", Assert.Single((await ListAsync(viewer)).Groups).Status);
        Assert.Equal((0, 1), ((await ListAsync(viewer)).Counts["unresolved"], (await ListAsync(viewer)).Counts["resolved"]));
        Assert.Equal(mine.FirstSeen, Assert.Single((await ListAsync(viewer, "&sort=firstSeen")).Groups).FirstSeen);
        Assert.Equal("System.InvalidOperationException: Order for acme-secret has no lines", (await ListAsync(_admin)).Groups.Single(g => g.Fingerprint == placing.Fingerprint).Title);
    }

    [Fact]
    public async Task An_editor_whose_policies_filter_rows_changes_a_groups_status_only_by_an_occurrence_within_the_query_range()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Query:MaxRange"] = "1.00:00:00" });
        var admin = server.CreateAuthenticatedClient();
        var tracker = server.Services.GetRequiredService<ErrorGroupTracker>();
        var observed = tracker.Observed;
        object Failure(string tenant, string exception, TimeSpan ago) => new Dictionary<string, object>
        {
            ["message"] = "Failed",
            ["level"] = "Error",
            ["exception"] = exception,
            ["timestamp"] = DateTimeOffset.UtcNow - ago,
            ["Tenant"] = tenant,
        };
        (await admin.PostAsJsonAsync(
            "/api/ingest/json",
            new[] { Failure("a", "System.TimeoutException: Old", TimeSpan.FromDays(3)), Failure("a", "System.ArgumentException: New", TimeSpan.FromHours(1)) },
            Ct)).EnsureSuccessStatusCode();
        await tracker.WhenObservedAsync(observed + 2, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        (await admin.PostAsJsonAsync("/api/access-policies", TenantA(roles: [Role.Editor]), Ct)).EnsureSuccessStatusCode();
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var fingerprints = new Dictionary<string, string>();
        await using (var scope = server.Services.CreateAsyncScope())
        {
            foreach (var group in await scope.ServiceProvider.GetRequiredService<MetadataDbContext>().ErrorGroups.ToListAsync(Ct))
            {
                fingerprints[group.Type!] = group.Fingerprint;
            }
        }

        Assert.Equal(HttpStatusCode.NotFound, (await editor.PutAsJsonAsync($"/api/errors/{fingerprints["System.TimeoutException"]}/status", new { status = "resolved" }, Ct)).StatusCode);
        (await editor.PutAsJsonAsync($"/api/errors/{fingerprints["System.ArgumentException"]}/status", new { status = "resolved" }, Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"/api/errors/{fingerprints["System.TimeoutException"]}/status", new { status = "resolved" }, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Built_in_properties_and_resource_attributes_copied_to_them_cant_be_hidden()
    {
        // Said as such, not as an error about a value for one.
        await AssertInvalidAsync(new { name = "No times", hiddenAttributes = new[] { "@Timestamp" }, roles = new[] { Role.Viewer } }, "hiddenAttributes", "Built-in properties can't be hidden");
        await AssertInvalidAsync(new { name = "No ids", hiddenAttributes = new[] { "@Id" }, roles = new[] { Role.Viewer } }, "hiddenAttributes", "Built-in properties can't be hidden");
        await AssertInvalidAsync(new { name = "No services", hiddenAttributes = new[] { "@Resource.service.name" }, roles = new[] { Role.Viewer } }, "hiddenAttributes", "@Service");
        await AssertInvalidAsync(new { name = "No environments", hiddenAttributes = new[] { "@Resource.deployment.environment.name" }, roles = new[] { Role.Viewer } }, "hiddenAttributes", "@Environment");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_with_a_sign_in_and_an_api_key_reads_as_the_user(bool accessToken)
    {
        await SeedAsync();
        var vic = await CreateUserAsync("vic", Role.Viewer);
        await PolicyAsync(TenantA(users: [vic], roles: []));
        var key = await CreateKeyAsync(["ingest"]);
        var client = await SignInAsync("vic");
        if (accessToken)
        {
            var token = (await (await client.PostAsJsonAsync("/api/auth/tokens", new { name = "cli", expiresInDays = 1 }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString()!;
            client = Bearer(token);
        }

        Assert.Equal(2, (await EventsAsync(client)).Count);

        client.DefaultRequestHeaders.Add(ApiKeyAuthentication.CompatHeader, key.Token);

        Assert.Equal(["page viewed", "order placed"], Messages(await EventsAsync(client)));
        Assert.Equal("2", await QueryAsync(client, "select count(*)"));
    }

    [Fact]
    public async Task The_error_group_is_hidden_with_an_attribute_it_is_made_from()
    {
        const string Failed = """[{ "timestamp": "2026-12-03T10:00:05Z", "message": "failed", "exception": "boom", "exception.type": "Timeout", "Tenant": "a" }]""";
        (await _admin.PostAsync("/api/ingest/json", new StringContent(Failed, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
        var group = Assert.Single(await EventsAsync(_admin)).GetProperty("errorGroup").GetString();
        Assert.NotNull(group);
        var policy = await PolicyAsync(new { name = "No types", hiddenAttributes = new[] { "`exception.type`" }, roles = new[] { Role.Viewer } });
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        // The same value gives the same fingerprint, so it would tell which errors are alike, or whether a guess is right.
        Assert.DoesNotContain(group, Assert.Single(await EventsAsync(viewer)).GetRawText(), StringComparison.Ordinal);
        foreach (var query in new[] { "select count(*) group by @ErrorGroup", $"select count(*) where @ErrorGroup = '{group}'", "| eval g = @ErrorGroup | stats count(*) by g" })
        {
            var refused = await viewer.PostAsJsonAsync("/api/query", new { query, from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("@ErrorGroup is hidden from you", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // Hiding another attribute leaves it.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "No emails", hiddenAttributes = new[] { "Email" }, roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(group, Assert.Single(await EventsAsync(viewer)).GetProperty("errorGroup").GetString());
    }

    [Fact]
    public void Scopes_are_told_apart_by_what_their_policies_say()
    {
        var a = AccessScope.Of([new AccessRule(1, "A", "Tenant = 'a'", ["Email"])]);

        Assert.Equal(a.Key, AccessScope.Of([new AccessRule(1, "Renamed", "Tenant = 'a'", ["Email"])]).Key);
        // The same id saying something else (deleted and made again, or a backup restored): another scope.
        Assert.NotEqual(a.Key, AccessScope.Of([new AccessRule(1, "A", "Tenant = 'b'", ["Email"])]).Key);
        Assert.NotEqual(a.Key, AccessScope.Of([new AccessRule(1, "A", "Tenant = 'a'", ["Phone"])]).Key);
        Assert.Equal(AccessScope.KeyLength, a.Key.Length);
        Assert.Equal("", AccessScope.Unrestricted.Key);

        // A rule's baselines are learned through its scope.
        var rule = new TellTail.Data.Alerts.AlertRule { Title = "", Query = "select count(*)" };
        var unrestricted = AnomalyBaselines.Basis(rule, TellTail.Query.ComputedFields.Empty);
        rule.RunScopeKey = a.Key;
        Assert.NotEqual(unrestricted, AnomalyBaselines.Basis(rule, TellTail.Query.ComputedFields.Empty));
    }

    [Fact]
    public void A_policy_filter_lets_through_nothing_it_cant_judge()
    {
        // Too large for the linear-time engine, and the backtracking one runs out of time on the value: undecided.
        var pattern = string.Concat(Enumerable.Repeat("[ab]{1000}[cd]", 10));
        var scope = AccessScope.Of([new AccessRule(1, "No codes", $"not (Code matches '{pattern}')", [])]);
        var undecided = Event("coded", "api") with { Attributes = new Dictionary<string, JsonElement> { ["Code"] = JsonSerializer.SerializeToElement(new string('a', 200_000)) } };
        Assert.Null(scope.Problem);

        Assert.False(scope.Allows(undecided));
        Assert.True(scope.Allows(Event("fine", "api")));
        // Word boundaries are ASCII, as the stores read them: é ends the word.
        var word = AccessScope.Of([new AccessRule(1, "No a", @"not (Code matches '\ba\b')", [])]);
        Assert.False(word.Allows(undecided with { Attributes = new Dictionary<string, JsonElement> { ["Code"] = JsonSerializer.SerializeToElement("aé") } }));
        // The caller's own filter: undecided is no match, as in live tail before.
        Assert.True(EventPredicate.Compile(scope.EventFilter!)(undecided));
    }

    [Fact]
    public async Task Live_tail_drops_count_only_events_the_subscriber_may_read()
    {
        var broadcaster = new LiveTailBroadcaster(Microsoft.Extensions.Options.Options.Create(new LiveTailOptions { BufferSize = 2 }));
        using var restricted = broadcaster.Subscribe("c", admit: e => e.Service == "a");

        broadcaster.OnCommitted([.. Enumerable.Range(0, 10).Select(i => Event($"b{i}", "b"))]);
        broadcaster.OnCommitted([Event("a1", "a"), Event("a2", "a"), Event("a3", "a")]);

        var batch = await restricted.ReadAsync(100, Ct);
        Assert.Equal(["a2", "a3"], batch.Events.Select(e => e.Message));
        Assert.Equal(1, batch.Dropped);
    }

    [Fact]
    public async Task A_slow_policy_filter_never_holds_up_ingest_and_ends_a_tail_too_far_behind()
    {
        var broadcaster = new LiveTailBroadcaster(Microsoft.Extensions.Options.Options.Create(new LiveTailOptions()));
        using var stuck = new ManualResetEventSlim();
        bool Admit(LogEvent e)
        {
            stuck.Wait(Ct);
            return e.Service == "a";
        }

        using var slow = broadcaster.Subscribe("c", admit: Admit);
        using var behind = broadcaster.Subscribe("d", admit: Admit);
        IReadOnlyList<LogEvent> many = [.. Enumerable.Repeat(Event("b", "b"), (LiveTailSubscription.MaxUnadmitted / 2) + 1)];

        // On this thread, as the batch writer's: returns though neither filter has judged an event.
        broadcaster.OnCommitted([Event("a1", "a")]);
        broadcaster.OnCommitted([Event("b1", "b"), Event("a2", "a")]);
        slow.Dispose();
        using var kept = broadcaster.Subscribe("c", admit: Admit);
        broadcaster.OnCommitted([Event("b2", "b"), Event("a3", "a")]);
        Assert.False(stuck.IsSet);
        for (var i = 0; i < 3; i++)
        {
            // Three, as the filter may hold one already.
            broadcaster.OnCommitted(many);
        }

        broadcaster.OnCommitted([Event("a4", "a")]);
        stuck.Set();

        // Too many waiting for the filter: the tail ends, after what was let through, rather than say how many it left out.
        var seen = new List<string>();
        await Assert.ThrowsAsync<LiveTailBehindException>(async () =>
        {
            while (true)
            {
                var batch = await kept.ReadAsync(100, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
                Assert.Equal(0, batch.Dropped);
                seen.AddRange(batch.Events.Select(e => e.Message));
            }
        });
        Assert.DoesNotContain("a4", seen);
        await Assert.ThrowsAsync<LiveTailBehindException>(async () =>
        {
            while (true)
            {
                await behind.ReadAsync(100, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            }
        });

        // One that keeps up goes on.
        using var fine = broadcaster.Subscribe("e", admit: e => e.Service == "a");
        broadcaster.OnCommitted(many);
        broadcaster.OnCommitted([Event("b3", "b"), Event("a5", "a")]);
        Assert.Equal(["a5"], (await fine.ReadAsync(100, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).Events.Select(e => e.Message));
    }

    [Fact]
    public async Task A_live_tail_stream_ends_once_the_scope_it_started_with_changes_whatever_else_runs()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:RecheckInterval"] = "00:00:02" });
        var admin = server.CreateAuthenticatedClient();
        var created = await admin.PostAsJsonAsync("/api/access-policies", TenantA(), Ct);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await using var hub = LiveTailTests.Hub(server, await server.SignInCookieAsync(Role.Viewer, "tailer"));
        await hub.StartAsync(Ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        _ = await LiveTailTests.TailAsync(hub, Ct);

        // Widened, then a new stream on the same connection (with the new scope) before the first one's re-check: the first
        // must not go on under the scope it started with.
        (await admin.PutAsJsonAsync($"/api/access-policies/{id}", new { name = "Tenant A", filter = "Tenant = 'b'", roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        _ = await LiveTailTests.TailAsync(hub, Ct);

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task A_live_tail_stream_ends_once_a_role_change_puts_its_user_under_a_policy()
    {
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["LiveTail:RecheckInterval"] = "00:00:00.300" });
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/access-policies", TenantA(), Ct)).EnsureSuccessStatusCode();
        await using var hub = LiveTailTests.Hub(server, await server.SignInCookieAsync(Role.Editor, "tailer"));
        await hub.StartAsync(Ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        _ = await LiveTailTests.TailAsync(hub, Ct);

        // An Editor no policy applies to becomes a Viewer, whom Tenant A applies to; the connection signed in as an Editor.
        var id = (await admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == "tailer").Id;
        (await admin.PatchAsJsonAsync($"/api/users/{id}", new { role = Role.Viewer }, Ct)).EnsureSuccessStatusCode();

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Live_tail_through_a_read_api_key_sends_only_what_its_policies_allow()
    {
        var key = await CreateKeyAsync(["read"]);
        await PolicyAsync(TenantA(roles: [], keys: [key.Id]));
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(_server.Server.BaseAddress, TailHub.Path.TrimStart('/')), options =>
            {
                options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => _server.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(key.Token);
            })
            .Build();
        await hub.StartAsync(Ct);
        var batches = await LiveTailTests.TailAsync(hub, Ct);

        await SeedAsync();

        var seen = new List<LogEvent>();
        while (seen.Count < 2)
        {
            seen.AddRange((await batches.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)).Events);
        }

        Assert.Equal(["order placed", "page viewed"], seen.Select(e => e.Message));
        Assert.All(seen, e => Assert.False(e.Attributes.ContainsKey("Email")));
    }

    [Fact]
    public async Task A_restricted_editor_cant_change_signals_or_computed_fields_rules_they_cant_see_read_through()
    {
        await PolicyAsync(TenantA(roles: [Role.Editor]));
        await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var field = await ComputedFieldAsync("t");
        var viaSignal = await ComputedFieldAsync("u");
        var unused = await ComputedFieldAsync("v");
        var api = await SignalTests.CreateAsync(_admin, "Api", "@Service = 'api'");
        var byU = await SignalTests.CreateAsync(_admin, "By u", "$u = 'a'");
        var web = await SignalTests.CreateAsync(_admin, "Web", "@Service = 'web'");
        var rule = new { title = "Admin's", query = "$t = 'a'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>(), signalIds = new[] { api.Id, byU.Id } };
        await CreateAlertAsync(_admin, rule);
        await CreateAlertAsync(ed, rule with { title = "Ed's", query = "@Level = 'Information'", signalIds = new[] { web.Id } });

        // What the Admin's rule (which ed can't see) reads through: not changed, deleted or imported over.
        foreach (var refused in new[]
        {
            await ed.PutAsJsonAsync($"/api/signals/{api.Id}", new { title = "Api", filter = "@Service = 'web'" }, Ct),
            await ed.DeleteAsync($"/api/signals/{api.Id}", Ct),
            await ed.PutAsJsonAsync($"/api/computed-fields/{field}", new { name = "t", kind = "expression", expression = "@Service" }, Ct),
            await ed.DeleteAsync($"/api/computed-fields/{field}", Ct),
            await ed.PutAsJsonAsync($"/api/computed-fields/{viaSignal}", new { name = "u", kind = "expression", expression = "@Service" }, Ct),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains(AlertAccess.DefinitionDenied, await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        const string Template = """{"kind":"Signal","version":1,"spec":{"title":"Api","filter":"@Service = 'web'"}}""";
        var imported = await ed.PostAsync("/api/templates/import", new StringContent(Template, Encoding.UTF8, "application/json"), Ct);
        Assert.Contains("use a signal with this title", await imported.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var createOnly = await ed.PostAsync("/api/templates/import?createOnly=true", new StringContent(Template, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, createOnly.StatusCode);
        Assert.Contains("\"skip\"", await createOnly.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal("@Service = 'api'", (await _admin.GetFromJsonAsync<JsonElement>($"/api/signals/{api.Id}", Ct)).GetProperty("filter").GetString());

        // What only rules they see read through, or nothing does: theirs to change; anything, for the Admin.
        (await ed.PutAsJsonAsync($"/api/signals/{web.Id}", new { title = "Web", filter = "@Service = 'web' and @Level = 'Information'" }, Ct)).EnsureSuccessStatusCode();
        (await ed.PutAsJsonAsync($"/api/computed-fields/{unused}", new { name = "v", kind = "expression", expression = "@Service" }, Ct)).EnsureSuccessStatusCode();
        (await _admin.PutAsJsonAsync($"/api/signals/{api.Id}", new { title = "Api", filter = "@Service = 'api' and @Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Sign_in_answers_with_the_users_access_and_editors_see_whom_rules_read_as()
    {
        await PolicyAsync(TenantA(roles: [Role.Editor]));
        var noPeers = await PolicyAsync(new { name = "No peers", hiddenAttributes = new[] { "`peer.service`" }, roles = new[] { Role.Viewer } });
        await CreateUserAsync("ed", Role.Editor);
        await CreateUserAsync("vic", Role.Viewer);

        var (ed, edAccess) = await SignInWithAnswerAsync("ed");
        Assert.Equal(["Tenant A"], edAccess.GetProperty("policies").EnumerateArray().Select(p => p.GetString()));
        Assert.True(edAccess.GetProperty("filtersRows").GetBoolean());
        // What a row filter on an attribute can't narrow; not error groups, service performance or the service map, which it narrows.
        Assert.Equal(
            ["profiles", "httpChecks", "storage", "metrics"],
            edAccess.GetProperty("refused").EnumerateArray().Select(p => p.GetString()));

        // A policy that only hides an attribute the service map is made from: the map is refused, and storage totals (any
        // policy), not other unfiltered reads (nor metrics, read without the series that carry a hidden name).
        var (vic, vicAccess) = await SignInWithAnswerAsync("vic");
        Assert.False(vicAccess.GetProperty("filtersRows").GetBoolean());
        Assert.Equal(["serviceMap", "storage"], vicAccess.GetProperty("refused").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await vic.GetAsync("/api/traces/service-map", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await vic.GetAsync("/api/traces/services", Ct)).StatusCode);

        // Who a rule reads as: the user who last saved it, told to Editors.
        var rule = new { title = "Api", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() };
        var id = await CreateAlertAsync(ed, rule);
        Assert.Equal("ed", (await _admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("runAs").GetString());
        Assert.Equal("ed", (await _admin.GetFromJsonAsync<JsonElement>("/api/alerts", Ct))[0].GetProperty("runAs").GetString());
        (await _admin.PutAsJsonAsync($"/api/alerts/{id}", rule, Ct)).EnsureSuccessStatusCode();
        Assert.Equal(TellTailFactory.AdminUserName, (await _admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("runAs").GetString());
        (await _admin.DeleteAsync($"/api/access-policies/{noPeers}", Ct)).EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Null, (await _server.CreateAuthenticatedClient(Role.Viewer, "viewer2").GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("runAs").ValueKind);
    }

    [Fact]
    public async Task Hidden_attributes_are_refused_through_lookups_variables_and_every_way_of_naming_them()
    {
        await SeedAsync();
        await PolicyAsync(TenantA());
        (await _admin.PutAsync("/api/lookup-tables/people", new StringContent("mail,team\na1@example.com,core\n", Encoding.UTF8, "text/csv"), Ct)).EnsureSuccessStatusCode();
        var viewer = _server.CreateAuthenticatedClient(Role.Viewer);

        foreach (var request in new object[]
        {
            new { query = "| lookup people on mail = Email | stats count(*) by team" },
            new { query = "select count(*) where Email in {{mail}}", variables = new Dictionary<string, string[]?> { ["mail"] = ["a1@example.com"] } },
            new { query = "select count(*) where Email.domain = 'x'" },
            new { query = "select count(*) where Email[?] = 'x'" },
            new { query = "select count(*) where typeof(Email) = 'string'" },
            new { query = "select count(*) where length(Email) > 3" },
        })
        {
            var response = await viewer.PostAsJsonAsync("/api/query", request, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{JsonSerializer.Serialize(request)}: {response.StatusCode} {body}");
            Assert.Contains("hidden from you by an access policy", body, StringComparison.Ordinal);
        }

        // All of a variable drops its condition, so nothing hidden is read: the count of every row the policy allows.
        var all = await viewer.PostAsJsonAsync("/api/query", new { query = "select count(*) where Email in {{mail}}", variables = new Dictionary<string, string[]?> { ["mail"] = null } }, Ct);
        Assert.Equal("select count(*)", (await all.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("query").GetString());
        Assert.Equal("2", await QueryAsync(viewer, "select count(*)"));
    }

    [Fact]
    public async Task Profiles_are_narrowed_by_a_policy_on_where_they_were_sent_from()
    {
        var at = DateTimeOffset.Parse("2026-12-03T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        ProfileSample Sample(string service, string environment, long value) => new()
        {
            Timestamp = at,
            EndTime = at.AddSeconds(10),
            Service = service,
            Environment = environment,
            Type = "cpu",
            Unit = "nanoseconds",
            Stack = ["main", service],
            Value = value,
            Labels = new Dictionary<string, string>(),
            Resource = new Dictionary<string, string> { ["service.name"] = service, ["cloud.region"] = service == "web" ? "eu" : "us" },
            ProfileId = $"{service}-{environment}",
            IngestedAt = at,
        };
        await _server.Services.GetRequiredService<IProfileStore>().AppendAsync([Sample("web", "prod", 10), Sample("web", "dev", 20), Sample("api", "prod", 40)], Ct);
        var vic = await CreateUserAsync("vic", Role.Viewer);
        var policy = await PolicyAsync(new { name = "EU web", filter = "@Resource.cloud.region = 'eu' and @Environment = 'prod'", roles = Array.Empty<string>(), userIds = new[] { vic } });
        var (client, access) = await SignInWithAnswerAsync("vic");
        Assert.DoesNotContain("profiles", access.GetProperty("refused").EnumerateArray().Select(r => r.GetString()));

        var types = await client.GetFromJsonAsync<JsonElement>($"/api/profiles/types?{Range}", Ct);
        Assert.Equal(["web 10"], types.GetProperty("types").EnumerateArray().Select(t => $"{t.GetProperty("service").GetString()} {t.GetProperty("total").GetInt64()}"));
        Assert.Equal(10, (await client.GetFromJsonAsync<JsonElement>($"/api/profiles/flamegraph?type=cpu:nanoseconds&{Range}", Ct)).GetProperty("total").GetInt64());
        Assert.Equal(70, (await _admin.GetFromJsonAsync<JsonElement>($"/api/profiles/flamegraph?type=cpu:nanoseconds&{Range}", Ct)).GetProperty("total").GetInt64());
        var series = await client.GetFromJsonAsync<JsonElement>($"/api/profiles/series?type=cpu:nanoseconds&{Range}", Ct);
        Assert.Equal(10, series.GetProperty("points").EnumerateArray().Sum(p => p.GetProperty("value").GetInt64()));

        // A filter that reads an attribute too can't be applied to samples: refused, and said so at sign-in.
        (await _admin.PutAsJsonAsync($"/api/access-policies/{policy}", new { name = "EU web", filter = "@Service = 'web' and Tenant = 'a'", roles = Array.Empty<string>(), userIds = new[] { vic }, version = 1 }, Ct)).EnsureSuccessStatusCode();
        var (refused, refusedAccess) = await SignInWithAnswerAsync("vic");
        Assert.Contains("profiles", refusedAccess.GetProperty("refused").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await refused.GetAsync($"/api/profiles/types?{Range}", Ct)).StatusCode);
    }

    [Fact]
    public async Task Templates_profiles_anomaly_charts_and_pins_go_through_the_callers_policies()
    {
        await SeedAsync();
        await PolicyAsync(TenantA(roles: [Role.Viewer, Role.Editor]));
        await CreateUserAsync("ed", Role.Editor);
        var ed = await SignInAsync("ed");
        var rule = new { title = "Admin's", query = "@Service = 'api'", @operator = ">", threshold = 0, window = "1m", interval = "10s", suppressFor = "5m", channelIds = Array.Empty<int>() };
        var admins = await CreateAlertAsync(_admin, rule);

        // Templates: the export leaves out rules they can't see; an imported rule reads as the importer.
        Assert.DoesNotContain("Admin's", await ed.GetStringAsync("/api/templates/export?kinds=alerts", Ct), StringComparison.Ordinal);
        const string Template = """{"kind":"AlertRule","version":1,"spec":{"title":"Imported","query":"@Service = 'api'","operator":">","threshold":0,"window":"1m","interval":"10s"}}""";
        (await ed.PostAsync("/api/templates/import", new StringContent(Template, Encoding.UTF8, "application/json"), Ct)).EnsureSuccessStatusCode();
        var imported = (await ed.GetFromJsonAsync<JsonElement>("/api/alerts", Ct)).EnumerateArray().Single(r => r.GetProperty("title").GetString() == "Imported");
        Assert.Equal("ed", imported.GetProperty("runAs").GetString());

        // Anomaly charts: of a rule they can't see, none; a preview reads as them.
        Assert.Equal(HttpStatusCode.NotFound, (await ed.GetAsync($"/api/alerts/{admins}/anomaly", Ct)).StatusCode);
        var preview = await ed.PostAsJsonAsync("/api/alerts/preview", new { query = "Email = 'x'", window = "1h" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
        Assert.Contains("hidden from you by an access policy", await preview.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Profiles, of every kind of read, are refused to a caller whose rows are filtered on an attribute (samples have none).
        foreach (var path in new[] { "/api/profiles/types", $"/api/profiles/flamegraph?type=cpu&{Range}", $"/api/profiles/series?type=cpu&{Range}" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await ed.GetAsync(path, Ct)).StatusCode);
        }

        // A pin they make is read through each reader's policies.
        var placed = (await EventsAsync(ed)).Single(e => Message(e) == "order placed").GetProperty("id").GetString();
        (await ed.PostAsJsonAsync("/api/pins", new { eventId = placed }, Ct)).EnsureSuccessStatusCode();
        Assert.DoesNotContain("@example.com", await ed.GetStringAsync($"/api/events/{placed}", Ct), StringComparison.Ordinal);
        Assert.Contains("a1@example.com", await _admin.GetStringAsync($"/api/events/{placed}", Ct), StringComparison.Ordinal);
    }

    /// <summary>
    /// Profiles are read through a row filter only when it reads nothing samples lack (<see cref="AccessScope.ResourceFilter"/>):
    /// of the built-in properties, only the service, environment and timestamp; resource attributes; every policy's filter.
    /// </summary>
    [Fact]
    public void Only_a_filter_on_where_data_was_sent_from_can_be_applied_to_profiles()
    {
        AccessScope Of(params string[] filters) => AccessScope.Of([.. filters.Select((f, i) => new AccessRule(i + 1, $"P{i}", f, []))]);
        var allowed = new[] { BuiltIn.Service, BuiltIn.Environment, BuiltIn.Timestamp };
        var applied = 0;
        foreach (var field in Enum.GetValues<BuiltIn>())
        {
            var scope = Of($"has(@{field})");
            if (scope.Problem is not null)
            {
                continue;
            }

            applied++;
            Assert.True((scope.ResourceFilter is not null) == allowed.Contains(field), $"@{field}");
            Assert.Equal(scope.ResourceFilter is null, !scope.Permits(AccessNeed.Resources, []));
        }

        Assert.True(applied >= 6, $"{applied} built-ins could be filtered on");

        // Of the functions, only hour_of_day and day_of_week read a column without naming it (the timestamp, allowed): a new
        // function fails here until ResourceFilter is checked against what it reads.
        Assert.Equal(
            [TqlFunction.Lower, TqlFunction.Upper, TqlFunction.Length, TqlFunction.Substring, TqlFunction.IndexOf, TqlFunction.HourOfDay,
                TqlFunction.DayOfWeek, TqlFunction.TypeOf, TqlFunction.Extract, TqlFunction.ToNumber, TqlFunction.ToText],
            Enum.GetValues<TqlFunction>());
        Assert.NotNull(Of("@Resource.cloud.region = 'eu' and @Service in ['a', 'b']", "hour_of_day(@Timestamp) < 12 or @Environment = 'prod'").ResourceFilter);
        Assert.Null(Of("@Service = 'a'", "Tenant = 'a'").ResourceFilter);
        Assert.Null(Of("@Service = 'a' or @Message like 'x%'").ResourceFilter);
        Assert.False(Of("@Service = 'a'", "Tenant = 'a'").Permits(AccessNeed.Resources, []));
        // Only hiding attributes: profiles are read as they are.
        var hiding = AccessScope.Of([new AccessRule(1, "No emails", null, ["Email"])]);
        Assert.Null(hiding.ResourceFilter);
        Assert.True(hiding.Permits(AccessNeed.Resources, []));
    }

    [Fact]
    public void Hidden_attributes_of_span_events_and_links_are_removed_too()
    {
        var scope = AccessScope.Of([new AccessRule(1, "No secrets", null, ["Secret", "`exception.message`"])]);
        var secret = new Dictionary<string, JsonElement> { ["Secret"] = JsonSerializer.SerializeToElement("x"), ["Kept"] = JsonSerializer.SerializeToElement(1) };
        var span = new Span
        {
            TraceId = new string('a', 32),
            SpanId = new string('b', 16),
            Name = "work",
            Kind = SpanKinds.Internal,
            Start = T0,
            DurationNs = 5_000_000,
            Status = SpanStatuses.Unset,
            IngestedAt = T0,
            Service = "api",
            Attributes = secret,
            Events = [new SpanEvent("retry", T0, secret)],
            Links = [new SpanLink(new string('c', 32), new string('d', 16), secret)],
            ErrorGroup = "0123456789abcdef",
        };

        var stripped = scope.Strip(span);

        Assert.Equal(["Kept"], stripped.Attributes.Keys);
        Assert.Equal(["Kept"], Assert.Single(stripped.Events).Attributes.Keys);
        Assert.Equal(["Kept"], Assert.Single(stripped.Links).Attributes.Keys);
        Assert.Null(stripped.ErrorGroup);
    }

    private static LogEvent Event(string message, string service) => new()
    {
        Timestamp = T0,
        IngestedAt = T0,
        Id = Guid.CreateVersion7(),
        Level = "Information",
        MessageTemplate = message,
        Message = message,
        TemplateHash = 0,
        Service = service,
    };

    /// <summary>
    /// Like <see cref="AuditTests"/> for audit entries: every endpoint a non-Admin can call says how it reads stored
    /// telemetry (<see cref="DataAccess"/>), and one that takes a read service, or a service of ours that takes one (by its
    /// registered implementation for an interface), isn't declared as reading none.
    /// </summary>
    [Fact]
    public void Every_endpoint_a_non_admin_can_call_declares_how_it_reads_telemetry()
    {
        var endpoints = _server.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        var undeclared = endpoints
            .Where(e => NonAdminCanCall(e) && e.Metadata.GetMetadata<DataAccessMetadata>() is null)
            .Select(Name).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.Empty(undeclared);

        using var services = _server.Services.CreateScope();
        // The read services, and what reads around a scope (allowed only where named).
        Type[] scopedReads = [typeof(IEventQuery), typeof(ITraceQuery), typeof(IMetricQuery), typeof(IProfileQuery), typeof(IServicePerformanceQuery), typeof(IErrorGroupQuery)];
        Type[] unscopedReads = [typeof(StoreReads), typeof(DuckDbEventStore), typeof(TellTail.Storage.ClickHouse.ClickHouseEventStore), typeof(IEventStore)];
        // Pinning copies the whole event once the scoped read found it; storage totals are refused to any caller a policy
        // restricts; an error group's status is set (its row made from every occurrence) once a scoped read found one.
        string[] readsAroundScope = ["PinEvent", "GetStorage", "SetErrorGroupStatus"];
        // These take the rollup store (the event store, which is one) for how far each rollup is built: no events, nor counts of them.
        string[] readsProgress = ["ListRollups", "GetRollup", "CreateRollup", "UpdateRollup", "RebuildRollup", "DeleteRollup"];
        var misdeclared = endpoints
            .Where(e => NonAdminCanCall(e) && e.Metadata.GetMetadata<MethodInfo>() is { } handler && handler.GetParameters().Any(p =>
                (Reads(p.ParameterType, []) && e.Metadata.GetMetadata<DataAccessMetadata>()?.Access == DataAccess.None && !readsProgress.Contains(Name(e)))
                || (unscopedReads.Contains(p.ParameterType) && !readsAroundScope.Contains(Name(e)))))
            .Select(Name).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.Empty(misdeclared);

        bool Reads(Type type, HashSet<Type> seen)
        {
            if (scopedReads.Contains(type) || unscopedReads.Contains(type))
            {
                return true;
            }

            if (!type.Assembly.GetName().Name!.StartsWith("TellTail.", StringComparison.Ordinal) || !seen.Add(type))
            {
                return false;
            }

            return type.IsInterface
                ? services.ServiceProvider.GetServices(type).Any(s => Reads(s!.GetType(), seen))
                : type.GetConstructors().Any(c => c.GetParameters().Any(p => Reads(p.ParameterType, seen)));
        }

        static bool NonAdminCanCall(RouteEndpoint e)
        {
            if (e.Metadata.GetMetadata<IAllowAnonymous>() is not null || e.Metadata.GetMetadata<IAuthorizeData>() is null)
            {
                return false;
            }

            var policies = e.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();
            return !policies.Contains(UserAuthentication.AdminPolicy) && !policies.Contains(ApiKeyAuthentication.IngestPolicy);
        }

        static string Name(RouteEndpoint e) => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName ?? e.RoutePattern.RawText!;
    }

    private async Task SeedAsync()
    {
        var response = await _admin.PostAsync("/api/ingest/json", new StringContent(Sample, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<int> PolicyAsync(object policy)
    {
        var response = await _admin.PostAsJsonAsync("/api/access-policies", policy, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private async Task AssertInvalidAsync(object policy, string field, string? contains = null)
    {
        var response = await _admin.PostAsJsonAsync("/api/access-policies", policy, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors");
        Assert.True(errors.TryGetProperty(field, out var messages), errors.GetRawText());
        if (contains is not null)
        {
            Assert.Contains(contains, messages[0].GetString(), StringComparison.Ordinal);
        }
    }

    private static async Task AssertRefusedAsync(Task<HttpResponseMessage> send, string field)
    {
        var response = await send;
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains("access policy", problem.GetProperty("errors").GetProperty(field)[0].GetString(), StringComparison.Ordinal);
    }

    private static async Task AssertAlertRefusedAsync(HttpClient client, object rule, string message)
    {
        var response = await client.PostAsJsonAsync("/api/alerts", rule, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(message, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").GetProperty("query")[0].GetString(), StringComparison.Ordinal);
    }

    private static async Task<int> CreateAlertAsync(HttpClient client, object rule)
    {
        var response = await client.PostAsJsonAsync("/api/alerts", rule, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    private static async Task<JsonElement> AlertStateAsync(HttpClient client, int id) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");

    private static async Task<List<JsonElement>> EventsAsync(HttpClient client, string? filter = null, string? order = null)
    {
        var url = $"/api/events?{Range}&limit=100"
            + (filter is null ? "" : "&filter=" + Uri.EscapeDataString(filter))
            + (order is null ? "" : "&order=" + order);
        var response = await client.GetAsync(url, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{url}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("events").EnumerateArray()];
    }

    private static string Message(JsonElement e) => e.GetProperty("message").GetString()!;

    private static List<string> Messages(IEnumerable<JsonElement> events) => [.. events.Select(Message)];

    // The rows as text, a row's cells joined by |, rows by ; in order (the stores order groups of equal counts as they will).
    private static async Task<string> QueryAsync(HttpClient client, string query)
    {
        var response = await client.PostAsJsonAsync("/api/query", new { query, from = T0.AddHours(-1), to = T0.AddHours(1) }, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{query}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        var rows = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray()
            .Select(r => string.Join('|', r.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString() : c.GetRawText())));
        return string.Join(';', rows.Order(StringComparer.Ordinal));
    }

    private async Task<string> CreateUserAsync(string userName, string role)
    {
        var response = await _admin.PostAsJsonAsync("/api/users", new { userName, password = Password, role }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<UserEndpoints.UserSummary>(Ct))!.Id;
    }

    private async Task<HttpClient> SignInAsync(string userName)
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        (await client.PostAsJsonAsync("/api/auth/login", new { userName, password = Password }, Ct)).EnsureSuccessStatusCode();
        return client;
    }

    private async Task<int> ComputedFieldAsync(string name)
    {
        var response = await _admin.PostAsJsonAsync("/api/computed-fields", new { name, kind = "expression", expression = "Tenant" }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
    }

    // A client signed in by password, and the access the sign-in answered with.
    private async Task<(HttpClient Client, JsonElement Access)> SignInWithAnswerAsync(string userName)
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Add(UserAuthentication.CsrfHeader, "1");
        var response = await client.PostAsJsonAsync("/api/auth/login", new { userName, password = Password }, Ct);
        response.EnsureSuccessStatusCode();
        return (client, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("access"));
    }

    private async Task<string> AdminIdAsync() =>
        (await _admin.GetFromJsonAsync<List<UserEndpoints.UserSummary>>("/api/users", Ct))!.Single(u => u.UserName == TellTailFactory.AdminUserName).Id;

    private async Task<(int Id, string Token)> CreateKeyAsync(string[] permissions)
    {
        var response = await _admin.PostAsJsonAsync("/api/apikeys", new { title = "key " + Guid.NewGuid().ToString("N")[..8], permissions }, Ct);
        var created = (await response.Content.ReadFromJsonAsync<ApiKeyEndpoints.CreatedApiKey>(Ct))!;
        return (created.ApiKey.Id, created.Token);
    }

    private HttpClient Bearer(string token)
    {
        var client = _server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Runs <see cref="BeforeNext"/> once, before the access policies are next read.</summary>
    private sealed class PolicyReads : DbCommandInterceptor
    {
        private Func<Task>? _beforeNext;

        public Func<Task>? BeforeNext
        {
            set => _beforeNext = value;
        }

        public bool Ran => _beforeNext is null;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"AccessPolicies\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _beforeNext, null) is { } run)
            {
                await run();
            }

            return result;
        }
    }
}
