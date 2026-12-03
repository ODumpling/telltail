namespace TellTail.Query.Sql;

/// <summary>
/// DuckDB: <c>$name</c> parameters, JSON paths as JSON Pointers (RFC 6901), <c>LIKE</c> with a backslash escape,
/// case-insensitive contains as a substring test on <c>lower()</c> of both sides (a columnar scan; no index yet),
/// regular expressions with <c>regexp_matches</c> (RE2 with its default options).
/// </summary>
public sealed class DuckDbDialect : ISqlDialect
{
    public static readonly DuckDbDialect Instance = new();

    public string Parameter(string name, SqlType type) => "$" + name;

    public string JsonPath(IReadOnlyList<string> keys) =>
        string.Concat(keys.Select(k => "/" + k.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal)));

    public string JsonValue(string column, string path, SqlType type)
    {
        var jsonType = $"json_type({column}, {path})";
        var text = $"json_extract_string({column}, {path})";
        return type switch
        {
            SqlType.String => $"CASE WHEN {jsonType} = 'VARCHAR' THEN {text} END",
            SqlType.Number => $"CASE WHEN {jsonType} IN ('BIGINT', 'UBIGINT', 'DOUBLE') THEN CAST({text} AS DOUBLE) END",
            SqlType.Boolean => $"CASE WHEN {jsonType} = 'BOOLEAN' THEN CAST({text} AS BOOLEAN) END",
            _ => throw new NotSupportedException($"JSON values are never compared as {type}."),
        };
    }

    public string MapValue(string column, string key) => $"map_extract_value({column}, {key})";

    public string JsonIsNull(string column, string path) => $"coalesce(json_type({column}, {path}), 'NULL') = 'NULL'";

    public string LikePattern(string pattern) => string.Join('%', pattern.Split('%').Select(EscapeLike));

    public string Like(string expression, string pattern) => $"{expression} LIKE {pattern} ESCAPE '\\'";

    public string ContainsIgnoreCase(string expression, string text) => $"contains(lower({expression}), lower({text}))";

    // In a capturing group, so the optimizer doesn't turn it into LIKE or contains(): that rewrite mishandles anchors
    // and empty groups ((?:)abc, a^, \A\A).
    public string RegexPattern(string pattern) => $"({pattern})";

    public string Matches(string expression, string pattern) => $"regexp_matches({expression}, {pattern})";

    public string JsonText(string column, string path) => $"nullif(CAST(json_extract({column}, {path}) AS VARCHAR), 'null')";

    public string TimeBucket(string timestamp, string widthMilliseconds) =>
        $"time_bucket(to_milliseconds({widthMilliseconds}), {timestamp}, TIMESTAMPTZ '1970-01-01 00:00:00+00')";

    public string Percentile(string expression, string fraction) => $"quantile_cont({expression}, {fraction})";

    // DuckDB compares UUIDs by their bytes.
    public string UuidOrder(string expression) => expression;

    // Makes every character literal in a LIKE ... ESCAPE '\' pattern.
    private static string EscapeLike(string text) => text
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
