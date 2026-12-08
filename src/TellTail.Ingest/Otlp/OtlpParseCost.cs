using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace TellTail.Ingest.Otlp;

/// <summary>
/// What a parsed OTLP request holds in memory, worked out on its bytes before it is parsed
/// (<see cref="OtlpPayload.Parse{T}"/>), so a request that would take far more than its size is refused first
/// (<see cref="TooLargeToParseException"/>).
/// </summary>
/// <remarks>
/// <para>
/// Each message counts the object parsing builds for it (its fields, and the list each of its repeated fields has, by its
/// descriptor); each string, byte string and number or bool in a oneof the object it is stored in; and each repeated
/// field the array its list holds its values in, grown as parsing grows it (<see cref="FieldState"/>). That is what the
/// parsed request holds, as Google.Protobuf builds messages, to within a few percent; fields it drops (unknown ones)
/// count nothing. Parsing allocates at most twice it: besides, only the arrays the lists outgrow. A nested message costs
/// 2 bytes on the wire and 40 to 200 once parsed, so many tiny nested values make a small request large.
/// </para>
/// <para>
/// A message field that isn't repeated, sent again in the same message, is merged into what the field holds: its lists
/// grow on from where they were, and in a oneof the message is first copied into a new one, so sending it K times takes
/// time and memory growing as K squared. Each occurrence after the first counts what the earlier ones did, again: more
/// than merging takes, so such a request is refused long before it costs much. So does the first occurrence of each
/// such field in an occurrence that is merged, at any depth: it is merged into (or, in a oneof, copies) the field's value
/// in the earlier ones, which is part of what they cost.
/// </para>
/// <para>
/// OTLP/JSON counts the message the same way, plus <see cref="JsonToken"/> for each property name and value it reads:
/// the JSON parser builds a token, and often a string, for each, short-lived but up to 3 times the rest. A message field
/// set twice in OTLP/JSON takes the last value (a oneof's is refused), and a repeated field's values sent under both
/// its names go in one list. A property its message doesn't have is left out of what is parsed (parsing would skip it),
/// so it and its value count nothing.
/// </para>
/// </remarks>
public static class OtlpParseCost
{
    /// <summary>The least a request may take parsed, however small: 64 MiB.</summary>
    public const long MinBudget = 64L * 1024 * 1024;

    /// <summary>
    /// Most a byte of a request may cost: no field of an OTLP message costs more for the fewest bytes it can be sent in
    /// (checked against the messages' descriptors by the tests). So a request of at most its budget over this many bytes
    /// can't pass it, and isn't costed, unless it sends a non-repeated message field twice in one message (above).
    /// </summary>
    internal const int MaxPerByte = 256;

    /// <summary>A boxed number or bool.</summary>
    internal const int Box = 24;

    /// <summary>
    /// Each OTLP/JSON property name or value: about two thirds of what the JSON parser allocates for one (a token, its
    /// text, and a number's value: about 74 bytes for a number in an array).
    /// </summary>
    internal const int JsonToken = 48;

    /// <summary>
    /// The characters of an OTLP/JSON token's text <see cref="JsonToken"/> allows for: a number at its longest
    /// (<c>-1.7976931348623157E+308</c>).
    /// </summary>
    internal const int JsonTokenText = 24;

    private const int ObjectHeader = 16;
    private const int ArrayHeader = 24;

    // RepeatedField<T>: its array and count.
    private const int RepeatedFieldSize = 32;

    // A ByteString: its memory over the array.
    private const int ByteStringSize = 32;

    /// <summary>
    /// Most a request of <paramref name="bodyBytes"/> (decompressed) may take parsed: <paramref name="maxExpansion"/> times
    /// its size, at least <see cref="MinBudget"/>; no limit when <paramref name="maxExpansion"/> is 0 or less.
    /// </summary>
    public static long Budget(long bodyBytes, int maxExpansion) =>
        maxExpansion <= 0 ? long.MaxValue : Math.Max(MinBudget, maxExpansion * Math.Max(0, bodyBytes));

