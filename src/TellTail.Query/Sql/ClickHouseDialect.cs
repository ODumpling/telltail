using System.Text.Json;

namespace TellTail.Query.Sql;

/// <summary>
/// ClickHouse: <c>{name:Type}</c> server-side parameters; attributes are JSON text, so a JSON path is a JSON array of
/// keys (bound as one string) walked with <c>JSONExtractRaw</c>; <c>LIKE</c> escapes with a backslash;
/// case-insensitive contains via <c>positionCaseInsensitiveUTF8</c>; the resource map yields NULL for a missing key.
/// </summary>
public sealed class ClickHouseDialect : ISqlDialect
{
    public static readonly ClickHouseDialect Instance = new();

    // Column type of `timestamp`; a parameter of the same type compares without conversion.
    private const string TimestampType = "DateTime64(9, 'UTC')";

    public string Parameter(string name, SqlType type) => $"{{{name}:{ParameterType(type)}}}";

    public string JsonPath(IReadOnlyList<string> keys) => JsonSerializer.Serialize(keys);

    public string JsonValue(string column, string path, SqlType type)
    {
        var raw = Raw(column, path);
        return type switch
        {
            SqlType.String => $"if(JSONType({raw}) = 'String', JSONExtractString({raw}), NULL)",
            SqlType.Number => $"if(JSONType({raw}) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat({raw}), NULL)",
            SqlType.Boolean => $"if(JSONType({raw}) = 'Bool', JSONExtractBool({raw}) = 1, NULL)",
            _ => throw new NotSupportedException($"JSON values are never compared as {type}."),
        };
    }

    public string MapValue(string column, string key) => $"if(mapContains({column}, {key}), {column}[{key}], NULL)";

    // A missing path yields empty text, whose JSONType is 'Null' like a JSON null's.
    public string JsonIsNull(string column, string path) => $"JSONType({Raw(column, path)}) = 'Null'";

    public string LikePattern(string pattern) => string.Join('%', pattern.Split('%').Select(EscapeLike));

    public string Like(string expression, string pattern) => $"{expression} LIKE {pattern}";

    public string ContainsIgnoreCase(string expression, string text) => $"positionCaseInsensitiveUTF8({expression}, {text}) > 0";

    // JSONExtractRaw re-serializes compactly, so equal values give equal text.
    public string JsonText(string column, string path)
    {
        var raw = Raw(column, path);
        return $"if(JSONType({raw}) = 'Null', NULL, {raw})";
    }

    // Millisecond intervals are counted from the Unix epoch.
    public string TimeBucket(string timestamp, string widthMilliseconds) =>
        $"toStartOfInterval({timestamp}, toIntervalMillisecond({widthMilliseconds}))";

    // Linear interpolation between the closest ranks, like the SQL standard's percentile_cont.
    public string Percentile(string expression, string fraction) => $"quantileExactInclusive({fraction})({expression})";

    private static string ParameterType(SqlType type) => type switch
    {
        SqlType.String => "String",
        SqlType.Number => "Float64",
        SqlType.Boolean => "Bool",
        SqlType.Integer => "Int64",
        SqlType.Timestamp => TimestampType,
        SqlType.Uuid => "UUID",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    // The raw JSON text at the path (a placeholder holding a JSON array of keys); empty when missing.
    private static string Raw(string column, string path) =>
        $"arrayFold((acc, k) -> JSONExtractRaw(acc, k), JSONExtract({path}, 'Array(String)'), {column})";

    // Makes every character literal in a LIKE pattern (backslash is the escape character).
    private static string EscapeLike(string text) => text
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
