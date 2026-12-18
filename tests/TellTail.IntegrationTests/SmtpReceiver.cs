using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TellTail.IntegrationTests;

/// <summary>
/// A minimal plain-text SMTP server on a free loopback port that records the messages it accepts. Replies 250 to
/// DATA unless replies are queued with <see cref="RespondToData"/> (one per message, in order).
/// </summary>
public sealed class SmtpReceiver : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _dataReplies = new();
    private readonly Task _accepting;
    private int _connections;
    private int _unanswered;
    private int _cut;

    public SmtpReceiver()
    {
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public ConcurrentQueue<Message> Messages { get; } = new();

    /// <summary>Advertise AUTH and refuse every sign-in (535), as with a wrong or expired password.</summary>
    public bool RejectSignIn { get; set; }

    /// <summary>Connections accepted so far.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Settings for <c>Alerts:Email:*</c> pointing at this server.</summary>
    public Dictionary<string, string> Settings() => new()
    {
        ["Alerts:Email:Host"] = "127.0.0.1",
        ["Alerts:Email:Port"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Alerts:Email:Security"] = "None",
        ["Alerts:Email:From"] = "TellTail <alerts@telltail.test>",
        ["Alerts:Email:RetryDelay"] = "00:00:00.010",
    };

    /// <summary>Queues replies to DATA (e.g. <c>451 try later</c>).</summary>
    public void RespondToData(params string[] replies)
    {
        foreach (var reply in replies)
        {
            _dataReplies.Enqueue(reply);
        }
    }

    /// <summary>The next <paramref name="count"/> messages are taken (recorded) but never answered, as by a server that is too slow to.</summary>
    public void LeaveUnanswered(int count) => _unanswered = count;

    /// <summary>The next <paramref name="count"/> messages are cut off after their first line: the connection is dropped, nothing is taken.</summary>
    public void CutOff(int count) => _cut = count;

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 localhost test SMTP");
        string? from = null;
        var to = new List<string>();
        try
        {
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                var command = line.Split(' ', 2)[0].ToUpperInvariant();
                switch (command)
                {
                    case "EHLO" or "HELO":
                        if (RejectSignIn)
                        {
                            await writer.WriteLineAsync("250-localhost");
                            await writer.WriteLineAsync("250 AUTH PLAIN LOGIN");
                        }
                        else
                        {
                            await writer.WriteLineAsync("250 localhost");
                        }

                        break;
                    case "AUTH":
                        await writer.WriteLineAsync("535 5.7.8 Authentication credentials invalid");
                        break;
                    case "MAIL":
                        from = line[(line.IndexOf(':') + 1)..].Trim().Trim('<', '>');
                        to.Clear();
                        await writer.WriteLineAsync("250 OK");
                        break;
                    case "RCPT":
                        to.Add(line[(line.IndexOf(':') + 1)..].Trim().Trim('<', '>'));
                        await writer.WriteLineAsync("250 OK");
                        break;
                    case "DATA":
                        await writer.WriteLineAsync("354 End data with <CR><LF>.<CR><LF>");
                        if (Interlocked.Decrement(ref _cut) >= 0)
                        {
                            await reader.ReadLineAsync(_stop.Token);
                            client.Client.LingerState = new LingerOption(true, 0);
                            return;
                        }

                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync(_stop.Token) is { } dataLine && dataLine != ".")
                        {
                            data.Append(dataLine.StartsWith("..", StringComparison.Ordinal) ? dataLine[1..] : dataLine).Append("\r\n");
                        }

                        if (Interlocked.Decrement(ref _unanswered) >= 0)
                        {
                            Messages.Enqueue(new Message(from ?? "", [.. to], data.ToString()));
                            break;
                        }

                        var reply = _dataReplies.TryDequeue(out var queued) ? queued : "250 OK queued";
                        if (reply.StartsWith('2'))
                        {
                            Messages.Enqueue(new Message(from ?? "", [.. to], data.ToString()));
                        }

                        await writer.WriteLineAsync(reply);
                        break;
                    case "QUIT":
                        await writer.WriteLineAsync("221 Bye");
                        return;
                    default:
                        await writer.WriteLineAsync("250 OK");
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        _stop.Dispose();
    }

    /// <param name="Data">The raw message (headers and MIME body).</param>
    public sealed record Message(string From, string[] To, string Data)
    {
        public MimeKit.MimeMessage Parse() => MimeKit.MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(Data)));
    }
}
