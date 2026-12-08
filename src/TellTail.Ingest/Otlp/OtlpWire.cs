using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace TellTail.Ingest.Otlp;

/// <summary>
/// Reads a protobuf request on its bytes, by its message's descriptors, before it is parsed
/// (<see cref="OtlpPayload.ParseProtobuf{T}"/>): counts its records (<see cref="OtlpRecords"/>), works out what parsing
/// it would take in memory (<see cref="OtlpParseCost"/>), and refuses bytes that don't read as a message. It allocates
/// nothing.
/// </summary>
/// <remarks>
/// <para>
/// Parsing drops unknown fields as it reads them, and skips a field of wire type 6 or 7 (there are none) as if it were
/// empty, where keeping unknown fields failed on one. This walk fails on one anywhere in the message, as parsing used to,
/// so such a byte can't hide the records after it from the count either.
/// </para>
/// <para>
/// Everything else it refuses, parsing refuses too: a tag, length or varint that doesn't read; field number 0; a length
/// past the end of what holds it; a group not closed by its own end-group tag, or an end-group tag without its start;
/// messages and groups nested deeper than parsing takes; packed values that don't fill their field (fixed-size ones) or
/// end in it (varints, of at most 10 bytes each). Strings, bytes and unknown fields' contents are skipped unread, for
/// parsing to check; a packed field with a negative length is empty to parsing, so skipped here too.
/// </para>
/// <para>
/// Which limit a request is refused for: one with more records than the cap is refused for that, at the first record past
/// it (bytes before it that don't read are malformed instead); then bytes that don't read anywhere; then the cost. So a
/// request past its budget is read through to its end, without working out the cost any further.
/// </para>
/// </remarks>
internal sealed class OtlpWire
{
    // Google.Protobuf's recursion limit (parsing's default). A nested message is read at depths below it; an unknown group
    // being dropped is checked one level deeper (one fewer nested group than parsing took when it kept unknown fields).
    private const int RecursionLimit = 100;

    /// <summary>A walk of <paramref name="request"/>, counting the messages in <paramref name="records"/> fields.</summary>
    internal OtlpWire(MessageDescriptor request, IReadOnlyCollection<FieldDescriptor> records)
    {
        Root = Node.For(request, records, []);
    }

    /// <summary>The request's message type.</summary>
    internal Node Root { get; }

    /// <summary>The walk of an OTLP request type, counting its records (none for a type without a cap here).</summary>
    public static OtlpWire For<T>()
        where T : IMessage<T>, new() => Cache<T>.Wire;

    /// <summary>The records in a protobuf request, counting no further than one past <paramref name="stopAbove"/>.</summary>
    /// <exception cref="InvalidEventException">The bytes don't read as the message (before the count passed
    /// <paramref name="stopAbove"/>).</exception>
    public long Count(ReadOnlySequence<byte> protobuf, long stopAbove = long.MaxValue) => Read(protobuf, stopAbove, long.MaxValue).Records;

