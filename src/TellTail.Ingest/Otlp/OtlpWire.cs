using System.Buffers;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace TellTail.Ingest.Otlp;

/// <summary>
/// Reads a protobuf request on its bytes, by its message's descriptors, before it is parsed
/// (<see cref="OtlpPayload.ParseProtobuf{T}"/>): counts its records (<see cref="OtlpRecords"/>) and refuses bytes that
/// don't read as a message. It allocates nothing.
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
/// messages and groups nested deeper than parsing takes. Strings, bytes, packed numbers and unknown fields' contents are
/// skipped unread, for parsing to check; a packed field with a negative length is empty to parsing, so skipped here too.
/// </para>
/// </remarks>
internal sealed class OtlpWire
{
    // Google.Protobuf's recursion limit (parsing's default). A nested message is read at depths below it; an unknown group
    // being dropped is checked one level deeper (one fewer nested group than parsing took when it kept unknown fields).
    private const int RecursionLimit = 100;

    private readonly Node _root;

    /// <summary>A walk of <paramref name="request"/>, counting the messages in <paramref name="records"/> fields.</summary>
    internal OtlpWire(MessageDescriptor request, IReadOnlyCollection<FieldDescriptor> records)
    {
        _root = Node.For(request, records, []);
    }

    /// <summary>The walk of an OTLP request type, counting its records (none for a type without a cap here).</summary>
    public static OtlpWire For<T>()
        where T : IMessage<T>, new() => Cache<T>.Wire;

    /// <summary>The records in a protobuf request, counting no further than one past <paramref name="stopAbove"/>.</summary>
    /// <exception cref="InvalidEventException">The bytes don't read as the message (before the count passed
    /// <paramref name="stopAbove"/>).</exception>
    public long Count(ReadOnlySequence<byte> protobuf, long stopAbove = long.MaxValue)
    {
        var reader = new SequenceReader<byte>(protobuf);
        long count = 0;
        if (!Walk(ref reader, protobuf.Length, _root, 0, ref count, stopAbove) && count <= stopAbove)
        {
            throw new InvalidEventException(
                $"Malformed OTLP protobuf payload: no valid field at byte {reader.Consumed} (a bad tag, wire type, length or nesting).");
        }

        return count;
    }

    // Returns false on malformed bytes, and once past stopAbove.
    private static bool Walk(ref SequenceReader<byte> reader, long end, Node node, int depth, ref long count, long stopAbove)
    {
        while (reader.Consumed < end)
        {
            if (!TryReadTag(ref reader, end, out var field, out var wireType))
            {
                return false;
            }

            if (wireType == WireFormat.WireType.LengthDelimited && node.IsPacked(field))
            {
                // Parsing reads packed values to the field's length, and takes a field with none, or a negative one, as empty.
                if (!TryReadVarint(ref reader, end, out var packed) || !TryAdvance(ref reader, end, Math.Max(0, (int)(uint)packed)))
                {
                    return false;
                }

                continue;
            }

            if (wireType != WireFormat.WireType.LengthDelimited || node.Message(field) is not { } message)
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

            if (node.IsRecords(field) && ++count > stopAbove)
            {
                return false;
            }

            if (!Walk(ref reader, reader.Consumed + length, message, depth + 1, ref count, stopAbove))
            {
                return false;
            }
        }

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

    /// <summary>A message type: which of its fields hold messages, which of those are records, and which are packable.</summary>
    private sealed class Node
    {
        private Node?[] _messages = [];
        private bool[] _records = [];
        private bool[] _packed = [];

        public Node? Message(int field) => (uint)field < (uint)_messages.Length ? _messages[field] : null;

        // Only for a field Message() found.
        public bool IsRecords(int field) => _records[field];

        // A repeated number, enum or bool: parsing takes its values packed (length-delimited) as well as one by one.
        public bool IsPacked(int field) => (uint)field < (uint)_packed.Length && _packed[field];

        // One node per message type, so types that nest themselves (AnyValue) end.
        public static Node For(MessageDescriptor message, IReadOnlyCollection<FieldDescriptor> records, Dictionary<MessageDescriptor, Node> nodes)
        {
            if (nodes.TryGetValue(message, out var node))
            {
                return node;
            }

            node = new Node();
            nodes[message] = node;
            var fields = message.Fields.InFieldNumberOrder();
            var size = fields.Count == 0 ? 0 : fields[fields.Count - 1].FieldNumber + 1;
            node._messages = new Node?[size];
            node._records = new bool[size];
            node._packed = new bool[size];
            foreach (var field in fields)
            {
                node._packed[field.FieldNumber] = field.IsRepeated
                    && field.FieldType is not (FieldType.Message or FieldType.Group or FieldType.String or FieldType.Bytes);

                // Map entries are left to parsing, which skips their other fields as it always has (OTLP has no maps).
                if (field.FieldType == FieldType.Message && !field.IsMap)
                {
                    node._messages[field.FieldNumber] = For(field.MessageType, records, nodes);
                    node._records[field.FieldNumber] = records.Contains(field);
                }
            }

            return node;
        }
    }

    private static class Cache<T>
        where T : IMessage<T>, new()
    {
        public static readonly OtlpWire Wire = OtlpRecords.For<T>()?.Wire ?? new OtlpWire(new T().Descriptor, []);
    }
}
