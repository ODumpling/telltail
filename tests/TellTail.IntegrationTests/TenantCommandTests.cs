using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Data.Tenants;
using TellTail.Server;

namespace TellTail.IntegrationTests;

/// <summary><c>TellTail.Server tenants super-admin</c> and <c>tenants adopt</c>, on the server's data folder.</summary>
public sealed class TenantCommandTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateTempSubdirectory("telltail-tenants-").FullName;

    private string Data => Path.Combine(_root, "data");

    private string Other => Path.Combine(_root, "other");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    private Task<(int ExitCode, string Output)> Run(string? password, params string[] args) => RunAsync(Data, Tenancy.Settings(), password, args);

    internal static async Task<(int ExitCode, string Output)> RunAsync(string dataPath, Dictionary<string, string> settings, string? password, params string[] args)
    {
        settings["Storage:DataPath"] = dataPath;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings!).Build();
        var output = new StringWriter();
        var exitCode = await TenantCommand.RunAsync(args, configuration, Path.GetTempPath(), _ => password, output, output, Ct);
        return (exitCode, output.ToString());
    }

    [Fact]
    public async Task The_first_super_admin_is_added_on_the_server_and_a_forgotten_password_set_there()
    {
        Assert.Equal(0, (await Run("the first password", "tenants", "super-admin", "add", "ann")).ExitCode);
        Assert.Equal(1, (await Run("the first password", "tenants", "super-admin", "add", "Ann")).ExitCode);
        Assert.Equal(1, (await Run("short", "tenants", "super-admin", "add", "bob")).ExitCode);
        Assert.Equal(1, (await Run(null, "tenants", "super-admin", "add", "bob")).ExitCode);
        Assert.Equal(1, (await Run("the first password", "tenants", "super-admin", "set-password", "bob")).ExitCode);

        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        await server.ConsoleAsync();
        Assert.Equal(HttpStatusCode.OK, await SignIn("the first password"));

        // With the server running, from a file (whose path has a colon, like a setting's name, but after the =).
        var file = Path.Combine(_root, OperatingSystem.IsWindows() ? "password" : "pass:word");
        await File.WriteAllTextAsync(file, "a second password\r\n", Ct);
        var (exitCode, output) = await Run(null, "tenants", "super-admin", "set-password", "ann", $"--password-file={file}");
        Assert.Equal((0, false), (exitCode, output.Contains("second", StringComparison.Ordinal)));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignIn("the first password"));
        Assert.Equal(HttpStatusCode.OK, await SignIn("a second password"));

        var log = await server.Services.GetRequiredService<TenantRegistry>().AuditAsync(null, 100, Ct);
        Assert.Equal(["super_admin.create", "super_admin.password_reset"], log.Where(e => e.ActorName == "server command").Select(e => e.Action).Order());

        // The way back in for one who lost their app and recovery codes: the password alone signs in again.
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var ann = (await registry.ListSuperAdminsAsync(Ct)).Single(a => a.UserName == "ann");
        Assert.True((await registry.EnableTwoFactorAsync(ann.Id, null, "not a key", 0, [new string('0', 64)], null, Ct)).Enabled);
        Assert.True((await SignInBody("a second password")).TryGetProperty("challenge", out _));
        (exitCode, output) = await Run("a third password", "tenants", "super-admin", "set-password", "ann", "--reset-two-factor");
        Assert.True(exitCode == 0 && output.Contains("Their two-factor sign-in was reset.", StringComparison.Ordinal), output);
        Assert.False((await SignInBody("a third password")).TryGetProperty("challenge", out _));
        Assert.Equal(0, await registry.RecoveryCodesLeftAsync(ann.Id, Ct));
        Assert.Contains("They had no two-factor sign-in.", (await Run("a fourth password", "tenants", "super-admin", "set-password", "ann", "--reset-two-factor")).Output, StringComparison.Ordinal);
        log = await registry.AuditAsync(null, 100, Ct);
        Assert.Single(log, e => e.ActorName == "server command" && e.Action == "super_admin.two_factor_reset");

        async Task<HttpStatusCode> SignIn(string password) =>
            (await server.At(Tenancy.ConsoleHost).PostAsJsonAsync("/api/console/session", new { userName = "ann", password }, Ct)).StatusCode;

        async Task<JsonElement> SignInBody(string password) =>
            await (await server.At(Tenancy.ConsoleHost).PostAsJsonAsync("/api/console/session", new { userName = "ann", password }, Ct)).JsonAsync();
    }

    [Theory]
    [InlineData("tenants")]
    [InlineData("tenants super-admin")]
    [InlineData("tenants super-admin add")]
    [InlineData("tenants super-admin add --password-file x")]
    [InlineData("tenants super-admin add ann --password hunter2")]
    [InlineData("tenants super-admin add ann --password=hunter2:")]
    [InlineData("tenants super-admin add ann --password-file")]
    [InlineData("tenants super-admin add ann --reset-two-factor")]
    [InlineData("tenants adopt")]
    [InlineData("tenants adopt acme --data")]
    [InlineData("tenants adopt acme --password-file x")]
    public async Task Bad_arguments_are_refused_with_the_usage(string commandLine)
    {
        var (exitCode, output) = await Run("hunter2", commandLine.Split(' '));
        Assert.Equal(2, exitCode);
        Assert.Contains("Usage: TellTail.Server tenants super-admin add", output, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public async Task An_install_of_its_own_becomes_a_tenant_with_all_it_has()
    {
        // Someone began to set up tenants there, and made none.
        string key;
        Assert.Equal(0, (await RunAsync(Other, Tenancy.Settings(), "a long pass phrase", "tenants", "super-admin", "add", "ann")).ExitCode);
        await using (var install = TellTailFactory.WithDataPath(Other, requireApiKey: true))
        {
            var admin = install.CreateAuthenticatedClient();
            key = await Tenancy.ApiKeyAsync(admin);
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(install.CreateClient(), key, "from before"));
            Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync("/api/signals", new { title = "Mine", filter = "@Level = 'Error'" }, Ct)).StatusCode);

            // Not while its server runs.
            var (refused, why) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
            Assert.Equal(1, refused);
            Assert.Contains("stop its server first", why, StringComparison.Ordinal);
        }

        // This server may run: it takes the tenant up.
        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        var root = await server.SuperAdminAsync();
        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", Other, "--name", "Acme Inc.");
        Assert.True(exitCode == 0, output);
        Assert.False(Directory.Exists(Other));
        await Tenancy.EventuallyAsync(async () => (await server.Tenant("acme").GetAsync("/api/version", Ct)).IsSuccessStatusCode, "the adopted tenant");

        var acme = await server.SignInAsync("acme");
        Assert.Equal(["from before"], await Tenancy.MessagesAsync(acme));
        Assert.Equal("Mine", Assert.Single((await acme.GetFromJsonAsync<JsonElement>("/api/signals", Ct)).EnumerateArray()).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(server.Tenant("acme"), key, "since"));
        Assert.Empty(await Tenancy.MessagesAsync(server.CreateAuthenticatedClient()));
        Assert.Equal("Acme Inc.", (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("name").GetString());
        Assert.Contains("tenant.adopt", await root.GetStringAsync("/api/console/audit", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_adoption_that_fails_at_the_end_puts_everything_back()
    {
        string cookie;
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            _ = install.CreateAuthenticatedClient(); // adds the Admin
            cookie = await install.CookieAsync("localhost");
        }

        // The first run makes the registry; then its entries can't be changed, which is the last thing an adoption does.
        Assert.Equal(1, (await Run(null, "tenants", "adopt", "acme", "--data", Path.Combine(_root, "nowhere"))).ExitCode);
        await RegistryAsync("CREATE TRIGGER refuse BEFORE UPDATE ON Tenants BEGIN SELECT RAISE(ABORT, 'on purpose'); END");
        var (failed, why) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
        Assert.True(failed == 1 && why.Contains("on purpose", StringComparison.Ordinal) && !why.Contains("Part of it", StringComparison.Ordinal), why);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Data, "tenants")));

        // Its users are still signed in: its cookie keys were kept.
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            var client = install.At("localhost", cookies: false);
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/users", Ct)).StatusCode);
        }

        await RegistryAsync("DROP TRIGGER refuse");
        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
        Assert.True(exitCode == 0, output);
        Assert.Empty(Directory.GetDirectories(Assert.Single(Directory.GetDirectories(Path.Combine(Data, "tenants"))), "keys*"));
    }

    private async Task RegistryAsync(string sql)
    {
        await using var registry = new SqliteConnection($"Data Source={Path.Combine(Data, "tenants", "registry.db")};Pooling=False");
        await registry.OpenAsync(Ct);
        await using var command = registry.CreateCommand();
#pragma warning disable CA2100 // the test's own text
        command.CommandText = sql;
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(Ct);
    }

    [Theory]
    [InlineData("before anything was moved")]
    [InlineData("after its folder was")]
    [InlineData("at the end")]
    public async Task An_adoption_that_was_cut_off_is_finished_by_running_it_again_not_deleted(string when)
    {
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(install.CreateClient(), null, "kept"));
        }

        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        var root = await server.SuperAdminAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var tenant = (await registry.AddAsync("acme", "Acme", Ct, TenantState.Adopting))!;
        var stores = server.Services.GetRequiredService<TenantStorage>().Of(tenant);
        if (when != "before anything was moved")
        {
            SqliteConnection.ClearAllPools();
            Directory.Move(Other, stores.DataPath);
        }

        if (when == "at the end")
        {
            TenantStorage.WriteOwner(stores);
            Directory.Move(Path.Combine(stores.DataPath, "keys"), Path.Combine(stores.DataPath, "keys.before-adoption"));
        }

        // It may still be going on.
        var (early, why) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
        Assert.True(early == 1 && why.Contains("is being adopted", StringComparison.Ordinal), why);
        await RegistryAsync($"UPDATE Tenants SET StateChangedAt = StateChangedAt - {TenantSupervisor.CreateTimeout.Ticks}");

        Assert.Equal("adopting", (await root.GetFromJsonAsync<JsonElement>("/api/tenants/acme", Ct)).GetProperty("state").GetString());
        if (when != "before anything was moved")
        {
            var refused = await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("run the same tenants adopt command again", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

            // Another install isn't what it goes on with.
            Directory.CreateDirectory(Other);
            await RefusedAsync($"there is a folder {Other} too");
            Directory.Delete(Other);
        }
        else
        {
            await RefusedAsync("There is no folder", "--data", Other + "-typo");
        }

        // Set up otherwise, the command would look for what was moved in the wrong place.
        await RegistryAsync("UPDATE Tenants SET StorageProvider = 'ClickHouse'");
        await RefusedAsync("begun with events in ClickHouse and metadata in Sqlite");
        var (_, incomplete) = await RunAsync(
            Data, new(Tenancy.Settings()) { ["Storage:Provider"] = "ClickHouse" }, null, "tenants", "adopt", "acme", "--data", Other, "--events-database", "acme_events");
        Assert.Contains("Storage:ClickHouse:ConnectionString isn't set", incomplete, StringComparison.Ordinal);
        Assert.Equal(tenant.Id, (await registry.FindAsync("acme", Ct))!.Id);
        await RegistryAsync("UPDATE Tenants SET StorageProvider = 'Embedded'");

        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", Other, "--name", "Acme Inc.");
        Assert.True(exitCode == 0, output);
        await Tenancy.EventuallyAsync(async () => (await server.Tenant("acme").GetAsync("/api/version", Ct)).IsSuccessStatusCode, "the adopted tenant");
        var kept = await server.TenantServices("acme").GetRequiredService<StoreReads>().Events.SearchAsync(new EventSearch { Limit = 10 }, Ct);
        Assert.Equal("kept", Assert.Single(kept).Message);
        Assert.False(Directory.Exists(Path.Combine(stores.DataPath, "keys.before-adoption")));
        Assert.Equal((tenant.Id, "Acme Inc."), ((await registry.FindAsync("acme", Ct))!.Id, (await registry.FindAsync("acme", Ct))!.Name));
        var adopted = Assert.Single(await registry.AuditAsync(null, 100, Ct), e => e.Action == "tenant.adopt");
        Assert.Equal((when == "before anything was moved" ? Other : "what an earlier run moved", "Acme Inc."), (adopted.Details, adopted.TargetName));

        // It keeps its entry, without which nobody would find what was moved.
        async Task RefusedAsync(string reason, params string[] args)
        {
            var (code, said) = await Run(null, ["tenants", "adopt", "acme", .. args is [] ? ["--data", Other] : args]);
            Assert.True(code == 1 && said.Contains(reason, StringComparison.Ordinal), said);
            Assert.Equal((tenant.Id, TenantState.Adopting), ((await registry.FindAsync("acme", Ct))!.Id, (await registry.FindAsync("acme", Ct))!.State));
        }
    }

    [Fact]
    public async Task Of_two_runs_that_finish_an_adoption_one_leaves_it_to_the_other()
    {
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            await install.CreateClient().GetAsync("/api/version", Ct);
        }

        // Started at the same moment, only one gets it.
        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        await server.ConsoleAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var begun = (await registry.AddAsync("acme", "Acme", Ct, TenantState.Adopting))!;
        Assert.NotNull(await registry.SetStateAsync(begun.Id, [TenantState.Adopting], TenantState.Adopting, Ct, since: begun.StateChangedAt));
        Assert.Null(await registry.SetStateAsync(begun.Id, [TenantState.Adopting], TenantState.Adopting, Ct, since: begun.StateChangedAt));
        await registry.RemoveAsync(begun.Id, Ct);

        // On one server a run waits for as long as another one is there, however slow: it may still be putting things back.
        await using (new FileStream(Path.Combine(Data, "tenants", "adopt.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var (locked, why) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
            Assert.True(locked == 1 && why.Contains("Another tenants adopt is running", StringComparison.Ordinal), why);
            Assert.Null(await registry.FindAsync("acme", Ct));
        }

        // One that took so long that the other went on with it (here, just before its last step) undoes nothing under it.
        await RegistryAsync("CREATE TRIGGER taken AFTER INSERT ON AuditEntries BEGIN UPDATE Tenants SET StateChangedAt = StateChangedAt + 1; END");
        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
        Assert.True(exitCode == 1 && output.Contains("Another run of this command", StringComparison.Ordinal), output);
        var tenant = (await registry.FindAsync("acme", Ct))!;
        Assert.Equal(TenantState.Adopting, tenant.State);
        Assert.True(File.Exists(Path.Combine(server.Services.GetRequiredService<TenantStorage>().Of(tenant).DataPath, "telltail.db")));
        Assert.False(Directory.Exists(Other));
    }

    [Fact]
    public async Task A_folder_that_cant_be_moved_stays_and_the_command_says_what_it_takes()
    {
        // In this server's own data folder, where its user can write.
        var folder = Path.Combine(Data, "adopt", "other");
        await using (var install = TellTailFactory.WithDataPath(folder))
        {
            await install.CreateClient().GetAsync("/api/version", Ct);
        }

        using (Unmovable(folder))
        {
            var (failed, why) = await Run(null, "tenants", "adopt", "acme", "--data", folder);
            Assert.True(failed == 1 && why.Contains("must be on the same disk", StringComparison.Ordinal) && !why.Contains("Part of it", StringComparison.Ordinal), why);
            Assert.True(File.Exists(Path.Combine(folder, "telltail.db")));
        }

        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", folder, "--name=Acme: EU");
        Assert.True(exitCode == 0, output);
        Assert.False(Directory.Exists(folder));
        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        await server.ConsoleAsync();
        Assert.Equal("Acme: EU", (await server.Services.GetRequiredService<TenantRegistry>().FindAsync("acme", Ct))!.Name);

        // A file open in it on Windows; elsewhere, the folder it is in belongs to someone else.
        static IDisposable Unmovable(string folder)
        {
            if (OperatingSystem.IsWindows())
            {
                return new FileStream(Path.Combine(folder, "open"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            }

            var parent = Path.GetDirectoryName(folder)!;
            var mode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return new Restored(parent, mode);
        }
    }

    [UnsupportedOSPlatform("windows")]
    private sealed class Restored(string folder, UnixFileMode mode) : IDisposable
    {
        public void Dispose() => File.SetUnixFileMode(folder, mode);
    }

    [Theory]
    [InlineData("Active")]
    [InlineData("Disabled")] // by a super-admin, right after
    public async Task An_adoption_whose_last_step_was_done_but_not_answered_isnt_undone(string state)
    {
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            await install.CreateClient().GetAsync("/api/version", Ct);
        }

        // To the command, its last step looks refused; the tenant is active.
        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        await server.ConsoleAsync();
        await RegistryAsync($"CREATE TRIGGER done AFTER INSERT ON AuditEntries BEGIN UPDATE Tenants SET State = '{state}', StateChangedAt = StateChangedAt + 1; END");
        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
        Assert.True(exitCode == 0 && output.Contains("Now the tenant acme", StringComparison.Ordinal), output);
        if (state == "Active")
        {
            await Tenancy.EventuallyAsync(async () => (await server.Tenant("acme").GetAsync("/api/version", Ct)).IsSuccessStatusCode, "the adopted tenant");
        }

        Assert.Equal(state, (await server.Services.GetRequiredService<TenantRegistry>().FindAsync("acme", Ct))!.State.ToString());
        Assert.False(Directory.Exists(Other));
    }

    [Fact]
    public async Task A_later_run_that_fails_keeps_the_entry_of_the_one_before()
    {
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            await install.CreateClient().GetAsync("/api/version", Ct);
        }

        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        await server.ConsoleAsync();
        var registry = server.Services.GetRequiredService<TenantRegistry>();
        var begun = (await registry.AddAsync("acme", "Acme", Ct, TenantState.Adopting))!;
        await RegistryAsync($"UPDATE Tenants SET StateChangedAt = StateChangedAt - {TenantSupervisor.CreateTimeout.Ticks}");
        await RegistryAsync("CREATE TRIGGER refuse BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT, 'on purpose'); END");

        // It finds nothing that was moved, but that may be because it looks in the wrong place (another server's settings).
        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
        Assert.True(exitCode == 1 && output.Contains("on purpose", StringComparison.Ordinal) && output.Contains("run the same command again", StringComparison.Ordinal), output);
        Assert.True(Directory.Exists(Other));
        Assert.Equal(begun.Id, (await registry.FindAsync("acme", Ct))!.Id);
    }

    [Fact]
    public async Task An_adoption_that_moved_nothing_can_be_given_up()
    {
        await using var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings());
        var root = await server.SuperAdminAsync();
        await server.Services.GetRequiredService<TenantRegistry>().AddAsync("acme", "Acme", Ct, TenantState.Adopting);
        Assert.Equal(HttpStatusCode.Conflict, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
        await RegistryAsync($"UPDATE Tenants SET StateChangedAt = StateChangedAt - {TenantSupervisor.CreateTimeout.Ticks}");

        // Only its entry goes, and no store is removed: the adoption may have gone on since we looked.
        await RegistryAsync("CREATE TRIGGER refuse BEFORE UPDATE ON Tenants BEGIN SELECT RAISE(ABORT, 'on purpose'); END");
        Assert.Equal(HttpStatusCode.NoContent, (await root.DeleteAsync("/api/tenants/acme?confirm=acme", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await root.GetAsync("/api/tenants/acme", Ct)).StatusCode);
        Assert.Contains("no data was removed", await root.GetStringAsync("/api/console/audit", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_adoption_that_was_given_up_while_it_was_paused_puts_everything_back()
    {
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(install.CreateClient(), null, "stays"));
        }

        await using (var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings()))
        {
            await server.ConsoleAsync();
        }

        // Someone deletes it in the console after it was paused for long, and it goes on: here, before its last step.
        await RegistryAsync("CREATE TRIGGER deleted AFTER INSERT ON AuditEntries BEGIN DELETE FROM Tenants; END");
        var (exitCode, output) = await Run(null, "tenants", "adopt", "acme", "--data", Other);
        Assert.True(exitCode == 1 && output.Contains("Not adopted", StringComparison.Ordinal) && output.Contains("is back where it was", StringComparison.Ordinal)
            && !output.Contains("Couldn't put back", StringComparison.Ordinal) && !output.Contains("Part of it", StringComparison.Ordinal), output);
        Assert.Empty(Directory.GetDirectories(Path.Combine(Data, "tenants")));
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            Assert.Equal(["stays"], await Tenancy.MessagesAsync(install.CreateAuthenticatedClient()));
        }
    }

    [Fact]
    public async Task What_cant_be_adopted_is_left_as_it_is()
    {
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            Assert.Equal(HttpStatusCode.OK, await Tenancy.IngestAsync(install.CreateClient(), null, "stays"));
        }

        await using (var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings()))
        {
            await server.CreateTenantAsync(await server.SuperAdminAsync(), "globex");
        }

        var empty = Path.Combine(_root, "empty");
        Directory.CreateDirectory(empty);
        await Refused("There is no folder", "acme", "--data", Path.Combine(_root, "nowhere"));
        await Refused("isn't a TellTail data folder", "acme", "--data", empty);
        await Refused("this server's own", "acme", "--data", Data);
        await Refused("this server's own", "acme", "--data", _root);
        await Refused("this server's own", "acme", "--data", Assert.Single(Directory.GetDirectories(Path.Combine(Data, "tenants"))));
        await Refused("Say where its data folder is", "acme");
        await Refused("--metadata-database", "acme", "--data", Other, "--metadata-database", "telltail");
        await Refused("--events-database", "acme", "--data", Other, "--events-database", "telltail");
        await Refused("There is a tenant globex already", "globex", "--data", Other);
        await Refused("can't be a tenant's name", "admin", "--data", Other);

        Directory.CreateDirectory(Path.Combine(Other, "migration"));
        await File.WriteAllTextAsync(Path.Combine(Other, "migration", "clickhouse.json"), "{}", Ct);
        await Refused("moved to ClickHouse", "acme", "--data", Other);
        Directory.Delete(Path.Combine(Other, "migration"), recursive: true);

        Directory.CreateDirectory(Path.Combine(Other, "tenants", "initech-12345678"));
        await Refused("tenants of its own", "acme", "--data", Other);
        Directory.Delete(Path.Combine(Other, "tenants"), recursive: true);

        // Its metadata open in something else, though its event store isn't (a server with events in ClickHouse).
        await using (var metadata = new SqliteConnection($"Data Source={Path.Combine(Other, "telltail.db")};Pooling=False"))
        {
            await metadata.OpenAsync(Ct);
            await using var read = metadata.CreateCommand();
            read.CommandText = "SELECT count(*) FROM sqlite_master";
            await read.ExecuteScalarAsync(Ct);
            await Refused("is in use", "acme", "--data", Other);
        }

        // As it was, and no entry is left whose deletion would take it along.
        await using (var install = TellTailFactory.WithDataPath(Other))
        {
            Assert.Equal(["stays"], await Tenancy.MessagesAsync(install.CreateAuthenticatedClient()));
        }

        await using (var server = TellTailFactory.WithDataPath(Data, Tenancy.Settings()))
        {
            var tenants = (await (await server.SuperAdminAsync()).GetFromJsonAsync<JsonElement>("/api/tenants", Ct)).GetProperty("tenants");
            Assert.Equal("globex", Assert.Single(tenants.EnumerateArray()).GetProperty("slug").GetString());
        }

        async Task Refused(string why, string slug, params string[] args)
        {
            var (exitCode, output) = await Run(null, ["tenants", "adopt", slug, .. args]);
            Assert.True(exitCode == 1 && output.Contains(why, StringComparison.Ordinal), $"{why}: {exitCode} {output}");
        }
    }
}
