using System.Buffers.Binary;

namespace TellTail.Storage.Embedded;

/// <summary>
/// Joins Parquet files of one schema, written alike by DuckDB, into one file holding their row groups in order, each as it
/// was: their bytes copied as they are, and one footer listing every row group, its offsets moved to where it now is (#312).
/// DuckDB's <c>COPY</c> takes one <c>ROW_GROUP_SIZE</c> for a whole file; a profile segment written a row group per
/// <c>COPY</c> and joined here gets a size per row group. The footer is Thrift (compact protocol), read into a tree of
/// fields and written back with only those offsets, the row count and the row groups' ordinals changed. What it can't
/// place fails, never writes a wrong file: page indexes (whose page offsets lie outside the footer), encryption, or files
/// whose schemas differ.
/// </summary>
internal static class ParquetConcat
{
    private static ReadOnlySpan<byte> Magic => "PAR1"u8;

    // FileMetaData, RowGroup, ColumnChunk and ColumnMetaData field ids (parquet.thrift).
    private const short FileSchema = 2, FileNumRows = 3, FileRowGroups = 4, FileEncryptionAlgorithm = 8, FileFooterSigningKey = 9;
    private const short RowGroupColumns = 1, RowGroupFileOffset = 5, RowGroupOrdinal = 7;
    private const short ChunkFileOffset = 2, ChunkMetaData = 3, ChunkOffsetIndexOffset = 4, ChunkColumnIndexOffset = 6, ChunkCryptoMetaData = 8, ChunkEncryptedMetaData = 9;
    private static readonly short[] MetaDataOffsets = [9, 10, 11, 14]; // data, index and dictionary pages; bloom filter

    /// <summary>
    /// Writes the row groups of <paramref name="inputs"/> (full paths, at least one), in order, as the Parquet file
    /// <paramref name="output"/>, with the first input's schema and file metadata.
    /// </summary>
    public static async Task ConcatAsync(IReadOnlyList<string> inputs, string output, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfZero(inputs.Count);
        ThriftStruct? merged = null;
        byte[]? schema = null;
        var rowGroups = new List<object>();
        long rows = 0;
        await using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        await target.WriteAsync(Magic.ToArray(), cancellationToken);
        foreach (var input in inputs)
        {
            await using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            var (footer, dataEnd) = await ReadFooterAsync(source, input, cancellationToken);
            if (footer.Has(FileEncryptionAlgorithm) || footer.Has(FileFooterSigningKey))
            {
                throw new NotSupportedException($"{input} is encrypted.");
            }

            var fileSchema = Thrift.Write(footer.Get(FileSchema));
            if (schema is null)
            {
                schema = fileSchema;
                merged = footer;
            }
            else if (!fileSchema.AsSpan().SequenceEqual(schema))
            {
                throw new InvalidDataException($"{input} has a schema unlike that of {inputs[0]}.");
            }

            // Its bytes from after its magic to its footer land at the target's end: every offset moves by as much.
            var shift = target.Position - Magic.Length;
            foreach (ThriftStruct rowGroup in ((ThriftList)footer.Get(FileRowGroups)).Items)
            {
                Shift(rowGroup, RowGroupFileOffset, shift);
                rowGroup.Set(RowGroupOrdinal, ThriftType.I16, (short)rowGroups.Count);
                foreach (ThriftStruct chunk in ((ThriftList)rowGroup.Get(RowGroupColumns)).Items)
                {
                    if (chunk.Has(ChunkOffsetIndexOffset) || chunk.Has(ChunkColumnIndexOffset) || chunk.Has(ChunkCryptoMetaData) || chunk.Has(ChunkEncryptedMetaData))
                    {
                        throw new NotSupportedException($"{input} has page indexes or encrypted columns, whose offsets can't be moved.");
                    }

                    Shift(chunk, ChunkFileOffset, shift);
                    var metaData = (ThriftStruct)chunk.Get(ChunkMetaData);
                    foreach (var field in MetaDataOffsets)
                    {
                        Shift(metaData, field, shift);
                    }
                }

                rowGroups.Add(rowGroup);
            }

            rows += (long)footer.Get(FileNumRows);
            source.Position = Magic.Length;
            await CopyAsync(source, target, dataEnd - Magic.Length, cancellationToken);
        }

        merged!.Set(FileNumRows, ThriftType.I64, rows);
        merged.Set(FileRowGroups, ThriftType.List, new ThriftList(ThriftType.Struct, rowGroups));
        var metadata = Thrift.Write(merged);
        await target.WriteAsync(metadata, cancellationToken);
        var trailer = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(trailer, metadata.Length);
        Magic.CopyTo(trailer.AsSpan(4));
        await target.WriteAsync(trailer, cancellationToken);
    }