    /// <summary>
    /// The records in a protobuf request, counting no further than one past <paramref name="stopAbove"/>, and whether
    /// parsing it would take more than <paramref name="budget"/> (<see cref="OtlpParseCost"/>).
    /// </summary>
    /// <remarks>
    /// The cost is worked out only when the request could pass the budget: when it is large enough, or sends a message
    /// field that isn't repeated twice in one message. Otherwise the bytes are only read through, as without a budget.
    /// </remarks>
    /// <exception cref="InvalidEventException">The bytes don't read as the message (before the count passed
    /// <paramref name="stopAbove"/>).</exception>
    public (long Records, bool OverBudget) Read(ReadOnlySequence<byte> protobuf, long stopAbove, long budget)
    {
        if (budget == long.MaxValue || Root.Size + (protobuf.Length * OtlpParseCost.MaxPerByte) <= budget)
        {
            var scan = new State { StopAbove = stopAbove, Budget = budget, FindMerges = budget < long.MaxValue };
            var reader = new SequenceReader<byte>(protobuf);
            var read = Scan(ref reader, protobuf.Length, Root, 0, ref scan);
            if (!scan.Merged)
            {
                return (Checked(read, scan, reader.Consumed), false);
            }
        }

        var walk = new State { StopAbove = stopAbove, Budget = budget, Cost = Root.Size };
        var costed = new SequenceReader<byte>(protobuf);
        var walked = Walk(ref costed, protobuf.Length, Root, 0, 0, ref walk);
        if (walk.Cost <= budget)
        {
            return (Checked(walked, walk, costed.Consumed), false);
        }

        // Past the budget: read on through for the record cap and bytes that don't read, which come first.
        var rest = new State { StopAbove = stopAbove, Budget = budget };
        var rescan = new SequenceReader<byte>(protobuf);
        var records = Checked(Scan(ref rescan, protobuf.Length, Root, 0, ref rest), rest, rescan.Consumed);
        return (records, records <= stopAbove);
    }

    /// <summary>What parsing a protobuf request would take (<see cref="OtlpParseCost"/>), worked out whatever its size.</summary>
    /// <exception cref="InvalidEventException">The bytes don't read as the message.</exception>
    internal long Cost(ReadOnlySequence<byte> protobuf)
    {
        var walk = new State { StopAbove = long.MaxValue, Budget = long.MaxValue, Cost = Root.Size };
        var reader = new SequenceReader<byte>(protobuf);
        Checked(Walk(ref reader, protobuf.Length, Root, 0, 0, ref walk), walk, reader.Consumed);
        return walk.Cost;
    }

    // The records counted; throws when the walk stopped on malformed bytes rather than at the cap.
    private static long Checked(bool read, State walk, long consumed)
    {
        if (!read && walk.Count <= walk.StopAbove)
        {
            throw new InvalidEventException(
                $"Malformed OTLP protobuf payload: no valid field at byte {consumed} (a bad tag, wire type, length or nesting).");
        }

        return walk.Count;
    }

    // Counts records and checks the bytes, without the cost. Returns false on malformed bytes, once past the record cap,
    // and (when looking for them) at a message field that isn't repeated sent twice in one message.
    private static bool Scan(ref SequenceReader<byte> reader, long end, Node node, int depth, ref State walk)
    {
        ulong sent = 0; // the message fields that aren't repeated, by number, sent so far
        while (reader.Consumed < end)
        {
            if (!TryReadTag(ref reader, end, out var field, out var wireType))
            {
                return false;
            }

            var info = node.Field(field);
            if (wireType == WireFormat.WireType.LengthDelimited && info is { Packable: true })
            {
                if (!TryReadPacked(ref reader, end, info, out _))
                {
                    return false;
                }

                continue;
            }

            if (wireType != WireFormat.WireType.LengthDelimited || info?.Message is not { } message)
            {
                // Not a message field, or one with another wire type (an unknown field to parsing).
                if (!Skip(ref reader, end, field, wireType, depth))
                {
                    return false;
                }

                continue;
            }

            if (!TryReadLength(ref reader, end, out var length) || end - reader.Consumed < length || depth >= RecursionLimit)
            {
                return false;
            }

            if (info.Records && ++walk.Count > walk.StopAbove)
            {
                return false;
            }

            if (walk.FindMerges && !info.Repeated)
            {
                var bit = field < 64 ? 1UL << field : 0; // none so large in OTLP: taken as sent twice, to be costed
                if (bit == 0 || (sent & bit) != 0)
                {
                    walk.Merged = true;
                    return false;
                }

                sent |= bit;
            }

            if (!Scan(ref reader, reader.Consumed + length, message, depth + 1, ref walk))
            {
                return false;
            }
        }

        return true;
    }