    /// <summary>A message's object, with the (empty) list of each repeated field.</summary>
    internal static long Message(MessageDescriptor message)
    {
        long references = 1; // unknown fields
        long longs = 0, ints = 0, bools = 0, lists = 0, optional = 0;
        foreach (var field in message.Fields.InDeclarationOrder())
        {
            if (field.RealContainingOneof is not null)
            {
                continue;
            }

            if (field.IsRepeated)
            {
                references++;
                lists++;
                continue;
            }

            if (field.HasPresence && field.FieldType is not (FieldType.Message or FieldType.Group))
            {
                optional++; // a proto3 optional scalar: a bit in a has-bits int
            }

            switch (ElementSize(field.FieldType))
            {
                case 8 when field.FieldType is FieldType.Message or FieldType.Group or FieldType.String or FieldType.Bytes:
                    references++;
                    break;
                case 8:
                    longs++;
                    break;
                case 4:
                    ints++;
                    break;
                default:
                    bools++;
                    break;
            }
        }

        var oneofs = message.Oneofs.Count(o => !o.IsSynthetic);
        references += oneofs; // the value, as an object
        ints += oneofs + ((optional + 31) / 32); // which field is set; the has-bits
        var fields = (8 * (references + longs)) + (4 * ints) + bools;
        return Math.Max(24, Align(ObjectHeader + fields)) + (lists * RepeatedFieldSize);
    }

    /// <summary>A string parsed from <paramref name="utf8Bytes"/> bytes of UTF-8 (at most one character a byte); none when empty.</summary>
    internal static long String(long utf8Bytes) => utf8Bytes <= 0 ? 0 : Align(22 + (2 * utf8Bytes));

    /// <summary>
    /// The text of an OTLP/JSON token of <paramref name="length"/> bytes past what <see cref="JsonToken"/> allows: the JSON
    /// parser reads it into a string, a character a byte (and a buffer as large again, short-lived), so a long number takes
    /// twice its length however little it holds. (A string field's value is that string: <see cref="String"/> counts it.)
    /// </summary>
    internal static long JsonText(long length) => 2 * Math.Max(0, length - JsonTokenText);

    /// <summary>
    /// A byte string of <paramref name="length"/> bytes read from protobuf: its object and array, even when empty. (From
    /// OTLP/JSON an empty one is the shared empty byte string, which costs nothing.)
    /// </summary>
    internal static long Bytes(long length) => ByteStringSize + Align(ArrayHeader + Math.Max(0, length));

    /// <summary>The array of a repeated field's list, holding up to <paramref name="capacity"/> values.</summary>
    internal static long Array(long capacity, int elementSize) => Align(ArrayHeader + (capacity * elementSize));

    internal static int ElementSize(FieldType type) => type switch
    {
        FieldType.Bool => 1,
        FieldType.Int32 or FieldType.UInt32 or FieldType.SInt32 or FieldType.Fixed32 or FieldType.SFixed32 or FieldType.Float or FieldType.Enum => 4,
        _ => 8, // 64-bit numbers, doubles and references
    };

    internal static int FixedSize(FieldType type) => type switch
    {
        FieldType.Fixed32 or FieldType.SFixed32 or FieldType.Float => 4,
        FieldType.Fixed64 or FieldType.SFixed64 or FieldType.Double => 8,
        _ => 0,
    };

    internal static WireFormat.WireType WireType(FieldType type) => type switch
    {
        FieldType.Message or FieldType.String or FieldType.Bytes => WireFormat.WireType.LengthDelimited,
        FieldType.Group => WireFormat.WireType.StartGroup,
        _ when FixedSize(type) == 4 => WireFormat.WireType.Fixed32,
        _ when FixedSize(type) == 8 => WireFormat.WireType.Fixed64,
        _ => WireFormat.WireType.Varint,
    };

    private static long Align(long size) => (size + 7) & ~7L;

    /// <summary>
    /// A field of one message as it is read: a repeated field's list (the values it holds, and the array they are in), or
    /// a message field that isn't repeated (the times it was sent, and what those occurrences cost).
    /// </summary>
    internal struct FieldState
    {
        /// <summary>The list's values; the times the message field was sent.</summary>
        public long Count;

        /// <summary>The values the list's array holds; what the message field's occurrences cost, merges aside.</summary>
        public long Capacity;

        /// <summary>
        /// How much more the list holds once <paramref name="added"/> more values are added, as Google.Protobuf grows it:
        /// one at a time, into an array of 8 that doubles when full; packed fixed-size values (<paramref name="bulk"/>)
        /// at once, into an array at least twice the one before, or as large as they need. The arrays it grows through
        /// are left to the collector, so parsing allocates at most as much again.
        /// </summary>
        public long Add(long added, int elementSize, bool bulk)
        {
            var need = Count + added;
            Count = need;
            if (need <= Capacity)
            {
                return 0;
            }

            var from = Capacity;
            var to = from == 0 ? 8 : from;
            if (bulk)
            {
                to = Math.Max(2 * from, Math.Max(to, need));
            }
            else
            {
                while (to < need)
                {
                    to *= 2;
                }
            }

            Capacity = to;
            return Array(to, elementSize) - (from == 0 ? 0 : Array(from, elementSize));
        }
    }
}
