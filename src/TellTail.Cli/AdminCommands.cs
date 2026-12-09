using System.CommandLine;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TellTail.Shipping;

namespace TellTail.Cli;

/// <summary><c>admin backup create|restore|status</c>: encrypted backups of the server's metadata (Admin).</summary>
public static class AdminCommands
{
    /// <summary>Where the passphrase comes from when no <c>--passphrase-file</c> is given (never a command-line argument).</summary>
    public const string PassphraseVariable = "TELLTAIL_BACKUP_PASSPHRASE";

    /// <summary>Largest backup a server restores (its <c>MetadataBackup.MaxArchiveBytes</c>): refused before uploading.</summary>
    public const long MaxArchiveBytes = 256L * 1024 * 1024;

    private const string BackupPath = "api/admin/backup";

    public static Command Admin(CliHost host, GlobalOptions global) =>
        new("admin", "Server administration (Admin).") { Backup(host, global), SnapshotCommands.Snapshot(host, global) };

    private static Command Backup(CliHost host, GlobalOptions global)
    {
        var command = new Command(
            "backup",
            "Encrypted backups of the server's metadata: users, API keys, access tokens, signals, dashboards, workspaces, alerts, channels, " +
            "checks, plugins, forwarding, filters, redaction and retention settings (not events or the audit log). The passphrase comes from " +
            $"--passphrase-file, else {PassphraseVariable}, else a prompt.")
        {
            Create(host, global),
            Restore(host, global),
            Status(host, global),
        };
        return command;
    }

