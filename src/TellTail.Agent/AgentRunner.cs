using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TellTail.Agent.Inputs;
using TellTail.Shipping;

namespace TellTail.Agent;

/// <summary>
/// Runs the agent: takes the data folder's lock, opens the buffer, starts the shipper and every input, and on stop lets the
/// inputs finish their hand-off before closing the buffer (events not yet sent stay buffered for the next start).
/// </summary>
internal sealed partial class AgentRunner(
    AgentConfig config, ILoggerFactory loggers, TimeProvider time, HttpMessageHandler? handler = null, JournalSource? journal = null)
{
    public const string LockFileName = "agent.lock";

    private static readonly TimeSpan StatusInterval = TimeSpan.FromMinutes(10);

    private readonly ILogger _logger = loggers.CreateLogger("TellTail.Agent");

    public static string Version { get; } =
        typeof(AgentRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>Set once the buffer is open and the inputs are started.</summary>
    public Shipper? Shipper { get; private set; }

    public EventBuffer? Buffer { get; private set; }

    /// <summary>Runs until <paramref name="stoppingToken"/> is cancelled; false (after logging why) when it couldn't start.</summary>
    public async Task<bool> RunAsync(CancellationToken stoppingToken)
    {
        FileStream lockFile;
        ForwardingQueue queue;
        try
        {
            Directory.CreateDirectory(config.DataPath);
            lockFile = new FileStream(Path.Combine(config.DataPath, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLockFailed(_logger, config.DataPath, ex.Message);
            return false;
        }

        await using (lockFile)
        {
            try
            {
                queue = ForwardingQueue.Open(Path.Combine(config.DataPath, "buffer"), config.MaxBufferBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogBufferOpenFailed(_logger, ex, config.DataPath);
                return false;
            }

            using (queue)
            {
                await RunAsync(queue, stoppingToken);
            }
        }

        return true;
    }

    private async Task RunAsync(ForwardingQueue queue, CancellationToken stoppingToken)
    {
        var buffer = Buffer = new EventBuffer(queue, time, loggers.CreateLogger<EventBuffer>());
        using var sender = new ShippingSender(handler ?? ShippingSender.CreateHandler(), config.Server.RequestTimeout, time, $"TellTail-Agent/{Version}");
        var shipper = Shipper = new Shipper(buffer, sender, config, time, loggers.CreateLogger<Shipper>());
        var shipping = Task.Run(() => shipper.RunAsync(stoppingToken), CancellationToken.None);

        var inputs = new List<Task>();
        foreach (var input in config.Inputs)
        {
            if (input.Unsupported is { } reason)
            {
                LogUnsupported(_logger, input.Name, reason);
                continue;
            }

            var context = new InputContext(
                input,
                Path.Combine(config.DataPath, "inputs", input.Name),
                config.HostName,
                buffer,
                time,
                loggers.CreateLogger($"TellTail.Agent.Inputs.{input.Name}"));
            inputs.Add(Task.Run(() => SuperviseAsync(context, stoppingToken), CancellationToken.None));
        }

        LogStarted(_logger, Version, config.Target.Url, inputs.Count, queue.Events);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(StatusInterval, time, stoppingToken);
                LogStatus(_logger, shipper.Sent, queue.Events, buffer.Dropped + shipper.Dropped);
            }
        }
        catch (OperationCanceledException)
        {
        }

        // Inputs first, so what they handed over is buffered before the buffer closes; the shipper before it too, so it never
        // uses a closed buffer.
        await Task.WhenAll(inputs);
        try
        {
            await shipping;
        }
        finally
        {
            await buffer.DisposeAsync();
        }

        LogStopped(_logger, shipper.Sent, queue.Events);
    }

    private async Task SuperviseAsync(InputContext context, CancellationToken stoppingToken)
    {
        for (var failures = 1; !stoppingToken.IsCancellationRequested; failures++)
        {
            try
            {
                await RunInputAsync(context, stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                var delay = RetryBackoff.Delay(failures, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5), null);
                LogInputFailed(_logger, ex, context.Name, delay);
                try
                {
                    await Task.Delay(delay, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RunInputAsync(InputContext context, CancellationToken stoppingToken)
    {
        switch (context.Settings.Type)
        {
            case InputType.File:
                using (var files = new FileInput(context))
                {
                    await files.RunAsync(stoppingToken);
                }

                break;
            case InputType.Journal:
                await new JournalInput(context, journal ?? new JournalctlSource(context.Settings.Options.Journalctl)).RunAsync(stoppingToken);
                break;
            case InputType.EventLog when OperatingSystem.IsWindows():
                await new EventLogInput(context, new WindowsEventLogSource()).RunAsync(stoppingToken);
                break;
        }
    }

    [LoggerMessage(LogLevel.Information, "TellTail agent {Version} sending to {Url}: {Inputs} inputs, {Buffered} events buffered")]
    private static partial void LogStarted(ILogger logger, string version, string url, int inputs, long buffered);

    [LoggerMessage(LogLevel.Information, "Sent {Sent} events; {Buffered} buffered, {Dropped} dropped since start")]
    private static partial void LogStatus(ILogger logger, long sent, long buffered, long dropped);

    [LoggerMessage(LogLevel.Information, "Stopped after sending {Sent} events; {Buffered} stay buffered")]
    private static partial void LogStopped(ILogger logger, long sent, long buffered);

    [LoggerMessage(LogLevel.Error, "Input {Input} is skipped: {Reason}")]
    private static partial void LogUnsupported(ILogger logger, string input, string reason);

    [LoggerMessage(LogLevel.Error, "Input {Input} failed; restarting it in {Delay}")]
    private static partial void LogInputFailed(ILogger logger, Exception ex, string input, TimeSpan delay);

    [LoggerMessage(LogLevel.Critical, "Can't use the data folder {Path} ({Error}): is another agent running with it?")]
    private static partial void LogLockFailed(ILogger logger, string path, string error);

    [LoggerMessage(LogLevel.Critical, "Can't open the buffer in {Path}")]
    private static partial void LogBufferOpenFailed(ILogger logger, Exception ex, string path);
}

/// <summary>Runs <see cref="AgentRunner"/> as the host's service; invalid settings stop the host with exit code 1.</summary>
internal sealed partial class AgentService(
    IOptions<AgentOptions> options, ILoggerFactory loggers, IHostApplicationLifetime lifetime, ILogger<AgentService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = AgentConfig.Load(options.Value, AppContext.BaseDirectory, out var errors);
        if (config is null)
        {
            foreach (var error in errors)
            {
                LogInvalid(logger, error);
            }

            Fail();
            return;
        }

        if (!await new AgentRunner(config, loggers, TimeProvider.System).RunAsync(stoppingToken))
        {
            Fail();
        }
    }

    private void Fail()
    {
        Environment.ExitCode = 1;
        lifetime.StopApplication();
    }

    [LoggerMessage(LogLevel.Critical, "Invalid setting: {Error}")]
    private static partial void LogInvalid(ILogger logger, string error);
}