    // Counts records, checks the bytes and works out the cost. Returns false on malformed bytes, once past the record
    // cap, and once past the budget. `prior`: what the earlier occurrences of this message cost when it is merged into
    // them (it is a message field that isn't repeated, sent again, or is in one), else 0.
    private static bool Walk(ref SequenceReader<byte> reader, long end, Node node, int depth, long prior, ref State walk)
    {
        // Where each repeated field's list, and each message field that isn't repeated, stands in this message so far.
        Span<OtlpParseCost.FieldState> fields = node.States > 0 ? stackalloc OtlpParseCost.FieldState[node.States] : default;
        while (reader.Consumed < end)
        {
            if (!TryReadTag(ref reader, end, out var field, out var wireType))
            {
                return false;
            }

            var info = node.Field(field);
            if (wireType == WireFormat.WireType.LengthDelimited && info is { Packable: true })
            {
                // Fixed-size values are added at once; varints one by one.
                if (!TryReadPacked(ref reader, end, info, out var values)
                    || (values > 0 && !walk.Add(fields[info.State].Add(values, info.ElementSize, bulk: info.FixedSize > 0))))
                {
                    return false;
                }

                continue;
            }

            if (info is null || wireType != info.WireType)
            {
                // A field this version doesn't know, or one sent with another wire type: an unknown field to parsing.
                if (!Skip(ref reader, end, field, wireType, depth))
                {
                    return false;
                }

                continue;
            }

            if (info.Message is { } message)
            {
                if (!TryReadLength(ref reader, end, out var length) || end - reader.Consumed < length || depth >= RecursionLimit)
                {
                    return false;
                }

                if (info.Records && ++walk.Count > walk.StopAbove)
                {
                    return false;
                }

                ref var state = ref fields[info.State];
                if (info.Repeated)
                {
                    if (!walk.Add(message.Size + state.Add(1, info.ElementSize, bulk: false))
                        || !Walk(ref reader, reader.Consumed + length, message, depth + 1, 0, ref walk))
                    {
                        return false;
                    }

                    continue;
                }

                // Sent again, it is merged into the earlier occurrences (in a oneof, copied first): they count again. In a
                // message merged into earlier ones, its first occurrence here is merged into its value there, which is
                // part of them: they count again (prior), and the message is read as merged into that.
                var merge = state.Count++ > 0 ? state.Capacity : prior;
                var (start, merges) = (walk.Cost, walk.Merges);
                walk.Merges += merge;
                if (!walk.Add(merge + message.Size) || !Walk(ref reader, reader.Consumed + length, message, depth + 1, merge, ref walk))
                {
                    return false;
                }

                // What its value holds now: what it was merged into, and what this occurrence added. A copy replaces what
                // it copies, so merges (here and in it) count once each, not again in every later one: K occurrences
                // count K squared, not 2 to the K.
                state.Capacity = merge + (walk.Cost - start) - (walk.Merges - merges);
                continue;
            }

            long cost;
            if (wireType == WireFormat.WireType.LengthDelimited)
            {
                // A string or bytes.
                if (!TryReadLength(ref reader, end, out var length) || !TryAdvance(ref reader, end, length))
                {
                    return false;
                }

                cost = info.Kind == FieldType.String ? OtlpParseCost.String(length) : OtlpParseCost.Bytes(length);
            }
            else if (!Skip(ref reader, end, field, wireType, depth))
            {
                return false;
            }
            else
            {
                cost = info.Boxed ? OtlpParseCost.Box : 0;
            }

            if (info.Repeated)
            {
                cost += fields[info.State].Add(1, info.ElementSize, bulk: false);
            }

            if (cost != 0 && !walk.Add(cost))
            {
                return false;
            }
        }

        return true;
    }

