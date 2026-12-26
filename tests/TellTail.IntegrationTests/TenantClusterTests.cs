using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.Utility;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary>Tenants in scaled mode: two nodes on one Postgres, ClickHouse and Redis, and installs there that become tenants.</summary>
[Collection(NpgsqlPoolsCollection.Name)]
public sealed class TenantClusterTests(ClusterFixture cluster) : IClassFixture<ClusterFixture>
{
    private const string Schema = PostgresTenantRegistryDbContext.Schema;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Dictionary<string, string> Settings()
    {
        var settings = Tenancy.Settings();
        foreach (var (key, value) in cluster.ClusterSettings())
        {
            settings[key] = value;
        }

        return settings;
    }

    private static TellTailFactory Node(Dictionary<string, string> settings, TimeProvider? clock = null) =>
        TellTailFactory.With(settings, services => services.AddSingleton(clock ?? TimeProvider.System));

    [Fact]
    public async Task A_super_admins_single_sign_on_begun_on_one_node_ends_on_another_with_one_key_ring()
    {
        var provider = new FakeOidcProvider();
        var settings = Settings();
        settings["Tenants:Console:Oidc:Authority"] = FakeOidcProvider.Issuer;
        settings["Tenants:Console:Oidc:ClientId"] = FakeOidcProvider.ClientId;
        settings["Tenants:Console:Oidc:ClientSecret"] = FakeOidcProvider.ClientSecret;
        settings["Tenants:Console:Oidc:SuperAdminGroups:0"] = "super-admins";
        await using var a = TellTailFactory.With(settings, services => services.UseConsoleOidc(provider));
        await using var b = TellTailFactory.With(settings, services => services.UseConsoleOidc(provider));
        await Task.WhenAll(a.ConsoleAsync(), b.ConsoleAsync());

        // Begun at node A, finished at node B: B reads the state A protected.
        var start = await a.At(Tenancy.ConsoleHost, cookies: false).GetAsync("/api/console/oidc/login?returnUrl=/tenants", Ct);
        var authorize = System.Web.HttpUtility.ParseQueryString(start.Headers.Location!.Query);
        var identity = new Dictionary<string, object> { ["sub"] = "u1", ["preferred_username"] = "dana", ["groups"] = new[] { "super-admins" } };
        var code = provider.IssueCode(identity, authorize["nonce"]!, authorize["code_challenge"]!);
        var finish = b.At(Tenancy.ConsoleHost, cookies: false);
        finish.DefaultRequestHeaders.Add("Cookie", string.Join("; ", start.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));
        var callback = await finish.GetAsync($"/api/console/oidc/callback?code={code}&state={Uri.EscapeDataString(authorize["state"]!)}", Ct);
        Assert.Equal("/tenants", callback.Headers.Location!.OriginalString);

        // Its session works on A too.
        var session = callback.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(SuperAdminAuthentication.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];
        var back = a.At(Tenancy.ConsoleHost, cookies: false);
        back.DefaultRequestHeaders.Add("Cookie", session);
        Assert.Equal(HttpStatusCode.OK, (await back.GetAsync("/api/tenants", Ct)).StatusCode);

        // Both consoles started, and made one key between them.
        await using var connection = new NpgsqlConnection(settings["Metadata:ConnectionString"]);
        await connection.OpenAsync(Ct);
        await using var count = new NpgsqlCommand($"SELECT count(*) FROM {Schema}.\"ConsoleKeys\"", connection);
        Assert.Equal(1L, await count.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task A_super_admins_saml_sign_in_begun_on_one_node_ends_on_another_and_its_assertion_is_used_once_on_any()
    {
        var idp = new FakeSamlIdp();
        const string console = $"http://{Tenancy.ConsoleHost}";
        var settings = Settings();
        settings["Tenants:Console:Saml:IdpSsoUrl"] = FakeSamlIdp.SsoUrl;
        settings["Tenants:Console:Saml:IdpEntityId"] = FakeSamlIdp.EntityId;
        settings["Tenants:Console:Saml:IdpCertificate"] = idp.CertificatePem;
        settings["Tenants:Console:Saml:BaseUrl"] = console;
        settings["Tenants:Console:Saml:SuperAdminGroups:0"] = "super-admins";
        await using var a = Node(settings);
        await using var b = Node(settings);
        await Task.WhenAll(a.ConsoleAsync(), b.ConsoleAsync());

        // Begun at node A, posted to node B, finished at node A: each reads what the other protected.
        var start = await a.At(Tenancy.ConsoleHost, cookies: false).GetAsync("/api/console/saml/login?returnUrl=/tenants", Ct);
        var state = start.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var response = FakeSamlIdp.Encode(idp.Respond(new FakeSamlIdp.Assertion
        {
            RequestId = FakeSamlIdp.ReadRequest(start.Headers.Location!).Id,
            Audience = $"{console}/api/console/saml/metadata",
            Recipient = $"{console}/api/console/saml/acs",
            Destination = $"{console}/api/console/saml/acs",
            Attributes = new() { ["groups"] = ["super-admins"] },
        }));
        var form = new Dictionary<string, string> { ["SAMLResponse"] = response };
        var acs = await b.At(Tenancy.ConsoleHost, cookies: false).PostAsync("/api/console/saml/acs", new FormUrlEncodedContent(form), Ct);
        Assert.Equal(HttpStatusCode.SeeOther, acs.StatusCode);
        var finish = a.At(Tenancy.ConsoleHost, cookies: false);
        finish.DefaultRequestHeaders.Add("Cookie", state);
        Assert.Equal("/tenants", (await finish.GetAsync(acs.Headers.Location, Ct)).Headers.Location!.OriginalString);

        // The same response at node A: used already, on B.
        var replayed = await a.At(Tenancy.ConsoleHost, cookies: false).PostAsync("/api/console/saml/acs", new FormUrlEncodedContent(form), Ct);
        Assert.Equal("/login?error=failed", replayed.Headers.Location!.OriginalString);
        Assert.Contains(
            await a.Services.GetRequiredService<TenantRegistry>().AuditAsync(null, 20, Ct),
            e => e.Details == "SAML single sign-on refused: the assertion was used before (replayed)");
    }

    [Fact]
    public async Task What_is_done_to_a_tenant_on_one_node_reaches_the_others()
    {
        var settings = Settings();
        var clock = new MovableClock();
        var dataOfB = Directory.CreateTempSubdirectory("telltail-node-b-").FullName;
        await using var a = Node(settings, clock);
        await using var firstB = TellTailFactory.WithDataPath(dataOfB, settings);
        var b = firstB;
        var root = await a.SuperAdminAsync();
        await b.ConsoleAsync();

        await a.CreateTenantAsync(root, "acme");
        await a.CreateTenantAsync(root, "globex");
        await Served(b, "acme", HttpStatusCode.OK);
        await Served(b, "globex", HttpStatusCode.OK);

        // Signed in on one node, read on the other; a live tail sees what the other node took in, of its own tenant only.
        var cookie = await a.CookieAsync($"acme.{Tenancy.Domain}");
        var acme = b.Tenant("acme", cookies: false);
        acme.DefaultRequestHeaders.Add("Cookie", cookie);
        await using (var hub = b.Tail($"acme.{Tenancy.Domain}", ("Cookie", cookie)))
        {
            await hub.StartAsync(Ct);
            var tail = await LiveTailTests.TailAsync(hub, Ct);
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(a.Tenant("globex"), await KeyAsync(a, "globex"), "globex's"));
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(a.Tenant("acme"), await KeyAsync(a, "acme"), "acme's"));
            var batch = await tail.ReadAsync(Ct).AsTask().WaitAsync(Timeout, Ct);
            Assert.Equal("acme's", Assert.Single(batch.Events).Message);
            await Task.Delay(300, Ct);
            Assert.False(tail.TryRead(out _));
        }

        Assert.Equal(["acme's"], await Tenancy.MessagesAsync(acme));

        // Each tenant has one leader for its jobs, whichever node that is.
        foreach (var slug in new[] { "acme", "globex" })
        {
            var elections = new[] { a, b }.Select(node => node.TenantServices(slug).GetRequiredService<PostgresLeaderElection>()).ToList();
            await Tenancy.EventuallyAsync(() => Task.FromResult(elections.Any(e => e.IsLeader)), $"a leader of {slug}");
            await Task.Delay(500, Ct);
            Assert.Single(elections, e => e.IsLeader);
        }

        // A session of the console holds on every node too.
        var consoleCookie = (await a.At(Tenancy.ConsoleHost, cookies: false).PostAsJsonAsync(
            "/api/console/session", new { userName = Tenancy.SuperAdmin, password = Tenancy.SuperAdminPassword }, Ct)).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/tenants"))
        {
            request.Headers.Add("Cookie", consoleCookie);
            Assert.Equal(HttpStatusCode.OK, (await b.At(Tenancy.ConsoleHost, cookies: false).SendAsync(request, Ct)).StatusCode);
        }

        // Disabled on one, gone from both. Its data can't go before every node must have stopped it.
        Assert.Equal(HttpStatusCode.OK, (await root.PostAsJsonAsync("/api/tenants/acme/disable", new { }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.Tenant("acme").GetAsync("/api/version", Ct)).StatusCode);
        await Served(b, "acme", HttpStatusCode.NotFound);
        await Served(b, "globex", HttpStatusCode.OK);
        var early = await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Contains("can't be deleted yet", await early.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var tenant = (await a.Services.GetRequiredService<TenantRegistry>().FindAsync("acme", Ct))!;
        var folders = new[] { a, b }.Select(node => Path.Combine(node.DataPath, "tenants", tenant.StorageName)).ToList();
        Assert.All(folders, folder => Assert.True(Directory.Exists(folder)));

        // One that starts while a tenant is disabled knows it too.
        await firstB.DisposeAsync();
        await using var secondB = TellTailFactory.WithDataPath(dataOfB, settings);
        await secondB.ConsoleAsync();
        await Served(secondB, "globex", HttpStatusCode.OK);
        Assert.Equal(1, await DatabasesAsync(settings, tenant.DatabaseName));
        clock.Advance(TenantSupervisor.StaleAfter);
        Assert.Equal(HttpStatusCode.Conflict, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
        clock.Advance(TenantSupervisor.StoppedAfter - TenantSupervisor.StaleAfter);
        var deleted = await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
        Assert.True(deleted.StatusCode == HttpStatusCode.NoContent, await deleted.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, await DatabasesAsync(settings, tenant.DatabaseName));

        // The node that didn't delete it forgets its queues.
        await Tenancy.EventuallyAsync(() => Task.FromResult(!folders.Any(Directory.Exists)), "both nodes' folders of the tenant to go");
        await secondB.DisposeAsync();
        Directory.Delete(dataOfB, recursive: true);
    }

    [Fact]
    public async Task A_node_that_cant_read_the_registry_stops_serving_tenants_until_it_can()
    {
        var settings = Settings();
        var clock = new MovableClock();
        await using var node = Node(settings, clock);
        await node.CreateTenantAsync(await node.SuperAdminAsync(), "acme");
        await Served(node, "acme", HttpStatusCode.OK);
        await using var tail = node.Tail($"acme.{Tenancy.Domain}", ("Cookie", await node.CookieAsync($"acme.{Tenancy.Domain}")));
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tail.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await tail.StartAsync(Ct);

        await ExecuteAsync(settings, $"ALTER SCHEMA {PostgresTenantRegistryDbContext.Schema} RENAME TO elsewhere");
        await Task.Delay(1500, Ct); // a read that had begun
        Assert.Equal(HttpStatusCode.OK, (await node.Tenant("acme").GetAsync("/api/version", Ct)).StatusCode);
        Assert.False(closed.Task.IsCompleted);
        clock.Advance(TenantSupervisor.StaleAfter);

        // Another node may have disabled it by now. The default tenant isn't in the registry.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await node.Tenant("acme").GetAsync("/api/version", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await node.CreateClient().GetAsync("/api/version", Ct)).StatusCode);

        // Nor does what had begun go on: it is stopped, with its tails and jobs.
        await closed.Task.WaitAsync(Timeout, Ct);

        await ExecuteAsync(settings, $"ALTER SCHEMA elsewhere RENAME TO {PostgresTenantRegistryDbContext.Schema}");
        await Served(node, "acme", HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_change_that_hangs_on_the_registry_doesnt_keep_a_node_from_stopping_its_tenants()
    {
        var settings = Settings();
        settings["Metadata:ConnectionString"] = new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"]) { CommandTimeout = 600 }.ConnectionString;
        var clock = new MovableClock();
        await using var node = Node(settings, clock);
        var root = await node.SuperAdminAsync();
        await node.CreateTenantAsync(root, "acme");
        await node.CreateTenantAsync(root, "globex");
        await Served(node, "acme", HttpStatusCode.OK);
        var stopping = node.Services.GetRequiredService<TenantSupervisor>().Route("acme").App!.Stopping;

        // Someone holds the row of another tenant that this node disables.
        await using var connection = new NpgsqlConnection(settings["Metadata:ConnectionString"]);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using var command = new NpgsqlCommand($"""UPDATE {Schema}."Tenants" SET "Name" = 'held' WHERE "Slug" = 'globex'""", connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
        var disabling = root.PostAsync("/api/tenants/globex/disable", null, Ct);
        await Task.Delay(1500, Ct);
        Assert.False(disabling.IsCompleted);
        Assert.False(stopping.IsCancellationRequested);
        clock.Advance(TenantSupervisor.StaleAfter);
        await Tenancy.EventuallyAsync(() => Task.FromResult(stopping.IsCancellationRequested), "acme to be stopped");

        await transaction.RollbackAsync(Ct);
        (await disabling).EnsureSuccessStatusCode();
        await Served(node, "globex", HttpStatusCode.NotFound);
        await Served(node, "acme", HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_start_that_waits_for_another_node_doesnt_hold_up_a_disable()
    {
        var settings = Settings();
        await using var node = Node(settings);
        var root = await node.SuperAdminAsync();
        await node.CreateTenantAsync(root, "acme");
        var tenant = (await node.Services.GetRequiredService<TenantRegistry>().FindAsync("acme", Ct))!;
        Assert.Equal(HttpStatusCode.OK, (await root.PostAsync("/api/tenants/acme/disable", null, Ct)).StatusCode);

        // A node that hangs while it starts the tenant has the lock they take turns with.
        var database = new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"]) { Database = tenant.DatabaseName }.ConnectionString;
        await using (await Cluster.TakeStartupTurnAsync(database, Ct))
        {
            var enabling = root.PostAsync("/api/tenants/acme/enable", null, Ct);
            await Tenancy.EventuallyAsync(
                async () => (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("status").GetString() == "starting", "acme to be starting");
            await Task.Delay(1000, Ct);
            Assert.False(enabling.IsCompleted);
            Assert.Equal(HttpStatusCode.OK, (await root.PostAsync("/api/tenants/acme/disable", null, Ct).WaitAsync(Timeout, Ct)).StatusCode);
            await enabling.WaitAsync(Timeout, Ct);
        }

        Assert.Equal(HttpStatusCode.OK, (await root.PostAsync("/api/tenants/acme/enable", null, Ct)).StatusCode);
        await Served(node, "acme", HttpStatusCode.OK);
    }

    [Fact]
    public async Task Databases_without_their_mark_are_removed_only_when_empty()
    {
        var settings = Settings();
        await using var server = Node(settings);
        await server.ConsoleAsync();
        var storage = server.Services.GetRequiredService<TenantStorage>();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        using var clickHouse = new ClickHouseClient(settings["Storage:ClickHouse:ConnectionString"]);

        // Cut off between making each and marking it: nothing in them, or not all of the mark.
        foreach (var slug in new[] { "bare", "half" })
        {
            var tenant = (await registry.AddAsync(slug, slug, Ct))!;
            await ExecuteAsync(settings, $"CREATE DATABASE {tenant.DatabaseName}");
            await clickHouse.ExecuteNonQueryAsync($"CREATE DATABASE {tenant.DatabaseName}", cancellationToken: Ct);
            if (slug == "half")
            {
                await clickHouse.ExecuteNonQueryAsync($"CREATE TABLE {tenant.DatabaseName}.{TenantStorage.OwnerTable} (id String) ENGINE = MergeTree ORDER BY id", cancellationToken: Ct);
            }

            await storage.DropAsync(storage.Of(tenant), Ct);
            Assert.Equal((0, 0), await Databases(tenant));
        }

        // Something in one of them: whose, nobody can tell.
        var other = (await registry.AddAsync("other", "other", Ct))!;
        await ExecuteAsync(settings, $"CREATE DATABASE {other.DatabaseName}");
        await clickHouse.ExecuteNonQueryAsync($"CREATE DATABASE {other.DatabaseName}", cancellationToken: Ct);
        await clickHouse.ExecuteNonQueryAsync($"CREATE TABLE {other.DatabaseName}.events (id String) ENGINE = MergeTree ORDER BY id", cancellationToken: Ct);
        Assert.Contains("ClickHouse database", await Refused(other), StringComparison.Ordinal);
        await clickHouse.ExecuteNonQueryAsync($"DROP TABLE {other.DatabaseName}.events SYNC", cancellationToken: Ct);
        await ExecuteAsync(settings, "CREATE TABLE users (id int)", other.DatabaseName);
        Assert.Contains("Postgres database", await Refused(other), StringComparison.Ordinal);
        Assert.Equal((0, 1), await Databases(other));

        async Task<string> Refused(Tenant tenant)
        {
            var refused = await Assert.ThrowsAsync<TenantStorageException>(() => storage.DropAsync(storage.Of(tenant), Ct));
            Assert.Contains("isn't marked as this tenant's", refused.Message, StringComparison.Ordinal);
            return refused.Message;
        }

        async Task<(long ClickHouse, long Postgres)> Databases(Tenant tenant) => (
            Convert.ToInt64(await clickHouse.ExecuteScalarAsync($"SELECT count() FROM system.databases WHERE name = '{tenant.DatabaseName}'", cancellationToken: Ct), CultureInfo.InvariantCulture),
            await DatabasesAsync(settings, tenant.DatabaseName));
    }

    [Fact]
    public async Task An_install_on_the_same_servers_becomes_a_tenant_by_its_databases()
    {
        // Two installs, each with databases of its own.
        var (settings, source) = (Settings(), cluster.ClusterSettings());
        source["Cluster:Enabled"] = "false";
        var (metadata, events) = (new NpgsqlConnectionStringBuilder(source["Metadata:ConnectionString"]).Database!, ClickHouseDatabase(source));
        string key;
        await using (var install = TellTailFactory.With(source))
        {
            var admin = install.CreateAuthenticatedClient();
            key = await Tenancy.ApiKeyAsync(admin);
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(install.CreateClient(), key, "from before"));

            var (running, why) = await AdoptAsync("--metadata-database", metadata, "--events-database", events);
            Assert.True(running == 1 && why.Contains("being accessed by other users", StringComparison.Ordinal), why);
        }

        NpgsqlConnection.ClearAllPools();
        await Refused("There is no Postgres database nowhere", "--metadata-database", "nowhere", "--events-database", events);
        await Refused("There is no ClickHouse database nowhere", "--metadata-database", metadata, "--events-database", "nowhere");
        await Refused("--events-database", "--metadata-database", metadata);
        await Refused("--metadata-database", "--events-database", events);
        await Refused("nothing of a data folder would be used", "--data", Path.GetTempPath());
        await Refused("this server's own", "--metadata-database", new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"]).Database!, "--events-database", events);
        await Refused("this server's own", "--metadata-database", metadata, "--events-database", ClickHouseDatabase(settings));

        await using var server = Node(settings);
        var root = await server.SuperAdminAsync();

        // An earlier try was cut off once it had renamed the first one.
        var begun = (await server.Services.GetRequiredService<TenantRegistry>().AddAsync("acme", "Acme", Ct, TenantState.Adopting))!;
        await ExecuteAsync(settings, $"ALTER DATABASE \"{metadata}\" RENAME TO {begun.DatabaseName}");
        Assert.Contains("is being adopted", (await AdoptAsync("--metadata-database", metadata, "--events-database", events)).Output, StringComparison.Ordinal);
        await ExecuteAsync(settings, $"""UPDATE {PostgresTenantRegistryDbContext.Schema}."Tenants" SET "StateChangedAt" = "StateChangedAt" - interval '1 hour'""");
        var (exitCode, output) = await AdoptAsync("--metadata-database", metadata, "--events-database", events);
        Assert.True(exitCode == 0, output);
        await Served(server, "acme", HttpStatusCode.OK);
        var acme = await server.SignInAsync("acme");
        Assert.Equal(["from before"], await Tenancy.MessagesAsync(acme));
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), key, "since"));
        Assert.Equal(["from before", "since"], await Tenancy.MessagesAsync(acme));
        Assert.Empty(await Tenancy.MessagesAsync(server.CreateAuthenticatedClient()));

        // A tenant's databases aren't an install's, and neither is one that has tenants.
        var tenant = (await server.Services.GetRequiredService<TenantRegistry>().FindAsync("acme", Ct))!;
        await Refused("is a tenant's already", "--metadata-database", tenant.DatabaseName, "--events-database", events);
        var others = Settings();
        var (_, hasTenants) = await TenantCommandTests.RunAsync(
            server.DataPath, others, null, "tenants", "adopt", "umbrella",
            "--metadata-database", new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"]).Database!, "--events-database", ClickHouseDatabase(settings));
        Assert.Contains("has tenants of its own", hasTenants, StringComparison.Ordinal);
        Assert.Equal("acme", Assert.Single((await root.GetFromJsonAsync<JsonElement>("/api/tenants", Ct)).GetProperty("tenants").EnumerateArray()).GetProperty("slug").GetString());

        Task<(int ExitCode, string Output)> AdoptAsync(params string[] args) => RunAdoptAsync(settings, "acme", args);

        async Task Refused(string why, params string[] args)
        {
            var (code, said) = await RunAdoptAsync(settings, "initech", args);
            Assert.True(code == 1 && said.Contains(why, StringComparison.Ordinal) && !said.Contains("Part of it", StringComparison.Ordinal), $"{why}: {code} {said}");
        }
    }

    /// <param name="givenUp">Deleted in the console meanwhile: it had been paused for long before it moved anything.</param>
    /// <param name="taken">And its name is taken just when its entry is put back.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_adoption_whose_rename_was_done_but_never_answered_is_finished_by_running_it_again(bool givenUp, bool taken)
    {
        var (settings, source) = (Settings(), cluster.ClusterSettings());
        source["Cluster:Enabled"] = "false";
        var (metadata, events) = (new NpgsqlConnectionStringBuilder(source["Metadata:ConnectionString"]).Database!, ClickHouseDatabase(source));
        await using (var install = TellTailFactory.With(source))
        {
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(install.CreateClient(), await Tenancy.ApiKeyAsync(install.CreateAuthenticatedClient()), "kept"));
        }

        NpgsqlConnection.ClearAllPools();
        string[] args = ["--metadata-database", metadata, "--events-database", events];
        var direct = new ClickHouseClientSettings(settings["Storage:ClickHouse:ConnectionString"]);
        await using (var lossy = await RenamesUnansweredAsync(
            direct, () => givenUp ? ExecuteAsync(settings, $"""DELETE FROM {Schema}."Tenants"; {(taken ? TakeName : "")}""") : Task.CompletedTask))
        {
            var through = new Uri(lossy.Urls.Single());
            var (failed, why) = await RunAdoptAsync(
                new(settings) { ["Storage:ClickHouse:ConnectionString"] = $"Host={through.Host};Port={through.Port};Database={direct.Database};Username={direct.Username};Password={direct.Password}" }, "acme", args);
            Assert.True(failed == 1 && why.Contains("Part of it is moved, or may be", StringComparison.Ordinal), why);
            Assert.True(why.Contains("run the same command again", StringComparison.Ordinal) != taken && why.Contains("by hand", StringComparison.Ordinal) == taken, why);
        }

        if (taken)
        {
            return;
        }

        // What could be put back was. The entry says where the rest is.
        Assert.Equal(1, await DatabasesAsync(settings, metadata));
        await ExecuteAsync(settings, $"""UPDATE {PostgresTenantRegistryDbContext.Schema}."Tenants" SET "StateChangedAt" = "StateChangedAt" - interval '1 hour'""");
        var (exitCode, output) = await RunAdoptAsync(settings, "acme", args);
        Assert.True(exitCode == 0 && output.Contains($"Postgres database {metadata}, what an earlier run moved", StringComparison.Ordinal), output);
        await using var server = Node(settings);
        await Served(server, "acme", HttpStatusCode.OK);
        Assert.Equal(["kept"], await Tenancy.MessagesAsync(await server.SignInAsync("acme")));
    }

    /// <summary>Refuses a new entry as the unique index does when another node has just added one of that name.</summary>
    private const string TakeName =
        $$"""
        CREATE FUNCTION {{Schema}}.taken() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE unique_violation; END $f$;
        CREATE TRIGGER taken BEFORE INSERT ON {{Schema}}."Tenants" FOR EACH ROW EXECUTE FUNCTION {{Schema}}.taken();
        """;

    /// <summary>Passes everything on to ClickHouse, but closes the connection instead of answering a rename that was done.</summary>
    private static async Task<WebApplication> RenamesUnansweredAsync(ClickHouseClientSettings server, Func<Task> renamed)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var proxy = builder.Build();
        var client = new HttpClient { BaseAddress = new($"http://{server.Host}:{server.Port}") };
        proxy.Lifetime.ApplicationStopped.Register(client.Dispose);
        proxy.Run(async context =>
        {
            var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            using var request = new HttpRequestMessage(new(context.Request.Method), $"{context.Request.Path}{context.Request.QueryString}") { Content = new ByteArrayContent(body.ToArray()) };
            foreach (var (name, value) in context.Request.Headers.Where(h => h.Key is not ("Host" or "Transfer-Encoding" or "Content-Length")))
            {
                _ = request.Headers.TryAddWithoutValidation(name, value.ToArray()) || request.Content.Headers.TryAddWithoutValidation(name, value.ToArray());
            }

            using var answer = await client.SendAsync(request, context.RequestAborted);
            body.Position = 0;
            using var sql = new StreamReader(context.Request.Headers.ContentEncoding == "gzip" ? new GZipStream(body, CompressionMode.Decompress) : body);
            if ((await sql.ReadToEndAsync(context.RequestAborted)).Contains("RENAME DATABASE", StringComparison.Ordinal))
            {
                Assert.True(answer.IsSuccessStatusCode);
                await renamed();
                context.Abort();
                return;
            }

            context.Response.StatusCode = (int)answer.StatusCode;
            foreach (var (name, value) in answer.Headers.Concat(answer.Content.Headers).Where(h => h.Key is not ("Transfer-Encoding" or "Connection" or "Keep-Alive")))
            {
                context.Response.Headers[name] = value.ToArray();
            }

            await answer.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        await proxy.StartAsync(Ct);
        return proxy;
    }

    private static async Task<(int ExitCode, string Output)> RunAdoptAsync(Dictionary<string, string> settings, string slug, params string[] args)
    {
        var folder = Directory.CreateTempSubdirectory("telltail-adopt-").FullName;
        try
        {
            // Another machine's folder would do: nothing in it is needed.
            return await TenantCommandTests.RunAsync(folder, new(settings), null, ["tenants", "adopt", slug, .. args]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task What_a_super_admin_has_under_way_neither_outlives_their_password_nor_keeps_them_from_being_removed()
    {
        const string password = "a long pass phrase";
        var settings = Settings();
        await using var node = Node(settings);
        await node.ConsoleAsync();
        var registry = node.Services.GetRequiredService<TenantRegistry>();
        var eve = (await registry.AddSuperAdminAsync("eve", password, Ct))!;
        var signedIn = (await registry.CheckPasswordAsync("eve", password, Ct)).Admin!;
        var session = (await registry.FindTokenAsync((await registry.CreateSessionAsync(signedIn, Ct))!, SuperAdminTokenKind.Session, Ct))!;

        // Another node is in the middle of changing the password: a session and a token wait for that, and then aren't made.
        var (made, token) = await DuringAsync(
            $"""UPDATE {Schema}."SuperAdmins" SET "PasswordHash" = 'another'; DELETE FROM {Schema}."Tokens" """, 2,
            () => Both(registry.CreateSessionAsync(signedIn, Ct), registry.CreateTokenAsync(eve.Id, session.Id, "late", TimeSpan.FromDays(1), Ct)));
        Assert.Equal((null, null), (made, token));

        // Another node is setting two-factor sign-in up: a session of a password checked before that waits, and isn't made.
        var ann = (await registry.AddSuperAdminAsync("ann", password, Ct))!;
        var annSignedIn = (await registry.CheckPasswordAsync("ann", password, Ct)).Admin!;
        var withoutCode = await DuringAsync(
            $"""UPDATE {Schema}."SuperAdmins" SET "TwoFactorSecret" = 'a key' WHERE "Id" = {ann.Id}; DELETE FROM {Schema}."Tokens" WHERE "SuperAdminId" = {ann.Id}""", 1,
            () => registry.CreateSessionAsync(annSignedIn, Ct));
        Assert.Null(withoutCode);

        // Codes tried at once, on any node, are counted before they are checked: no more than the lockout allows.
        var admitted = await Task.WhenAll(Enumerable.Range(0, 3 * TenantRegistry.MaxFailedSignIns).Select(_ => registry.AdmitCodeAsync(ann.Id, 0, Ct)));
        Assert.Equal(TenantRegistry.MaxFailedSignIns, admitted.Count(a => a));
        Assert.NotNull((await registry.FindSuperAdminAsync(ann.Id, Ct))!.LockedUntil);

        // Wrong passwords counted meanwhile don't cut a longer lock short.
        await ExecuteAsync(settings, $"""UPDATE {Schema}."SuperAdmins" SET "LockedUntil" = now() + interval '1 day' WHERE "Id" = {ann.Id}""");
        var codeLock = (await registry.FindSuperAdminAsync(ann.Id, Ct))!.LockedUntil;
        for (var i = 0; i < TenantRegistry.MaxFailedSignIns; i++)
        {
            await registry.CountFailedSignInAsync(ann.Id, Ct);
        }

        Assert.Equal(codeLock, (await registry.FindSuperAdminAsync(ann.Id, Ct))!.LockedUntil);
        Assert.Equal("ann", (await registry.RemoveSuperAdminAsync(ann.Id, Ct)).Removed?.UserName);

        // Another node is in the middle of making a token (or a session): a removal waits for it, and isn't refused.
        var root = (await registry.AddSuperAdminAsync("root", password, Ct))!;
        var (removed, last) = await DuringAsync(
            $"""UPDATE {Schema}."SuperAdmins" SET "FailedSignIns" = "FailedSignIns" WHERE "Id" = {eve.Id}""", 1, () => registry.RemoveSuperAdminAsync(eve.Id, Ct));
        Assert.Equal(("eve", false), (removed?.UserName, last));
        Assert.Null((await registry.SetPasswordAsync(eve.Id, password, Ct)).Admin);

        // Of two who remove each other, one stays.
        for (var i = 0; i < 10; i++)
        {
            var other = (await registry.AddSuperAdminAsync($"other {i}", password, Ct))!;
            var (first, second) = await Both(registry.RemoveSuperAdminAsync(root.Id, Ct), registry.RemoveSuperAdminAsync(other.Id, Ct));
            Assert.True(first.Last != second.Last, $"{first} {second}");
            root = Assert.Single(await registry.ListSuperAdminsAsync(Ct));
        }

        static async Task<(T1, T2)> Both<T1, T2>(Task<T1> one, Task<T2> two) => (await one, await two);

        // Does it while a transaction of someone else's has done the SQL, which it ends once that many statements wait for it.
        async Task<T> DuringAsync<T>(string sql, int waiting, Func<Task<T>> action)
        {
            await using var connection = new NpgsqlConnection(settings["Metadata:ConnectionString"]);
            await connection.OpenAsync(Ct);
            await using var transaction = await connection.BeginTransactionAsync(Ct);
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(Ct);
            var result = action();
            await Tenancy.EventuallyAsync(async () => result.IsCompleted || await WaitingAsync() >= waiting, "the others to wait");
            await transaction.CommitAsync(Ct);
            return await result;
        }

        async Task<long> WaitingAsync()
        {
            await using var connection = new NpgsqlConnection(settings["Metadata:ConnectionString"]);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE 'UPDATE%SuperAdmins%'", connection);
            return (long)(await command.ExecuteScalarAsync(Ct))!;
        }
    }

    private static string ClickHouseDatabase(Dictionary<string, string> settings) =>
        settings["Storage:ClickHouse:ConnectionString"].Split(';').Single(p => p.StartsWith("Database=", StringComparison.Ordinal))["Database=".Length..];

    private static async Task<string> KeyAsync(TellTailFactory server, string slug) => await Tenancy.ApiKeyAsync(await server.SignInAsync(slug));

    private static Task Served(TellTailFactory server, string slug, HttpStatusCode status) =>
        Tenancy.EventuallyAsync(async () => (await server.Tenant(slug).GetAsync("/api/version", Ct)).StatusCode == status, $"{slug} to answer {status}");

    private static async Task<long> DatabasesAsync(Dictionary<string, string> settings, string name)
    {
        await using var connection = new NpgsqlConnection(settings["Metadata:ConnectionString"]);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = @name", connection);
        command.Parameters.AddWithValue("name", name);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task ExecuteAsync(Dictionary<string, string> settings, string sql, string? database = null)
    {
        var target = new NpgsqlConnectionStringBuilder(settings["Metadata:ConnectionString"]) { Pooling = false };
        target.Database = database ?? target.Database;
        await using var connection = new NpgsqlConnection(target.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
