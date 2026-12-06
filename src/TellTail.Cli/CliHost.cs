using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Connections.Client;

namespace TellTail.Cli;

/// <summary>
/// What the commands touch outside themselves: the console, environment variables, the profiles file and the network.
/// <see cref="Default"/> is the real one; tests swap parts (an in-memory server's handler, captured output).
/// </summary>
public sealed class CliHost
{
    public static CliHost Default { get; } = new();

    public TextWriter Out { get; init; } = Console.Out;

    public TextWriter Error { get; init; } = Console.Error;

    /// <summary>Standard input as bytes (ingest, <c>-f -</c>, <c>--token -</c>).</summary>
    public Func<Stream> OpenStandardInput { get; init; } = Console.OpenStandardInput;

    /// <summary>Whether standard input is a pipe or file rather than a terminal (<c>--token -</c> then reads it instead of asking).</summary>
    public Func<bool> IsInputRedirected { get; init; } = () => Console.IsInputRedirected;

    public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>The profiles file: <c>TELLTAIL_CONFIG</c>, else <see cref="CliConfig.DefaultPath"/>.</summary>
    public string ConfigPath => GetEnvironmentVariable("TELLTAIL_CONFIG") is { Length: > 0 } path ? path : _configPath ?? CliConfig.DefaultPath();

    /// <summary>Overrides <see cref="CliConfig.DefaultPath"/> (tests).</summary>
    public string? DefaultConfigPath
    {
        get => _configPath;
        init => _configPath = value;
    }

    private readonly string? _configPath;

    /// <summary>
    /// The handler every request goes through: no redirects (they would carry the token elsewhere) and no cookie jar
    /// (sign-in sends its cookie itself).
    /// </summary>
    public Func<HttpMessageHandler> CreateHandler { get; init; } = () => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    };

    /// <summary>Changes the live tail connection (tests: the in-memory server's handler and long polling).</summary>
    public Action<HttpConnectionOptions>? ConfigureHub { get; init; }

    /// <summary>Asks for a line of text (null at the end of input).</summary>
    public Func<string, string?> Prompt { get; init; } = DefaultPrompt;

    /// <summary>Asks for a secret without echoing it (null at the end of input).</summary>
    public Func<string, string?> PromptSecret { get; init; } = DefaultPromptSecret;

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Events per <c>search</c> request when paging (the server's most; tests page with fewer).</summary>
    public int SearchPageSize { get; init; } = 1000;

    /// <summary>The machine's name, for naming the access token <c>login</c> creates.</summary>
    public string MachineName { get; init; } = Environment.MachineName;

    private static string? DefaultPrompt(string label)
    {
        Console.Error.Write(label);
        return Console.ReadLine();
    }

    private static string? DefaultPromptSecret(string label)
    {
        Console.Error.Write(label);
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine();
        }

        var secret = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return secret.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (secret.Length > 0)
                {
                    secret.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                secret.Append(key.KeyChar);
            }
        }
    }
}
