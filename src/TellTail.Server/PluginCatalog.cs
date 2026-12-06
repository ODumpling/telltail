using Microsoft.Extensions.Options;
using TellTail.Plugins;

namespace TellTail.Server;

/// <summary>An installed plugin: its manifest, folder and the program its command resolved to.</summary>
public sealed record InstalledPlugin(PluginManifest Manifest, string Folder, string CommandPath);

/// <summary>A plugin folder that couldn't be loaded, and why.</summary>
public sealed record PluginLoadError(string Folder, string Error);

/// <summary>One discovery pass over <see cref="PluginCatalog.Root"/>.</summary>
public sealed record PluginScan(IReadOnlyList<InstalledPlugin> Plugins, IReadOnlyList<PluginLoadError> Errors)
{
    public static readonly PluginScan Empty = new([], []);

    public InstalledPlugin? Find(string id) => Plugins.FirstOrDefault(p => p.Manifest.Id == id);
}

/// <summary>
/// Discovers plugins: each folder directly under <c>Plugins:Path</c> with a <c>telltail-plugin.json</c> manifest. Plugins
/// are installed by whoever administers the host (copying a folder), never through the API. A folder is refused when it,
/// its manifest or its command is a link, when the command resolves outside the folder, or when its manifest isn't
/// valid; a second folder with an id already taken is refused too. Errors are logged once each.
/// </summary>
public sealed partial class PluginCatalog
{
    private readonly ILogger<PluginCatalog> _logger;
    private readonly Lock _lock = new();
    private HashSet<string> _logged = [];
    private volatile PluginScan _current = PluginScan.Empty;

    public PluginCatalog(IServiceProvider services, IOptions<PluginOptions> options, IHostEnvironment environment, ILogger<PluginCatalog> logger)
    {
        _logger = logger;
        Root = string.IsNullOrWhiteSpace(options.Value.Path)
            ? System.IO.Path.Combine(EventStorage.ResolveDataPath(services), "plugins")
            : System.IO.Path.GetFullPath(options.Value.Path, environment.ContentRootPath);
    }

    /// <summary>The folder plugins are installed in (absolute).</summary>
    public string Root { get; }

    /// <summary>The latest scan (empty before the first).</summary>
    public PluginScan Current => _current;

    /// <summary>Discovers the installed plugins again.</summary>
    public PluginScan Scan()
    {
        var plugins = new List<InstalledPlugin>();
        var errors = new List<PluginLoadError>();
        if (Directory.Exists(Root))
        {
            IEnumerable<DirectoryInfo> folders;
            try
            {
                folders = new DirectoryInfo(Root).EnumerateDirectories().OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                folders = [];
                errors.Add(new PluginLoadError(Root, $"Couldn't list the plugins folder: {ex.Message}"));
            }

            foreach (var folder in folders)
            {
                var (plugin, error) = Load(folder);
                if (plugin is not null && plugins.Any(p => p.Manifest.Id == plugin.Manifest.Id))
                {
                    error = $"Another folder already has the plugin id {plugin.Manifest.Id}.";
                    plugin = null;
                }

                if (plugin is not null)
                {
                    plugins.Add(plugin);
                }
                else if (error is not null)
                {
                    errors.Add(new PluginLoadError(folder.Name, error));
                }
            }
        }

        var scan = new PluginScan(plugins, errors);
        _current = scan;
        LogNewErrors(errors);
        return scan;
    }

