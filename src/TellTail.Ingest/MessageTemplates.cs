using System.Text;
using System.Text.Json;

namespace TellTail.Ingest;

/// <summary>Message template helpers: hashing (event type) and rendering <c>{Property}</c> placeholders.</summary>
public static class MessageTemplates
{
    /// <summary>32-bit FNV-1a over the template's UTF-16 code units; stable across processes and backends.</summary>
    public static uint Hash(string template)
    {
        const uint offsetBasis = 2166136261;
        const uint prime = 16777619;

        var hash = offsetBasis;
        foreach (var c in template)
        {
            hash = (hash ^ (byte)c) * prime;
            hash = (hash ^ (byte)(c >> 8)) * prime;
        }

        return hash;
    }

    /// <summary>
    /// Replaces <c>{Name}</c>, <c>{@Name}</c>, <c>{$Name}</c> and <c>{Name,align:format}</c> with property values.
    /// Strings render unquoted, other values as JSON. Unknown names and <c>{{</c>/<c>}}</c> escapes are kept literal/unescaped.
    /// </summary>
    public static string Render(string template, IReadOnlyDictionary<string, JsonElement> properties)
    {
        var output = new StringBuilder(template.Length);
        var i = 0;
        while (i < template.Length)
        {
            var c = template[i];
            if (c is '{' or '}' && i + 1 < template.Length && template[i + 1] == c)
            {
                output.Append(c);
                i += 2;
                continue;
            }

            var close = c == '{' ? template.IndexOf('}', i + 1) : -1;
            if (close < 0)
            {
                output.Append(c);
                i++;
                continue;
            }

            var token = template.AsSpan(i + 1, close - i - 1);
            var name = token.TrimStart("@$");
            var end = name.IndexOfAny(',', ':');
            if (end >= 0)
            {
                name = name[..end];
            }

            if (properties.TryGetValue(name.ToString(), out var value))
            {
                output.Append(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText());
            }
            else
            {
                output.Append(template, i, close - i + 1);
            }

            i = close + 1;
        }

        return output.ToString();
    }
}
