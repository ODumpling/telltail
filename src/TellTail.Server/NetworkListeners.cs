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
using TellTail.Ingest;

namespace TellTail.Server;

/// <summary>
/// The configured UDP, TCP and TLS listeners of one network ingest format (syslog: <see cref="SyslogListeners"/>, GELF:
/// <see cref="GelfListeners"/>). The format turns a datagram or a frame (split by its <see cref="INetworkFrameReader"/>)
/// into an event; here it is filtered by the listener's minimum level, given its properties, and handed to the
/// <see cref="IngestQueue"/> in batches with the global parsing pipeline, ingest filters and default redaction rules applied, like HTTP
/// ingest. There is no API key on the wire.
/// </summary>
/// <remarks>
/// Back-pressure: while the ingest queue is full, batches wait and are retried; once <see cref="SinkCapacity"/> messages
/// or the format's <c>MaxBufferedBytes</c> (estimated) wait, TCP and TLS connections stop being read and UDP datagrams
/// are dropped (counted). A TCP or TLS frame takes its room before it is parsed (the most it can take, until it is), so
/// what is held outside the budget is each connection's frame buffer and the one datagram each UDP listener parses at a
/// time. Messages still waiting when the server stops are dropped (counted). Message contents are never logged.
/// </remarks>
public abstract partial class NetworkListeners<TOptions> : IHostedService, IDisposable
    where TOptions : ListenerOptions
{
    /// <summary>Messages parsed but not yet queued for storage, across the format's listeners.</summary>
    public const int SinkCapacity = 10_000;

    private const int MaxBatch = 1_000;
    private const int MaxDatagram = 64 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ErrorBackOff = TimeSpan.FromSeconds(1);

    private readonly string _format;
    private readonly string _formatInText;
    private readonly IReadOnlyList<TOptions> _configured;
    private readonly IOptions<IngestOptions> _ingestOptions;
    private readonly IngestQueue _queue;
    private readonly IngestRedaction _redaction;
    private readonly IngestFilters _filters;
    private readonly ParsingPipelines _pipelines;
    private readonly IHostEnvironment _environment;
    private readonly ILogger _logger;

    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly Channel<(LogEvent Event, long Size)> _sink = Channel.CreateBounded<(LogEvent, long)>(
        new BoundedChannelOptions(SinkCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly ListenerByteBudget _budget;

    private readonly List<Listener> _listeners = [];
    private readonly ConcurrentDictionary<Task, byte> _tasks = new();
    private Task _pump = Task.CompletedTask;
    private int _disposed;

    /// <param name="format">The format's name at the start of log messages (<c>Syslog</c>, <c>GELF</c>).</param>
    /// <param name="formatInText">The format's name inside log messages (<c>syslog</c>, <c>GELF</c>).</param>
    private protected NetworkListeners(
        string format,
        string formatInText,
        IReadOnlyList<TOptions> listeners,
        long maxBufferedBytes,
        ListenerMetrics metrics,
        IOptions<IngestOptions> ingestOptions,
        IngestQueue queue,
        IngestRedaction redaction,
        IngestFilters filters,
        ParsingPipelines pipelines,
        IHostEnvironment environment,
        TimeProvider time,
        ILogger logger)
    {
        _format = format;
        _formatInText = formatInText;
        _configured = listeners;
        _budget = new ListenerByteBudget(maxBufferedBytes);
        Metrics = metrics;
        _ingestOptions = ingestOptions;
        _queue = queue;
        _redaction = redaction;
        _filters = filters;
        _pipelines = pipelines;
        _environment = environment;
        Time = time;
        _logger = logger;
    }

    /// <summary>The bound endpoints, in configuration order (with the port taken when 0 was configured).</summary>
    public IReadOnlyList<IPEndPoint> EndPoints => [.. _listeners.Select(l => l.EndPoint)];

    protected TimeProvider Time { get; }

    internal ListenerMetrics Metrics { get; }

    /// <summary>A listener's state of the format's own (e.g. the time zone of its timestamps); disposed with it if it can be.</summary>
    protected virtual object? CreateState(TOptions options, string setting) => null;

    /// <summary>The event of one UDP datagram (<paramref name="datagram"/> is valid only during the call), or null for none.</summary>
    protected abstract LogEvent? OnDatagram(Listener listener, ReadOnlyMemory<byte> datagram, EndPoint remote);

    /// <summary>The frame reader of a TCP or TLS connection.</summary>
    protected abstract INetworkFrameReader CreateFrameReader(Listener listener, Stream stream);

    /// <summary>The event of one frame of a TCP or TLS connection, or null for none.</summary>
    protected abstract LogEvent? OnFrame(Listener listener, NetworkFrame frame, EndPoint? remote);

    /// <summary>
    /// The most <see cref="ListenerByteBudget.Estimate"/> gives for the event of a frame of <paramref name="messageBytes"/>
    /// bytes, with the listener's properties.
    /// </summary>
    protected abstract long MaxEstimate(Listener listener, int messageBytes);

    /// <summary>The sender's address (IPv4 when mapped to IPv6), for messages that name no host.</summary>
    protected static IPAddress? Address(EndPoint? remote) => remote is IPEndPoint ip
        ? ip.Address.IsIPv4MappedToIPv6 ? ip.Address.MapToIPv4() : ip.Address
        : null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (var i = 0; i < _configured.Count; i++)
            {
                _listeners.Add(Open(i, _configured[i]));
            }
        }
        catch
        {
            Close();
            foreach (var listener in _listeners)
            {
                listener.DisposeResources();
            }

            throw;
        }

        foreach (var listener in _listeners)
        {
            Track(listener.Options.Protocol == ListenerProtocol.Udp
                ? Task.Run(() => ReceiveAsync(listener), CancellationToken.None)
                : Task.Run(() => AcceptAsync(listener), CancellationToken.None));
            LogListening(_format, listener.Name, listener.EndPoint, listener.Setting);
        }

        if (_listeners.Count > 0)
        {
            _pump = Task.Run(PumpAsync, CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops accepting (closes the ports and connections), then queues what was received. Safe to call again, at the same
    /// time, or after <see cref="Dispose"/>: a host can be stopped twice at once (its owner's shutdown and the app's own).
    /// </summary>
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
            listener.DisposeResources();
        }

        // The token sources aren't disposed (they hold no timer): a stop may still be cancelling them.
        GC.SuppressFinalize(this);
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

    /// <summary>One bound port.</summary>
    protected sealed class Listener
    {
        internal int Connections;
        internal long RefusedLoggedAt = long.MinValue;
        internal long FailedLoggedAt = long.MinValue;

        internal Listener(
            string setting, TOptions options, Socket socket, ServerCertificate? certificate, int? minimumRank,
            List<(string Name, JsonElement Value)> properties, object? state)
        {
            Setting = setting;
            Options = options;
            Socket = socket;
            EndPoint = (IPEndPoint)socket.LocalEndPoint!;
            Certificate = certificate;
            MinimumRank = minimumRank;
            Properties = properties;
            State = state;
            FirstMessageTimeout = options.FirstMessageTimeout < options.IdleTimeout ? options.FirstMessageTimeout : options.IdleTimeout;
            Name = options.Protocol.ToString().ToLowerInvariant();
        }

        public TOptions Options { get; }

        /// <summary>The format's own state (<see cref="CreateState"/>).</summary>
        public object? State { get; }

        /// <summary><c>udp</c>, <c>tcp</c> or <c>tls</c>.</summary>
        public string Name { get; }

        /// <summary>The listener's configuration key, for messages.</summary>
        public string Setting { get; }

        internal Socket Socket { get; }

        internal IPEndPoint EndPoint { get; }

        internal ServerCertificate? Certificate { get; }

        /// <summary>
        /// No complete message this long after a connection opens (TLS: its handshake) closes it while
        /// <see cref="SlotsScarce"/>; checked again each period while not.
        /// </summary>
        internal TimeSpan FirstMessageTimeout { get; }

        /// <summary>More than half of <see cref="ListenerOptions.MaxConnections"/> are open.</summary>
        internal bool SlotsScarce => 2L * Volatile.Read(ref Connections) > Options.MaxConnections;

        internal int? MinimumRank { get; }

        internal List<(string Name, JsonElement Value)> Properties { get; }

        internal void DisposeResources()
        {
            Certificate?.Dispose();
            (State as IDisposable)?.Dispose();
        }
    }

    /// <summary>A TLS listener's certificate with its chain (sent to clients), and the certificates to dispose.</summary>
    internal sealed class ServerCertificate(SslStreamCertificateContext context, X509Certificate2Collection certificates) : IDisposable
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

    private Listener Open(int index, TOptions listener)
    {
        var setting = listener.Setting(index);
        var certificate = listener.Protocol == ListenerProtocol.Tls ? LoadCertificate(listener.Certificate, setting) : null;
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
        return new Listener(setting, listener, socket, certificate, minimumRank, properties, CreateState(listener, setting));
    }

    /// <summary>Binds <paramref name="address"/>, or with none every IPv6 and IPv4 address (IPv4 only where IPv6 is off).</summary>
    private static Socket Bind(ListenerProtocol protocol, IPAddress? address, int port)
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

    private static Socket Bind(ListenerProtocol protocol, IPAddress address, int port, bool dualMode)
    {
        var udp = protocol == ListenerProtocol.Udp;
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
    /// matching <see cref="ListenerCertificateOptions.KeyPath"/> (PEM); of several, see <see cref="LeafFirst"/>.
    /// </summary>
    private ServerCertificate LoadCertificate(ListenerCertificateOptions options, string setting)
    {
        var path = Path.GetFullPath(options.Path!.Trim(), _environment.ContentRootPath);
        var certificates = new X509Certificate2Collection();
        X509Certificate2? leaf = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(options.KeyPath))
            {
                certificates.ImportFromPemFile(path);
                leaf = PemLeaf(certificates, File.ReadAllText(Path.GetFullPath(options.KeyPath.Trim(), _environment.ContentRootPath)), options.Password, setting);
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
                // An earlier ICMP error, or a datagram larger than any message: nothing to read.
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

            try
            {
                if (OnDatagram(listener, buffer.AsMemory(0, received.ReceivedBytes), received.RemoteEndPoint) is { } parsed
                    && Admit(listener, parsed) is { } e)
                {
                    // Parsed first, so the estimate is of the event (one datagram at a time is held outside the budget).
                    var size = ListenerByteBudget.Estimate(e);
                    if (!_budget.TryTake(size))
                    {
                        Metrics.Dropped("queue_full", 1);
                    }
                    else if (!_sink.Writer.TryWrite((e, size)))
                    {
                        _budget.Release(size);
                        Metrics.Dropped(stopping.IsCancellationRequested ? "shutdown" : "queue_full", 1);
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessageFailed(ex, _format, listener.Setting);
                Metrics.Dropped("error", 1);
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
                Metrics.Refused(listener.Name);
                if (Due(ref listener.RefusedLoggedAt))
                {
                    LogRefused(_format, listener.Setting, listener.Options.MaxConnections);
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
            LogReceiveFailed(_format, listener.Setting, error);
        }

        try
        {
            await Task.Delay(ErrorBackOff, Time, stopping);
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
        var now = Time.GetTimestamp();
        var last = Interlocked.Read(ref loggedAt);
        return (last == long.MinValue || Time.GetElapsedTime(last, now) >= WarningInterval)
            && Interlocked.CompareExchange(ref loggedAt, now, last) == last;
    }

    private async Task ServeAsync(Listener listener, Socket client)
    {
        Metrics.Connection(listener.Name, 1);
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

            using var reader = CreateFrameReader(listener, (Stream?)tls ?? network);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            using var deadline = new FirstMessageDeadline(listener, idle, Time);
            while (true)
            {
                idle.CancelAfter(listener.Options.IdleTimeout);
                if (await reader.ReadAsync(idle.Token) is not { } frame)
                {
                    break;
                }

                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                deadline.Met();
                await HandleFrameAsync(listener, frame, remote, stopping);
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested)
        {
            // Stopping: the connection is closed.
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or AuthenticationException or ObjectDisposedException)
        {
            LogConnectionClosed(_format, listener.Setting, remote?.ToString(), ex.GetType().Name, ex.Message);
        }
        catch (Exception ex)
        {
            LogMessageFailed(ex, _format, listener.Setting);
        }
        finally
        {
            client.Dispose();
            Interlocked.Decrement(ref listener.Connections);
            Metrics.Connection(listener.Name, -1);
        }
    }

    /// <summary>
    /// The <see cref="ListenerOptions.FirstMessageTimeout"/> of a TCP or TLS connection (from its handshake for TLS).
    /// Every timeout until the connection completes a message, a timer checks whether the listener's slots are scarce
    /// (more than half of <see cref="ListenerOptions.MaxConnections"/> open); if so, the connection is closed (its read
    /// cancelled), so silent connections can't hold every slot. With slots to spare, it is checked again a timeout
    /// later: quiet senders that connect early and send later are kept until IdleTimeout.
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
    /// Parses a TCP or TLS frame and hands its event to the sink, waiting while the sink is full (by bytes or count):
    /// the connection isn't read meanwhile. Room for the most the frame can take once parsed
    /// (<see cref="MaxEstimate"/>) is taken first, so the parsed event never waits outside the budget; once parsed, the
    /// event keeps its <see cref="ListenerByteBudget.Estimate"/> and the rest is given back. A message still waiting
    /// when the server stops is dropped (counted).
    /// </summary>
    private async ValueTask HandleFrameAsync(Listener listener, NetworkFrame frame, EndPoint? remote, CancellationToken stopping)
    {
        var reserved = MaxEstimate(listener, frame.Data.Length);
        try
        {
            await _budget.TakeAsync(reserved, stopping);
        }
        catch (OperationCanceledException)
        {
            Metrics.Received(listener.Name, frame.Truncated);
            Metrics.Dropped("shutdown", 1);
            throw;
        }

        LogEvent? e;
        long size;
        try
        {
            e = OnFrame(listener, frame, remote) is { } parsed ? Admit(listener, parsed) : null;
            size = e is null ? 0 : ListenerByteBudget.Estimate(e);
        }
        catch
        {
            _budget.Release(reserved);
            throw;
        }

        _budget.Adjust(reserved, size);
        if (e is null)
        {
            return;
        }

        try
        {
            await _sink.Writer.WriteAsync((e, size), stopping);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            _budget.Release(size);
            Metrics.Dropped("shutdown", 1);
            throw;
        }
    }

    /// <summary>The event with the listener's properties, or null when it is below the listener's minimum level.</summary>
    private static LogEvent? Admit(Listener listener, LogEvent e)
    {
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

    /// <summary>Queues received events in batches until the sink is completed (stop) or aborted (stop timed out).</summary>
    private async Task PumpAsync()
    {
        var reader = _sink.Reader;
        var limit = Math.Min(MaxBatch, _queue.Capacity);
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
            Metrics.Dropped("shutdown", dropped);
        }
    }

    private async Task StoreAsync(List<LogEvent> batch)
    {
        IReadOnlyList<LogEvent> events = batch;
        try
        {
            // The global parsing pipeline and ingest filters, then the default redaction rules (as for HTTP ingest without a key).
            events = await _filters.ApplyAsync(await _pipelines.ApplyAsync(batch, null, _abort.Token), null, _abort.Token);
            if (events.Count < batch.Count)
            {
                Metrics.Dropped("filtered", batch.Count - events.Count);
            }

            if (events.Count == 0)
            {
                return;
            }

            events = (await _redaction.GetAsync(null, _abort.Token)).Apply(events);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Stored unredacted would be worse than not stored.
            // (Those the filters dropped are counted already.)
            LogStoreFailed(ex, events.Count, _formatInText);
            Metrics.Dropped("error", events.Count);
            return;
        }

        var retryAfter = _ingestOptions.Value.RetryAfter > TimeSpan.FromMilliseconds(50) ? _ingestOptions.Value.RetryAfter : TimeSpan.FromMilliseconds(50);
        while (true)
        {
            switch (_queue.TryEnqueue(events, out var committed))
            {
                case EnqueueResult.Accepted:
                    // A failed commit is logged and counted by the batch writer.
                    _ = committed.ContinueWith(
                        static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return;
                case EnqueueResult.Full or EnqueueResult.Throttled:
                    await Task.Delay(retryAfter, Time, _abort.Token);
                    break;
                case EnqueueResult.OverLimit:
                    // Waiting would fill the listener's buffers for as long as the limit is reached.
                    Metrics.Dropped("storage_limit", events.Count);
                    return;
                default:
                    Metrics.Dropped("shutdown", events.Count);
                    return;
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "{Format} listening on {Protocol} {EndPoint} ({Setting})")]
    private partial void LogListening(string format, string protocol, IPEndPoint endPoint, string setting);

    [LoggerMessage(LogLevel.Warning, "{Format} listener {Setting} has {MaxConnections} connections open (MaxConnections); closing new ones")]
    private partial void LogRefused(string format, string setting, int maxConnections);

    [LoggerMessage(LogLevel.Warning, "{Format} listener {Setting}: receiving failed ({Error})")]
    private partial void LogReceiveFailed(string format, string setting, SocketError error);

    [LoggerMessage(LogLevel.Debug, "{Format} listener {Setting}: connection from {Remote} closed ({Error}: {Reason})")]
    private partial void LogConnectionClosed(string format, string setting, string? remote, string error, string reason);

    [LoggerMessage(LogLevel.Warning, "{Format} listener {Setting}: a message could not be handled")]
    private partial void LogMessageFailed(Exception exception, string format, string setting);

    [LoggerMessage(LogLevel.Error, "Storing {Count} {Format} messages failed (parsing pipelines, ingest filters or redaction rules could not be read); they were dropped")]
    private partial void LogStoreFailed(Exception exception, int count, string format);
}