    private static void Shift(ThriftStruct value, short field, long shift)
    {
        if (value.TryGet(field, out var offset))
        {
            value.Set(field, ThriftType.I64, (long)offset! + shift);
        }
    }

    /// <summary>A Parquet file's footer, parsed, and where it starts (its data's end).</summary>
    private static async Task<(ThriftStruct Footer, long DataEnd)> ReadFooterAsync(FileStream source, string path, CancellationToken cancellationToken)
    {
        var head = new byte[Magic.Length];
        var trailer = new byte[8];
        if (source.Length < head.Length + trailer.Length)
        {
            throw new InvalidDataException($"{path} is too short to be a Parquet file.");
        }

        await source.ReadExactlyAsync(head, cancellationToken);
        source.Position = source.Length - trailer.Length;
        await source.ReadExactlyAsync(trailer, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(trailer);
        var dataEnd = source.Length - trailer.Length - length;
        if (!head.AsSpan().SequenceEqual(Magic) || !trailer.AsSpan(4).SequenceEqual(Magic) || length <= 0 || dataEnd < Magic.Length)
        {
            throw new InvalidDataException($"{path} is not a Parquet file.");
        }

        var footer = new byte[length];
        source.Position = dataEnd;
        await source.ReadExactlyAsync(footer, cancellationToken);
        return (Thrift.ReadStruct(footer), dataEnd);
    }

    private static async Task CopyAsync(Stream source, Stream target, long count, CancellationToken cancellationToken)
    {
        var buffer = new byte[1 << 20];
        while (count > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            count -= read;
        }
    }
}

/// <summary>Thrift compact protocol type ids.</summary>
internal enum ThriftType : byte
{
    True = 1,
    False = 2,
    Byte = 3,
    I16 = 4,
    I32 = 5,
    I64 = 6,
    Double = 7,
    Binary = 8,
    List = 9,
    Set = 10,
    Map = 11,
    Struct = 12,
}

/// <summary>
/// A Thrift struct read as its fields in order: each a field id, a type and a value (<see cref="bool"/>, <see cref="sbyte"/>,
/// <see cref="short"/>, <see cref="int"/>, <see cref="long"/>, <see cref="double"/>, <see cref="T:byte[]"/> for binary,
/// <see cref="ThriftList"/>, <see cref="ThriftMap"/> or <see cref="ThriftStruct"/>).
/// </summary>
internal sealed class ThriftStruct
{
    public List<(short Id, ThriftType Type, object Value)> Fields { get; } = [];

    public bool Has(short id) => Fields.Exists(f => f.Id == id);

    public bool TryGet(short id, out object? value)
    {
        var index = Fields.FindIndex(f => f.Id == id);
        value = index < 0 ? null : Fields[index].Value;
        return index >= 0;
    }

    public object Get(short id) => TryGet(id, out var value) ? value! : throw new InvalidDataException($"Thrift field {id} is missing.");

