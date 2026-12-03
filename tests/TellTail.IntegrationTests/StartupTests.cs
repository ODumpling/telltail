using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TellTail.IntegrationTests;

/// <summary>Runs the real server process: the factory stops <c>Program</c> right after <c>Build()</c>.</summary>
public sealed class StartupTests
{
    [Fact]
    public async Task Startup_failure_exits_with_code_1_instead_of_crashing()
    {
        // Port 1 on loopback: connection refused at once.
        var (exitCode, output) = await RunServerAsync(new()
        {
            ["Metadata:Provider"] = "Postgres",
            ["Metadata:ConnectionString"] = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x",
        });

        // Not a crash: the runtime's abort (134 on Unix) cannot end PID 1 in a container, which then hangs.
        Assert.True(exitCode == 1, $"exit code {exitCode}:\n{output}");
        Assert.Contains("TellTail stopped on an unhandled error", output);
        Assert.Contains("Failed to connect to 127.0.0.1:1", output);
    }

    /// <summary>Runs the server with <paramref name="settings"/> (and a temp data folder) until it exits.</summary>
    internal static async Task<(int ExitCode, string Output)> RunServerAsync(Dictionary<string, string> settings)
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-startup-").FullName;
        // <dotnet root>/shared/Microsoft.NETCore.App/<version>/
        var dotnetRoot = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var start = new ProcessStartInfo(Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        {
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "TellTail.Server.dll"), "--urls", "http://127.0.0.1:0" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["Storage__DataPath"] = dataPath;
        start.Environment["Ingest__OtlpGrpcUrl"] = "";
        foreach (var (key, value) in settings)
        {
            start.Environment[key.Replace(":", "__", StringComparison.Ordinal)] = value;
        }

        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException($"The server did not exit:\n{await stdout}{await stderr}");
            }

            return (process.ExitCode, await stdout + await stderr);
        }
        finally
        {
            Directory.Delete(dataPath, recursive: true);
        }
    }
}
