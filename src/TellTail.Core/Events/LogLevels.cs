namespace TellTail.Core.Events;

/// <summary>Canonical level names, lowest to highest severity.</summary>
public static class LogLevels
{
    public const string Verbose = "Verbose";
    public const string Debug = "Debug";
    public const string Information = "Information";
    public const string Warning = "Warning";
    public const string Error = "Error";
    public const string Fatal = "Fatal";

    /// <summary>
    /// Maps common spellings ("info", "WARN", "err", "critical", ...) to a canonical name.
    /// Unrecognized values are kept as given so nothing is lost.
    /// </summary>
    public static string Normalize(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        null or "" => Information,
        "verbose" or "trace" or "vrb" or "trc" => Verbose,
        "debug" or "dbg" => Debug,
        "information" or "info" or "inf" => Information,
        "warning" or "warn" or "wrn" => Warning,
        "error" or "err" or "eror" or "fail" => Error,
        "fatal" or "critical" or "crit" or "ftl" => Fatal,
        _ => level.Trim(),
    };
}