    /// <summary>Sets field <paramref name="id"/>, in place, or added where its id puts it.</summary>
    public void Set(short id, ThriftType type, object value)
    {
        var index = Fields.FindIndex(f => f.Id == id);
        if (index >= 0)
        {
            Fields[index] = (id, type, value);
            return;
        }

        index = Fields.FindIndex(f => f.Id > id);
        Fields.Insert(index < 0 ? Fields.Count : index, (id, type, value));
    }
}

/// <summary>A Thrift list or set: its elements' type and its elements (a boolean element as its byte, as read).</summary>
internal sealed record ThriftList(ThriftType ElementType, List<object> Items);

/// <summary>A Thrift map: its keys' and values' types and its entries.</summary>
internal sealed record ThriftMap(ThriftType KeyType, ThriftType ValueType, List<(object Key, object Value)> Entries);

/// <summary>The Thrift compact protocol, as far as a Parquet footer takes: a struct read into a tree, and written back.</summary>
internal static class Thrift
{
    public static ThriftStruct ReadStruct(byte[] bytes)
    {
        var position = 0;
        var value = ReadStruct(bytes, ref position);
        return position == bytes.Length ? value : throw new InvalidDataException("A Parquet footer holds more than its metadata.");
    }

    public static byte[] Write(object value)
    {
        var stream = new MemoryStream();
        if (value is ThriftStruct s)
        {
            WriteStruct(stream, s);
        }
        else
        {
            WriteValue(stream, TypeOf(value), value);
        }

        return stream.ToArray();
    }

    private static ThriftStruct ReadStruct(byte[] bytes, ref int position)
    {
        var value = new ThriftStruct();
        short last = 0;
        while (true)
        {
            var header = Next(bytes, ref position);
            if (header == 0)
            {
                return value;
            }

            var type = (ThriftType)(header & 0x0F);
            var delta = header >> 4;
            var id = delta != 0 ? (short)(last + delta) : checked((short)ReadZigZag(bytes, ref position));
            last = id;
            value.Fields.Add((id, type, type is ThriftType.True or ThriftType.False ? type == ThriftType.True : ReadValue(bytes, ref position, type)));
        }
    }

    private static object ReadValue(byte[] bytes, ref int position, ThriftType type)
    {
        switch (type)
        {
            case ThriftType.True or ThriftType.False:
                return Next(bytes, ref position); // a boolean element of a list, set or map: one byte
            case ThriftType.Byte:
                return (sbyte)Next(bytes, ref position);
            case ThriftType.I16:
                return checked((short)ReadZigZag(bytes, ref position));
            case ThriftType.I32:
                return checked((int)ReadZigZag(bytes, ref position));
            case ThriftType.I64:
                return ReadZigZag(bytes, ref position);
            case ThriftType.Double:
                var d = BinaryPrimitives.ReadDoubleLittleEndian(Take(bytes, ref position, 8));
                return d;
            case ThriftType.Binary:
                return Take(bytes, ref position, checked((int)ReadVarint(bytes, ref position))).ToArray();
            case ThriftType.List or ThriftType.Set:
                var header = Next(bytes, ref position);
                var count = header >> 4;
                if (count == 15)
                {
                    count = checked((int)ReadVarint(bytes, ref position));
                }

                var elementType = (ThriftType)(header & 0x0F);
                var items = new List<object>(Math.Min(count, bytes.Length));
                for (var i = 0; i < count; i++)
                {
                    items.Add(ReadValue(bytes, ref position, elementType));
                }

                return new ThriftList(elementType, items);
            case ThriftType.Map:
                var size = checked((int)ReadVarint(bytes, ref position));
                if (size == 0)
                {
                    return new ThriftMap(ThriftType.Byte, ThriftType.Byte, []);
                }

                var types = Next(bytes, ref position);
                var (keyType, valueType) = ((ThriftType)(types >> 4), (ThriftType)(types & 0x0F));
                var entries = new List<(object, object)>(Math.Min(size, bytes.Length));
                for (var i = 0; i < size; i++)
                {
                    entries.Add((ReadValue(bytes, ref position, keyType), ReadValue(bytes, ref position, valueType)));
                }

                return new ThriftMap(keyType, valueType, entries);
            case ThriftType.Struct:
                return ReadStruct(bytes, ref position);
            default:
                throw new InvalidDataException($"Unknown Thrift compact type {(int)type}.");
        }
    }

