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
/// values, taken in column-name order, so it is the same on every evaluation and node and whatever order the query lists
/// the keys in), its <see cref="Name"/> in words (control characters written out) and its key <see cref="Values"/> as a
/// JSON object, with the key columns whose value there was <see cref="Shortened"/>.
/// </summary>
public sealed record AlertGroupKey(string Id, string Name, string Values, IReadOnlyList<string> Shortened)
{
    /// <summary>What a missing (null) key value reads as.</summary>
    public const string None = "(none)";

    /// <summary>Longest a key value is shown (in <see cref="Name"/> and <see cref="Values"/>) before it is shortened.</summary>
    public const int MaxDisplayLength = 200;

    // What ValuesJson shortens long values to, in turn, until the JSON fits the column.
    private static readonly int[] ValueLimits = [MaxDisplayLength, 40, 1];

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

    /// <summary>
    /// The group with these key columns and values: its <see cref="Name"/> and <see cref="Values"/> list them in this
    /// order; its <see cref="Id"/> doesn't depend on the order.
    /// </summary>
    public static AlertGroupKey From(IReadOnlyList<(string Name, JsonElement Value)> key)
    {
        var canonical = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(canonical))
        {
            writer.WriteStartArray();
            foreach (var (name, value) in key.OrderBy(k => k.Name, StringComparer.Ordinal))
            {
                writer.WriteStartArray();
                writer.WriteStringValue(name);
                value.WriteTo(writer);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        var id = Convert.ToHexStringLower(SHA256.HashData(canonical.WrittenSpan))[..AlertGroupState.IdLength];
        var text = string.Join(", ", key.Select(k => $"{Escape(k.Name)} = {Display(k.Value)}"));
        var (values, shortened) = ValuesJson(key);
        return new AlertGroupKey(id, Shorten(text, AlertGroupState.MaxNameLength), values, shortened);
    }

    /// <summary>The group a stored state is for.</summary>
    public static AlertGroupKey Of(AlertGroupState group) => new(group.Id, group.Name, group.Values, group.Shortened);

    /// <summary>
    /// A key value as text: a string as is (control characters written out, see <see cref="Escape"/>), <see cref="None"/>
    /// for null, anything else as JSON.
    /// </summary>
    public static string Display(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Shorten(Escape(value.GetString()!), MaxDisplayLength),
        JsonValueKind.Null or JsonValueKind.Undefined => None,
        _ => Shorten(value.GetRawText(), MaxDisplayLength),
    };

    /// <summary>
    /// <paramref name="text"/> with its control characters (U+0000 to U+001F and U+007F) written out: <c>\n</c>,
    /// <c>\r</c>, <c>\t</c>, else <c>\u0000</c>. A group's name is stored, shown and sent, and some stores refuse NUL in
    /// text.
    /// </summary>
    public static string Escape(string text)
    {
        if (!text.Any(IsControl))
        {
            return text;
        }

        var escaped = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            _ = c switch
            {
                '\n' => escaped.Append("\\n"),
                '\r' => escaped.Append("\\r"),
                '\t' => escaped.Append("\\t"),
                _ when IsControl(c) => escaped.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}"),
                _ => escaped.Append(c),
            };
        }

        return escaped.ToString();
    }

    /// <summary>
    /// Whether the value of key column <paramref name="name"/> in <see cref="Values"/> stands in for a longer one (it was
    /// shortened): it can't be matched against events.
    /// </summary>
    public bool IsShortened(string name) => Shortened.Contains(name, StringComparer.Ordinal);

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

    /// <summary>
    /// <c>@Service = 'checkout' and Status = 500</c>: a filter for the group's key values (each a literal), for
    /// <paramref name="target"/>; null if none can be written. Shortened values (<see cref="Shortened"/>) and ones that don't
    /// parse are left out, so it may match other groups too.
    /// </summary>
    public string? Filter(ComputedFields? computed, TqlTarget target)
    {
        try
        {
            using var values = JsonDocument.Parse(Values);
            var parts = new List<string>();
            foreach (var key in values.RootElement.EnumerateObject())
            {
                // A shortened value would match nothing (or the wrong events): its key is left out.
                var literal = IsShortened(key.Name) ? null : key.Value.ValueKind switch
                {
                    JsonValueKind.String => new StringLiteral(key.Value.GetString()!, default).ToString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => key.Value.GetRawText(),
                    JsonValueKind.Null => "null",
                    _ => null,
                };

                // Each condition on its own, so one that doesn't parse (a type the property can't compare with) only
                // leaves its key out.
                if (literal is not null && $"{key.Name} = {literal}" is var part && Parses(part, computed, target))
                {
                    parts.Add(part);
                }
            }

            return parts.Count == 0 ? null : string.Join(" and ", parts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Parses(string filter, ComputedFields? computed, TqlTarget target)
    {
        try
        {
            TqlParser.Parse(filter, target, target == TqlTarget.Events ? computed ?? ComputedFields.Empty : ComputedFields.Empty);
            return true;
        }
        catch (TqlException)
        {
            return false;
        }
    }

    private static bool IsControl(char c) => c < 0x20 || c == 0x7F;

    // {"@Service":"checkout",...}: JSON (so control characters are escaped), and the names of the values shortened. Long
    // values are kept as shortened text, shorter until the whole fits the column; the names are kept whole (they come
    // from the query, and say which keys the group is for). Names too long for even that: {} (the keys are unknown).
    private static (string Json, List<string> Shortened) ValuesJson(IReadOnlyList<(string Name, JsonElement Value)> key)
    {
        foreach (var limit in ValueLimits)
        {
            var shortened = new List<string>();
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var (name, value) in key)
                {
                    writer.WritePropertyName(name);
                    var raw = value.GetRawText();
                    var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : raw;
                    if (raw.Length > limit && Shorten(text, limit) is var cut && (cut != text || value.ValueKind != JsonValueKind.String))
                    {
                        // (A string whose JSON is long only for its escapes is whole at this limit: kept as is.)
                        writer.WriteStringValue(cut);
                        shortened.Add(name);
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
                return (json, shortened);
            }
        }

        return ("{}", []);
    }

    // Never between the two halves of a surrogate pair (half of one isn't text a store takes).
    private static string Shorten(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut] + "…";
    }
}
