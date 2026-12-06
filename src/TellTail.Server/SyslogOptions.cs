using Microsoft.Extensions.Options;
using TellTail.Ingest.Syslog;

namespace TellTail.Server;

/// <summary>Syslog ingest, bound from <c>Ingest:Syslog</c>: no listeners (off) by default.</summary>
public sealed class SyslogOptions
{
    public const string SectionName = "Ingest:Syslog";

    public const long DefaultMaxBufferedBytes = 64 * 1024 * 1024;

    /// <summary>The ports to listen on; read at startup.</summary>
    public List<SyslogListenerOptions> Listeners { get; set; } = [];

    /// <summary>
    /// Roughly how much memory messages received but not yet queued for storage may take (estimated from the parsed
    /// events), across listeners; past it, TCP and TLS stop being read and UDP datagrams are dropped. At least the most
    /// one message of each listener's <see cref="SyslogListenerOptions.MaxMessageSize"/> can take.
    /// </summary>
    public long MaxBufferedBytes { get; set; } = DefaultMaxBufferedBytes;
}

/// <summary>One syslog port (<c>Ingest:Syslog:Listeners:&lt;n&gt;</c>): UDP (RFC 5426), TCP (RFC 6587) or TLS (RFC 5425).</summary>
public sealed class SyslogListenerOptions : ListenerOptions
{
    public const int DefaultMaxMessageSize = 64 * 1024;

    public SyslogFormat Format { get; set; } = SyslogFormat.Auto;

    /// <summary>
    /// The time zone (IANA or Windows id) of timestamps that carry no offset: RFC 3164's, and ISO 8601 ones without one.
    /// </summary>
    public string TimeZone { get; set; } = "UTC";

    /// <summary>Longer messages are cut to this many bytes.</summary>
    public override int MaxMessageSize { get; set; } = DefaultMaxMessageSize;

    internal override string SectionName => SyslogOptions.SectionName;

    /// <summary>The <see cref="TimeZone"/>, or null when it is not a known zone.</summary>
    internal TimeZoneInfo? FindTimeZone()
    {
        if (string.IsNullOrWhiteSpace(TimeZone))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(TimeZone.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }
}

/// <summary>Checks <see cref="SyslogOptions"/> at startup, naming the listener and setting at fault.</summary>
internal sealed class SyslogOptionsValidator(IHostEnvironment environment) : IValidateOptions<SyslogOptions>
{
    internal const int MaxMessageSizeLimit = 1024 * 1024;

    /// <summary>RFC 5424 receivers must take messages of at least this many bytes.</summary>
    internal const int MinMessageSize = 480;

    public ValidateOptionsResult Validate(string? name, SyslogOptions options)
    {
        var errors = new List<string>();
        if (options.MaxBufferedBytes < 1)
        {
            errors.Add($"{SyslogOptions.SectionName}:MaxBufferedBytes must be positive.");
        }

        for (var i = 0; i < options.Listeners.Count; i++)
        {
            var listener = options.Listeners[i];
            var at = listener.Setting(i);
            ListenerValidation.Validate(
                errors, at, listener, environment, (MinMessageSize, MaxMessageSizeLimit),
                $"{SyslogOptions.SectionName}:MaxBufferedBytes", options.MaxBufferedBytes, SyslogListeners.MaxEstimate);

            if (!Enum.IsDefined(listener.Format))
            {
                errors.Add($"{at}:Format must be Auto, Rfc5424 (5424) or Rfc3164 (3164).");
            }

            if (listener.FindTimeZone() is null)
            {
                errors.Add($"{at}:TimeZone '{listener.TimeZone}' is not a known time zone (an IANA or Windows id, such as Europe/Berlin or UTC).");
            }
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
