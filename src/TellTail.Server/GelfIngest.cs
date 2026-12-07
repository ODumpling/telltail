using System.Net;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
using TellTail.Ingest;
using TellTail.Ingest.Gelf;

namespace TellTail.Server;

public static class GelfIngest
{
    /// <summary>Registers the GELF listeners (<see cref="GelfOptions"/>); none run unless configured.</summary>
    public static IHostApplicationBuilder AddGelfIngest(this IHostApplicationBuilder builder)
    {
        builder.Services.AddOptions<GelfOptions>()
            .BindConfiguration(GelfOptions.SectionName)
            .Configure<IConfiguration>((options, configuration) =>
                options.Listeners = ListenerValidation.Bind<GelfListenerOptions>(configuration, GelfOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<GelfOptions>, GelfOptionsValidator>();
        builder.Services.AddSingleton<GelfListeners>();
        // Registered after the batch writer, so it stops (and stops accepting) before the writer drains the queue.
        builder.Services.AddHostedService(sp => sp.GetRequiredService<GelfListeners>());
        return builder;
    }
}

/// <summary>
/// GELF ingest: the configured UDP, TCP and TLS listeners (<see cref="GelfOptions"/>). A UDP datagram is one message,
/// GZIP- or ZLIB-compressed or not, or one chunk of a message (reassembled by <see cref="GelfChunkAssembler"/>); TCP and
/// TLS carry NUL-delimited messages (<see cref="GelfFrameReader"/>). Messages are parsed by <see cref="GelfParser"/>;
/// see <see cref="NetworkListeners{TOptions}"/> for what happens to them next. A message larger than the listener's
/// <see cref="GelfListenerOptions.MaxMessageSize"/>, decompressed or reassembled, is dropped, as is an invalid one
/// (both counted).
/// </summary>
public sealed class GelfListeners : NetworkListeners<GelfListenerOptions>
{
    /// <summary>A chunked message not complete this long after its first chunk is dropped (GELF 1.1).</summary>
    public static readonly TimeSpan ChunkTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The most chunked messages being reassembled at once, per UDP listener.</summary>
    public const int MaxPendingMessages = 1_000;

    /// <summary>The most chunk data held while reassembling, per UDP listener.</summary>
    public const long MaxPendingBytes = 32 * 1024 * 1024;

    private static readonly TimeSpan ExpiryInterval = TimeSpan.FromSeconds(1);

    private readonly IngestMetrics _metrics;
    private readonly long _started;

    public GelfListeners(
        IOptions<GelfOptions> options,
        IOptions<IngestOptions> ingestOptions,
        IngestQueue queue,
        IngestRedaction redaction,
        IngestFilters filters,
        ParsingPipelines pipelines,
        IngestMetrics metrics,
        IHostEnvironment environment,
        TimeProvider time,
        ILogger<GelfListeners> logger)
        : base("GELF", "GELF", options.Value.Listeners, options.Value.MaxBufferedBytes, metrics.Gelf, ingestOptions, queue, redaction, filters, pipelines, environment, time, logger)
    {
        _metrics = metrics;
        _started = time.GetTimestamp();
    }

    /// <summary>
    /// The most <see cref="ListenerByteBudget.Estimate"/> gives for a message of <paramref name="messageBytes"/> bytes
    /// (decompressed), given the parser's limits, with the listener's <paramref name="properties"/>.
    /// </summary>
    public static long MaxEstimate(int messageBytes, IReadOnlyDictionary<string, string> properties)
    {
        // Each byte of the JSON is in at most one field. As text (message, host, a name) it takes at most 2 bytes. Kept
        // as JSON, it takes itself and at most 12 bytes of rows, as each row has a byte of its own (a primitive, the
        // [ or { and the ] or } of an array or object, the "": of a name): 13 bytes (arrays nested 14 deep come
        // closest: 12.6). Numbers rewritten longer (1e400, 5 bytes: 23 bytes and a row) and characters escaped when a
        // value is rewritten (an emoji, 4 bytes: 12) stay within that; so do the service, a field's text kept as JSON
        // too (3 bytes and a row), and a level that maps to no level, kept as JSON text (at most 6 bytes per character,
        // with its quotes and a row) from at least a byte per character. Then each property's entry, the parser's own
        // few, the level's name, and the host, which may instead be the sender's address.
        const int PerProperty = ListenerByteBudget.PropertyBytes + 64;
        var size = ListenerByteBudget.EventBytes + (2 * ListenerByteBudget.MaxLevelLength) + (13L * messageBytes)
            + ((GelfParser.MaxProperties + GelfParser.FixedProperties) * (long)PerProperty)
            + ListenerByteBudget.PropertyBytes + ListenerByteBudget.Text(GelfParser.HostResource) + (2 * ListenerByteBudget.MaxAddressLength);
        foreach (var (name, value) in properties)
        {
            size += ListenerByteBudget.PropertyBytes + ListenerByteBudget.Text(name) + (6L * value.Length) + 2 + ListenerByteBudget.RowBytes;
        }

        return size;
    }

    /// <summary>UDP: the listener's chunk reassembly.</summary>
    protected override object? CreateState(GelfListenerOptions options, string setting) =>
        options.Protocol == ListenerProtocol.Udp ? new Reassembly(this, options.MaxMessageSize) : null;

    protected override LogEvent? OnDatagram(Listener listener, ReadOnlyMemory<byte> datagram, EndPoint remote)
    {
        if (!GelfChunkAssembler.IsChunk(datagram.Span))
        {
            return Parse(listener, datagram, remote, compressed: true);
        }

        var reassembly = (Reassembly)listener.State!;
        var outcome = reassembly.Assembler.Add(datagram.Span, Address(remote), Now, out var message, out var dropped);
        Incomplete(dropped);
        switch (outcome)
        {
            case GelfChunkOutcome.Complete:
                return Parse(listener, message!, remote, compressed: true);
            case GelfChunkOutcome.TooLarge:
                // A message, dropped: received, so the counts add up.
                Metrics.Received(listener.Name);
                Metrics.Dropped("too_large", 1);
                break;
            case GelfChunkOutcome.Duplicate:
                _metrics.GelfChunkDropped("duplicate");
                break;
            case GelfChunkOutcome.Invalid:
                _metrics.GelfChunkDropped("invalid");
                break;
            case GelfChunkOutcome.Full:
                _metrics.GelfChunkDropped("full");
                break;
        }

        return null;
    }

    protected override INetworkFrameReader CreateFrameReader(Listener listener, Stream stream) =>
        new GelfFrameReader(stream, listener.Options.MaxMessageSize);

    protected override LogEvent? OnFrame(Listener listener, NetworkFrame frame, EndPoint? remote)
    {
        if (frame.Truncated)
        {
            Metrics.Received(listener.Name);
            Metrics.Dropped("too_large", 1);
            return null;
        }

        // Uncompressed on a stream, per GELF 1.1 (a compressed message could hold a NUL).
        return Parse(listener, frame.Data, remote, compressed: false);
    }

    protected override long MaxEstimate(Listener listener, int messageBytes) => MaxEstimate(messageBytes, listener.Options.Properties);

    private TimeSpan Now => Time.GetElapsedTime(_started);

    private LogEvent? Parse(Listener listener, ReadOnlyMemory<byte> payload, EndPoint? remote, bool compressed)
    {
        Metrics.Received(listener.Name);
        var json = payload;
        if (compressed)
        {
            switch (GelfPayload.TryDecode(payload, listener.Options.MaxMessageSize, out json))
            {
                case GelfPayloadError.TooLarge:
                    Metrics.Dropped("too_large", 1);
                    return null;
                case GelfPayloadError.Invalid:
                    Metrics.Dropped("invalid", 1);
                    return null;
            }
        }

        if (!GelfParser.TryParse(json, Time.GetUtcNow(), out var e, out _, Address(remote)?.ToString()))
        {
            Metrics.Dropped("invalid", 1);
            return null;
        }

        return e;
    }

    /// <summary>
    /// Chunked messages dropped incomplete (not all chunks within <see cref="ChunkTimeout"/>, or the oldest dropped to
    /// make room): received, and dropped.
    /// </summary>
    private void Incomplete(int messages)
    {
        if (messages > 0)
        {
            Metrics.Received("udp", messages);
            Metrics.Dropped("incomplete", messages);
        }
    }

    /// <summary>A UDP listener's chunk reassembly, with a timer that drops incomplete messages when no chunks arrive.</summary>
    private sealed class Reassembly : IDisposable
    {
        private readonly ITimer _timer;

        public Reassembly(GelfListeners owner, int maxMessageSize)
        {
            Assembler = new GelfChunkAssembler(maxMessageSize, MaxPendingMessages, MaxPendingBytes, ChunkTimeout);
            _timer = owner.Time.CreateTimer(
                static state =>
                {
                    var (owner, assembler) = ((GelfListeners, GelfChunkAssembler))state!;
                    owner.Incomplete(assembler.Expire(owner.Now));
                },
                (owner, Assembler),
                ExpiryInterval,
                ExpiryInterval);
        }

        public GelfChunkAssembler Assembler { get; }

        public void Dispose() => _timer.Dispose();
    }
}
