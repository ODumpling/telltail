using System.Text.Json;

namespace TellTail.Query.Sql;

/// <summary>
/// ClickHouse: <c>{name:Type}</c> server-side parameters; attributes are JSON text, so a JSON path is a JSON array of
/// keys (bound as one string) walked with <c>JSONExtractRaw</c>; <c>LIKE</c> escapes with a backslash;
/// case-insensitive contains as a substring test on <c>lowerUTF8</c> of both sides; the resource map yields NULL for a
/// missing key; UUIDs order by their text; regular expressions with <c>match</c> (RE2 behind a substring prefilter, see
/// <see cref="RegexPattern"/>).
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
            SqlType.Number => $"multiIf(JSONType({raw}) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat({raw}), {Overflowed(raw)}, toFloat64OrNull({raw}), NULL)",
            SqlType.Boolean => $"if(JSONType({raw}) = 'Bool', JSONExtractBool({raw}) = 1, NULL)",
            _ => throw new NotSupportedException($"JSON values are never compared as {type}."),
        };
    }

    public string MapValue(string column, string key) => $"if(mapContains({column}, {key}), {column}[{key}], NULL)";

    // A missing path yields empty text, whose JSONType is 'Null' like a JSON null's (but not an Overflowed number's).
    public string JsonIsNull(string column, string path)
    {
        var raw = Raw(column, path);
        return $"JSONType({raw}) = 'Null' AND NOT match({raw}, '^-?[0-9]+$')";
    }

    public string LikePattern(string pattern) => string.Join('%', pattern.Split('%').Select(EscapeLike));

    public string Like(string expression, string pattern) => $"{expression} LIKE {pattern}";

    public string ContainsIgnoreCase(string expression, string text) => $"position({Lower(expression)}, {Lower(text)}) > 0";

    // ClickHouse turns RE2's dot_nl on; (?-s) puts it back (a later (?s) in the pattern still turns it on). Its
    // required-substring analysis (the match prefilter and the message skip index) misreads some patterns ([^]a]a,
    // \x41, \pLé, a multi-byte character before ?) and skips values that match; a never-matching alternative with no
    // text (\b\B) leaves it no required substring, so it is off. It goes first: the analysis can lose its place in
    // the pattern ([^])] reads as the group's end) and never see a later branch.
    public string RegexPattern(string pattern) => $"(?-s)\\b\\B|(?:{pattern})";

    public string Matches(string expression, string pattern) => $"match({expression}, {pattern})";

    // JSONExtractRaw re-serializes compactly, so equal values give equal text, and a double that is a whole number
    // becomes an integer (1.0 → 1, -0.0 → -0, written as 0 here); other numbers are keyed like the embedded store's.
    public string JsonText(string column, string path)
    {
        var raw = Raw(column, path);
        return $"multiIf(JSONType({raw}) = 'Double', {NumberKey($"JSONExtractFloat({raw})")}, {Overflowed(raw)}, {NumberKey($"toFloat64OrNull({raw})")}, "
            + $"JSONType({raw}) = 'Null', NULL, JSONType({raw}) = 'Int64', toString(JSONExtractInt({raw})), {raw})";
    }

    // A whole double from 2^64 to 1e21 (1e20) re-serializes as plain digits that JSONType can't read ('Null'); missing
    // values and JSON null are never digits.
    private static string Overflowed(string raw) => $"JSONType({raw}) = 'Null' AND match({raw}, '^-?[0-9]+$')";

    // Millisecond intervals are counted from the Unix epoch.
    public string TimeBucket(string timestamp, string widthMilliseconds) =>
        $"toStartOfInterval({timestamp}, toIntervalMillisecond({widthMilliseconds}))";

    // Linear interpolation between the closest ranks, like the SQL standard's percentile_cont, as lo + d * (hi - lo)
    // over the sorted values (bound to s), which rounds like the embedded store. groupArray skips NULLs.
    public string Percentile(string expression, string fraction)
    {
        var rank = $"(length(s) - 1) * {fraction}";
        var lo = $"s[toUInt64(floor({rank})) + 1]";
        var hi = $"s[toUInt64(ceil({rank})) + 1]";
        return $"arrayMap(s -> if(empty(s), NULL, {lo} + ({rank} - floor({rank})) * ({hi} - {lo})), [arraySort(groupArray({expression}))])[1]";
    }

    public string Double(string expression) => $"toFloat64({expression})";

    // The leaf's type is read from the column itself: JSONExtractRaw writes a whole double as an integer (1.0 → 1),
    // also inside an object or array it returns, so no text it returns tells 9007199254740992.0 (a double) from
    // 9007199254740992. JSONType takes the keys as arguments (a string looks up a member, an integer an element), so
    // the SQL is shaped by the path: a key that is a canonical index is an element of an array and a member of
    // anything else, a branch for each. Past MaxIndexKeys of them, the type comes from the leaf's parent as
    // JSONExtractRaw returns it (exact for a parent that is the column, else a nested whole double reads as an integer).
    public string JsonInteger(string column, string path, IReadOnlyList<string> keys)
    {
        var list = $"JSONExtract({path}, 'Array(String)')";
        string type;
        if (keys.Count(IsArrayIndex) <= MaxIndexKeys)
        {
            type = Type(0, "");
        }
        else
        {
            var parent = Fold(column, $"arrayPopBack({list})");
            var key = $"arrayElement({list}, -1)";
            type = $"if(JSONType({parent}) = 'Array', if(match({key}, '{ArrayIndex}'), toString(JSONType({parent}, toInt64OrZero({key}) + 1)), ''), "
                + $"toString(JSONType({parent}, {key})))";
        }

        return $"if({type} IN ('Int64', 'UInt64'), toInt128OrNull({Raw(column, path)}), NULL)";

        // The type at keys[i..], given the arguments that reach keys[i]'s parent.
        string Type(int i, string arguments)
        {
            if (i == keys.Count)
            {
                return $"toString(JSONType({column}{arguments}))";
            }

            var key = $"arrayElement({list}, {i + 1})";
            var member = Type(i + 1, $"{arguments}, {key}");
            return IsArrayIndex(keys[i])
                ? $"if(JSONType({column}{arguments}) = 'Array', {Type(i + 1, $"{arguments}, toInt64({key}) + 1")}, {member})"
                : member;
        }
    }

    // Each one doubles the SQL.
    private const int MaxIndexKeys = 3;

    private static bool IsArrayIndex(string key) =>
        key == "0" || key.Length is > 0 and <= 18 && key[0] is >= '1' and <= '9' && key.All(char.IsAsciiDigit);

    public string ExactInteger(string text) => $"toInt128({text})";

    public string NullIfZero(string expression) => $"nullIf({expression}, 0)";

    // isNaN(NULL) is NULL, which arrayFilter drops; [1] of an empty Array(Nullable(Float64)) is NULL.
    public string NullIfNaN(string expression) => $"arrayFilter(v -> NOT isNaN(v), [toNullable({expression})])[1]";

    public string NullIfNotFinite(string expression) => $"arrayFilter(v -> isFinite(v), [toNullable({expression})])[1]";

    // The same steps as the other backends, rather than ClickHouse's own %.
    public string Remainder(string left, string right) =>
        $"arrayMap((a, b) -> a - b * trunc(a / b), [toNullable({left})], [toNullable({right})])[1]";

    // ClickHouse compares UUIDs by their two 64-bit halves in its internal byte order; the text orders by the bytes.
    public string UuidOrder(string expression) => $"toString({expression})";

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

    // The raw JSON text at the path (a placeholder holding a JSON array of keys); empty when missing. Like a JSON
    // Pointer, a key steps into an array when it is a canonical index (0, 1, ... without leading zeros);
    // JSONExtractRaw counts array elements from 1.
    private static string Raw(string column, string path) => Fold(column, $"JSONExtract({path}, 'Array(String)')");

    // An array index key, as a JSON path step.
    private const string ArrayIndex = "^(0|[1-9][0-9]{0,17})$";

    // The raw JSON at keys (an Array(String) expression) in column, '' where there is none.
    private static string Fold(string column, string keys) =>
        $"arrayFold((acc, k) -> if(JSONType(acc) = 'Array', if(match(k, '{ArrayIndex}'), "
        + $"JSONExtractRaw(acc, toInt64OrZero(k) + 1), ''), JSONExtractRaw(acc, k)), {keys}, {column})";

    // The key of double d, exactly as DuckDbDialect's: an integral value in the 64-bit integer range as integer text,
    // infinity as the largest finite double, anything else as its double text.
    private static string NumberKey(string d) =>
        $"multiIf(isInfinite({d}), if({d} > 0, '{ISqlDialect.MaxDouble}', '-{ISqlDialect.MaxDouble}'), "
        + $"{d} = trunc({d}) AND {d} >= {ISqlDialect.MinInt64} AND {d} < {ISqlDialect.MaxInt64Exclusive}, toString(toInt64({d})), "
        + $"{d} = trunc({d}) AND {d} >= 0 AND {d} < {ISqlDialect.MaxUInt64Exclusive}, toString(toUInt64({d})), "
        + $"toString({d}))";

    // Lower-cases one code point at a time (simple case mapping), like the embedded store: lowerUTF8 applies the full
    // mapping, which differs only for U+0130 (to i plus a combining dot) and a word-final capital sigma (to ς).
    private static string Lower(string expression) => $"lowerUTF8(replaceAll(replaceAll({expression}, 'İ', 'I'), 'Σ', 'σ'))";

    // Makes every character literal in a LIKE pattern (backslash is the escape character).
    private static string EscapeLike(string text) => text
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
