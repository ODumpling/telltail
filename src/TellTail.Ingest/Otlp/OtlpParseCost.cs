using System.Numerics;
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
/// field the array its list holds its values in (room for 8, doubling as it fills). That is what the parsed request
/// holds, as Google.Protobuf builds messages, to within a few percent; fields it drops (unknown ones) count nothing.
/// Parsing allocates at most twice it: besides, only the arrays the lists outgrow. A nested message costs 2 bytes on the
/// wire and 40 to 200 once parsed, so many tiny nested values make a small request large.
/// </para>
/// <para>
/// OTLP/JSON counts the message the same way, plus <see cref="JsonToken"/> for each property name and value it reads:
/// the JSON parser builds a token, and often a string, for each, short-lived but up to 3 times the rest.
/// </para>
/// </remarks>
public static class OtlpParseCost
{
    /// <summary>The least a request may take parsed, however small: 64 MiB.</summary>
    public const long MinBudget = 64L * 1024 * 1024;

    /// <summary>A boxed number or bool.</summary>
    internal const int Box = 24;

    /// <summary>Each OTLP/JSON property name or value: about a quarter of what the JSON parser allocates for one.</summary>
    internal const int JsonToken = 32;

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

    /// <summary>A byte string of <paramref name="length"/> bytes; none when empty.</summary>
    internal static long Bytes(long length) => length <= 0 ? 0 : ByteStringSize + Align(ArrayHeader + length);

    /// <summary>
    /// How much more a repeated field's list holds as <paramref name="added"/> more values are added to the
    /// <paramref name="count"/> it has: its array, of 8 values and doubling as it fills. (Packed fixed-size values may be
    /// added at once, into an array just large enough, so this is at most twice that.) The arrays it grows through are
    /// left to the collector, so parsing allocates at most as much again.
    /// </summary>
    internal static long Grow(ref int count, long added, int elementSize)
    {
        var from = Capacity(count);
        var to = Capacity(count + added);
        count = (int)Math.Min(int.MaxValue, count + added);
        return to == from ? 0 : Array(to, elementSize) - (from == 0 ? 0 : Array(from, elementSize));
    }

    private static long Array(long capacity, int elementSize) => Align(ArrayHeader + (capacity * elementSize));

    /// <summary>The array of a list with <paramref name="count"/> values: 8, doubling.</summary>
    private static long Capacity(long count) => count == 0 ? 0 : Math.Max(8, (long)BitOperations.RoundUpToPowerOf2((ulong)count));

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
}
