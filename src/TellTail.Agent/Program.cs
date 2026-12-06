using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TellTail.Agent;

// TellTail agent: tails files, the system journal and the Windows event log, and ships them to TellTail.
//   TellTail.Agent [--config <file.json>] [--check] [--Agent:Key=value ...]
var parsed = AgentCommandLine.Parse(args);
if (parsed.Error is { } usage)
{
    Console.Error.WriteLine(usage);
    Console.Error.WriteLine(AgentCommandLine.Usage);
    return 2;
}

if (parsed.Help)
{
    Console.WriteLine(AgentCommandLine.Usage);
    return 0;
}

if (parsed.Version)
{
    Console.WriteLine(AgentRunner.Version);
    return 0;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = parsed.HostArgs,
    ApplicationName = "TellTail.Agent",
    // appsettings.json next to the program, also when run as a service.
    ContentRootPath = AppContext.BaseDirectory,
});

if (parsed.ConfigFile is { } configFile)
{
    // After appsettings.json, before environment variables and the command line (which override it).
    var at = builder.Configuration.Sources.ToList().FindIndex(s => s is EnvironmentVariablesConfigurationSource);
    var source = new JsonConfigurationSource { Path = Path.GetFullPath(configFile), Optional = false, ReloadOnChange = false };
    source.ResolveFileProvider();
    builder.Configuration.Sources.Insert(at < 0 ? builder.Configuration.Sources.Count : at, source);
}

builder.Services.AddWindowsService(o => o.ServiceName = "TellTailAgent");
builder.Services.AddSystemd();
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));

if (parsed.Check)
{
    var options = builder.Configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions();
    return await AgentCheck.RunAsync(options, parsed.ConfigFile, Console.Out);
}

builder.Services.AddHostedService<AgentService>();
using var host = builder.Build();
await host.RunAsync();
return Environment.ExitCode;

namespace TellTail.Agent
{
    /// <summary>The agent's own command-line options; everything else is configuration (<c>--Agent:Server:Url=...</c>).</summary>
    internal sealed record AgentCommandLine(string[] HostArgs, string? ConfigFile, bool Check, bool Help, bool Version, string? Error)
    {
        /// <summary>Names the settings file when <c>--config</c> doesn't.</summary>
        public const string ConfigVariable = "TELLTAIL_AGENT_CONFIG";

        public const string Usage = """
            Usage: TellTail.Agent [--config <file.json>] [--check] [--Agent:<Key>=<value> ...]

              --config <file>  Settings file (JSON, an "Agent" section); default: $TELLTAIL_AGENT_CONFIG, if set.
                               appsettings.json next to the program, environment variables (Agent__Server__Url=...)
                               and the command line are read too, each overriding the one before.
              --check          Check the settings, the data folder, each input and that the server answers; then exit
                               (0: fine, 1: a problem).
              --version        Print the version.
            """;

        public static AgentCommandLine Parse(string[] args)
        {
            var host = new List<string>();
            string? config = null;
            bool check = false, help = false, version = false;
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                switch (arg)
                {
                    case "--check":
                        check = true;
                        break;
                    case "--help" or "-h" or "-?" or "/?":
                        help = true;
                        break;
                    case "--version":
                        version = true;
                        break;
                    case "--config":
                        if (i + 1 >= args.Length)
                        {
                            return new AgentCommandLine([], null, false, false, false, "--config needs a file.");
                        }

                        config = args[++i];
                        break;
                    default:
                        if (arg.StartsWith("--config=", StringComparison.Ordinal))
                        {
                            config = arg["--config=".Length..];
                        }
                        else
                        {
                            host.Add(arg);
                        }

                        break;
                }
            }

            config ??= Environment.GetEnvironmentVariable(ConfigVariable) is { Length: > 0 } fromEnvironment ? fromEnvironment : null;
            return new AgentCommandLine([.. host], config, check, help, version, null);
        }
    }
}