    /// <summary>The plugin of a folder; neither when the folder has no manifest (not a plugin). Never throws.</summary>
    internal static (InstalledPlugin? Plugin, string? Error) Load(DirectoryInfo folder)
    {
        try
        {
            if (folder.LinkTarget is not null)
            {
                return (null, "The folder is a link; plugins are loaded only from real folders.");
            }

            var manifestFile = new FileInfo(System.IO.Path.Combine(folder.FullName, PluginProtocol.ManifestFileName));
            if (!manifestFile.Exists)
            {
                return (null, null);
            }

            if (manifestFile.LinkTarget is not null)
            {
                return (null, $"{PluginProtocol.ManifestFileName} is a link.");
            }

            if (manifestFile.Length > PluginManifest.MaxBytes)
            {
                return (null, $"{PluginProtocol.ManifestFileName} is larger than {PluginManifest.MaxBytes / 1024} KiB.");
            }

            var manifest = PluginManifest.TryParse(File.ReadAllBytes(manifestFile.FullName), out var error);
            if (manifest is null)
            {
                return (null, error);
            }

            var command = ResolveCommand(folder.FullName, manifest.Command, out error);
            return command is null ? (null, error) : (new InstalledPlugin(manifest, folder.FullName, command), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, $"Couldn't read the plugin: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Whatever goes wrong with one folder stays that folder's error: discovery (and the server) carries on.
            return (null, $"Couldn't load the plugin: {ex.Message}");
        }
    }

    /// <summary>
    /// The program to start: a path relative to the folder (it must stay inside it and no part of it may be a link), or a
    /// bare program name found in the folder or else on <c>PATH</c> (an interpreter such as <c>dotnet</c> or <c>python3</c>).
    /// </summary>
    internal static string? ResolveCommand(string folder, string command, out string? error)
    {
        error = null;
        var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        var isBare = command.IndexOfAny(['/', '\\']) < 0 && !System.IO.Path.IsPathRooted(command);
        if (System.IO.Path.IsPathRooted(command))
        {
            error = "command: use a path relative to the plugin's folder, or a program name on PATH.";
            return null;
        }

        var local = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, command));
        if (!local.StartsWith(root + System.IO.Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            error = "command: the path leads outside the plugin's folder.";
            return null;
        }

        var candidates = OperatingSystem.IsWindows() && System.IO.Path.GetExtension(local).Length == 0
            ? new[] { local, local + ".exe", local + ".cmd", local + ".bat" }
            : [local];
        if (candidates.FirstOrDefault(File.Exists) is { } file)
        {
            if (HasLink(root, file))
            {
                error = "command: the program (or a folder on its way) is a link.";
                return null;
            }

            if (!IsExecutable(file))
            {
                error = $"command: {command} isn't executable (chmod +x it).";
                return null;
            }

            return file;
        }

        if (isBare && FindOnPath(command) is { } onPath)
        {
            return onPath;
        }

        error = isBare
            ? $"command: {command} is neither in the plugin's folder nor on PATH."
            : $"command: {command} doesn't exist in the plugin's folder.";
        return null;
    }

    private static bool HasLink(string root, string file)
    {
        for (var path = file; path.Length > root.Length; path = System.IO.Path.GetDirectoryName(path)!)
        {
            FileSystemInfo info = path == file ? new FileInfo(path) : new DirectoryInfo(path);
            if (info.LinkTarget is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a file can be run: on Linux and macOS it needs an execute bit; on Windows any file can.</summary>
    private static bool IsExecutable(string file) =>
        OperatingSystem.IsWindows()
        || (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    /// <summary>
    /// The first executable file of that name in a folder on <c>PATH</c>. Relative entries (an empty one, <c>.</c>) are
    /// skipped: they would resolve against the server's working directory.
    /// </summary>
    private static string? FindOnPath(string name)
    {
        var extensions = OperatingSystem.IsWindows() && System.IO.Path.GetExtension(name).Length == 0
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = directory.Trim('"');
            if (!System.IO.Path.IsPathFullyQualified(folder))
            {
                continue;
            }

            foreach (var extension in extensions)
            {
                try
                {
                    var candidate = System.IO.Path.Combine(folder, name + extension);
                    if (File.Exists(candidate) && IsExecutable(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // An invalid PATH entry.
                }
            }
        }

        return null;
    }

    private void LogNewErrors(List<PluginLoadError> errors)
    {
        lock (_lock)
        {
            var now = errors.Select(e => $"{e.Folder}\n{e.Error}").ToHashSet();
            foreach (var error in errors.Where(e => !_logged.Contains($"{e.Folder}\n{e.Error}")))
            {
                LogLoadFailed(_logger, error.Folder, error.Error);
            }

            _logged = now;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Plugins: the plugin in {Folder} wasn't loaded: {Error}")]
    private static partial void LogLoadFailed(ILogger logger, string folder, string error);
}
