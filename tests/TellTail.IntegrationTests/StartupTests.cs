using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Grpc.Net.Client;
using TellTail.Server;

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

    [Fact]
    public Task Otlp_grpc_joins_configured_kestrel_endpoints() => ExportsOverGrpcAsync((http, grpc) => new()
    {
        ["Kestrel:Endpoints:Web:Url"] = $"http://127.0.0.1:{http}",
        ["Ingest:OtlpGrpcUrl"] = $"http://127.0.0.1:{grpc}",
    });

    // An endpoint configured by hand for gRPC (HTTP/2 only) on the same port serves it.
    [Fact]
    public Task Otlp_grpc_uses_a_configured_http2_endpoint_on_its_port() => ExportsOverGrpcAsync((http, grpc) => new()
    {
        ["Kestrel:Endpoints:Web:Url"] = $"http://127.0.0.1:{http}",
        ["Kestrel:Endpoints:Grpc:Url"] = $"http://127.0.0.1:{grpc}",
        ["Kestrel:Endpoints:Grpc:Protocols"] = "Http2",
        ["Ingest:OtlpGrpcUrl"] = $"http://127.0.0.1:{grpc}",
    });

    private static async Task ExportsOverGrpcAsync(Func<int, int, Dictionary<string, string>> configure)
    {
        var (http, grpc) = (FreePort(), FreePort());
        var dataPath = Directory.CreateTempSubdirectory("telltail-startup-").FullName;
        var settings = configure(http, grpc);
        settings["Ingest:RequireApiKey"] = "false";
        using var process = Process.Start(Start(dataPath, settings))!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var errors = process.StandardError.ReadToEndAsync(Ct);
        try
        {
            using var client = new HttpClient();
            await WaitUntilReadyAsync(client, process, new Uri($"http://127.0.0.1:{http}/health/ready"));

            using var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{grpc}");
            var response = await channel.CreateCallInvoker().AsyncUnaryCall(OtlpGrpc.ExportLogs, null, new(cancellationToken: Ct), OtlpIngestTests.Request("endpoints"));

            Assert.Null(response.PartialSuccess);
        }
        catch (Exception ex)
        {
            process.Kill(entireProcessTree: true);
            throw new InvalidOperationException($"Server output:\n{await output}{await errors}", ex);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync(CancellationToken.None);
            await DeleteAsync(dataPath);
        }
    }

    [Fact]
    public async Task Otlp_grpc_on_the_port_of_a_configured_kestrel_endpoint_fails_startup()
    {
        var port = FreePort();

        var (exitCode, output) = await RunServerAsync(new()
        {
            ["Kestrel:Endpoints:Web:Url"] = $"http://127.0.0.1:{port}",
            ["Ingest:OtlpGrpcUrl"] = $"http://127.0.0.1:{port}",
        });

        Assert.True(exitCode == 1, $"exit code {exitCode}:\n{output}");
        Assert.Contains("uses the port of Kestrel:Endpoints:Web", output, StringComparison.Ordinal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilReadyAsync(HttpClient client, Process process, Uri ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"The server exited with code {process.ExitCode}.");
            }

            try
            {
                if ((await client.GetAsync(ready, timeout.Token)).IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }

            await Task.Delay(200, timeout.Token);
        }
    }

    /// <summary>Runs the server with <paramref name="settings"/> (and a temp data folder) until it exits.</summary>
    internal static async Task<(int ExitCode, string Output)> RunServerAsync(Dictionary<string, string> settings)
    {
        var dataPath = Directory.CreateTempSubdirectory("telltail-startup-").FullName;
        try
        {
            using var process = Process.Start(Start(dataPath, settings))!;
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
            await DeleteAsync(dataPath);
        }
    }

    // Windows may hold the files of a process that has just exited for a moment longer.
    private static async Task DeleteAsync(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 25)
            {
                await Task.Delay(200, CancellationToken.None);
            }
        }
    }

    /// <summary>The server process with <paramref name="settings"/>, its data in <paramref name="dataPath"/>.</summary>
    private static ProcessStartInfo Start(string dataPath, Dictionary<string, string> settings)
    {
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

        return start;
    }
}
