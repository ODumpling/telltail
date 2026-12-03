using System.Text.Json;
using System.Text.Json.Nodes;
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

    // Unknown fields are ignored so newer clients keep working.
    private static readonly JsonParser Parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    // OTLP/JSON encodes trace and span ids as hex, where proto3 JSON expects base64; base64 ids are not accepted.
    private static readonly HashSet<string> HexIdFields = new(StringComparer.Ordinal)
    {
        "traceId", "spanId", "parentSpanId", "trace_id", "span_id", "parent_span_id",
    };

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

    /// <summary>Parses a request message. Throws <see cref="InvalidEventException"/> when the body is malformed.</summary>
    public static T Parse<T>(ReadOnlyMemory<byte> body, OtlpEncoding encoding)
        where T : IMessage<T>, new()
    {
        try
        {
            if (encoding == OtlpEncoding.Protobuf)
            {
                var message = new T();
                message.MergeFrom(body.Span);
                return message;
            }

            var json = JsonNode.Parse(body.Span, documentOptions: new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            if (json is not JsonObject)
            {
                throw new InvalidEventException("Expected a JSON object.");
            }

            HexIdsToBase64(json);
            return Parser.Parse<T>(json.ToJsonString());
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException or JsonException or FormatException
            or InvalidOperationException)
        {
            throw new InvalidEventException($"Malformed OTLP {(encoding == OtlpEncoding.Json ? "JSON" : "protobuf")} payload: {ex.Message}");
        }
    }

    public static byte[] Encode(IMessage message, OtlpEncoding encoding) => encoding == OtlpEncoding.Json
        ? System.Text.Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(message))
        : message.ToByteArray();

    private static bool TryFromHex(string hex, out byte[] bytes)
    {
        bytes = new byte[hex.Length / 2];
        return hex.Length % 2 == 0 && Convert.FromHexString(hex, bytes, out _, out _) == System.Buffers.OperationStatus.Done;
    }

    private static void HexIdsToBase64(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, value) in obj.ToList())
                {
                    // Not hex (base64 included): replaced by text that isn't base64 either, so a known field fails to
                    // parse while an unknown one is still ignored.
                    if (HexIdFields.Contains(name) && value is JsonValue id && id.GetValueKind() == JsonValueKind.String)
                    {
                        obj[name] = TryFromHex(id.GetValue<string>(), out var bytes) ? Convert.ToBase64String(bytes) : NotHex;
                    }
                    else
                    {
                        HexIdsToBase64(value);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    HexIdsToBase64(item);
                }

                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                _ = value.GetValue<string>(); // lone surrogates throw here
                break;
        }
    }
}