    // A packed field's values, read as parsing reads them, to the field's length: a field with none, or a negative one,
    // is empty; fixed-size values must fill it, and each varint must end within it, in at most 10 bytes.
    private static bool TryReadPacked(ref SequenceReader<byte> reader, long end, FieldInfo info, out long values)
    {
        values = 0;
        if (!TryReadVarint(ref reader, end, out var packed))
        {
            return false;
        }

        var length = Math.Max(0, (int)(uint)packed);
        if (end - reader.Consumed < length)
        {
            return false;
        }

        if (info.FixedSize > 0)
        {
            values = length / info.FixedSize;
            reader.Advance(length);
            return length % info.FixedSize == 0;
        }

        var run = 0;
        var read = true;
        if (reader.UnreadSpan.Length >= length)
        {
            read = Varints(reader.UnreadSpan[..length], ref run, ref values);
        }
        else
        {
            foreach (var segment in reader.UnreadSequence.Slice(0, length))
            {
                read = read && Varints(segment.Span, ref run, ref values);
            }
        }

        reader.Advance(length);
        return read && run == 0;
    }

    // Packed varints: one ends at each byte without its high bit, after at most 9 with it (`run`: those at the end of the
    // bytes before). False at a varint longer than 10 bytes. Read 64 bytes at a time, then 16, as a mask of their high
    // bits (bit i: byte i); fewer than 16 (most short fields) byte by byte. None branches on a byte's high bit (values of
    // one byte and two mixed at random would mispredict one per value).
    private static bool Varints(ReadOnlySpan<byte> bytes, ref int run, ref long values)
    {
        ref var first = ref MemoryMarshal.GetReference(bytes);
        var offset = 0;
        for (; bytes.Length - offset >= 64; offset += 64)
        {
            ulong mask = 0;
            for (var i = 0; i < 4; i++)
            {
                mask |= (ulong)Vector128.LoadUnsafe(ref first, (nuint)(offset + (16 * i))).ExtractMostSignificantBits() << (16 * i);
            }

            if (!Block(mask, 64, ref run, ref values))
            {
                return false;
            }
        }

        for (; bytes.Length - offset >= 16; offset += 16)
        {
            if (!Block(Vector128.LoadUnsafe(ref first, (nuint)offset).ExtractMostSignificantBits(), 16, ref run, ref values))
            {
                return false;
            }
        }

        foreach (var b in bytes[offset..])
        {
            var high = b >> 7;
            values += high ^ 1;
            run = (run + 1) & -high;
            if (run >= 10)
            {
                return false;
            }
        }

        return true;
    }

    // `n` bytes (16 or 64) by the mask of their high bits.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Block(ulong mask, int n, ref int run, ref long values)
    {
        values += n - BitOperations.PopCount(mask);

        // The run the bytes before ended with goes on into these.
        var leading = BitOperations.TrailingZeroCount(~mask);
        if (leading >= n)
        {
            run += n;
            return run < 10;
        }

        // Bit i of `within`: bytes i to i + 9 all have it.
        var within = mask;
        for (var i = 1; i < 10; i++)
        {
            within &= mask >> i;
        }

        if (run + leading >= 10 || within != 0)
        {
            return false;
        }

        run = BitOperations.LeadingZeroCount(~(mask << (64 - n)));
        return true;
    }

    // Skips a field as parsing drops an unknown one, but fails on wire types 6 and 7, as parsing used to.
    private static bool Skip(ref SequenceReader<byte> reader, long end, int field, WireFormat.WireType wireType, int depth)
    {
        switch (wireType)
        {
            case WireFormat.WireType.Varint:
                return TryReadVarint(ref reader, end, out _);
            case WireFormat.WireType.Fixed64:
                return TryAdvance(ref reader, end, 8);
            case WireFormat.WireType.Fixed32:
                return TryAdvance(ref reader, end, 4);
            case WireFormat.WireType.LengthDelimited:
                return TryReadLength(ref reader, end, out var length) && TryAdvance(ref reader, end, length);
            case WireFormat.WireType.StartGroup:
                if (++depth >= RecursionLimit)
                {
                    return false;
                }

                while (TryReadTag(ref reader, end, out var inner, out var innerType))
                {
                    if (innerType == WireFormat.WireType.EndGroup)
                    {
                        return inner == field;
                    }

                    if (!Skip(ref reader, end, inner, innerType, depth))
                    {
                        return false;
                    }
                }

                return false;
            default:
                return false; // an end-group tag without its start, or wire type 6 or 7
        }
    }

