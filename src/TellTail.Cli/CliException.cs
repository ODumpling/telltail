namespace TellTail.Cli;

/// <summary>Process exit codes, documented on the docs site's command-line page.</summary>
public static class ExitCodes
{
    public const int Ok = 0;

    /// <summary>Anything else: the server unreachable or failing, a network error, a local file that can't be read.</summary>
    public const int Error = 1;

    /// <summary>Wrong arguments or options.</summary>
    public const int Usage = 2;

    /// <summary>Not signed in, a bad or expired token, or the role or key can't do it (401, 403).</summary>
    public const int Auth = 3;

    /// <summary>No such signal, dashboard, alert, key or token (404).</summary>
    public const int NotFound = 4;

    /// <summary>The server refused the request: invalid input (such as a bad TQL query) or a conflict (400, 409, 412, 422).</summary>
    public const int Invalid = 5;

    /// <summary>Stopped with Ctrl+C before it finished (<c>tail</c> stops with 0).</summary>
    public const int Interrupted = 130;
}

/// <summary>Ends a command with <see cref="ExitCode"/>, printing <see cref="Exception.Message"/> (and any <see cref="Details"/>) to standard error.</summary>
public sealed class CliException(int exitCode, string message, IReadOnlyList<string>? details = null) : Exception(message)
{
    public int ExitCode { get; } = exitCode;

    public IReadOnlyList<string> Details { get; } = details ?? [];

    public static CliException Usage(string message) => new(ExitCodes.Usage, message);
}
