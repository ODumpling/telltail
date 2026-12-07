extern alias cli;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using cli::TellTail.Cli;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Data.Users;
using TellTail.Migration;
using TellTail.Server;
using static TellTail.Server.AccessTokenEndpoints;

namespace TellTail.IntegrationTests;

/// <summary><c>telltail admin backup create|restore|status</c> against an in-memory server of its own (a restore replaces everything).</summary>
public sealed class BackupCliTests : IDisposable
{
    private const string Server = "http://localhost/";

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-data-").FullName;
    private readonly string _folder = Directory.CreateTempSubdirectory("telltail-cli-backup-").FullName;
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal) { ["TELLTAIL_SERVER"] = Server };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dataPath, recursive: true);
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Backups_are_created_listed_and_restored_without_the_passphrase_on_the_command_line()
    {
        await using var server = BackupTests.BackupServer(_dataPath);
        var admin = server.CreateAuthenticatedClient();
        _environment["TELLTAIL_TOKEN"] = await AccessTokenAsync(admin);
        var path = Path.Combine(_folder, "metadata.ttbackup");

        // Asked for twice (without echo) when neither a file nor the environment gives it.
        var created = await RunAsync(server, ["admin", "backup", "create", "--out", path], secrets: [BackupTests.Passphrase, BackupTests.Passphrase]);
        Assert.Equal(0, created.Code);
        Assert.Contains($"Wrote {path}", created.Error, StringComparison.Ordinal);
        Assert.True(BackupCipher.LooksLikeArchive(await File.ReadAllBytesAsync(path, Ct)));
        Assert.Empty(Directory.GetFiles(_folder, "*.tmp"));

        var mismatch = await RunAsync(server, ["admin", "backup", "create", "--out", Path.Combine(_folder, "other.ttbackup")], secrets: [BackupTests.Passphrase, "something else entirely"]);
        Assert.Equal(ExitCodes.Usage, mismatch.Code);
        Assert.Contains("don't match", mismatch.Error, StringComparison.Ordinal);

        _environment[AdminCommands.PassphraseVariable] = BackupTests.Passphrase;
        var exists = await RunAsync(server, ["admin", "backup", "create", "--out", path]);
        Assert.Equal(ExitCodes.Usage, exists.Code);
        Assert.Contains("--force", exists.Error, StringComparison.Ordinal);
        Assert.Equal(0, (await RunAsync(server, ["admin", "backup", "create", "--out", path, "--force"])).Code);

        var status = await RunAsync(server, ["admin", "backup", "status"]);
        Assert.Equal(0, status.Code);
        Assert.Contains("Scheduled backups: off", status.Out, StringComparison.Ordinal);
        var json = JsonDocument.Parse((await RunAsync(server, ["admin", "backup", "status", "-o", "json"])).Out).RootElement;
        Assert.False(json.GetProperty("schedule").GetProperty("enabled").GetBoolean());

        (await admin.PostAsJsonAsync("/api/signals", new { title = "After the backup", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();

        // Restoring asks first; without an answer (or with input redirected, without --yes) nothing happens.
        var unconfirmed = await RunAsync(server, ["admin", "backup", "restore", path]);
        Assert.Equal(ExitCodes.Usage, unconfirmed.Code);
        var piped = await RunAsync(server, ["admin", "backup", "restore", path, "--passphrase-file", "-"], stdin: BackupTests.Passphrase + "\n");
        Assert.Equal(ExitCodes.Usage, piped.Code);
        Assert.Contains("--yes", piped.Error, StringComparison.Ordinal);

        // A file larger than a server restores isn't uploaded.
        Assert.Equal(MetadataBackup.MaxArchiveBytes, AdminCommands.MaxArchiveBytes);
        var large = Path.Combine(_folder, "large.ttbackup");
        await using (var file = File.Create(large))
        {
            file.SetLength(AdminCommands.MaxArchiveBytes + 1);
        }

        var tooLarge = await RunAsync(server, ["admin", "backup", "restore", large, "--yes"]);
        Assert.Equal(ExitCodes.Error, tooLarge.Code);
        Assert.Contains("larger than a restore takes", tooLarge.Error, StringComparison.Ordinal);
        File.Delete(large);

        var wrongFile = Path.Combine(_folder, "wrong.txt");
        await File.WriteAllTextAsync(wrongFile, "not the passphrase at all\n", Ct);
        var wrong = await RunAsync(server, ["admin", "backup", "restore", path, "--yes", "--passphrase-file", wrongFile]);
        Assert.Equal(ExitCodes.Invalid, wrong.Code);
        Assert.Contains("passphrase is wrong", wrong.Error, StringComparison.Ordinal);
        Assert.Single((await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct))!);

        var restored = await RunAsync(server, ["admin", "backup", "restore", path, "--yes", "--passphrase-file", "-"], stdin: BackupTests.Passphrase + "\r\n");
        Assert.Equal(0, restored.Code);
        Assert.Matches(@"^Restored \d+ rows in 34 tables from a backup taken .+ \(schema \w+\)\.", restored.Out);
        Assert.Empty((await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct))!);

        // A token that isn't an Admin's can't.
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);
        _environment["TELLTAIL_TOKEN"] = await AccessTokenAsync(viewer);
        Assert.Equal(ExitCodes.Auth, (await RunAsync(server, ["admin", "backup", "create", "--out", Path.Combine(_folder, "viewer.ttbackup")])).Code);
        Assert.False(File.Exists(Path.Combine(_folder, "viewer.ttbackup")));
    }

    [Fact]
    public async Task A_scheduled_backup_restores_with_the_same_passphrase_file_when_it_has_more_lines()
    {
        // Only the first line is the passphrase, for the server and the command-line client alike.
        var passphraseFile = Path.Combine(_folder, "passphrase.txt");
        await File.WriteAllTextAsync(passphraseFile, BackupTests.Passphrase + "\r\nrotated on 2026-12-01 by ops\n", Ct);
        await using var server = BackupTests.BackupServer(_dataPath, new Dictionary<string, string>
        {
            ["Backup:PassphraseFile"] = passphraseFile,
        });
        var admin = server.CreateAuthenticatedClient();
        _environment["TELLTAIL_TOKEN"] = await AccessTokenAsync(admin);
        var run = await server.Services.GetRequiredService<MetadataBackups>().RunScheduledAsync(Ct);
        Assert.True(run.Succeeded, run.Error);
        (await admin.PostAsJsonAsync("/api/signals", new { title = "After the backup", filter = "@Level = 'Error'" }, Ct)).EnsureSuccessStatusCode();

        var backup = Path.Combine(_dataPath, "backups", run.File!);
        var restored = await RunAsync(server, ["admin", "backup", "restore", backup, "--yes", "--passphrase-file", passphraseFile]);
        Assert.Equal(0, restored.Code);
        Assert.Empty((await admin.GetFromJsonAsync<List<JsonElement>>("/api/signals", Ct))!);
    }

    private static async Task<string> AccessTokenAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/auth/tokens", new { name = "cli" }, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreatedToken>(Ct))!.Token;
    }

    private async Task<(int Code, string Out, string Error)> RunAsync(TellTailFactory server, string[] args, string? stdin = null, string[]? secrets = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var answers = new Queue<string>(secrets ?? []);
        var input = stdin is null ? [] : Encoding.UTF8.GetBytes(stdin);
        var host = new CliHost
        {
            Out = output,
            Error = error,
            OpenStandardInput = () => new MemoryStream(input),
            IsInputRedirected = () => input.Length > 0,
            GetEnvironmentVariable = name => _environment.GetValueOrDefault(name),
            DefaultConfigPath = Path.Combine(_folder, "cli.json"),
            CreateHandler = () => server.Server.CreateHandler(),
            Prompt = _ => null,
            PromptSecret = _ => answers.TryDequeue(out var answer) ? answer : null,
        };
        var code = await CliApp.RunAsync(args, host, Ct);
        return (code, output.ToString(), error.ToString());
    }
}