    private static Command Create(CliHost host, GlobalOptions global)
    {
        var output = new Option<string?>("--out", "-o") { Description = "File to write (default: the server's file name, in the current folder)" };
        var passphraseFile = PassphraseFileOption();
        var force = new Option<bool>("--force") { Description = "Replace the file if it exists" };
        var command = new Command("create", "Download an encrypted backup of the metadata. Keep the passphrase: without it the backup can't be restored.")
        {
            output, passphraseFile, force,
        };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            // Before the server spends time on a backup that couldn't be written (the server names the file otherwise).
            if (parse.GetValue(output) is { } chosen && File.Exists(Path.GetFullPath(chosen)) && !parse.GetValue(force))
            {
                throw CliException.Usage($"{Path.GetFullPath(chosen)} exists; choose another --out, or pass --force to replace it.");
            }

            var passphrase = await PassphraseAsync(host, parse.GetValue(passphraseFile), confirm: true, cancellationToken);
            var context = CliContext.Resolve(host, global, parse);
            using var api = context.Api();
            using var request = new HttpRequestMessage(HttpMethod.Post, BackupPath)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { passphrase }, CliApp.Web), Encoding.UTF8, "application/json"),
            };
            using var response = await api.SendAsync(request, cancellationToken);
            var archive = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var name = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');
            var path = Path.GetFullPath(parse.GetValue(output) ?? (string.IsNullOrEmpty(name) ? "telltail-metadata.ttbackup" : Path.GetFileName(name)));
            if (File.Exists(path) && !parse.GetValue(force))
            {
                throw CliException.Usage($"{path} exists; choose another --out, or pass --force to replace it.");
            }

            WriteAtomically(path, archive);
            await host.Error.WriteLineAsync($"Wrote {path} ({archive.Length.ToString("N0", CultureInfo.InvariantCulture)} bytes).");
            return ExitCodes.Ok;
        });
    }

    private static Command Restore(CliHost host, GlobalOptions global)
    {
        var file = new Argument<string>("file") { Description = "The backup file" };
        var passphraseFile = PassphraseFileOption();
        var yes = new Option<bool>("--yes", "-y") { Description = "Don't ask before replacing the server's metadata" };
        var command = new Command(
            "restore",
            "Replace all of the server's metadata with a backup's, in one transaction. Users, keys and tokens become the backup's: " +
            "sessions and tokens that aren't in it stop working.")
        {
            file, passphraseFile, yes,
        };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var path = parse.GetValue(file)!;
            byte[] archive;
            try
            {
                if (new FileInfo(path).Length > MaxArchiveBytes)
                {
                    throw new CliException(ExitCodes.Error, $"{path} is larger than a restore takes ({MaxArchiveBytes / (1024 * 1024)} MiB).");
                }

                archive = await File.ReadAllBytesAsync(path, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CliException(ExitCodes.Error, $"Can't read {path}: {ex.Message}");
            }

            var context = CliContext.Resolve(host, global, parse);
            if (!parse.GetValue(yes))
            {
                if (host.IsInputRedirected())
                {
                    throw CliException.Usage("Restoring replaces all metadata on the server: pass --yes to confirm.");
                }

                var answer = host.Prompt($"This replaces all users, keys, signals, dashboards, alerts and settings on {context.Server}. Type 'restore' to continue: ");
                if (answer?.Trim() != "restore")
                {
                    throw CliException.Usage("Not restored.");
                }
            }

            var passphrase = await PassphraseAsync(host, parse.GetValue(passphraseFile), confirm: false, cancellationToken);
            using var api = context.Api();
            using var form = new MultipartFormDataContent();
            var content = new ByteArrayContent(archive);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(content, "archive", Path.GetFileName(path));
            form.Add(new StringContent(passphrase, Encoding.UTF8), "passphrase");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{BackupPath}/restore") { Content = form };
            using var response = await api.SendAsync(request, cancellationToken);
            var restored = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)).RootElement;
            var rows = restored.GetProperty("rows").GetInt32();
            var tables = restored.GetProperty("tables").GetArrayLength();
            var createdAt = restored.GetProperty("createdAt").GetDateTimeOffset();
            await host.Out.WriteLineAsync(
                $"Restored {rows.ToString(CultureInfo.InvariantCulture)} rows in {tables.ToString(CultureInfo.InvariantCulture)} tables " +
                $"from a backup taken {ApiClient.Format(createdAt)} (schema {restored.GetProperty("schema").GetString()}).");
            await host.Error.WriteLineAsync("Signed-in users and tokens now come from the backup; if this profile stops working, run `telltail login`.");
            return ExitCodes.Ok;
        });
    }

    private static Command Status(CliHost host, GlobalOptions global)
    {
        var output = CliApp.OutputOption("text", "json");
        return new Command("status", "Show the scheduled backups: settings, the last run and the files kept.") { output }.WithAction(async (parse, cancellationToken) =>
        {
            using var api = CliContext.Resolve(host, global, parse).Api();
            var status = await api.GetJsonAsync(BackupPath, cancellationToken);
            if (parse.GetValue(output) == "json")
            {
                await CliApp.WriteJsonAsync(host, status);
                return ExitCodes.Ok;
            }

            var schedule = status.GetProperty("schedule");
            var enabled = schedule.GetProperty("enabled").GetBoolean();
            var interval = TimeSpan.FromSeconds(schedule.GetProperty("intervalSeconds").GetInt32());
            await host.Out.WriteLineAsync(enabled
                ? $"Scheduled backups: every {interval.ToString("c", CultureInfo.InvariantCulture)}, keeping {schedule.GetProperty("retain").GetInt32().ToString(CultureInfo.InvariantCulture)}, in {schedule.GetProperty("directory").GetString()}"
                : "Scheduled backups: off (Backup:Enabled)");
            if (status.TryGetProperty("lastRun", out var last) && last.ValueKind == JsonValueKind.Object)
            {
                var at = ApiClient.Format(last.GetProperty("at").GetDateTimeOffset());
                await host.Out.WriteLineAsync(last.GetProperty("succeeded").GetBoolean()
                    ? $"Last run: {at}, wrote {last.GetProperty("file").GetString()}"
                    : $"Last run: {at}, FAILED: {TerminalText.Escape(last.GetProperty("error").GetString() ?? "")}");
            }

            if (status.TryGetProperty("nextRunAt", out var next) && next.ValueKind == JsonValueKind.String)
            {
                await host.Out.WriteLineAsync($"Next run: {ApiClient.Format(next.GetDateTimeOffset())}");
            }

            var files = status.GetProperty("files").EnumerateArray().ToList();
            if (files.Count > 0)
            {
                await host.Out.WriteLineAsync();
                Table.Write(host.Out, ["FILE", "SIZE", "CREATED"], files.Select(f => (IReadOnlyList<string>)
                [
                    f.GetProperty("name").GetString()!,
                    f.GetProperty("size").GetInt64().ToString(CultureInfo.InvariantCulture),
                    ApiClient.Format(f.GetProperty("createdAt").GetDateTimeOffset()),
                ]));
            }

            return ExitCodes.Ok;
        });
    }

    private static Option<string?> PassphraseFileOption() => new("--passphrase-file")
    {
        Description = $"A file holding the passphrase (its first line), or - for standard input (default: {PassphraseVariable}, else asked for)",
    };

    /// <summary>The passphrase from the file (or standard input), the environment, or a prompt (asked twice for a new backup).</summary>
    private static async Task<string> PassphraseAsync(CliHost host, string? file, bool confirm, CancellationToken cancellationToken)
    {
        string? passphrase;
        if (file is not null)
        {
            var text = await CliApp.ReadInputAsync(host, file, cancellationToken);
            passphrase = SecretFile.FirstLine(text);
        }
        else if (host.GetEnvironmentVariable(PassphraseVariable) is { Length: > 0 } fromEnvironment)
        {
            passphrase = fromEnvironment;
        }
        else
        {
            passphrase = host.PromptSecret("Backup passphrase: ");
            if (confirm && passphrase is { Length: > 0 } && host.PromptSecret("Repeat the passphrase: ") != passphrase)
            {
                throw CliException.Usage("The passphrases don't match.");
            }
        }

        return string.IsNullOrEmpty(passphrase)
            ? throw CliException.Usage($"No passphrase: use --passphrase-file or {PassphraseVariable}, or type it when asked.")
            : passphrase;
    }

    /// <summary>Writes a new file next to <paramref name="path"/> (owner-only on Unix), then moves it into place.</summary>
    private static void WriteAtomically(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        try
        {
            // A new file, so a temporary file left with wider permissions is never reused.
            File.Delete(temporary);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }

            throw new CliException(ExitCodes.Error, $"Can't write {path}: {ex.Message}");
        }
    }
}
