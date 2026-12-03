namespace TellTail.Query.Sql;

/// <summary>DuckDB: <c>$name</c> parameters, JSON paths as JSON Pointers (RFC 6901).</summary>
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

    public string JsonIsNull(string column, string path) => $"coalesce(json_type({column}, {path}), 'NULL') = 'NULL'";
}
