using System.Net;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Syslog;

namespace TellTail.Server;

public static class SyslogIngest
{
    /// <summary>Registers the syslog listeners (<see cref="SyslogOptions"/>); none run unless configured.</summary>
    public static IHostApplicationBuilder AddSyslogIngest(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<SyslogOptions>()
            .BindConfiguration(SyslogOptions.SectionName)
            .Configure<IConfiguration>((options, configuration) =>
                options.Listeners = ListenerValidation.Bind<SyslogListenerOptions>(configuration, SyslogOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<SyslogOptions>, SyslogOptionsValidator>();
        builder.Services.AddSingleton<SyslogListeners>();
        // Registered after the batch writer, so it stops (and stops accepting) before the writer drains the queue.
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SyslogListeners>());
        return builder;
    }
}

/// <summary>
/// Syslog ingest: the configured UDP, TCP and TLS listeners (<see cref="SyslogOptions"/>). Messages are parsed by
/// <see cref="SyslogParser"/> (TCP and TLS framed by <see cref="SyslogFrameReader"/>); see
/// <see cref="NetworkListeners{TOptions}"/> for what happens to them next. Messages longer than the listener's
/// <see cref="SyslogListenerOptions.MaxMessageSize"/> are cut to it (counted).
/// </summary>
public sealed class SyslogListeners(
    IOptions<SyslogOptions> options,
    IOptions<IngestOptions> ingestOptions,
    IngestQueue queue,
    IngestRedaction redaction,
    IngestFilters filters,
    ParsingPipelines pipelines,
    IngestMetrics metrics,
    IHostEnvironment environment,
    TimeProvider time,
    ILogger<SyslogListeners> logger)
    : NetworkListeners<SyslogListenerOptions>(
        "Syslog", "syslog", options.Value.Listeners, options.Value.MaxBufferedBytes, metrics.Syslog, ingestOptions, queue, redaction, filters, pipelines, environment, time, logger)
{
    /// <summary>
    /// The most <see cref="ListenerByteBudget.Estimate"/> gives for a message of <paramref name="messageBytes"/> bytes
    /// on the wire, given the parser's limits, with the listener's <paramref name="properties"/>.
    /// </summary>
    public static long MaxEstimate(int messageBytes, IReadOnlyDictionary<string, string> properties)
    {
        // The parser's properties: structured data (names of SD-ID.PARAM-NAME), facility, severity, msgid and
        // sd.truncated; each value's JSON beyond its text (quotes, commas, a short constant) within 32 bytes, and its
        // rows (its own, and an array's end when a param repeats).
        const int ParserProperties = SyslogParser.MaxStructuredData + 4;
        const long PerProperty = ListenerByteBudget.PropertyBytes + (2 * ((2 * SyslogParser.MaxStructuredDataName) + 1)) + 32
            + (2 * ListenerByteBudget.RowBytes);

        // The message, service and resource values are disjoint parts of the text, at most a character per byte (2
        // bytes each); the JSON values (msgid, SD values) too, at most 6 bytes per character (\uXXXX escapes), and the
        // row of each value of a repeated param (one per ` a=""`, 5 bytes or more). The host may instead be the
        // sender's address.
        var size = ListenerByteBudget.EventBytes + (2 * ListenerByteBudget.MaxLevelLength) + (8L * messageBytes) + (ParserProperties * PerProperty)
            + (2 * ListenerByteBudget.PropertyBytes) + ListenerByteBudget.Text(SyslogParser.HostResource)
            + ListenerByteBudget.Text(SyslogParser.ProcessIdResource) + (2 * ListenerByteBudget.MaxAddressLength);
        foreach (var (name, value) in properties)
        {
            size += ListenerByteBudget.PropertyBytes + ListenerByteBudget.Text(name) + (6L * value.Length) + 2 + ListenerByteBudget.RowBytes;
        }

        return size;
    }

    /// <summary>The zone of timestamps without an offset (checked at startup).</summary>
    protected override object? CreateState(SyslogListenerOptions options, string setting) => options.FindTimeZone() ?? TimeZoneInfo.Utc;

    protected override LogEvent? OnDatagram(Listener listener, ReadOnlyMemory<byte> datagram, EndPoint remote)
    {
        var max = listener.Options.MaxMessageSize;
        var truncated = datagram.Length > max;
        Metrics.Received(listener.Name, truncated);
        return Parse(listener, datagram.Span[..Math.Min(datagram.Length, max)], remote);
    }

    protected override INetworkFrameReader CreateFrameReader(Listener listener, Stream stream) =>
        new SyslogFrameReader(stream, listener.Options.MaxMessageSize);

    protected override LogEvent? OnFrame(Listener listener, NetworkFrame frame, EndPoint? remote)
    {
        Metrics.Received(listener.Name, frame.Truncated);
        return Parse(listener, frame.Data.Span, remote);
    }

    protected override long MaxEstimate(Listener listener, int messageBytes) => MaxEstimate(messageBytes, listener.Options.Properties);

    private LogEvent Parse(Listener listener, ReadOnlySpan<byte> message, EndPoint? remote) =>
        SyslogParser.Parse(message, Time.GetUtcNow(), listener.Options.Format, Address(remote)?.ToString(), (TimeZoneInfo)listener.State!);
}
