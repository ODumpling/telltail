using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using Google.Protobuf;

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

    // OTLP/JSON encodes trace and span ids as hex, where proto3 JSON expects base64; base64 ids are not accepted.
    private static readonly byte[][] HexIdFields =
        [.. new[] { "traceId", "spanId", "parentSpanId", "trace_id", "span_id", "parent_span_id" }.Select(System.Text.Encoding.UTF8.GetBytes)];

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
    /// metric data points: <see cref="OtlpRecords"/>) on its bytes, before any is built. Fields this version doesn't know
    /// are dropped. Throws <see cref="InvalidEventException"/> when the body is malformed.
    /// </summary>
    /// <exception cref="TooManyRowsException">The request has more than <paramref name="maxRows"/> records.</exception>
    public static T Parse<T>(ReadOnlyMemory<byte> body, OtlpEncoding encoding, int maxRows = int.MaxValue)
        where T : IMessage<T>, new()
    {
        if (encoding == OtlpEncoding.Protobuf)
        {
            return ParseProtobuf<T>(new ReadOnlySequence<byte>(body), maxRows);
        }

        try
        {
            return ParseJson<T>(body.Span, maxRows);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException or JsonException or FormatException
            or InvalidOperationException && ex is not InvalidEventException)
        {
            throw new InvalidEventException($"Malformed OTLP JSON payload: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses a binary protobuf request message (OTLP/gRPC's too), refusing one with more than <paramref name="maxRows"/>
    /// records before parsing it. Fields this version doesn't know are dropped.
    /// </summary>
    /// <remarks>
    /// The request is read on its bytes first (<see cref="OtlpWire"/>), whatever the cap: that counts its records, and
    /// refuses bytes parsing would skip while dropping unknown fields but used to refuse (wire types 6 and 7).
    /// </remarks>
    /// <exception cref="TooManyRowsException">The request has more than <paramref name="maxRows"/> records.</exception>
    /// <exception cref="InvalidEventException">The bytes are malformed.</exception>
    public static T ParseProtobuf<T>(ReadOnlySequence<byte> body, int maxRows = int.MaxValue)
        where T : IMessage<T>, new()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRows);
        if (OtlpWire.For<T>().Count(body, maxRows) > maxRows)
        {
            throw new TooManyRowsException(OtlpRecords.For<T>()!.What, maxRows);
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

    public static byte[] Encode(IMessage message, OtlpEncoding encoding) => encoding == OtlpEncoding.Json
        ? System.Text.Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(message))
        : message.ToByteArray();

    // OTLP/JSON is rewritten token by token into what the proto3 JSON parser takes (hex ids as base64), counting records
    // on the way, then parsed: no tree of the document is built, but the rewritten text is buffered whole (about the
    // body's size) before parsing starts, and parsing builds the message.
    private static T ParseJson<T>(ReadOnlySpan<byte> body, int maxRows)
        where T : IMessage<T>, new()
    {
        var records = maxRows < int.MaxValue ? OtlpRecords.For<T>() : null;
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, WriterOptions))
        {
            Rewrite(body, writer, records, maxRows);
        }

        output.Position = 0;
        using var text = new StreamReader(output, System.Text.Encoding.UTF8);
        return Parser.Parse<T>(text);
    }

    private static void Rewrite(ReadOnlySpan<byte> json, Utf8JsonWriter writer, OtlpRecords? records, int maxRows)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaxJsonDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new FormatException("Expected a JSON object.");
        }

        // Per open container: whether it is an array, and its step on the way to the records (-1: off the way). An object
        // at step k may have step k's field; an array at step k holds step k-1's messages, or the records at the last step.
        Span<bool> arrays = stackalloc bool[MaxJsonDepth + 2];
        Span<int> steps = stackalloc int[MaxJsonDepth + 2];
        var top = 0;
        steps[0] = records is null ? -1 : 0;
        writer.WriteStartObject();

        var next = -1; // the step of the value after a property name
        var hexId = false;
        long count = 0;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    hexId = IsHexIdField(ref reader);
                    next = steps[top] >= 0 ? records!.Match(ref reader, steps[top]) : -1;
                    WriteUtf8(ref reader, writer, propertyName: true);
                    continue;
                case JsonTokenType.EndObject:
                    writer.WriteEndObject();
                    top--;
                    continue;
                case JsonTokenType.EndArray:
                    writer.WriteEndArray();
                    top--;
                    continue;
            }

            // A value: an array's element, or a property's.
            var inArray = arrays[top];
            var step = inArray ? steps[top] : next;
            if (inArray && step >= 0 && step == records!.Depth)
            {
                if (++count > maxRows)
                {
                    throw new TooManyRowsException(records.What, maxRows);
                }

                step = -1;
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    writer.WriteStartObject();
                    steps[top + 1] = step >= 0 && (inArray || !records!.IsRepeated(step - 1)) ? step : -1;
                    arrays[++top] = false;
                    break;
                case JsonTokenType.StartArray:
                    writer.WriteStartArray();
                    steps[top + 1] = step >= 0 && !inArray && records!.IsRepeated(step - 1) ? step : -1;
                    arrays[++top] = true;
                    break;
                case JsonTokenType.String when hexId && !inArray:
                    WriteHexId(ref reader, writer);
                    break;
                case JsonTokenType.String:
                    WriteUtf8(ref reader, writer, propertyName: false);
                    break;
                case JsonTokenType.Number:
                    writer.WriteRawValue(reader.ValueSpan, skipInputValidation: true);
                    break;
                case JsonTokenType.True or JsonTokenType.False:
                    writer.WriteBooleanValue(reader.TokenType == JsonTokenType.True);
                    break;
                case JsonTokenType.Null:
                    writer.WriteNullValue();
                    break;
            }
        }
    }

    private static bool IsHexIdField(ref Utf8JsonReader reader)
    {
        foreach (var name in HexIdFields)
        {
            if (reader.ValueTextEquals(name))
            {
                return true;
            }
        }

        return false;
    }

    // Not hex (base64 included): replaced by text that isn't base64 either, so a known field fails to parse while an
    // unknown one is still ignored.
    private static void WriteHexId(ref Utf8JsonReader reader, Utf8JsonWriter writer)
    {
        var length = reader.ValueSpan.Length; // unescaped, never longer
        var rented = length > StackLimit ? ArrayPool<char>.Shared.Rent(length) : null;
        try
        {
            var chars = rented is null ? stackalloc char[StackLimit] : rented.AsSpan();
            var hex = chars[..reader.CopyString(chars)]; // invalid UTF-8 or a lone surrogate throws here
            var bytes = (rented is null ? stackalloc byte[StackLimit / 2] : new byte[hex.Length / 2])[..(hex.Length / 2)];
            if (hex.Length % 2 == 0 && Convert.FromHexString(hex, bytes, out _, out _) == OperationStatus.Done)
            {
                writer.WriteBase64StringValue(bytes);
            }
            else
            {
                writer.WriteStringValue(NotHex);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    // Writes a string or property name, unescaped and checked: invalid UTF-8 or a lone surrogate throws, as parsing would.
    private static void WriteUtf8(ref Utf8JsonReader reader, Utf8JsonWriter writer, bool propertyName)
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

            if (propertyName)
            {
                writer.WritePropertyName(text);
            }
            else
            {
                writer.WriteStringValue(text);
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

    private static class Parsers<T>
        where T : IMessage<T>, new()
    {
        // Unknown fields are dropped, not kept on the message: parsed, they cost many times what they take to send.
        public static readonly MessageParser<T> DiscardingUnknownFields = new MessageParser<T>(() => new T()).WithDiscardUnknownFields(true);
    }
}
