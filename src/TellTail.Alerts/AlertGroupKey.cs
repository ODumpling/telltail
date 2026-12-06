using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TellTail.Data.Alerts;
using TellTail.Query;

namespace TellTail.Alerts;

/// <summary>
/// A group of a grouped rule, from a result row: its stable <see cref="Id"/> (a hash of the key columns and their full
/// values, so it is the same on every evaluation and node), its <see cref="Name"/> in words and its key
/// <see cref="Values"/> as a JSON object.
/// </summary>
public sealed record AlertGroupKey(string Id, string Name, string Values)
{
    /// <summary>What a missing (null) key value reads as.</summary>
    public const string None = "(none)";

    private const int MaxDisplayLength = 200;

    /// <summary>The group of <paramref name="row"/>; its first <paramref name="columns"/> of kind group are the key.</summary>
    public static AlertGroupKey From(IReadOnlyList<ResultColumn> columns, object?[] row)
    {
        var key = new List<(string Name, JsonElement Value)>();
        for (var i = 0; i < columns.Count; i++)
        {
            if (columns[i].Kind == ColumnKind.Group)
            {
                key.Add((columns[i].Name, ToJson(row[i])));
            }
        }

        return From(key);
    }

    /// <summary>The group with these key columns and values.</summary>
    public static AlertGroupKey From(IReadOnlyList<(string Name, JsonElement Value)> key)
    {
        var canonical = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(canonical))
        {
            writer.WriteStartArray();
            foreach (var (name, value) in key)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(name);
                value.WriteTo(writer);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        var id = Convert.ToHexStringLower(SHA256.HashData(canonical.WrittenSpan))[..AlertGroupState.IdLength];
        var text = string.Join(", ", key.Select(k => $"{k.Name} = {Display(k.Value)}"));
        return new AlertGroupKey(id, Shorten(text, AlertGroupState.MaxNameLength), ValuesJson(key));
    }

    /// <summary>The group a stored state is for.</summary>
    public static AlertGroupKey Of(AlertGroupState group) => new(group.Id, group.Name, group.Values);

    /// <summary>A key value as text: a string as is, <see cref="None"/> for null, anything else as JSON.</summary>
    public static string Display(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Shorten(value.GetString()!, MaxDisplayLength),
        JsonValueKind.Null or JsonValueKind.Undefined => None,
        _ => Shorten(value.GetRawText(), MaxDisplayLength),
    };

    /// <summary>A result cell as JSON (see <c>AggregateResult</c> for what cells hold).</summary>
    public static JsonElement ToJson(object? cell) => cell switch
    {
        null => JsonSerializer.SerializeToElement<string?>(null),
        JsonElement element => element,
        double number when !double.IsFinite(number) => JsonSerializer.SerializeToElement(number.ToString(CultureInfo.InvariantCulture)),
        DateTimeOffset at => JsonSerializer.SerializeToElement(at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture)),
        string or double or bool or long or int => JsonSerializer.SerializeToElement(cell, cell.GetType()),
        _ => JsonSerializer.SerializeToElement(Convert.ToString(cell, CultureInfo.InvariantCulture)),
    };

    // {"@Service":"checkout",...}; a long value is kept as shortened text, and the whole fits the column.
    private static string ValuesJson(IReadOnlyList<(string Name, JsonElement Value)> key)
    {
        foreach (var limit in new[] { MaxDisplayLength, 40 })
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var (name, value) in key)
                {
                    writer.WritePropertyName(limit == MaxDisplayLength ? name : Shorten(name, limit));
                    var raw = value.GetRawText();
                    if (raw.Length > limit)
                    {
                        writer.WriteStringValue(Shorten(value.ValueKind == JsonValueKind.String ? value.GetString()! : raw, limit));
                    }
                    else
                    {
                        value.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
            if (json.Length <= AlertGroupState.MaxValuesLength)
            {
                return json;
            }
        }

        return "{}";
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
