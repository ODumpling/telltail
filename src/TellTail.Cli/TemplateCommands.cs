using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TellTail.Core.Templates;

namespace TellTail.Cli;

/// <summary>
/// <c>templates export</c> and <c>templates import</c>: config as code. Export writes a bundle (to standard output or a
/// file) or the directory layout (one file per object, for git); import reads files, directories and standard input,
/// checks them here (so errors name the file), and sends them as one import, printing the plan or outcome.
/// </summary>
public static class TemplateCommands
{
    public static Command Create(CliHost host, GlobalOptions global) =>
        new("templates", "Config as code: export and import signals, dashboards, channels, alert rules, rollups and reports as JSON templates (Editor).")
        {
            Export(host, global),
            Import(host, global),
        };

    private static Command Export(CliHost host, GlobalOptions global)
    {
        var kinds = new Option<string[]>("--kind")
        {
            Description = "Export only these kinds (repeatable): signals, dashboards, channels, alerts, rollups, reports (default: all)",
        };
        kinds.AcceptOnlyFromAmong("signals", "dashboards", "channels", "alerts", "rollups", "reports");
        var file = new Option<string?>("--file", "-f") { Description = "Write the bundle to this file instead of standard output" };
        var dir = new Option<string?>("--dir", "-d")
        {
            Description = "Write one file per object under this directory (signals/, dashboards/, channels/, alerts/, rollups/, reports/); "
                + "*.json files left in those folders from an earlier export are removed",
        };
        var command = new Command("export", "Export as templates: no secrets, references by name, sorted for clean diffs.") { kinds, file, dir };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            var path = parse.GetValue(file);
            var directory = parse.GetValue(dir);
            if (path is not null && directory is not null)
            {
                throw CliException.Usage("Use --file or --dir, not both.");
            }

            using var api = CliContext.Resolve(host, global, parse).Api();
            var chosen = parse.GetValue(kinds) is { Length: > 0 } given ? string.Join(",", given.Distinct()) : null;
            using var request = new HttpRequestMessage(HttpMethod.Get, ApiClient.WithQuery("api/templates/export", ("kinds", chosen)));
            using var response = await api.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);

            if (directory is not null)
            {
                var errors = new List<TemplateError>();
                var bundle = TemplateDocuments.Parse(text, "the server's export", errors)
                    ?? throw new CliException(ExitCodes.Error, $"The server's export isn't valid templates: {string.Join("; ", errors)}");
                var files = TemplateDocuments.ToFiles(bundle);
                WriteDirectory(directory, files, Folders(chosen));
                await host.Error.WriteLineAsync(
                    $"Wrote {files.Count.ToString(CultureInfo.InvariantCulture)} template file{(files.Count == 1 ? "" : "s")} to {directory}.");
            }
            else if (path is not null)
            {
                Write(path, text);
                await host.Error.WriteLineAsync($"Wrote the templates to {path}.");
            }
            else
            {
                await host.Out.WriteAsync(text);
            }

