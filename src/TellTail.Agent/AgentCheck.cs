using System.Diagnostics;
using System.Net.Sockets;
using TellTail.Agent.Inputs;
using TellTail.Shipping;

namespace TellTail.Agent;

/// <summary>
/// <c>--check</c>: validates the settings, the data folder and each input, and that the server answers (a <c>GET</c> of the
/// URL; any HTTP response counts, nothing is sent). Exit code 0 when everything needed to run is fine, 1 otherwise;
/// problems with single inputs are warnings.
/// </summary>
internal static class AgentCheck
{
    public static async Task<int> RunAsync(AgentOptions options, string? configFile, TextWriter output, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        output.WriteLine($"TellTail agent {AgentRunner.Version}");
        output.WriteLine($"Settings file: {configFile ?? "(none: appsettings.json, environment and command line only)"}");
        var config = AgentConfig.Load(options, AppContext.BaseDirectory, out var errors);
        if (config is null)
        {
            errors.ForEach(e => output.WriteLine($"error: {e}"));
            return 1;
        }

        var failed = false;
        output.WriteLine($"Data folder: {config.DataPath}");
        try
        {
            Directory.CreateDirectory(config.DataPath);
            var probe = Path.Combine(config.DataPath, $".check-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(probe, "", cancellationToken);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            output.WriteLine($"error: the data folder isn't writable: {ex.Message}");
            failed = true;
        }

        foreach (var input in config.Inputs)
        {
            CheckInput(input, output);
        }

        output.WriteLine($"Server: {config.Target.Url} ({config.Target.Kind.ToString().ToLowerInvariant()}{(config.Target.ApiKey is null ? ", no API key" : ", with an API key")})");
        using var http = new HttpClient(handler ?? ShippingSender.CreateHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var response = await http.GetAsync(config.Target.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            output.WriteLine($"  reachable: HTTP {(int)response.StatusCode} to a GET (events are POSTed)");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            var detail = ex.InnerException is SocketException socket ? $"{ex.Message} ({socket.SocketErrorCode})" : ex.Message;
            output.WriteLine($"error: the server can't be reached: {detail}");
            failed = true;
        }

        output.WriteLine(failed ? "Check failed." : "Check passed.");
        return failed ? 1 : 0;
    }

    private static void CheckInput(InputSettings input, TextWriter output)
    {
        output.WriteLine($"Input {input.Name} ({input.Type.ToString().ToLowerInvariant()})");
        if (input.Unsupported is { } reason)
        {
            output.WriteLine($"  warning: skipped on this machine: {reason}");
            return;
        }

        switch (input.Type)
        {
            case InputType.File:
                var exclude = input.Options.Exclude.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Glob.Matcher(p.Trim())).ToList();
                foreach (var pattern in input.Options.Paths)
                {
                    var glob = Glob.Parse(pattern.Trim())!;
                    if (!Directory.Exists(glob.Root))
                    {
                        output.WriteLine($"  warning: {pattern}: the folder {glob.Root} doesn't exist (yet)");
                        continue;
                    }

                    var files = glob.Files().Where(f => !exclude.Any(e => e(f))).ToList();
                    var unreadable = files.Where(f => !CanRead(f)).ToList();
                    output.WriteLine($"  {pattern}: {files.Count} files");
                    foreach (var file in unreadable.Take(5))
                    {
                        output.WriteLine($"  warning: can't read {file}");
                    }
                }

                break;
            case InputType.Journal:
                var arguments = new List<string> { "--output=json", "--lines=1", "--no-pager", "--quiet" };
                if (!string.IsNullOrWhiteSpace(input.Options.Directory))
                {
                    arguments.Add($"--directory={input.Options.Directory.Trim()}");
                }

                output.WriteLine(Run(input.Options.Journalctl, arguments) is { } problem ? $"  warning: {problem}" : "  journalctl reads the journal");
                break;
            case InputType.EventLog:
                if (OperatingSystem.IsWindows())
                {
                    foreach (var channel in input.Options.Channels)
                    {
                        try
                        {
                            using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(channel.Trim());
                            using var record = reader.ReadEvent();
                            output.WriteLine($"  {channel}: readable");
                        }
                        catch (Exception ex) when (ex is System.Diagnostics.Eventing.Reader.EventLogException or UnauthorizedAccessException)
                        {
                            output.WriteLine($"  warning: {channel}: {ex.Message}");
                        }
                    }
                }

                break;
        }
    }

    private static bool CanRead(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Runs a program briefly; null when it exits 0, else what went wrong.</summary>
    private static string? Run(string program, List<string> arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        arguments.ForEach(start.ArgumentList.Add);
        try
        {
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(15)))
            {
                process.Kill(entireProcessTree: true);
                return $"{program} didn't finish within 15 s";
            }

            var text = error.Result.Trim();
            return process.ExitCode == 0 && text.Length == 0 ? null : $"{program} exited with {process.ExitCode}: {text}";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"can't run {program}: {ex.Message}";
        }
    }
}
