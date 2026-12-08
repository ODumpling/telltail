using System.Text.Json;

namespace TellTail.Ingest;

/// <summary>
/// Counts a JSON array's items on its bytes, without building them: a request of more events than it may store
/// (<c>/api/ingest/json</c>) is refused before its document is built, which takes up to 13 times what it reads (12 bytes
/// a token).
/// </summary>
public static class JsonItems
{
    /// <summary>
    /// The items of <paramref name="json"/>, a JSON array; null when it is another JSON value. The whole text is read,
    /// so text that isn't one JSON value throws whatever it holds. Allocates nothing.
    /// </summary>
    /// <exception cref="JsonException">The text isn't one JSON value, read with <paramref name="options"/>.</exception>
    public static int? Count(ReadOnlySpan<byte> json, JsonReaderOptions options)
    {
        var reader = new Utf8JsonReader(json, options);
        if (!reader.Read())
        {
            throw new JsonException("Expected a JSON value."); // only whitespace or comments
        }

        int? items = null;
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            items = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                reader.Skip();
                items++;
            }
        }
        else
        {
            reader.Skip();
        }

        // Only whitespace (and comments, where allowed) may follow: anything else throws here.
        while (reader.Read())
        {
        }

        return items;
    }

    /// <summary>What a serializer with <paramref name="options"/> reads JSON with.</summary>
    public static JsonReaderOptions ReaderOptions(JsonSerializerOptions options) => new()
    {
        AllowTrailingCommas = options.AllowTrailingCommas,
        CommentHandling = options.ReadCommentHandling,
        MaxDepth = options.MaxDepth == 0 ? 64 : options.MaxDepth,
    };
}
