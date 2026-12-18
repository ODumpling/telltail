using System.CommandLine;
using System.Text.Json;

namespace TellTail.Cli;

/// <summary>The <c>telltail</c> command: builds the command tree and runs it, mapping failures to exit codes.</summary>
public static class CliApp
{
    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    internal static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static RootCommand Build(CliHost host)
    {
        var global = new GlobalOptions();
        var root = new RootCommand(
            "Command-line client for TellTail: search, tail, query and ingest log events, manage signals, dashboards, alerts and API keys, and back up the server's metadata.");
        root.Options.Add(global.Server);
        root.Options.Add(global.Token);
        root.Options.Add(global.Profile);

        root.Subcommands.Add(AuthCommands.Login(host, global));
        root.Subcommands.Add(AuthCommands.Logout(host, global));
        root.Subcommands.Add(AuthCommands.WhoAmI(host, global));
        root.Subcommands.Add(AuthCommands.Profiles(host));
        root.Subcommands.Add(EventCommands.Search(host, global));
        root.Subcommands.Add(EventCommands.Tail(host, global));
        root.Subcommands.Add(EventCommands.Query(host, global));
        root.Subcommands.Add(IngestCommand.Create(host, global));
        root.Subcommands.Add(ResourceCommands.Signals(host, global));
        root.Subcommands.Add(ResourceCommands.Dashboards(host, global));
        root.Subcommands.Add(ResourceCommands.Alerts(host, global));
        root.Subcommands.Add(ResourceCommands.Reports(host, global));
        root.Subcommands.Add(ResourceCommands.Rollups(host, global));
        root.Subcommands.Add(ResourceCommands.ApiKeys(host, global));
        root.Subcommands.Add(TemplateCommands.Create(host, global));
        root.Subcommands.Add(AdminCommands.Admin(host, global));
        root.Subcommands.Add(TenantCommands.Tenants(host, global));
        return root;
    }

    /// <summary>Runs <paramref name="args"/>; returns the exit code (<see cref="ExitCodes"/>).</summary>
    public static async Task<int> RunAsync(string[] args, CliHost host, CancellationToken cancellationToken = default)
    {
        // No response files: TQL starts with @ (@Level = 'Error'), which would read as one.
        var parse = Build(host).Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        if (parse.Errors.Count > 0)
        {
            foreach (var error in parse.Errors)
            {
                await host.Error.WriteLineAsync(error.Message);
            }

            await host.Error.WriteLineAsync("Run 'telltail --help' (or '<command> --help') for usage.");
            return ExitCodes.Usage;
        }

        try
        {
            return await parse.InvokeAsync(
                new InvocationConfiguration
                {
                    Output = host.Out,
                    Error = host.Error,
                    EnableDefaultExceptionHandler = false,

                    // After Ctrl+C, how long a command may take to stop: ingest sends the events it holds first.
                    ProcessTerminationTimeout = IngestCommand.InterruptGrace + TimeSpan.FromSeconds(2),
                },
                cancellationToken);
        }
        catch (CliException ex)
        {
            // Messages may carry the server's words (problem details): escaped for the terminal.
            await host.Out.FlushAsync(CancellationToken.None);
            await host.Error.WriteLineAsync($"telltail: {TerminalText.Escape(ex.Message)}");
            foreach (var detail in ex.Details)
            {
                await host.Error.WriteLineAsync($"  {TerminalText.Escape(detail)}");
            }

            return ex.ExitCode;
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C (or the caller) stopped the command.
            return cancellationToken.IsCancellationRequested ? ExitCodes.Ok : ExitCodes.Interrupted;
        }
    }

    /// <summary>Sets <paramref name="action"/> as the command's action; returns the command.</summary>
    internal static Command WithAction(this Command command, Func<ParseResult, CancellationToken, Task<int>> action)
    {
        command.SetAction(action);
        return command;
    }

    /// <summary>An <c>--output</c> option taking one of <paramref name="formats"/> (the first is the default).</summary>
    internal static Option<string> OutputOption(params string[] formats)
    {
        var option = new Option<string>("--output", "-o")
        {
            Description = $"Output format: {string.Join(", ", formats)}",
            DefaultValueFactory = _ => formats[0],
        };
        option.AcceptOnlyFromAmong(formats);
        return option;
    }

    /// <summary>Reads a whole file, or standard input for <c>-</c>.</summary>
    internal static async Task<string> ReadInputAsync(CliHost host, string path, CancellationToken cancellationToken)
    {
        try
        {
            if (path == "-")
            {
                using var reader = new StreamReader(host.OpenStandardInput());
                return await reader.ReadToEndAsync(cancellationToken);
            }

            return await File.ReadAllTextAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CliException(ExitCodes.Error, $"Can't read {path}: {ex.Message}");
        }
    }

    /// <summary>Checks that <paramref name="text"/> is JSON (a typo is reported here, not as a server error).</summary>
    internal static string RequireJson(string text, string source)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return text;
        }
        catch (JsonException ex)
        {
            throw CliException.Usage($"{source} isn't valid JSON: {ex.Message}");
        }
    }

    internal static Task WriteJsonAsync(CliHost host, JsonElement value) =>
        host.Out.WriteLineAsync(JsonSerializer.Serialize(value, Indented));
}
