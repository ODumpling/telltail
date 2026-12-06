using System.Text.Json;
using System.Text.Json.Serialization;

namespace TellTail.Cli;

/// <summary>A saved server and its credential (an access token or an API key; never printed).</summary>
public sealed class CliProfile
{
    public string? Server { get; set; }

    public string? Token { get; set; }
}

/// <summary>
/// The profiles file (<c>cli.json</c>): named profiles and the current one. On Unix it is written readable by its owner
/// only (0600, in a 0700 folder); on Windows it lives in the user's own application data folder.
/// </summary>
public sealed class CliConfig
{
    public const string DefaultProfile = "default";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string? CurrentProfile { get; set; }

    public Dictionary<string, CliProfile> Profiles { get; set; } = new(StringComparer.Ordinal);

    /// <summary><c>%APPDATA%\TellTail\cli.json</c> on Windows; <c>$XDG_CONFIG_HOME/telltail/cli.json</c> (default <c>~/.config</c>) elsewhere.</summary>
    public static string DefaultPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TellTail", "cli.json");
        }

        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config))
        {
            config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(config, "telltail", "cli.json");
    }

    public static CliConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            return new CliConfig();
        }

        try
        {
            var config = JsonSerializer.Deserialize<CliConfig>(File.ReadAllText(path), Json) ?? new CliConfig();
            config.Profiles = new Dictionary<string, CliProfile>(config.Profiles, StringComparer.Ordinal);
            return config;
        }
        catch (JsonException ex)
        {
            throw new CliException(ExitCodes.Error, $"Can't read {path}: {ex.Message}");
        }
    }

    /// <summary>Writes the file whole (through a new temporary file), owner-only on Unix.</summary>
    public void Save(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        if (!Directory.Exists(folder))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder);
            }
            else
            {
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // A temporary file left over by an earlier run (or put there by someone else) is never reused: it would keep its
        // mode and owner. The new one is created exclusively, owner-only from the start, before the token is written.
        var temporary = path + ".tmp";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, this, Json);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The first error is the one to report.
            }

            throw;
        }
    }
}
