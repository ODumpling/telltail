using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using TellTail.Core.Events;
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
            {
                // Each listener on its own: the list binder skips an item with a value it can't convert (Protocol=quic),
                // which would drop that listener silently. Binding one fails startup with the setting and value instead.
                options.Listeners =
                [
                    .. configuration.GetSection($"{SyslogOptions.SectionName}:Listeners").GetChildren().Select(section =>
                    {
                        var listener = section.Get<SyslogListenerOptions>() ?? new();
                        listener.Key = section.Key;
                        return listener;
                    }),
                ];
            })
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
/// <see cref="SyslogParser"/> (TCP and TLS framed by <see cref="SyslogFrameReader"/>), filtered by the listener's minimum
/// level, given its properties, and handed to the <see cref="IngestQueue"/> in batches with the default redaction rules
/// applied, like HTTP ingest. There is no API key on the wire.
/// </summary>
/// <remarks>
/// Back-pressure: while the ingest queue is full, batches wait and are retried; once <see cref="SinkCapacity"/> messages
/// or <see cref="SyslogOptions.MaxBufferedBytes"/> (estimated) wait, TCP and TLS connections stop being read and UDP
/// datagrams are dropped (counted). Messages still waiting when the server stops are dropped (counted). Message
/// contents are never logged.
/// </remarks>
public sealed partial class SyslogListeners(
    IOptions<SyslogOptions> options,
    IOptions<IngestOptions> ingestOptions,
    IngestQueue queue,
    IngestRedaction redaction,
    IngestMetrics metrics,
    IHostEnvironment environment,
    TimeProvider time,
    ILogger<SyslogListeners> logger) : IHostedService, IDisposable
{
    /// <summary>Messages parsed but not yet queued for storage, across listeners.</summary>
    public const int SinkCapacity = 10_000;

    private const int MaxBatch = 1_000;
    private const int MaxDatagram = 64 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ErrorBackOff = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly Channel<(LogEvent Event, long Size)> _sink = Channel.CreateBounded<(LogEvent, long)>(
        new BoundedChannelOptions(SinkCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly SyslogByteBudget _budget = new(options.Value.MaxBufferedBytes);

    private readonly List<Listener> _listeners = [];
    private readonly ConcurrentDictionary<Task, byte> _tasks = new();
    private Task _pump = Task.CompletedTask;
    private int _disposed;

    /// <summary>The bound endpoints, in configuration order (with the port taken when 0 was configured).</summary>
    public IReadOnlyList<IPEndPoint> EndPoints => [.. _listeners.Select(l => l.EndPoint)];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var configured = options.Value.Listeners;
        try
        {
            for (var i = 0; i < configured.Count; i++)
            {
                _listeners.Add(Open(i, configured[i]));
            }
        }
        catch
        {
            Close();
            throw;
        }

        foreach (var listener in _listeners)
        {
            Track(listener.Options.Protocol == SyslogProtocol.Udp
                ? Task.Run(() => ReceiveAsync(listener), CancellationToken.None)
                : Task.Run(() => AcceptAsync(listener), CancellationToken.None));
            LogListening(listener.Name, listener.EndPoint, listener.Setting);
        }

        if (_listeners.Count > 0)
        {
            _pump = Task.Run(PumpAsync, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <summary>Stops accepting (closes the ports and connections), then queues what was received.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_listeners.Count == 0)
        {
            return;
        }

        await _stopping.CancelAsync();
        Close();
        using var abort = cancellationToken.Register(_abort.Cancel);
        try
        {
            await Task.WhenAll(_tasks.Keys).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }

        _sink.Writer.TryComplete();
        try
        {
            await _pump.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        // Disposed both as itself and as the hosted service.
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _stopping.Cancel();
        _abort.Cancel();
        Close();
        foreach (var listener in _listeners)
        {
            listener.Certificate?.Dispose();
        }

        _stopping.Dispose();
        _abort.Dispose();
    }

    private void Close()
    {
        foreach (var listener in _listeners)
        {
            listener.Socket.Dispose();
        }
    }

    private void Track(Task task)
    {
        _tasks.TryAdd(task, 0);
        task.ContinueWith(t => _tasks.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private sealed class Listener(
        string setting, SyslogListenerOptions options, Socket socket, ServerCertificate? certificate, int? minimumRank,
        List<(string Name, JsonElement Value)> properties)
    {
        public int Connections;
        public long RefusedLoggedAt = long.MinValue;
        public long FailedLoggedAt = long.MinValue;

        public SyslogListenerOptions Options { get; } = options;

        public Socket Socket { get; } = socket;

        public IPEndPoint EndPoint { get; } = (IPEndPoint)socket.LocalEndPoint!;

        public ServerCertificate? Certificate { get; } = certificate;

        /// <summary>The zone of timestamps without an offset (checked at startup).</summary>
        public TimeZoneInfo TimeZone { get; } = options.FindTimeZone() ?? TimeZoneInfo.Utc;

        /// <summary>
        /// No complete message this long after a connection opens (TLS: its handshake) closes it while
        /// <see cref="SlotsScarce"/>; checked again each period while not.
        /// </summary>
        public TimeSpan FirstMessageTimeout { get; } =
            options.FirstMessageTimeout < options.IdleTimeout ? options.FirstMessageTimeout : options.IdleTimeout;

        /// <summary>More than half of <see cref="SyslogListenerOptions.MaxConnections"/> are open.</summary>
        public bool SlotsScarce => 2L * Volatile.Read(ref Connections) > Options.MaxConnections;

        public int? MinimumRank { get; } = minimumRank;

        public List<(string Name, JsonElement Value)> Properties { get; } = properties;

        /// <summary><c>udp</c>, <c>tcp</c> or <c>tls</c>.</summary>
        public string Name { get; } = options.Protocol.ToString().ToLowerInvariant();

        public string Setting { get; } = setting;
    }

    /// <summary>A TLS listener's certificate with its chain (sent to clients), and the certificates to dispose.</summary>
    private sealed class ServerCertificate(SslStreamCertificateContext context, X509Certificate2Collection certificates) : IDisposable
    {
        public SslStreamCertificateContext Context { get; } = context;

        public void Dispose()
        {
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }

    private Listener Open(int index, SyslogListenerOptions listener)
    {
        var setting = listener.Setting(index);
        var certificate = listener.Protocol == SyslogProtocol.Tls ? LoadCertificate(listener.Certificate, setting) : null;
        var address = string.IsNullOrWhiteSpace(listener.Address) ? null : IPAddress.Parse(listener.Address.Trim());
        var port = listener.Port.GetValueOrDefault();
        Socket socket;
        try
        {
            socket = Bind(listener.Protocol, address, port);
        }
        catch (SocketException ex)
        {
            certificate?.Dispose();
            throw new InvalidOperationException(
                $"{setting}: can't listen on {listener.Protocol.ToString().ToLowerInvariant()} {address?.ToString() ?? "*"}:{port}: {ex.Message}", ex);
        }

        var minimumRank = string.IsNullOrWhiteSpace(listener.MinimumLevel) ? null : LogLevels.Rank(LogLevels.Normalize(listener.MinimumLevel));
        List<(string, JsonElement)> properties = [.. listener.Properties.Select(p => (p.Key, JsonSerializer.SerializeToElement(p.Value)))];
        return new Listener(setting, listener, socket, certificate, minimumRank, properties);
    }

    /// <summary>Binds <paramref name="address"/>, or with none every IPv6 and IPv4 address (IPv4 only where IPv6 is off).</summary>
    private static Socket Bind(SyslogProtocol protocol, IPAddress? address, int port)
    {
        if (address is null)
        {
            if (Socket.OSSupportsIPv6)
            {
                try
                {
                    return Bind(protocol, IPAddress.IPv6Any, port, dualMode: true);
                }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.AddressNotAvailable)
                {
                }
            }

            address = IPAddress.Any;
        }

        return Bind(protocol, address, port, dualMode: false);
    }

    private static Socket Bind(SyslogProtocol protocol, IPAddress address, int port, bool dualMode)
    {
        var udp = protocol == SyslogProtocol.Udp;
        var socket = udp
            ? new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp)
            : new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (dualMode)
            {
                socket.DualMode = true;
            }

            if (udp)
            {
                // A larger receive buffer rides out bursts; the OS may cap it.
                try
                {
                    socket.ReceiveBufferSize = 4 * 1024 * 1024;
                }
                catch (SocketException)
                {
                }
            }

            socket.Bind(new IPEndPoint(address, port));
            if (!udp)
            {
                socket.Listen(512);
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The certificate and the intermediates found with it (a PFX's other certificates, or a PEM bundle's), so clients
    /// that know only the root can build the chain. The leaf is the certificate with the private key (PFX) or the one
    /// matching <see cref="SyslogCertificateOptions.KeyPath"/> (PEM); of several, see <see cref="LeafFirst"/>.
    /// </summary>
    private ServerCertificate LoadCertificate(SyslogCertificateOptions options, string setting)
    {
        var path = Path.GetFullPath(options.Path!.Trim(), environment.ContentRootPath);
        var certificates = new X509Certificate2Collection();
        X509Certificate2? leaf = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(options.KeyPath))
            {
                certificates.ImportFromPemFile(path);
                leaf = PemLeaf(certificates, File.ReadAllText(Path.GetFullPath(options.KeyPath.Trim(), environment.ContentRootPath)), options.Password, setting);
                if (OperatingSystem.IsWindows())
                {
                    // SChannel can't use the ephemeral key of a PEM-loaded certificate.
                    using var pem = leaf;
                    leaf = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
                }
            }
            else
            {
                certificates = X509CertificateLoader.LoadPkcs12CollectionFromFile(path, options.Password);
                leaf = LeafFirst(certificates).FirstOrDefault(c => c.HasPrivateKey);
                if (leaf is null)
                {
                    throw new InvalidOperationException($"{setting}:Certificate has no private key (set KeyPath for a PEM certificate).");
                }

                certificates.Remove(leaf);
            }

            var context = SslStreamCertificateContext.Create(leaf, certificates, offline: true);
            certificates.Add(leaf);
            return new ServerCertificate(context, certificates);
        }
        catch (Exception ex)
        {
            leaf?.Dispose();
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }

            if (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"{setting}:Certificate could not be loaded: {ex.Message}", ex);
            }

            throw;
        }
    }

    /// <summary>
    /// The certificates in the order they are tried as the server certificate: those that are no CA (no basic
    /// constraints, or CA false) first, then those valid now, then the one that expires last first. A bundle may hold
    /// an expired certificate for the same key next to its renewal, a staged renewal not valid yet, or a CA certificate
    /// with the key.
    /// </summary>
    private static IEnumerable<X509Certificate2> LeafFirst(X509Certificate2Collection certificates)
    {
        var now = DateTime.Now; // NotBefore and NotAfter are local times.
        return certificates
            .OrderBy(c => c.Extensions.OfType<X509BasicConstraintsExtension>().Any(b => b.CertificateAuthority))
            .ThenByDescending(c => c.NotBefore <= now && now <= c.NotAfter)
            .ThenByDescending(c => c.NotAfter)
            .ToList();
    }

    /// <summary>
    /// The certificate of a PEM bundle that matches the key, with it (removed from <paramref name="certificates"/>);
    /// see <see cref="LeafFirst"/> when several match.
    /// </summary>
    private static X509Certificate2 PemLeaf(X509Certificate2Collection certificates, string keyPem, string? password, string setting)
    {
        Exception? mismatch = null;
        foreach (var certificate in LeafFirst(certificates))
        {
            try
            {
                var pem = certificate.ExportCertificatePem();
                var leaf = string.IsNullOrEmpty(password)
                    ? X509Certificate2.CreateFromPem(pem, keyPem)
                    : X509Certificate2.CreateFromEncryptedPem(pem, keyPem, password);
                certificates.Remove(certificate);
                certificate.Dispose();
                return leaf;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
            {
                // Not this certificate's key (or a key that can't be read: reported if none matches).
                mismatch ??= ex;
            }
        }

        throw new InvalidOperationException(certificates.Count == 0
            ? $"{setting}:Certificate:Path holds no PEM certificate."
            : $"{setting}:Certificate: no certificate in Path matches the key in KeyPath ({mismatch?.Message})", mismatch);
    }

    private async Task ReceiveAsync(Listener listener)
    {
        var buffer = GC.AllocateUninitializedArray<byte>(MaxDatagram);
        EndPoint any = new IPEndPoint(listener.Socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        var stopping = _stopping.Token;
        while (!stopping.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await listener.Socket.ReceiveFromAsync(buffer, SocketFlags.None, any, stopping);
            }
            catch (Exception ex) when (stopping.IsCancellationRequested || ex is ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
            {
                // An earlier ICMP error, or a datagram larger than any syslog message: nothing to read.
                continue;
            }
            catch (SocketException ex)
            {
                if (!await BackOffAsync(listener, ex.SocketErrorCode, stopping))
                {
                    break;
                }

                continue;
            }

            var max = listener.Options.MaxMessageSize;
            var truncated = received.ReceivedBytes > max;
            metrics.SyslogReceived(listener.Name, truncated);
            try
            {
                var message = buffer.AsSpan(0, Math.Min(received.ReceivedBytes, max));
                if (ToEvent(listener, message, received.RemoteEndPoint) is { } e)
                {
                    // Parsed first, so the estimate is of the event (one datagram at a time is held outside the budget).
                    var size = SyslogByteBudget.Estimate(e);
                    if (!_budget.TryTake(size))
                    {
                        metrics.SyslogDropped("queue_full", 1);
                    }
                    else if (!_sink.Writer.TryWrite((e, size)))
                    {
                        _budget.Release(size);
                        metrics.SyslogDropped(stopping.IsCancellationRequested ? "shutdown" : "queue_full", 1);
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessageFailed(ex, listener.Setting);
                metrics.SyslogDropped("error", 1);
            }
        }
    }

    private async Task AcceptAsync(Listener listener)
    {
        var stopping = _stopping.Token;
        while (!stopping.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.Socket.AcceptAsync(stopping);
            }
            catch (Exception ex) when (stopping.IsCancellationRequested || ex is ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.OperationAborted)
            {
                // The client went away before it was accepted.
                continue;
            }
            catch (SocketException ex)
            {
                // Out of file descriptors (TooManyOpenSockets) and the like: wait rather than spin.
                if (!await BackOffAsync(listener, ex.SocketErrorCode, stopping))
                {
                    break;
                }

                continue;
            }

            if (Interlocked.Increment(ref listener.Connections) > listener.Options.MaxConnections)
            {
                Interlocked.Decrement(ref listener.Connections);
                metrics.SyslogRefused(listener.Name);
                if (Due(ref listener.RefusedLoggedAt))
                {
                    LogRefused(listener.Setting, listener.Options.MaxConnections);
                }

                client.Dispose();
                continue;
            }

            Track(Task.Run(() => ServeAsync(listener, client), CancellationToken.None));
        }
    }

    /// <summary>After a socket error: logs it (at most once a minute per listener) and waits a second; false when stopping.</summary>
    private async Task<bool> BackOffAsync(Listener listener, SocketError error, CancellationToken stopping)
    {
        if (Due(ref listener.FailedLoggedAt))
        {
            LogReceiveFailed(listener.Setting, error);
        }

        try
        {
            await Task.Delay(ErrorBackOff, time, stopping);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Whether a rate-limited warning last logged at <paramref name="loggedAt"/> is due again (and marks it logged).</summary>
    private bool Due(ref long loggedAt)
    {
        var now = time.GetTimestamp();
        var last = Interlocked.Read(ref loggedAt);
        return (last == long.MinValue || time.GetElapsedTime(last, now) >= WarningInterval)
            && Interlocked.CompareExchange(ref loggedAt, now, last) == last;
    }

    private async Task ServeAsync(Listener listener, Socket client)
    {
        metrics.SyslogConnection(listener.Name, 1);
        var stopping = _stopping.Token;
        EndPoint? remote = null;
        try
        {
            remote = client.RemoteEndPoint;
            client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            await using var network = new NetworkStream(client, ownsSocket: true);
            await using var tls = listener.Certificate is null ? null : new SslStream(network, leaveInnerStreamOpen: true);
            if (tls is not null)
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                handshake.CancelAfter(listener.Options.IdleTimeout < HandshakeTimeout ? listener.Options.IdleTimeout : HandshakeTimeout);
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = listener.Certificate!.Context,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    },
                    handshake.Token);
            }

            using var reader = new SyslogFrameReader((Stream?)tls ?? network, listener.Options.MaxMessageSize);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            using var deadline = new FirstMessageDeadline(listener, idle, time);
            while (true)
            {
                idle.CancelAfter(listener.Options.IdleTimeout);
                if (await reader.ReadAsync(idle.Token) is not { } frame)
                {
                    break;
                }

                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                deadline.Met();
                metrics.SyslogReceived(listener.Name, frame.Truncated);
                if (ToEvent(listener, frame.Data.Span, remote) is { } e)
                {
                    // Parsed first, so the estimate is of the event (one message per connection is held outside the budget).
                    await WriteAsync(e, SyslogByteBudget.Estimate(e), stopping);
                }
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            // Stopping: the connection is closed.
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or AuthenticationException or ObjectDisposedException)
        {
            LogConnectionClosed(listener.Setting, remote?.ToString(), ex.GetType().Name, ex.Message);
        }
        catch (Exception ex)
        {
            LogMessageFailed(ex, listener.Setting);
        }
        finally
        {
            client.Dispose();
            Interlocked.Decrement(ref listener.Connections);
            metrics.SyslogConnection(listener.Name, -1);
        }
    }

    /// <summary>
    /// The <see cref="SyslogListenerOptions.FirstMessageTimeout"/> of a TCP or TLS connection (from its handshake for
    /// TLS). Every timeout until the connection completes a message, a timer checks whether the listener's slots are
    /// scarce (more than half of <see cref="SyslogListenerOptions.MaxConnections"/> open); if so, the connection is
    /// closed (its read cancelled), so silent connections can't hold every slot. With slots to spare, it is checked
    /// again a timeout later: quiet senders that connect early and send later are kept until IdleTimeout.
    /// </summary>
    /// <remarks>
    /// Race-free by one state change: the first message (<see cref="Met"/>) and the timer each try to move it from
    /// waiting, and only the timer that wins cancels the read. A message that completes as the timer wins is still
    /// handled; the connection closes on its next read.
    /// </remarks>
    private sealed class FirstMessageDeadline : IDisposable
    {
        private const int Waiting = 0;
        private const int Done = 1;

        private readonly Listener _listener;
        private readonly CancellationTokenSource _read;
        private readonly ITimer _timer;
        private int _state;

        public FirstMessageDeadline(Listener listener, CancellationTokenSource read, TimeProvider time)
        {
            _listener = listener;
            _read = read;
            var timeout = listener.FirstMessageTimeout;
            _timer = time.CreateTimer(static state => ((FirstMessageDeadline)state!).Check(), this, timeout, timeout);
        }

        /// <summary>A message was completed: the deadline no longer applies.</summary>
        public void Met()
        {
            if (Volatile.Read(ref _state) == Waiting && Interlocked.Exchange(ref _state, Done) == Waiting)
            {
                _timer.Dispose();
            }
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _state, Done);
            _timer.Dispose();
        }

        private void Check()
        {
            if (!_listener.SlotsScarce || Interlocked.CompareExchange(ref _state, Done, Waiting) != Waiting)
            {
                return;
            }

            // The timer is disposed with the connection, which this ends.
            try
            {
                _read.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The connection ended meanwhile.
            }
        }
    }

    /// <summary>
    /// Hands a TCP or TLS message to the sink, waiting while it is full (by count or bytes): the connection isn't read
    /// meanwhile. A message still waiting when the server stops is dropped (counted).
    /// </summary>
    private async ValueTask WriteAsync(LogEvent e, long size, CancellationToken stopping)
    {
        try
        {
            await _budget.TakeAsync(size, stopping);
        }
        catch (OperationCanceledException)
        {
            metrics.SyslogDropped("shutdown", 1);
            throw;
        }

        try
        {
            await _sink.Writer.WriteAsync((e, size), stopping);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            _budget.Release(size);
            metrics.SyslogDropped("shutdown", 1);
            throw;
        }
    }

    /// <summary>The event for one message, or null when it is below the listener's minimum level.</summary>
    private LogEvent? ToEvent(Listener listener, ReadOnlySpan<byte> message, EndPoint? remote)
    {
        var e = SyslogParser.Parse(message, time.GetUtcNow(), listener.Options.Format, Host(remote), listener.TimeZone);
        if (listener.MinimumRank is { } minimum && LogLevels.Rank(e.Level) is { } rank && rank < minimum)
        {
            return null;
        }

        if (listener.Properties.Count == 0)
        {
            return e;
        }

        var attributes = new Dictionary<string, JsonElement>(e.Attributes, StringComparer.Ordinal);
        foreach (var (name, value) in listener.Properties)
        {
            attributes[name] = value;
        }

        return e with { Attributes = attributes };
    }

    /// <summary>The sender's address, for messages that name no host.</summary>
    private static string? Host(EndPoint? remote) => remote is IPEndPoint ip
        ? (ip.Address.IsIPv4MappedToIPv6 ? ip.Address.MapToIPv4() : ip.Address).ToString()
        : null;

    /// <summary>Queues received events in batches until the sink is completed (stop) or aborted (stop timed out).</summary>
    private async Task PumpAsync()
    {
        var reader = _sink.Reader;
        var limit = Math.Min(MaxBatch, queue.Capacity);
        List<LogEvent> batch = [];
        try
        {
            while (await reader.WaitToReadAsync(_abort.Token))
            {
                batch = new List<LogEvent>(Math.Min(limit, reader.Count));
                long size = 0;
                while (batch.Count < limit && reader.TryRead(out var item))
                {
                    batch.Add(item.Event);
                    size += item.Size;
                }

                // The batch's room is freed once it is queued for storage (or dropped): while it waits for the ingest
                // queue, it still counts, so the budget bounds everything held.
                try
                {
                    await StoreAsync(batch);
                }
                finally
                {
                    _budget.Release(size);
                }

                batch = [];
            }
        }
        catch (OperationCanceledException)
        {
        }

        var dropped = batch.Count;
        while (reader.TryRead(out _))
        {
            dropped++;
        }

        if (dropped > 0)
        {
            metrics.SyslogDropped("shutdown", dropped);
        }
    }

    private async Task StoreAsync(List<LogEvent> batch)
    {
        IReadOnlyList<LogEvent> events;
        try
        {
            events = (await redaction.GetAsync(null, _abort.Token)).Apply(batch);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Stored unredacted would be worse than not stored.
            LogStoreFailed(ex, batch.Count);
            metrics.SyslogDropped("error", batch.Count);
            return;
        }

        var retryAfter = ingestOptions.Value.RetryAfter > TimeSpan.FromMilliseconds(50) ? ingestOptions.Value.RetryAfter : TimeSpan.FromMilliseconds(50);
        while (true)
        {
            switch (queue.TryEnqueue(events, out var committed))
            {
                case EnqueueResult.Accepted:
                    // A failed commit is logged and counted by the batch writer.
                    _ = committed.ContinueWith(
                        static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return;
                case EnqueueResult.Full:
                    await Task.Delay(retryAfter, time, _abort.Token);
                    break;
                default:
                    metrics.SyslogDropped("shutdown", events.Count);
                    return;
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Syslog listening on {Protocol} {EndPoint} ({Setting})")]
    private partial void LogListening(string protocol, IPEndPoint endPoint, string setting);

    [LoggerMessage(LogLevel.Warning, "Syslog listener {Setting} has {MaxConnections} connections open (MaxConnections); closing new ones")]
    private partial void LogRefused(string setting, int maxConnections);

    [LoggerMessage(LogLevel.Warning, "Syslog listener {Setting}: receiving failed ({Error})")]
    private partial void LogReceiveFailed(string setting, SocketError error);

    [LoggerMessage(LogLevel.Debug, "Syslog listener {Setting}: connection from {Remote} closed ({Error}: {Reason})")]
    private partial void LogConnectionClosed(string setting, string? remote, string error, string reason);

    [LoggerMessage(LogLevel.Warning, "Syslog listener {Setting}: a message could not be handled")]
    private partial void LogMessageFailed(Exception exception, string setting);

    [LoggerMessage(LogLevel.Error, "Storing {Count} syslog messages failed (redaction rules could not be read); they were dropped")]
    private partial void LogStoreFailed(Exception exception, int count);
}
