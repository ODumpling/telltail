using System.Globalization;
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
    /// Replaces <c>{Name}</c>, <c>{@Name}</c>, <c>{$Name}</c> and <c>{Name,alignment:format}</c> with property values.
    /// </summary>
    /// <remarks>
    /// Formats apply to numbers and ISO 8601 date strings using the invariant culture; <c>:j</c> renders JSON.
    /// Top-level strings render unquoted, objects as <c>Type { A: 1, B: "x" }</c> (type from <c>$type</c>), arrays as <c>[1, 2]</c>.
    /// <paramref name="renderings"/> are client-side renderings of the tokens that have a format, in template order;
    /// when given (and their count matches) they are used as-is. Unknown names and malformed tokens stay literal; <c>{{</c>/<c>}}</c> unescape.
    /// </remarks>
    public static string Render(
        string template,
        IReadOnlyDictionary<string, JsonElement> properties,
        IReadOnlyList<string>? renderings = null)
    {
        var output = new StringBuilder(template.Length);
        var formatted = 0;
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
            if (token.Contains('{'))
            {
                // "{a {B}": the first brace is text; the real token starts later.
                output.Append(c);
                i++;
                continue;
            }

            if (!TryParseToken(token, out var name, out var alignment, out var format))
            {
                output.Append(template, i, close - i + 1);
                i = close + 1;
                continue;
            }

            // Renderings follow the client's tokens with a format, in order, whether or not the property is present.
            var rendering = format is not null ? formatted++ : -1;
            if (rendering >= 0 && renderings is not null && rendering < renderings.Count)
            {
                output.Append(renderings[rendering]);
            }
            else if (properties.TryGetValue(name, out var value))
            {
                var rendered = RenderValue(value, format);
                output.Append(alignment switch
                {
                    > 0 => rendered.PadLeft(alignment),
                    < 0 => rendered.PadRight(-alignment),
                    _ => rendered,
                });
            }
            else
            {
                output.Append(template, i, close - i + 1);
            }

            i = close + 1;
        }

        // Renderings that don't line up with the formatted tokens can't be trusted: render everything here instead.
        return renderings is not null && formatted != renderings.Count
            ? Render(template, properties)
            : output.ToString();
    }

    /// <summary>
    /// Whether <paramref name="template"/> has a property token (<c>{Name}</c> as <see cref="Render"/> reads one) whose
    /// name is letters, digits and <c>_</c>, not starting with a digit, and whose format (if any) has no whitespace or is a
    /// date and time format (<c>{Timestamp:yyyy-MM-dd HH:mm:ss}</c>: whitespace only among date and time letters, digits,
    /// punctuation and quoted text), so it renders differently with the property than without. Braces that Render would
    /// also leave as they are but that aren't a property read like one aren't: JSON such as <c>{"id":42}</c>,
    /// <c>{200}</c>, and printed structs such as <c>{Method:GET Path:/users/42}</c>. One pass, however the braces nest.
    /// </summary>
    public static bool HasProperty(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var open = -1;
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '}' && open >= 0)
            {
                // Render takes the first } after a { as its token's end (the token has no { in it: open is the last one).
                if (TryParseToken(template.AsSpan(open + 1, i - open - 1), out var name, out _, out var format)
                    && (char.IsLetter(name[0]) || name[0] == '_')
                    && name.All(n => char.IsLetterOrDigit(n) || n == '_')
                    && (format is null || IsFormat(format)))
                {
                    return true;
                }

                open = -1;
            }
            else if (c is '{' or '}' && i + 1 < template.Length && template[i + 1] == c)
            {
                // {{ and }} are text; a { before {{ doesn't open a token either (its token would have a { in it).
                open = -1;
                i++;
            }
            else if (c == '{')
            {
                open = i;
            }
        }

        return false;
    }

    // A property's format: anything without whitespace; with whitespace, a date and time format (letters only those
    // custom date and time formats use, outside quoted text).
    private static bool IsFormat(string format)
    {
        if (!format.Any(char.IsWhiteSpace))
        {
            return true;
        }

        var quote = '\0';
        foreach (var c in format)
        {
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '\'' or '"')
            {
                quote = c;
            }
            else if (char.IsLetter(c) && !DateTimeFormatLetters.Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private const string DateTimeFormatLetters = "dfFghHKmMstyz";

    private const int MaxAlignment = 1000;

    // [@|$]Name[,alignment][:format]; an empty format counts as none.
    private static bool TryParseToken(ReadOnlySpan<char> token, out string name, out int alignment, out string? format)
    {
        name = "";
        alignment = 0;
        format = null;

        if (token.Length > 0 && token[0] is '@' or '$')
        {
            token = token[1..];
        }

        var colon = token.IndexOf(':');
        if (colon >= 0)
        {
            format = colon + 1 < token.Length ? token[(colon + 1)..].ToString() : null;
            token = token[..colon];
        }

        var comma = token.IndexOf(',');
        if (comma >= 0)
        {
            if (!int.TryParse(token[(comma + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out alignment))
            {
                return false;
            }

            if (alignment is < -MaxAlignment or > MaxAlignment)
            {
                alignment = 0; // valid token, but too wide to pad
            }

            token = token[..comma];
        }

        if (token.IsEmpty || token.Contains(' '))
        {
            return false;
        }

        name = token.ToString();
        return true;
    }

    private static string RenderValue(JsonElement value, string? format)
    {
        if (format == "j")
        {
            return value.GetRawText();
        }

        try
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    var text = value.GetString()!;
                    return format is not null && EventNormalizer.TryParseIsoDateTime(text, out var date)
                        ? date.ToString(format, CultureInfo.InvariantCulture)
                        : text;
                case JsonValueKind.Number when format is not null:
                    if (value.TryGetInt64(out var integer))
                    {
                        return integer.ToString(format, CultureInfo.InvariantCulture);
                    }

                    return value.TryGetDecimal(out var number)
                        ? number.ToString(format, CultureInfo.InvariantCulture)
                        : value.GetDouble().ToString(format, CultureInfo.InvariantCulture);
            }
        }
        catch (FormatException)
        {
            // Not a format this value understands: fall back to the plain rendering.
        }

        var output = new StringBuilder();
        AppendStructured(output, value, topLevel: true);
        return output.ToString();
    }

    private static void AppendStructured(StringBuilder output, JsonElement value, bool topLevel)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String when topLevel:
                output.Append(value.GetString());
                break;
            case JsonValueKind.String:
                output.Append('"').Append(value.GetString()!.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
                break;
            case JsonValueKind.Array:
                output.Append('[');
                var first = true;
                foreach (var item in value.EnumerateArray())
                {
                    output.Append(first ? "" : ", ");
                    AppendStructured(output, item, topLevel: false);
                    first = false;
                }

                output.Append(']');
                break;
            case JsonValueKind.Object:
                if (value.TryGetProperty("$type", out var type) && type.ValueKind == JsonValueKind.String)
                {
                    output.Append(type.GetString()).Append(' ');
                }

                output.Append("{ ");
                foreach (var property in value.EnumerateObject())
                {
                    if (property.NameEquals("$type"))
                    {
                        continue;
                    }

                    output.Append(property.Name).Append(": ");
                    AppendStructured(output, property.Value, topLevel: false);
                    output.Append(", ");
                }

                output.Length -= output[^2] == ',' ? 2 : 0;
                output.Append(" }");
                break;
            default:
                output.Append(value.GetRawText());
                break;
        }
    }
}