    // Tags are 32-bit varints (longer ones are cut to 32 bits, as parsing does); field 0 is invalid.
    private static bool TryReadTag(ref SequenceReader<byte> reader, long end, out int field, out WireFormat.WireType wireType)
    {
        field = 0;
        wireType = default;
        if (!TryReadVarint(ref reader, end, out var value))
        {
            return false;
        }

        var tag = (uint)value;
        field = WireFormat.GetTagFieldNumber(tag);
        wireType = WireFormat.GetTagWireType(tag);
        return field != 0;
    }

    // Lengths are 32-bit varints; a negative one is invalid.
    private static bool TryReadLength(ref SequenceReader<byte> reader, long end, out int length)
    {
        length = 0;
        if (!TryReadVarint(ref reader, end, out var value))
        {
            return false;
        }

        length = (int)(uint)value;
        return length >= 0;
    }

    private static bool TryReadVarint(ref SequenceReader<byte> reader, long end, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (reader.Consumed >= end || !reader.TryRead(out var b))
            {
                return false;
            }

            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return true;
            }
        }

        return false; // more than 10 bytes
    }

    private static bool TryAdvance(ref SequenceReader<byte> reader, long end, long count)
    {
        if (end - reader.Consumed < count)
        {
            return false;
        }

        reader.Advance(count);
        return true;
    }

    private struct State
    {
        public long Count;
        public long StopAbove;
        public long Cost;
        public long Budget;

        // What merges added to the cost (message fields that aren't repeated, sent again, and the fields merged in them).
        public long Merges;

        // Scanning, without the cost: whether to look for a message field that isn't repeated sent twice, and whether one was.
        public bool FindMerges;
        public bool Merged;

        // False once past the budget.
        public bool Add(long cost)
        {
            Cost += cost;
            return Cost <= Budget;
        }
    }

    /// <summary>
    /// A message type: its fields (by number) as parsing reads them, which hold the records, and what an instance of it
    /// takes in memory.
    /// </summary>
    internal sealed class Node
    {
        private FieldInfo?[] _fields = [];
        private FieldInfo[] _named = [];

        /// <summary>What one instance takes in memory once parsed, its empty repeated fields included (<see cref="OtlpParseCost"/>).</summary>
        public long Size { get; private set; }

        /// <summary>Its fields that are repeated, or messages: where each stands is kept while an instance is read (<see cref="FieldInfo.State"/>).</summary>
        public int States { get; private set; }

        /// <summary>Its fields, by number.</summary>
        public IEnumerable<FieldInfo> Fields => _named;

        public FieldInfo? Field(int field) => (uint)field < (uint)_fields.Length ? _fields[field] : null;

        /// <summary>The field an OTLP/JSON property names, by its JSON or proto name, as the JSON parser takes it; null if none.</summary>
        public FieldInfo? Field(ref Utf8JsonReader reader)
        {
            if (!reader.ValueIsEscaped && !reader.HasValueSequence)
            {
                var name = reader.ValueSpan;
                foreach (var field in _named)
                {
                    if (name.SequenceEqual(field.JsonName) || (field.Name is { } proto && name.SequenceEqual(proto)))
                    {
                        return field;
                    }
                }

                return null;
            }

            foreach (var field in _named)
            {
                if (reader.ValueTextEquals(field.JsonName) || (field.Name is { } proto && reader.ValueTextEquals(proto)))
                {
                    return field;
                }
            }

            return null;
        }

        // One node per message type, so types that nest themselves (AnyValue) end.
        public static Node For(MessageDescriptor message, IReadOnlyCollection<FieldDescriptor> records, Dictionary<MessageDescriptor, Node> nodes)
        {
            if (nodes.TryGetValue(message, out var node))
            {
                return node;
            }

            node = new Node { Size = OtlpParseCost.Message(message) };
            nodes[message] = node;
            var fields = message.Fields.InFieldNumberOrder();
            node._fields = new FieldInfo?[fields.Count == 0 ? 0 : fields[fields.Count - 1].FieldNumber + 1];
            foreach (var field in fields)
            {
                // Map entries are left to parsing, which skips their other fields as it always has (OTLP has no maps).
                if (field.IsMap)
                {
                    continue;
                }

                var info = new FieldInfo(field, records.Contains(field));
                node._fields[field.FieldNumber] = info;
                if (info.Repeated || field.FieldType == FieldType.Message)
                {
                    info.State = node.States++;
                }

                if (field.FieldType == FieldType.Message)
                {
                    info.Message = For(field.MessageType, records, nodes);
                }
            }

            node._named = [.. node._fields.OfType<FieldInfo>()];
            return node;
        }
    }

    /// <summary>A field of a message type, as parsing reads it and stores it.</summary>
    internal sealed class FieldInfo(FieldDescriptor field, bool records)
    {
        // OTLP/JSON sends these as hex, where proto3 JSON sends bytes as base64.
        private static readonly string[] HexIdFields = ["trace_id", "span_id", "parent_span_id", "profile_id"];

        public int Number { get; } = field.FieldNumber;

        /// <summary>Where it stands in an instance being read, among its message's <see cref="Node.States"/>; -1 if it isn't kept.</summary>
        public int State { get; set; } = -1;

        public FieldType Kind { get; } = field.FieldType;

        public bool Repeated { get; } = field.IsRepeated;

        /// <summary>Whether it holds the records counted (<see cref="OtlpRecords"/>).</summary>
        public bool Records { get; } = records;

        /// <summary>An id OTLP/JSON sends as hex: a trace, span or profile id.</summary>
        public bool HexId { get; } = field.FieldType == FieldType.Bytes && !field.IsRepeated && HexIdFields.Contains(field.Name);

        /// <summary>A repeated number, enum or bool: parsing takes its values packed (length-delimited) as well as one by one.</summary>
        public bool Packable { get; } = field.IsRepeated && field.FieldType is not (FieldType.Message or FieldType.Group or FieldType.String or FieldType.Bytes);

        /// <summary>Bytes a packed value takes on the wire when fixed (fixed32, float, ...), else 0 (varints).</summary>
        public int FixedSize { get; } = OtlpParseCost.FixedSize(field.FieldType);

        /// <summary>Bytes one value takes in a repeated field's array.</summary>
        public int ElementSize { get; } = OtlpParseCost.ElementSize(field.FieldType);

        /// <summary>A number or bool in a oneof: parsing stores it boxed, an object of its own each time it is read.</summary>
        public bool Boxed { get; } = field.RealContainingOneof is not null
            && field.FieldType is not (FieldType.Message or FieldType.Group or FieldType.String or FieldType.Bytes);

        /// <summary>The wire type parsing reads it with (one by one, for a repeated scalar).</summary>
        public WireFormat.WireType WireType { get; } = OtlpParseCost.WireType(field.FieldType);

        /// <summary>The message type it holds; null for anything else.</summary>
        public Node? Message { get; set; }

        public byte[] JsonName { get; } = Encoding.UTF8.GetBytes(field.JsonName);

        /// <summary>Its proto name, which OTLP/JSON takes too; null when it is its JSON name.</summary>
        public byte[]? Name { get; } = field.Name == field.JsonName ? null : Encoding.UTF8.GetBytes(field.Name);
    }

    private static class Cache<T>
        where T : IMessage<T>, new()
    {
        public static readonly OtlpWire Wire = OtlpRecords.For<T>()?.Wire ?? new OtlpWire(new T().Descriptor, []);
    }
}
