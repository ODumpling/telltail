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

    /// <summary>
    /// A <see cref="JsonDocument"/> metadata row: one per value (an array or object, or a primitive), one per property
    /// name, and one per end of an array or object.
    /// </summary>
    internal const int RowBytes = 12;

    /// <summary>The longest sender address (an IPv6 address), the host when the message names none.</summary>
    internal const int MaxAddressLength = 45;

    /// <summary>The longest level an event of these formats has (<see cref="LogLevels.Information"/>).</summary>
    internal const int MaxLevelLength = 11;

    private long _used;
    private int _waiters;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Bytes held now.</summary>
    public long Used => Interlocked.Read(ref _used);

    /// <summary>
    /// An upper bound on the memory a parsed message holds until it is stored: the event, its texts (UTF-16), and per
    /// property its entry, name (UTF-16) and value (a <see cref="JsonDocument"/>: its UTF-8 JSON, and a
    /// <see cref="RowBytes"/> row per value, property name and end of an array or object inside it).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Checked against the memory parsed events retain (<see cref="GC.GetTotalMemory"/> after a full collection, with
    /// the array pool warmed, .NET 10 x64), per event. The JSON part is exact: <see cref="JsonElement.Clone"/> allocates
    /// <see cref="Json"/> and about 130 bytes (the document and its two arrays), which <see cref="PropertyBytes"/> covers.
    /// </para>
    /// <para>
    /// Syslog: a 100-byte RFC 5424 message with 2 SD params retains 1.7 KB (estimate 2.6 KB); a 93-byte RFC 3164 one
    /// 1.1 KB (1.8 KB); a 64 KB plain message 132 KB (133 KB); a 64 KB one of empty SD params, capped at 256, 64 KB
    /// (75 KB; 1.65 MB before the cap); 256 SD params of 240 characters 125 KB (137 KB), or 432 KB (444 KB) when every
    /// character is escaped in JSON (<c>&lt;</c>); 256 values of one param 8.6 KB (9.5 KB); 256 params with
    /// 64-character names 123 KB (135 KB); 32000 <c>é</c> 65 KB (66 KB).
    /// </para>
    /// <para>
    /// GELF, 1 MiB messages (a field that is an array of the given items, unless said): <c>[[],[],…]</c> 9.44 MB
    /// (estimate 9.44 MB; 6.6 MB when counted per item rather than per row); <c>[{},{},…]</c> 9.44 MB (9.44 MB);
    /// <c>[[[]],…]</c> 11.12 MB (11.12 MB); arrays nested 14 deep 13.20 MB (13.20 MB); <c>[0,0,…]</c> 7.34 MB
    /// (7.34 MB); an object of 67000 small properties (800 KB) 2.90 MB (2.90 MB); 256 fields of 4 KB text 1.08 MB
    /// (1.09 MB); a 1 MB message text 2.10 MB (2.10 MB); a 1 MB level 0.8 KB (1.2 KB).
    /// </para>
    /// </remarks>
    public static long Estimate(LogEvent e)
    {
        var size = EventBytes + Text(e.Level) + Text(e.Message) + Text(e.Service) + Text(e.Exception) + Text(e.Environment)
            + Text(e.TraceId) + Text(e.SpanId) + (ReferenceEquals(e.MessageTemplate, e.Message) ? 0 : Text(e.MessageTemplate));
        foreach (var (name, value) in e.Attributes)
        {
            size += PropertyBytes + Text(name) + Json(value);
        }

        foreach (var (name, value) in e.Resource)
        {
            size += PropertyBytes + Text(name) + Text(value);
        }

        return size;
    }

    /// <summary>The bytes a text takes in memory (UTF-16).</summary>
    internal static long Text(string? text) => 2L * (text?.Length ?? 0);

    /// <summary>The bytes of a JSON value's <see cref="JsonDocument"/> beyond the object: its UTF-8 JSON and its rows.</summary>
    internal static long Json(JsonElement value) => JsonMarshal.GetRawUtf8Value(value).Length + (RowBytes * Rows(value));

    /// <summary>The <see cref="JsonDocument"/> rows of a value: its own, its end's, and those of what is inside it.</summary>
    internal static long Rows(JsonElement value)
    {
        long rows = 1;
        switch (value.ValueKind)
        {
            case JsonValueKind.Array:
                rows++;
                foreach (var item in value.EnumerateArray())
                {
                    rows += Rows(item);
                }

                break;
            case JsonValueKind.Object:
                rows++;
                foreach (var property in value.EnumerateObject())
                {
                    rows += 1 + Rows(property.Value);
                }

                break;
        }

        return rows;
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
        if (TryTake(size))
        {
            return;
        }

        // Counted before trying again, so a release after the try sees the waiter (and one before it made room).
        Interlocked.Increment(ref _waiters);
        try
        {
            while (true)
            {
                var released = Volatile.Read(ref _released);
                if (TryTake(size))
                {
                    return;
                }

                await released.Task.WaitAsync(cancellationToken);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _waiters);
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
        if (Volatile.Read(ref _waiters) > 0)
        {
            Interlocked.Exchange(ref _released, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    /// <summary>
    /// Changes what a message holds from <paramref name="taken"/> to <paramref name="size"/> bytes: gives back the
    /// difference, or takes it without waiting.
    /// </summary>
    public void Adjust(long taken, long size)
    {
        if (size < taken)
        {
            Release(taken - size);
        }
        else if (size > taken)
        {
            Interlocked.Add(ref _used, size - taken);
        }
    }
}
