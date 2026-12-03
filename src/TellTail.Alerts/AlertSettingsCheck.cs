using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace TellTail.Alerts;

/// <summary>Warns at startup about alert settings that work but are unsafe.</summary>
public sealed partial class AlertSettingsCheck(IOptions<AlertOptions> options, ILogger<AlertSettingsCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var email = options.Value.Email;
        if (email.SignsInWithoutTls)
        {
            LogPlaintextSignIn(email.Host!.Trim());
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(LogLevel.Warning,
        "Alert email signs in to {Host} with Alerts:Email:Security=None: the SMTP user name and password are sent unencrypted. Use StartTls or SslOnConnect")]
    private partial void LogPlaintextSignIn(string host);
}
