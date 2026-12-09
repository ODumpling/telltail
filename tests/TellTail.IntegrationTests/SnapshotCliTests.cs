extern alias cli;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using cli::TellTail.Cli;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Users;
using TellTail.Storage.Embedded;
using static TellTail.Server.AccessTokenEndpoints;

namespace TellTail.IntegrationTests;

/// <summary><c>telltail admin snapshot create|status</c>.</summary>
public sealed class SnapshotCliTests : IDisposable
{
    private const string Server = "http://localhost/";

    private readonly string _destination = Directory.CreateTempSubdirectory("telltail-cli-snapshot-").FullName;
    private readonly string _folder = Directory.CreateTempSubdirectory("telltail-cli-config-").FullName;
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal) { ["TELLTAIL_SERVER"] = Server };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_destination, recursive: true);
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task A_snapshot_is_taken_waited_for_and_listed()
    {
        SnapshotCommands.PollInterval = TimeSpan.FromMilliseconds(50);
        await using var server = TellTailFactory.With(new Dictionary<string, string> { ["Snapshots:Destination"] = _destination });
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        await store.AppendAsync([SnapshotStoreTests.Event(DateTimeOffset.UtcNow.AddDays(-1), "api", "sealed")], Ct);
        await store.SealAsync(Ct);
        _environment["TELLTAIL_TOKEN"] = await AccessTokenAsync(server.CreateAuthenticatedClient());

        var created = await RunAsync(server, ["admin", "snapshot", "create", "--wait"]);
        Assert.Equal(0, created.Code);
        Assert.Matches($@"^Taking snapshot \S+ to {System.Text.RegularExpressions.Regex.Escape(_destination)}\.", created.Error);
        Assert.Matches(@"^Took snapshot \S+: \d+ files, \d+ copied \(\d+ bytes\); deleted 0 older snapshots\.", created.Out);

        var status = await RunAsync(server, ["admin", "snapshot", "status"]);
        Assert.Equal(0, status.Code);
        Assert.Contains("Scheduled snapshots: off (Snapshots:Enabled)", status.Out, StringComparison.Ordinal);
        Assert.Contains("SEGMENTS", status.Out, StringComparison.Ordinal);
        var json = JsonDocument.Parse((await RunAsync(server, ["admin", "snapshot", "status", "-o", "json"])).Out).RootElement;
        var snapshot = Assert.Single(json.GetProperty("snapshots").EnumerateArray().ToList());
        Assert.Equal(1, snapshot.GetProperty("segments").GetInt64());
        Assert.Contains(snapshot.GetProperty("id").GetString()!, created.Out, StringComparison.Ordinal);

        // A token that isn't an Admin's can't.
        _environment["TELLTAIL_TOKEN"] = await AccessTokenAsync(server.CreateAuthenticatedClient(Role.Editor));
        Assert.Equal(ExitCodes.Auth, (await RunAsync(server, ["admin", "snapshot", "create"])).Code);
    }

    private static async Task<string> AccessTokenAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/auth/tokens", new { name = "cli" }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedToken>(Ct))!.Token;
    }

    private async Task<(int Code, string Out, string Error)> RunAsync(TellTailFactory server, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var host = new CliHost
        {
            Out = output,
            Error = error,
            OpenStandardInput = () => new MemoryStream(),
            IsInputRedirected = () => false,
            GetEnvironmentVariable = name => _environment.GetValueOrDefault(name),
            DefaultConfigPath = Path.Combine(_folder, "cli.json"),
            CreateHandler = () => server.Server.CreateHandler(),
            Prompt = _ => null,
            PromptSecret = _ => null,
        };
        var code = await CliApp.RunAsync(args, host, Ct);
        return (code, output.ToString(), error.ToString());
    }
}