            return ExitCodes.Ok;
        });
    }

    private static Command Import(CliHost host, GlobalOptions global)
    {
        var paths = new Argument<string[]>("path")
        {
            Description = "Template files, directories (every *.json under them) or - for standard input",
            Arity = ArgumentArity.OneOrMore,
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "Show what would change, and check everything, without saving" };
        var createOnly = new Option<bool>("--create-only") { Description = "Only create what is missing; leave objects that exist as they are" };
        var output = CliApp.OutputOption("table", "json");
        var command = new Command(
            "import",
            "Import templates: each object is created or updated by name, all in one transaction (nothing is saved if any is invalid).")
        {
            paths, dryRun, createOnly, output,
        };
        return command.WithAction(async (parse, cancellationToken) =>
        {
            // Read and checked here first, so problems name the file.
            var errors = new List<TemplateError>();
            var parts = new List<TemplateBundle>();
            foreach (var path in parse.GetValue(paths) ?? [])
            {
                var part = path != "-" && Directory.Exists(path)
                    ? TemplateDocuments.ReadDirectory(path, errors)
                    : TemplateDocuments.Parse(await CliApp.ReadInputAsync(host, path, cancellationToken), path == "-" ? "standard input" : path, errors);
                if (part is not null)
                {
                    parts.Add(part);
                }
            }

            if (errors.Count > 0)
            {
                throw new CliException(ExitCodes.Invalid, "These aren't valid templates; nothing was sent.", [.. errors.Select(e => e.ToString())]);
            }

            var bundle = TemplateDocuments.Merge(parts);
            using var api = CliContext.Resolve(host, global, parse).Api();
            var query = ApiClient.WithQuery(
                "api/templates/import", ("dryRun", parse.GetValue(dryRun) ? "true" : null), ("createOnly", parse.GetValue(createOnly) ? "true" : null));
            using var request = new HttpRequestMessage(HttpMethod.Post, query)
            {
                Content = new StringContent(TemplateDocuments.Serialize(bundle), Encoding.UTF8, "application/json"),
            };
            using var response = await api.SendAsync(request, [HttpStatusCode.UnprocessableEntity], cancellationToken);
            var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)).RootElement;

            if (parse.GetValue(output) == "json")
            {
                await CliApp.WriteJsonAsync(host, result);
            }
            else
            {
                await WritePlanAsync(host, result);
            }

            return response.StatusCode == HttpStatusCode.UnprocessableEntity ? ExitCodes.Invalid : ExitCodes.Ok;
        });
    }

    /// <summary>The items as a table (action, kind, name, changed fields), then warnings and errors, then the outcome.</summary>
    private static async Task WritePlanAsync(CliHost host, JsonElement result)
    {
        var items = result.GetProperty("items").EnumerateArray().ToList();
        Table.Write(host.Out, ["ACTION", "KIND", "NAME", "CHANGES"], items.Select(i => (IReadOnlyList<string>)
        [
            i.GetProperty("errors").EnumerateObject().Any() ? "invalid" : Text(i, "action"),
            Text(i, "kind"),
            Text(i, "name"),
            string.Join(", ", i.GetProperty("changes").EnumerateArray().Select(c => Text(c, "field"))),
        ]));

        foreach (var item in items)
        {
            var what = $"{Text(item, "kind")} \"{Text(item, "name")}\"";
            foreach (var warning in item.GetProperty("warnings").EnumerateArray())
            {
                await host.Out.WriteLineAsync(TerminalText.Escape($"warning: {what}: {warning.GetString()}"));
            }

            foreach (var field in item.GetProperty("errors").EnumerateObject())
            {
                foreach (var message in field.Value.EnumerateArray())
                {
                    await host.Error.WriteLineAsync(TerminalText.Escape($"error: {what}: {field.Name}: {message.GetString()}"));
                }
            }
        }

        var summary = result.GetProperty("summary");
        var counts = string.Create(
            CultureInfo.InvariantCulture,
            $"{Count(summary, "create")} to create, {Count(summary, "update")} to update, {Count(summary, "unchanged")} unchanged, {Count(summary, "skip")} skipped");
        var outcome = result.GetProperty("applied").GetBoolean()
            ? $"Applied: {counts.Replace(" to create", " created", StringComparison.Ordinal).Replace(" to update", " updated", StringComparison.Ordinal)}."
            : result.GetProperty("valid").GetBoolean()
                ? $"Dry run: {counts}. Nothing was saved."
                : $"Not applied: {Count(summary, "invalid")} invalid. Nothing was saved.";
        await host.Error.WriteLineAsync(outcome);
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static int Count(JsonElement summary, string name) => summary.GetProperty(name).GetInt32();

    /// <summary>The layout's folders the export holds (all if <paramref name="kinds"/> is null).</summary>
    private static IReadOnlyList<string> Folders(string? kinds) =>
        kinds is null ? TemplateDocuments.Folders : [.. kinds.Split(',').Select(k => k switch
        {
            "signals" => TemplateDocuments.SignalsFolder,
            "dashboards" => TemplateDocuments.DashboardsFolder,
            "channels" => TemplateDocuments.ChannelsFolder,
            "rollups" => TemplateDocuments.RollupsFolder,
            "reports" => TemplateDocuments.ReportsFolder,
            _ => TemplateDocuments.AlertsFolder,
        })];

    /// <summary>
    /// Writes the files, then removes <c>*.json</c> files in <paramref name="folders"/> that this export didn't write
    /// (objects deleted or renamed since an earlier export). Written first, so a failure leaves the old files, not none.
    /// </summary>
    private static void WriteDirectory(string directory, IReadOnlyList<(string Path, string Json)> files, IReadOnlyList<string> folders)
    {
        try
        {
            foreach (var (path, json) in files)
            {
                var target = Path.Combine(directory, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, json);
            }

            var written = files.Select(f => Path.GetFullPath(Path.Combine(directory, f.Path))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in folders.Select(f => Path.Combine(directory, f)).Where(Directory.Exists))
            {
                foreach (var stale in Directory.EnumerateFiles(folder, "*.json").Where(f => !written.Contains(Path.GetFullPath(f))))
                {
                    File.Delete(stale);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.Error, $"Can't write to {directory}: {ex.Message}");
        }
    }

    private static void Write(string path, string text)
    {
        try
        {
            File.WriteAllText(path, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.Error, $"Can't write {path}: {ex.Message}");
        }
    }
}
