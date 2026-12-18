extern alias cli;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using cli::TellTail.Cli;

namespace TellTail.IntegrationTests;

/// <summary><c>telltail tenants</c> and signing in to the super-admins' console with the command-line client.</summary>
public sealed class TenantCliTests : IAsyncDisposable
{
    private const string Console = $"http://{Tenancy.ConsoleHost}/";

    private readonly TellTailFactory _server = TellTailFactory.With(Tenancy.Settings());
    private readonly string _folder = Directory.CreateTempSubdirectory("telltail-cli-tenants-").FullName;
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Tenants_are_managed_with_a_super_admins_token()
    {
        var root = await _server.SuperAdminAsync();
        var token = (await (await root.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct)).JsonAsync()).GetProperty("token").GetString()!;

        var login = await RunAsync(["login", "--server", Console, "--token", "-"], stdin: token);
        Assert.Equal((0, true), (login.Code, login.Error.Contains("as the super-admin root", StringComparison.Ordinal)));
        Assert.Contains("root (super-admin)", (await RunAsync(["whoami"])).Out, StringComparison.Ordinal);
        Assert.Contains("access token", (await RunAsync(["profiles", "list"])).Out, StringComparison.Ordinal);

        var created = await RunAsync(["tenants", "create", "acme", "--title", "Acme Inc.", "--admin", TellTailFactory.AdminUserName], secrets: [TellTailFactory.AdminPassword, TellTailFactory.AdminPassword]);
        Assert.True(created.Code == 0, created.Error);
        Assert.Equal("running", JsonDocument.Parse(created.Out).RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain(TellTailFactory.AdminPassword, created.Out + created.Error, StringComparison.Ordinal);
        await _server.SignInAsync("acme");

        _environment["TELLTAIL_ADMIN_PASSWORD"] = TellTailFactory.AdminPassword;
        var again = await RunAsync(["tenants", "create", "acme", "--admin", "x"]);
        Assert.Equal((ExitCodes.Invalid, true), (again.Code, again.Error.Contains("There is a tenant acme already", StringComparison.Ordinal)));
        Assert.Equal(ExitCodes.Usage, (await RunAsync(["tenants", "create", "globex", "--admin", "x", "--password", "hunter2"])).Code);

        Assert.Equal(0, (await RunAsync(["tenants", "rename", "acme", "Acme GmbH"])).Code);
        var list = await RunAsync(["tenants", "list"]);
        Assert.Matches(@"acme\s+Acme GmbH\s+running\s+1\s+0", list.Out);
        Assert.Equal("acme", JsonDocument.Parse((await RunAsync(["tenants", "list", "-o", "json"])).Out).RootElement[0].GetProperty("slug").GetString());
        Assert.Equal("Acme GmbH", JsonDocument.Parse((await RunAsync(["tenants", "get", "acme"])).Out).RootElement.GetProperty("name").GetString());
        Assert.Equal(ExitCodes.NotFound, (await RunAsync(["tenants", "get", "globex"])).Code);

        // Only a disabled one can go, and only when that is meant.
        Assert.Equal(ExitCodes.Invalid, (await RunAsync(["tenants", "delete", "acme", "--yes"])).Code);
        var disabled = await RunAsync(["tenants", "disable", "acme"]);
        Assert.Equal((0, "acme: disabled"), (disabled.Code, disabled.Error.Trim()));
        Assert.Equal(HttpStatusCode.NotFound, (await _server.Tenant("acme").GetAsync("/api/version", Ct)).StatusCode);
        Assert.Equal("acme: running", (await RunAsync(["tenants", "enable", "acme"])).Error.Trim());
        Assert.Equal(0, (await RunAsync(["tenants", "disable", "acme"])).Code);
        Assert.Equal(ExitCodes.Usage, (await RunAsync(["tenants", "delete", "acme"])).Code);
        Assert.Equal(ExitCodes.Usage, (await RunAsync(["tenants", "delete", "acme"], answer: "globex")).Code);
        Assert.Equal(0, (await RunAsync(["tenants", "delete", "acme"], answer: "acme")).Code);
        Assert.Empty(JsonDocument.Parse((await RunAsync(["tenants", "list", "-o", "json"])).Out).RootElement.EnumerateArray());

        Assert.Equal(0, (await RunAsync(["logout"])).Code);
        Assert.Equal(ExitCodes.Auth, (await RunAsync(["tenants", "list", "--server", Console, "--token", token])).Code);
    }

    [Fact]
    public async Task Signing_in_says_where_a_credential_belongs()
    {
        var root = await _server.SuperAdminAsync();
        var token = (await (await root.PostAsJsonAsync("/api/console/tokens", new { name = "ci" }, Ct)).JsonAsync()).GetProperty("token").GetString()!;

        // The console takes no passwords from here, and its tokens are good there only.
        var password = await RunAsync(["login", "--server", Console, "--user", Tenancy.SuperAdmin], secrets: [Tenancy.SuperAdminPassword]);
        Assert.Equal((ExitCodes.Usage, true), (password.Code, password.Error.Contains("create an access token there", StringComparison.Ordinal)));
        var elsewhere = await RunAsync(["login", "--server", "http://localhost/", "--token", "-"], stdin: token);
        Assert.Equal((ExitCodes.Auth, true), (elsewhere.Code, elsewhere.Error.Contains("isn't a console", StringComparison.Ordinal)));
        var wrong = await RunAsync(["login", "--server", Console, "--token", "-"], stdin: "tts_not-a-real-token");
        Assert.Equal((ExitCodes.Auth, true), (wrong.Code, wrong.Error.Contains("didn't accept the token", StringComparison.Ordinal)));
        Assert.False(File.Exists(Path.Combine(_folder, "cli.json")));
    }

    private async Task<(int Code, string Out, string Error)> RunAsync(string[] args, string? stdin = null, string[]? secrets = null, string? answer = null)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var typed = new Queue<string>(secrets ?? []);
        var code = await CliApp.RunAsync(
            args,
            new CliHost
            {
                Out = output,
                Error = error,
                OpenStandardInput = () => new MemoryStream(Encoding.UTF8.GetBytes(stdin ?? "")),
                IsInputRedirected = () => stdin is not null,
                GetEnvironmentVariable = name => _environment.GetValueOrDefault(name),
                DefaultConfigPath = Path.Combine(_folder, "cli.json"),
                CreateHandler = () => _server.Server.CreateHandler(),
                Prompt = _ => answer,
                PromptSecret = _ => typed.TryDequeue(out var secret) ? secret : null,
                MachineName = "test-box",
            },
            Ct);
        return (code, output.ToString(), error.ToString());
    }
}
