using System.Runtime.InteropServices;
using System.Text.Json;
using TellTail.Core.Events;

namespace TellTail.Server;

/// <summary>
/// The memory budget of network messages (syslog, GELF) received but not yet queued for storage
/// (<see cref="SyslogOptions.MaxBufferedBytes"/>, <see cref="GelfOptions.MaxBufferedBytes"/>). A message is always let
/// in while nothing else is held, so one larger than the budget still gets through.
/// </summary>
public sealed class ListenerByteBudget(long limit)
{
    /// <summary>The event object and its fixed-size parts (ids, times, level, dictionaries).</summary>
    internal const int EventBytes = 512;

    /// <summary>A property's dictionary entry and, for an attribute, its <see cref="JsonDocument"/> (object and metadata).</summary>
    internal const int PropertyBytes = 256;

    /// <summary>An array item's metadata.</summary>
    internal const int ArrayItemBytes = 16;

    /// <summary>A nested object property's metadata (its name and its value).</summary>
    internal const int ObjectPropertyBytes = 32;

    /// <summary>The longest sender address (an IPv6 address), the host when the message names none.</summary>
    internal const int MaxAddressLength = 45;

    private long _used;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Bytes held now.</summary>
    public long Used => Interlocked.Read(ref _used);

    /// <summary>
    /// An upper bound on the memory a parsed message holds until it is stored: the event, its text (UTF-16), and per
    /// property its entry, name (UTF-16) and value (a <see cref="JsonDocument"/> with its UTF-8 JSON and metadata, per
    /// array item and object property inside it).
    /// </summary>
    /// <remarks>
    /// Checked against the memory parsed syslog events retain (<see cref="GC.GetTotalMemory"/> after a full collection,
    /// .NET 10 x64), per event: a 100-byte RFC 5424 message with 2 SD params retains 1.75 KB (estimate 2.5 KB); a
    /// 93-byte RFC 3164 one 1.1 KB (1.8 KB); a 64 KB plain message 131 KB (131 KB); a 64 KB one with 7342 empty SD
    /// params, capped at 256, 64 KB (72 KB; 1.65 MB before the cap); 256 SD params of 240 characters 125 KB (133 KB), or
    /// 432 KB (440 KB) when every character is escaped in JSON (<c>&lt;</c>); 256 values of one param 7 KB (8.5 KB); 256
    /// params with 64-character names 125 KB (133 KB); 32000 <c>é</c> 65 KB (65 KB).
    /// </remarks>
    public static long Estimate(LogEvent e)
    {
        var size = EventBytes + Text(e.Message) + Text(e.Service) + Text(e.Exception)
            + (ReferenceEquals(e.MessageTemplate, e.Message) ? 0 : Text(e.MessageTemplate));
        foreach (var (name, value) in e.Attributes)
        {
            size += PropertyBytes + Text(name) + JsonMarshal.GetRawUtf8Value(value).Length + Nested(value);
        }

        foreach (var (name, value) in e.Resource)
        {
            size += PropertyBytes + Text(name) + Text(value);
        }

        return size;
    }

    /// <summary>The bytes a text takes in memory (UTF-16).</summary>
    internal static long Text(string? text) => 2L * (text?.Length ?? 0);

    /// <summary>The metadata of the items and properties inside an array or object, at any depth.</summary>
    private static long Nested(JsonElement value)
    {
        long size = 0;
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    size += ArrayItemBytes + Nested(item);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    size += ObjectPropertyBytes + Nested(property.Value);
                }

                break;
        }

        return size;
    }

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
