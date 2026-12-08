using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace TellTail.Ingest.Otlp;

/// <summary>OTLP/HTTP body encodings.</summary>
public enum OtlpEncoding
{
    Protobuf,
    Json,
}

/// <summary>Decodes OTLP/HTTP request bodies and encodes responses, in binary protobuf or OTLP/JSON.</summary>
public static class OtlpPayload
{
    public const string ProtobufContentType = "application/x-protobuf";
    public const string JsonContentType = "application/json";

    private const int MaxJsonDepth = 128;

    // Strings up to this many bytes are unescaped on the stack.
    private const int StackLimit = 256;

    // Unknown fields are ignored so newer clients keep working.
    private static readonly JsonParser Parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    // Read only by the proto3 JSON parser, so text needn't be escaped beyond what JSON requires.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = MaxJsonDepth + 1 };

    // The proto3 JSON formatter's output, however deep the message: rewritten for Encode.
    private static readonly JsonReaderOptions FormattedReaderOptions = new() { MaxDepth = 4096 };
    private static readonly JsonWriterOptions FormattedWriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 4096 };

    // The ids OTLP/JSON writes as hex, by their JSON names, as the proto3 JSON formatter writes them (base64).
    private static readonly byte[][] HexIdNames =
        [.. new[] { "traceId", "spanId", "parentSpanId", "profileId" }.Select(System.Text.Encoding.UTF8.GetBytes)];

    private const string NotHex = "(id is not hex)";

    /// <summary>The encoding for a request <c>Content-Type</c> (parameters such as charset ignored); null if unsupported.</summary>
    public static OtlpEncoding? FromContentType(string? contentType)
    {
        var mediaType = contentType?.Split(';', 2)[0].Trim();
        return mediaType switch
        {
            _ when string.Equals(mediaType, ProtobufContentType, StringComparison.OrdinalIgnoreCase) => OtlpEncoding.Protobuf,
            _ when string.Equals(mediaType, JsonContentType, StringComparison.OrdinalIgnoreCase) => OtlpEncoding.Json,
            _ => null,
        };
    }

    public static string ContentType(OtlpEncoding encoding) =>
        encoding == OtlpEncoding.Json ? JsonContentType : ProtobufContentType;

    /// <summary>
    /// Parses a request message, refusing one with more than <paramref name="maxRows"/> records (log records, spans or
    /// metric data points: <see cref="OtlpRecords"/>), or that would take more than <paramref name="maxExpansion"/> times
    /// its size once parsed (<see cref="OtlpParseCost"/>), on its bytes, before any is built. Fields this version doesn't
    /// know are dropped. Throws <see cref="InvalidEventException"/> when the body is malformed.
    /// </summary>
    /// <remarks>
    /// Which limit a request is refused for: past the record cap, at the first record past it, unless bytes before it are
    /// malformed; then malformed anywhere (OTLP/JSON: text the JSON reader refuses); then past the budget. What only the
    /// proto3 JSON parser checks (types, ids, a oneof set twice) is malformed only within both limits.
    /// </remarks>
    /// <param name="maxExpansion">Most the parsed request may take, as a multiple of the body's size (at least
    /// <see cref="OtlpParseCost.MinBudget"/>); 0 for no limit.</param>
    /// <exception cref="TooManyRowsException">The request has more than <paramref name="maxRows"/> records.</exception>
    /// <exception cref="TooLargeToParseException">The request would take more than its budget once parsed.</exception>
    public static T Parse<T>(ReadOnlyMemory<byte> body, OtlpEncoding encoding, int maxRows = int.MaxValue, int maxExpansion = 0)
        where T : IMessage<T>, new()
    {
        if (encoding == OtlpEncoding.Protobuf)
        {
            return ParseProtobuf<T>(new ReadOnlySequence<byte>(body), maxRows, maxExpansion);
        }

        try
        {
            return ParseJson<T>(body.Span, maxRows, maxExpansion);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException or JsonException or FormatException
            or InvalidOperationException && ex is not InvalidEventException)
        {
            throw new InvalidEventException($"Malformed OTLP JSON payload: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses a binary protobuf request message (OTLP/gRPC's too), refusing one with more than <paramref name="maxRows"/>
    /// records, or that would take more than <paramref name="maxExpansion"/> times its size once parsed, before parsing
    /// it. Fields this version doesn't know are dropped.
    /// </summary>
    /// <remarks>
    /// The request is read on its bytes first (<see cref="OtlpWire"/>), whatever the limits: that counts its records, works
    /// out what parsing it would take (<see cref="OtlpParseCost"/>), and refuses bytes parsing would skip while dropping
    /// unknown fields but used to refuse (wire types 6 and 7).
    /// </remarks>
    /// <param name="maxExpansion">Most the parsed request may take, as a multiple of the body's size (at least
    /// <see cref="OtlpParseCost.MinBudget"/>); 0 for no limit.</param>
    /// <exception cref="TooManyRowsException">The request has more than <paramref name="maxRows"/> records.</exception>
    /// <exception cref="TooLargeToParseException">The request would take more than its budget once parsed.</exception>
    /// <exception cref="InvalidEventException">The bytes are malformed.</exception>
    public static T ParseProtobuf<T>(ReadOnlySequence<byte> body, int maxRows = int.MaxValue, int maxExpansion = 0)
        where T : IMessage<T>, new()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRows);
        var budget = OtlpParseCost.Budget(body.Length, maxExpansion);
        var (records, overBudget) = OtlpWire.For<T>().Read(body, maxRows, budget);
        if (records > maxRows)
        {
            throw new TooManyRowsException(OtlpRecords.For<T>()!.What, maxRows);
        }

        if (overBudget)
        {
            throw new TooLargeToParseException(budget, maxExpansion);
        }

        try
        {
            return Parsers<T>.DiscardingUnknownFields.ParseFrom(body);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidOperationException)
        {
            throw new InvalidEventException($"Malformed OTLP protobuf payload: {ex.Message}");
        }
    }

    /// <summary>What parsing a request would take (<see cref="OtlpParseCost"/>), worked out whatever its size.</summary>
    internal static long Cost<T>(ReadOnlyMemory<byte> body, OtlpEncoding encoding)
        where T : IMessage<T>, new()
    {
        if (encoding == OtlpEncoding.Protobuf)
        {
            return OtlpWire.For<T>().Cost(new ReadOnlySequence<byte>(body));
        }

        var walk = new JsonWalk(OtlpWire.For<T>().Root, null, int.MaxValue, long.MaxValue, costed: true);
        Rewrite(body.Span, null, walk);
        return walk.Cost;
    }

    /// <summary>A request as OTLP sends it, what <see cref="Parse{T}"/> reads: OTLP/JSON writes trace, span and profile ids as hex.</summary>
    public static byte[] Encode(IMessage message, OtlpEncoding encoding) => encoding == OtlpEncoding.Json
        ? HexIds(System.Text.Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(message)))
        : message.ToByteArray();

    /// <summary>A response (OTLP's, or a <c>google.rpc.Status</c>), which holds no ids: proto3 JSON, or protobuf.</summary>
    public static byte[] EncodeResponse(IMessage message, OtlpEncoding encoding) => encoding == OtlpEncoding.Json
        ? System.Text.Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(message))
        : message.ToByteArray();

    // Proto3 JSON (base64 ids) to OTLP/JSON (hex ids).
    private static byte[] HexIds(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, FormattedReaderOptions);
        using var output = new MemoryStream(json.Length);
        using (var writer = new Utf8JsonWriter(output, FormattedWriterOptions))
        {
            var hexId = false;
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        hexId = IsHexIdName(ref reader);
                        writer.WritePropertyName(reader.GetString()!);
                        continue;
                    case JsonTokenType.StartObject:
                        writer.WriteStartObject();
                        break;
                    case JsonTokenType.EndObject:
                        writer.WriteEndObject();
                        break;
                    case JsonTokenType.StartArray:
                        writer.WriteStartArray();
                        break;
                    case JsonTokenType.EndArray:
                        writer.WriteEndArray();
                        break;
                    case JsonTokenType.String when hexId:
                        writer.WriteStringValue(Convert.ToHexStringLower(reader.GetBytesFromBase64()));
                        break;
                    case JsonTokenType.String:
                        writer.WriteStringValue(reader.GetString());
                        break;
                    default:
                        writer.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                        break;
                }

                hexId = false;
            }
        }

        return output.ToArray();
    }

    private static bool IsHexIdName(ref Utf8JsonReader reader)
    {
        foreach (var name in HexIdNames)
        {
            if (reader.ValueTextEquals(name))
            {
                return true;
            }
        }

        return false;
    }

    // OTLP/JSON is rewritten token by token into what the proto3 JSON parser takes (hex ids as base64), counting records
    // and working out what parsing it takes on the way, then parsed: no tree of the document is built, but the rewritten
    // text is buffered whole (about the body's size) before parsing starts, and parsing builds the message.
    private static T ParseJson<T>(ReadOnlySpan<byte> body, int maxRows, int maxExpansion)
        where T : IMessage<T>, new()
    {
        var budget = OtlpParseCost.Budget(body.Length, maxExpansion);
        var wire = OtlpWire.For<T>();

        // A body too small to pass its budget however it is sent isn't costed.
        var costed = budget < long.MaxValue && wire.Root.Size + (body.Length * (long)OtlpParseCost.MaxPerByte) > budget;
        var walk = new JsonWalk(wire.Root, OtlpRecords.For<T>(), maxRows, budget, costed);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, WriterOptions))
        {
            Rewrite(body, writer, walk);
        }

        if (walk.OverBudget)
        {
            throw new TooLargeToParseException(budget, maxExpansion);
        }

        output.Position = 0;
        using var text = new StreamReader(output, System.Text.Encoding.UTF8);
        return Parser.Parse<T>(text);
    }

    // Writes to `writer` until the walk passes its budget, then only reads on, for the records and malformed text. A
    // property its message doesn't have, which parsing would skip, is checked as other text is and left out.
    private static void Rewrite(ReadOnlySpan<byte> json, Utf8JsonWriter? writer, JsonWalk walk)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaxJsonDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new FormatException("Expected a JSON object.");
        }

        var top = 0;
        writer?.WriteStartObject();
        while (reader.Read())
        {
            if (walk.OverBudget)
            {
                writer = null;
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName when walk.Property(ref reader, top):
                    WriteUtf8(ref reader, writer, propertyName: true);
                    continue;
                case JsonTokenType.PropertyName:
                    Skip(ref reader);
                    continue;
                case JsonTokenType.EndObject:
                    writer?.WriteEndObject();
                    top--;
                    continue;
                case JsonTokenType.EndArray:
                    writer?.WriteEndArray();
                    top--;
                    continue;
            }

            // A value: an array's element, or a property's.
            var hexId = walk.Value(ref reader, top);
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    writer?.WriteStartObject();
                    top++;
                    break;
                case JsonTokenType.StartArray:
                    writer?.WriteStartArray();
                    top++;
                    break;
                case JsonTokenType.String when hexId:
                    WriteHexId(ref reader, writer);
                    break;
                case JsonTokenType.String:
                    WriteUtf8(ref reader, writer, propertyName: false);
                    break;
                case JsonTokenType.Number:
                    writer?.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                    break;
                case JsonTokenType.True or JsonTokenType.False:
                    writer?.WriteBooleanValue(reader.TokenType == JsonTokenType.True);
                    break;
                case JsonTokenType.Null:
                    writer?.WriteNullValue();
                    break;
            }
        }
    }

    // Reads past a property and its value, checking them as parsing would skip them: text as it would be written
    // (WriteUtf8), and numbers within a double's range.
    private static void Skip(ref Utf8JsonReader reader)
    {
        WriteUtf8(ref reader, null, propertyName: true);
        reader.Read(); // the value: text past the property, however it ends, throws
        var depth = reader.CurrentDepth;
        while (true)
        {
            if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
            {
                WriteUtf8(ref reader, null, propertyName: false);
            }
            else if (reader.TokenType == JsonTokenType.Number && !(reader.TryGetDouble(out var number) && double.IsFinite(number)))
            {
                throw new FormatException("Numeric value out of range.");
            }

            // Past a value at the property's depth, or at the end of the object or array that began there.
            if (reader.CurrentDepth == depth && reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
            {
                return;
            }

            reader.Read();
        }
    }

    // Not hex (base64 included): replaced by text that isn't base64 either, so the field fails to parse.
    private static void WriteHexId(ref Utf8JsonReader reader, Utf8JsonWriter? writer)
    {
        var length = reader.ValueSpan.Length; // unescaped, never longer
        var chars = length > StackLimit ? ArrayPool<char>.Shared.Rent(length) : null;
        var bytes = length > StackLimit ? ArrayPool<byte>.Shared.Rent(length / 2) : null;
        try
        {
            var text = chars is null ? stackalloc char[StackLimit] : chars.AsSpan();
            var hex = text[..reader.CopyString(text)]; // invalid UTF-8 or a lone surrogate throws here
            var id = (bytes is null ? stackalloc byte[StackLimit / 2] : bytes.AsSpan())[..(hex.Length / 2)];
            if (writer is null)
            {
                return;
            }

            if (hex.Length % 2 == 0 && Convert.FromHexString(hex, id, out _, out _) == OperationStatus.Done)
            {
                writer.WriteBase64StringValue(id);
            }
            else
            {
                writer.WriteStringValue(NotHex);
            }
        }
        finally
        {
            if (chars is not null)
            {
                ArrayPool<char>.Shared.Return(chars);
                ArrayPool<byte>.Shared.Return(bytes!);
            }
        }
    }

    // Writes a string or property name, unescaped and checked: invalid UTF-8 or a lone surrogate throws, as parsing would.
    private static void WriteUtf8(ref Utf8JsonReader reader, Utf8JsonWriter? writer, bool propertyName)
    {
        byte[]? rented = null;
        try
        {
            scoped ReadOnlySpan<byte> text;
            if (!reader.ValueIsEscaped)
            {
                text = reader.ValueSpan;
            }
            else
            {
                var length = reader.ValueSpan.Length; // unescaped, never longer
                rented = length > StackLimit ? ArrayPool<byte>.Shared.Rent(length) : null;
                var buffer = rented is null ? stackalloc byte[StackLimit] : rented.AsSpan();
                text = buffer[..reader.CopyString(buffer)];
            }

            if (!System.Text.Unicode.Utf8.IsValid(text))
            {
                throw new FormatException("text that is not valid UTF-8.");
            }

            if (writer is not null && propertyName)
            {
                writer.WritePropertyName(text);
            }
            else
            {
                writer?.WriteStringValue(text);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// OTLP/JSON read token by token by the request's descriptors: each open object's message type and each open array's
    /// repeated field, so a property's field is looked up once. That counts the records (refusing past the cap at the
    /// first record past it), finds the ids sent as hex, and, when <c>costed</c>, works out what parsing it takes
    /// (<see cref="OtlpParseCost"/>): the message as protobuf would build it, plus each property name and value read.
    /// </summary>
    private sealed class JsonWalk
    {
        private readonly OtlpRecords? _records;
        private readonly int _maxRows;
        private readonly long _budget;
        private readonly bool _costed;

        // Per open container: an object's message type (null: not one parsing builds), or an array's repeated field (null:
        // not one), and, when costed, where each repeated field of an object stands (<see cref="OtlpWire.FieldInfo.State"/>).
        private readonly OtlpWire.Node?[] _objects = new OtlpWire.Node?[MaxJsonDepth + 2];
        private readonly OtlpWire.FieldInfo?[] _lists = new OtlpWire.FieldInfo?[MaxJsonDepth + 2];
        private readonly bool[] _arrays = new bool[MaxJsonDepth + 2];
        private readonly OtlpParseCost.FieldState[]?[]? _fields;

        // The field of the property just read; its object's message type is known.
        private OtlpWire.FieldInfo? _property;
        private long _count;

        public JsonWalk(OtlpWire.Node root, OtlpRecords? records, int maxRows, long budget, bool costed)
        {
            _records = records;
            _maxRows = maxRows;
            _budget = budget;
            _costed = costed;
            _objects[0] = root;
            if (costed)
            {
                _fields = new OtlpParseCost.FieldState[]?[MaxJsonDepth + 2];
                Open(0, root);
                Add(root.Size);
            }
        }

        /// <summary>The cost so far (when costed).</summary>
        public long Cost { get; private set; }

        /// <summary>Whether the cost passed the budget: then it is worked out no further.</summary>
        public bool OverBudget { get; private set; }

        /// <summary>
        /// A property name, in the object at <paramref name="top"/>; false when the object's message has no such field,
        /// so parsing would skip it: then it and its value cost nothing, and are left out.
        /// </summary>
        public bool Property(ref Utf8JsonReader reader, int top)
        {
            var message = _objects[top];
            _property = message?.Field(ref reader);
            if (message is not null && _property is null)
            {
                return false;
            }

            if (_costed && !OverBudget)
            {
                Add(OtlpParseCost.JsonToken + OtlpParseCost.JsonText(reader.ValueSpan.Length));
            }

            return true;
        }

        /// <summary>A value (a container's start included), in the container at <paramref name="top"/>; whether it is a hex id.</summary>
        public bool Value(ref Utf8JsonReader reader, int top)
        {
            var inArray = _arrays[top];
            var field = inArray ? _lists[top] : _property is { Repeated: false } ? _property : null;
            if (inArray && field is { Records: true } && ++_count > _maxRows)
            {
                throw new TooManyRowsException(_records!.What, _maxRows);
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    _objects[top + 1] = field?.Message;
                    _lists[top + 1] = null;
                    _arrays[top + 1] = false;
                    break;
                case JsonTokenType.StartArray:
                    _objects[top + 1] = null;
                    _lists[top + 1] = _objects[top] is not null && _property is { Repeated: true } ? _property : null;
                    _arrays[top + 1] = true;
                    break;
            }

            // A property's value is read once: one sent outside any known object (or in an array) has no field.
            _property = null;
            if (_costed && !OverBudget)
            {
                Charge(ref reader, top, field, inArray);
            }

            return !inArray && field is { HexId: true };
        }

        private void Charge(ref Utf8JsonReader reader, int top, OtlpWire.FieldInfo? field, bool inArray)
        {
            long cost = OtlpParseCost.JsonToken;
            if (inArray && field is not null)
            {
                // A repeated field's values go in one list, whichever of its names they are sent under.
                cost += _fields![top - 1]![field.State].Add(1, field.ElementSize, bulk: false);
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject when field?.Message is { } message:
                    Open(top + 1, message);
                    cost += message.Size;
                    break;
                case JsonTokenType.String:
                    // Escaped, its text is longer than it reads; bytes are hex (parsed as base64, 4 characters for 3 bytes)
                    // or base64, at most 3 bytes for 4 characters, and none when empty. Text that isn't a string field's
                    // value (bytes, a number or an enum's name) is read into a string besides.
                    var length = reader.ValueSpan.Length;
                    cost += field?.Kind switch
                    {
                        FieldType.String => OtlpParseCost.String(length),
                        FieldType.Bytes when length == 0 => 0,
                        FieldType.Bytes => OtlpParseCost.Bytes(((3L * length) + 3) / 4)
                            + OtlpParseCost.JsonText(field.HexId ? 4 * (((length / 2) + 2) / 3) : length),
                        _ => (field is { Boxed: true } ? OtlpParseCost.Box : 0) + OtlpParseCost.JsonText(length),
                    };
                    break;
                case JsonTokenType.Number:
                    cost += (field is { Boxed: true } ? OtlpParseCost.Box : 0) + OtlpParseCost.JsonText(reader.ValueSpan.Length);
                    break;
                case JsonTokenType.True or JsonTokenType.False:
                    cost += field is { Boxed: true } ? OtlpParseCost.Box : 0;
                    break;
            }

            Add(cost);
        }

        // An object of `message` opens at `depth`: its lists start empty.
        private void Open(int depth, OtlpWire.Node message)
        {
            var fields = _fields![depth];
            if (fields is null || fields.Length < message.States)
            {
                _fields[depth] = new OtlpParseCost.FieldState[Math.Max(8, message.States)];
            }
            else
            {
                System.Array.Clear(fields, 0, message.States);
            }
        }

        private void Add(long cost)
        {
            Cost += cost;
            OverBudget = Cost > _budget;
        }
    }

    private static class Parsers<T>
        where T : IMessage<T>, new()
    {
        // Unknown fields are dropped, not kept on the message: parsed, they cost many times what they take to send.
        public static readonly MessageParser<T> DiscardingUnknownFields = new MessageParser<T>(() => new T()).WithDiscardUnknownFields(true);
    }
}
