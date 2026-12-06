using System.Runtime.InteropServices;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Ingest.Syslog;

namespace TellTail.Server;

/// <summary>
/// The memory budget of syslog messages received but not yet queued for storage (<see cref="SyslogOptions.MaxBufferedBytes"/>).
/// A message is always let in while nothing else is held, so one larger than the budget still gets through.
/// </summary>
public sealed class SyslogByteBudget(long limit)
{
    private long _used;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Bytes held now.</summary>
    public long Used => Interlocked.Read(ref _used);

    /// <summary>The event object and its fixed-size parts (ids, times, level, dictionaries).</summary>
    private const int EventBytes = 512;

    /// <summary>A property's dictionary entry and, for an attribute, its <see cref="JsonDocument"/> (object and metadata).</summary>
    private const int PropertyBytes = 256;

    /// <summary>An array value's metadata per item.</summary>
    private const int ArrayItemBytes = 16;

    /// <summary>The longest sender address (an IPv6 address), the host when the message names none.</summary>
    private const int MaxAddressLength = 45;

    /// <summary>
    /// An upper bound on the memory a parsed message holds until it is stored: the event, its text (UTF-16), and per
    /// property its entry, name (UTF-16) and value (a <see cref="JsonDocument"/> with its UTF-8 JSON and metadata).
    /// </summary>
    /// <remarks>
    /// Checked against the memory parsed events retain (<see cref="GC.GetTotalMemory"/> after a full collection, .NET 10
    /// x64), per event: a 100-byte RFC 5424 message with 2 SD params retains 1.75 KB (estimate 2.5 KB); a 93-byte RFC
    /// 3164 one 1.1 KB (1.8 KB); a 64 KB plain message 131 KB (131 KB); a 64 KB one with 7342 empty SD params, capped at
    /// 256, 64 KB (72 KB; 1.65 MB before the cap); 256 SD params of 240 characters 125 KB (133 KB), or 432 KB (440 KB)
    /// when every character is escaped in JSON (<c>&lt;</c>); 256 values of one param 7 KB (8.5 KB); 256 params with
    /// 64-character names 125 KB (133 KB); 32000 <c>é</c> 65 KB (65 KB).
    /// </remarks>
    public static long Estimate(LogEvent e)
    {
        var size = EventBytes + Text(e.Message) + Text(e.Service)
            + (ReferenceEquals(e.MessageTemplate, e.Message) ? 0 : Text(e.MessageTemplate));
        foreach (var (name, value) in e.Attributes)
        {
            size += PropertyBytes + Text(name) + JsonMarshal.GetRawUtf8Value(value).Length
                + (value.ValueKind == JsonValueKind.Array ? (long)ArrayItemBytes * value.GetArrayLength() : 0);
        }

        foreach (var (name, value) in e.Resource)
        {
            size += PropertyBytes + Text(name) + Text(value);
        }

        return size;
    }

    /// <summary>
    /// The most <see cref="Estimate"/> gives for a message of <paramref name="messageBytes"/> bytes on the wire,
    /// given the parser's limits, with the listener's <paramref name="properties"/>.
    /// </summary>
    public static long MaxEstimate(int messageBytes, IReadOnlyDictionary<string, string> properties)
    {
        // The parser's properties: structured data (names of SD-ID.PARAM-NAME), facility, severity, msgid and
        // sd.truncated; each value's JSON beyond its text (quotes, commas, a short constant) within 32 bytes.
        const int ParserProperties = SyslogParser.MaxStructuredData + 4;
        const long PerProperty = PropertyBytes + (2 * ((2 * SyslogParser.MaxStructuredDataName) + 1)) + 32 + ArrayItemBytes;

        // The message, service and resource values are disjoint parts of the text, at most a character per byte (2
        // bytes each); the JSON values (msgid, SD values) too, at most 6 bytes per character (\uXXXX escapes). The
        // host may instead be the sender's address.
        var size = EventBytes + (8L * messageBytes) + (ParserProperties * PerProperty)
            + (2 * PropertyBytes) + Text(SyslogParser.HostResource) + Text(SyslogParser.ProcessIdResource) + (2 * MaxAddressLength);
        foreach (var (name, value) in properties)
        {
            size += PropertyBytes + Text(name) + (6L * value.Length) + 2;
        }

        return size;
    }

    private static long Text(string? text) => 2L * (text?.Length ?? 0);

    /// <summary>Takes <paramref name="size"/> bytes if they fit; false (nothing taken) if not.</summary>
    public bool TryTake(long size)
    {
        var used = Interlocked.Add(ref _used, size);
        if (used <= limit || used == size)
        {
            return true;
        }

        Interlocked.Add(ref _used, -size);
        return false;
    }

    /// <summary>Takes <paramref name="size"/> bytes, waiting until they fit.</summary>
    public async ValueTask TakeAsync(long size, CancellationToken cancellationToken)
    {
        while (true)
        {
            // Read before trying, so a release between the two isn't missed.
            var released = Volatile.Read(ref _released);
            if (TryTake(size))
            {
                return;
            }

            await released.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Gives back bytes taken, waking whoever waits.</summary>
    public void Release(long size)
    {
        if (size == 0)
        {
            return;
        }

        Interlocked.Add(ref _used, -size);
        Interlocked.Exchange(ref _released, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }
}