    private static void WriteStruct(Stream stream, ThriftStruct value)
    {
        short last = 0;
        foreach (var (id, type, field) in value.Fields)
        {
            var fieldType = type is ThriftType.True or ThriftType.False ? ((bool)field ? ThriftType.True : ThriftType.False) : type;
            var delta = id - last;
            if (delta is > 0 and <= 15)
            {
                stream.WriteByte((byte)((delta << 4) | (byte)fieldType));
            }
            else
            {
                stream.WriteByte((byte)fieldType);
                WriteZigZag(stream, id);
            }

            last = id;
            if (fieldType is not (ThriftType.True or ThriftType.False))
            {
                WriteValue(stream, fieldType, field);
            }
        }

        stream.WriteByte(0);
    }

    private static void WriteValue(Stream stream, ThriftType type, object value)
    {
        switch (type)
        {
            case ThriftType.True or ThriftType.False:
                stream.WriteByte((byte)value);
                break;
            case ThriftType.Byte:
                stream.WriteByte((byte)(sbyte)value);
                break;
            case ThriftType.I16:
                WriteZigZag(stream, (short)value);
                break;
            case ThriftType.I32:
                WriteZigZag(stream, (int)value);
                break;
            case ThriftType.I64:
                WriteZigZag(stream, (long)value);
                break;
            case ThriftType.Double:
                Span<byte> d = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(d, (double)value);
                stream.Write(d);
                break;
            case ThriftType.Binary:
                var bytes = (byte[])value;
                WriteVarint(stream, (ulong)bytes.Length);
                stream.Write(bytes);
                break;
            case ThriftType.List or ThriftType.Set:
                var list = (ThriftList)value;
                if (list.Items.Count < 15)
                {
                    stream.WriteByte((byte)((list.Items.Count << 4) | (byte)list.ElementType));
                }
                else
                {
                    stream.WriteByte((byte)(0xF0 | (byte)list.ElementType));
                    WriteVarint(stream, (ulong)list.Items.Count);
                }

                foreach (var item in list.Items)
                {
                    WriteValue(stream, list.ElementType, item);
                }

                break;
            case ThriftType.Map:
                var map = (ThriftMap)value;
                WriteVarint(stream, (ulong)map.Entries.Count);
                if (map.Entries.Count > 0)
                {
                    stream.WriteByte((byte)(((byte)map.KeyType << 4) | (byte)map.ValueType));
                    foreach (var (k, v) in map.Entries)
                    {
                        WriteValue(stream, map.KeyType, k);
                        WriteValue(stream, map.ValueType, v);
                    }
                }

                break;
            case ThriftType.Struct:
                WriteStruct(stream, (ThriftStruct)value);
                break;
            default:
                throw new InvalidDataException($"Unknown Thrift compact type {(int)type}.");
        }
    }

    private static ThriftType TypeOf(object value) => value switch
    {
        ThriftList => ThriftType.List,
        ThriftMap => ThriftType.Map,
        ThriftStruct => ThriftType.Struct,
        _ => throw new ArgumentException($"Can't write a {value.GetType()} alone.", nameof(value)),
    };

    private static byte Next(byte[] bytes, ref int position) =>
        position < bytes.Length ? bytes[position++] : throw new InvalidDataException("A Parquet footer ends early.");

    private static ReadOnlySpan<byte> Take(byte[] bytes, ref int position, int count)
    {
        if (count < 0 || count > bytes.Length - position)
        {
            throw new InvalidDataException("A Parquet footer ends early.");
        }

        position += count;
        return bytes.AsSpan(position - count, count);
    }

    private static ulong ReadVarint(byte[] bytes, ref int position)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = Next(bytes, ref position);
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }

        throw new InvalidDataException("A Thrift varint is too long.");
    }

    private static long ReadZigZag(byte[] bytes, ref int position)
    {
        var value = ReadVarint(bytes, ref position);
        return (long)(value >> 1) ^ -(long)(value & 1);
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        stream.WriteByte((byte)value);
    }

    private static void WriteZigZag(Stream stream, long value) => WriteVarint(stream, (ulong)((value << 1) ^ (value >> 63)));
}
