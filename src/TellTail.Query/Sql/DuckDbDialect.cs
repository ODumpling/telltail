namespace TellTail.Query.Sql;

/// <summary>
/// DuckDB: <c>$name</c> parameters, JSON paths as JSON Pointers (RFC 6901), <c>LIKE</c> with a backslash escape,
/// case-insensitive contains as a substring test on <c>lower()</c> of both sides (a columnar scan; no index yet),
/// regular expressions with <c>regexp_matches</c> (RE2 with its default options); doubles follow IEEE 754
/// (<c>x / 0</c> is infinity).
/// </summary>
public sealed class DuckDbDialect : ISqlDialect
{
    public static readonly DuckDbDialect Instance = new();

    public string Parameter(string name, SqlType type) => "$" + name;

    public object ParameterValue(object value, SqlType type) => value;

    public string TimeBound(string placeholder, DateTimeOffset value) => placeholder;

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

    // A JSON Pointer to the member: JsonValue reads any path in one step already.
    public string JsonMember(string key) => JsonPath([key]);

    public string JsonMemberString(string column, string member) => JsonValue(column, member, SqlType.String);

    // A lambda over a one-element list reads value once (as NullIfZero does).
    public SqlFragment Let(SqlFragment value, string name, Func<string, SqlFragment> body) =>
        SqlText.IsSimple(value) ? body(value.ToString()) : $"list_transform([{value}], lambda {name}: {body(name)})[1]";

    public string MapValue(string column, string key) => $"map_extract_value({column}, {key})";

    public string JsonIsNull(string column, string path) => $"coalesce(json_type({column}, {path}), 'NULL') = 'NULL'";

    // json_keys gives the object's member names unescaped; NULL (or an empty list) has no keys.
    public string JsonHasNoKey(string column, IReadOnlyList<string> keys) => keys.Count == 0
        ? "true"
        : $"NOT coalesce(list_has_any(json_keys({column}), [{string.Join(", ", keys)}]), false)";

    public string LikePattern(string pattern) => string.Join('%', pattern.Split('%').Select(EscapeLike));

    public SqlFragment Like(SqlFragment expression, string pattern) => $"{expression} LIKE {pattern} ESCAPE '\\'";

    public SqlFragment ContainsIgnoreCase(SqlFragment expression, string text) => $"contains(lower({expression}), lower({text}))";

    // Backslashes are plain characters in DuckDB's string literals.
    private const string Separators = "'" + SearchQuery.Separators + "'";

    public SqlFragment SearchWords(SqlFragment text) => $"regexp_replace(lower({text}), {Separators}, ' ', 'g')";

    // The term's words as SearchWords writes them, without a space first or last; NULL when it has none.
    private static string TermWords(string term) => $"nullif(trim(regexp_replace(lower({term}), {Separators}, ' ', 'g')), '')";

    public SqlFragment SearchPhrase(string words, string term, bool prefix) =>
        $"contains(' ' || {words} || ' ', ' ' || {TermWords(term)}{(prefix ? "" : " || ' '")})";

    // levenshtein counts bytes, so each word is first written as ASCII, a character per code point: a character of the
    // term as its first position in the term (from 'A'), any other as '@'. That keeps every distance (only whether two
    // code points are equal matters), and the term has at most 32 code points, so all stay below 128. Words whose
    // lengths differ by more than the distance are left out first.
    public SqlFragment SearchFuzzy(string words, string term, int distance, string name)
    {
        var w = name + "w";
        return Let(TermWords(term), name + "t", t =>
            $"coalesce(list_bool_or(list_transform(list_filter(string_split({words}, ' '), lambda {w}: {w} <> '' AND abs(length({w}) - length({t})) <= {distance}), "
            + $"lambda {w}: levenshtein({Positions(w, t, name + "c")}, {Positions(t, t, name + "d")}) <= {distance})), false)");
    }

    // The ASCII form of word: each code point as chr(64 + its first position in term), 64 ('@') when it isn't there.
    private static string Positions(string word, string term, string c) =>
        $"array_to_string(list_transform(string_split({word}, ''), lambda {c}: chr(64 + coalesce(list_position(string_split({term}, ''), {c}), 0))), '')";

    // In a capturing group, so the optimizer doesn't turn it into LIKE or contains(): that rewrite mishandles anchors
    // and empty groups ((?:)abc, a^, \A\A).
    public string RegexPattern(string pattern) => $"({pattern})";

    public SqlFragment Matches(SqlFragment expression, string pattern) => $"regexp_matches({expression}, {pattern})";

    // RegexPattern's group is group 1 (the whole match), so the pattern's first is 2. regexp_extract gives '' when
    // nothing matches, so whether it matches is tested first, on the text read once. The group number is ours, not
    // query text.
    public SqlFragment Extract(SqlFragment expression, string pattern, int group, string name) =>
        Let(expression, name, text => $"CASE WHEN regexp_matches({text}, {pattern}) THEN regexp_extract({text}, {pattern}, {group + 1}) END");

    // The pattern is ours (not query text). TRY_CAST parses to the nearest double; one past the range is infinite.
    public SqlFragment ToNumber(SqlFragment expression, string name) => Let(expression, name, text =>
        NullIfNotFinite($"CASE WHEN regexp_full_match({text}, '{ISqlDialect.NumberPattern}') THEN TRY_CAST({text} AS DOUBLE) END"));

    // As TqlText.Number: a whole number by NumberKey's integer text (a CASE runs only the branch it takes, so no cast
    // sees a number outside its type), any other from its integer part i and fraction f (see TqlText.Number), each cast
    // to an integer first. || is NULL for NULL (concat would skip it).
    public SqlFragment NumberText(SqlFragment number, string name) => Let(number, name, d =>
    {
        var size = $"abs({d})";
        var integer = $"trunc({size})";
        return Let($"floor(({size} - {integer}) * CAST(1000000 AS DOUBLE) + CAST(0.5 AS DOUBLE))", name + "f", f =>
            $"CASE WHEN NOT isfinite({d}) THEN NULL "
            + $"WHEN {d} = trunc({d}) THEN CASE WHEN {d} >= {ISqlDialect.MinInt64} AND {d} < {ISqlDialect.MaxInt64Exclusive} THEN CAST(CAST({d} AS BIGINT) AS VARCHAR) "
            + $"WHEN {d} >= 0 AND {d} < {ISqlDialect.MaxUInt64Exclusive} THEN CAST(CAST({d} AS UBIGINT) AS VARCHAR) END "
            + $"ELSE CASE WHEN {d} < 0 AND ({integer} > 0 OR {f} > 0) THEN '-' ELSE '' END "
            + $"|| CAST(CAST({integer} AS BIGINT) + CASE WHEN {f} = 1000000 THEN 1 ELSE 0 END AS VARCHAR) "
            + $"|| CASE WHEN {f} > 0 AND {f} < 1000000 THEN '.' || rtrim(lpad(CAST(CAST({f} AS BIGINT) AS VARCHAR), 6, '0'), '0') ELSE '' END END");
    });

    public string IntegerText(string integer) => $"CAST({integer} AS VARCHAR)";

    public string UuidText(string expression) => $"CAST({expression} AS VARCHAR)";

    public string JsonTextValue(string text, SqlType type) => JsonValue(text, "'$'", type);

    public string LookupKey(string value, string timestamp) => value;

    public string Nullable(string value) => value;

    // error() fails the statement where it is read (its message is the marker).
    public string Fail(string condition, string marker, string otherwise) => $"CASE WHEN {condition} THEN error('{marker}') ELSE {otherwise} END";

    // NOT MATERIALIZED: each use reads the source with its own conditions pushed down, rather than all of it held once.
    public string CommonRelation(string name, string select) => $"{name} AS NOT MATERIALIZED ({select})";

    // Each chunk read as a list of rows, the lists joined, one row per element. Ignoring case, each row with its position
    // (generate_subscripts beside unnest, over the list read once), and per lower-cased key the row at the least: arg_min
    // of the whole row (it skips only a NULL row, never a cell).
    public string LookupRelation(IReadOnlyList<string> chunks, int columns, string name, bool ignoreCase)
    {
        var rows = chunks.Count == 0 ? "from_json('[]', '[[\"VARCHAR\"]]')"
            : $"flatten([{string.Join(", ", chunks.Select(c => $"from_json({c}, '[[\"VARCHAR\"]]')"))}])";
        var key = ignoreCase ? $"{ToLower($"{name}_r[1]")} AS {name}_k" : $"{name}_r[1] AS {name}_k";
        var select = string.Join(", ", Enumerable.Range(0, columns).Select(i => $"{name}_r[{i + 2}] AS {name}_{i}").Prepend(key));
        var unnested = ignoreCase
            ? $"(SELECT arg_min({name}_r, {name}_i) AS {name}_r FROM (SELECT unnest({name}_l) AS {name}_r, generate_subscripts({name}_l, 1) AS {name}_i "
                + $"FROM (SELECT {rows} AS {name}_l)) GROUP BY {ToLower($"{name}_r[1]")})"
            : $"(SELECT unnest({rows}) AS {name}_r)";
        return $"(SELECT {select} FROM {unnested} AS {name}_u) AS {name}";
    }

    // Integers keep their text; a non-integer JSON number (1.0, 1e2) is keyed by its double value.
    public string JsonText(string column, string path) =>
        $"CASE json_type({column}, {path}) WHEN 'DOUBLE' THEN {NumberKey($"CAST(json_extract_string({column}, {path}) AS DOUBLE)")} "
        + $"ELSE nullif(CAST(json_extract({column}, {path}) AS VARCHAR), 'null') END";

    public string TimeBucket(string timestamp, string widthMilliseconds) =>
        $"time_bucket(to_milliseconds({widthMilliseconds}), {timestamp}, TIMESTAMPTZ '1970-01-01 00:00:00+00')";

    public SqlFragment Percentile(SqlFragment expression, string fraction) => $"quantile_cont({expression}, {fraction})";

    public SqlFragment Double(SqlFragment expression) => $"CAST({expression} AS DOUBLE)";

    // arg_min and arg_max skip rows whose value is NULL (arg_min_null keeps them), so the value is read once.
    public SqlFragment FirstValue(SqlFragment value, string order, bool last, string name) =>
        $"{(last ? "arg_max" : "arg_min")}({value}, {order})";

    public string Previous(string expression, string partition, string order) =>
        $"lag({expression}) OVER (PARTITION BY {partition} ORDER BY {order})";

    // Lists are 1-based; past the end an index reads NULL.
    public string SubtractArrays(string left, string right) =>
        $"list_transform(range(1, len({left}) + 1), lambda tql_i: {left}[tql_i] - coalesce({right}[tql_i], 0))";

    // No element-wise sum aggregate: each array unnested with its positions (0, a placeholder, so a group whose arrays
    // are all empty still has a row), summed per group, layout and position, then rebuilt in position order. The layout
    // (a list) would be hashed and compared in every unnested row as a key, so each group's layouts are numbered first
    // (tql_id) and only the number is unnested; the layout, min and max are joined back per group and number.
    public string SumArrays(string source, IReadOnlyList<string> keys, string layout, string array, string min, string max)
    {
        var k = string.Concat(keys.Select(key => key + ", "));
        var partition = keys.Count == 0 ? "" : $"PARTITION BY {string.Join(", ", keys)} ";
        var join = string.Concat(keys.Select(key => $" AND tql_g.{key} IS NOT DISTINCT FROM tql_l.{key}"));
        return $"WITH tql_p AS MATERIALIZED (SELECT {k}{layout}, {min} AS tql_lo, {max} AS tql_hi, {array} AS tql_a, "
            + $"dense_rank() OVER ({partition}ORDER BY {layout}) AS tql_id FROM {source}) "
            + $"SELECT {string.Concat(keys.Select(key => $"tql_g.{key}, "))}tql_l.{layout}, tql_g.tql_sum, tql_l.tql_min, tql_l.tql_max FROM ("
            + $"SELECT {k}tql_id, list(coalesce(tql_s, 0) ORDER BY tql_i) FILTER (WHERE tql_i > 0) AS tql_sum FROM ("
            + $"SELECT {k}tql_id, tql_i, CAST(sum(tql_v) AS DOUBLE) AS tql_s FROM ("
            + $"SELECT {k}tql_id, unnest(range(len(tql_a) + 1)) AS tql_i, unnest(list_prepend(NULL, tql_a)) AS tql_v FROM tql_p"
            + $") GROUP BY {k}tql_id, tql_i) GROUP BY {k}tql_id) AS tql_g JOIN ("
            + $"SELECT {k}tql_id, any_value({layout}) AS {layout}, min(tql_lo) AS tql_min, max(tql_hi) AS tql_max FROM tql_p GROUP BY {k}tql_id"
            + $") AS tql_l ON tql_g.tql_id = tql_l.tql_id{join}";
    }

    public string JsonTextNumber(string text) => $"TRY_CAST({text} AS DOUBLE)";

    public string JsonInteger(string column, string path, IReadOnlyList<string> keys) =>
        $"CASE WHEN json_type({column}, {path}) IN ('BIGINT', 'UBIGINT') THEN CAST(json_extract_string({column}, {path}) AS HUGEINT) END";

    public string ExactInteger(string text) => $"CAST({text} AS HUGEINT)";

    // TRY_CAST would also read text such as '1.5' or ' 1' as an integer, so only digits are cast (JSON writes none
    // with leading zeros, so 20 digits hold every integer of the range).
    public string JsonTextInteger(string text) =>
        $"CASE WHEN regexp_full_match({text}, '-?[0-9]{{1,20}}') AND TRY_CAST({text} AS HUGEINT) BETWEEN {MinInteger} AND {MaxInteger} THEN TRY_CAST({text} AS HUGEINT) END";

    private const string MinInteger = "CAST('-9223372036854775808' AS HUGEINT)", MaxInteger = "CAST('18446744073709551615' AS HUGEINT)";

    // nullif(x, 0) is CASE WHEN x = 0 THEN NULL ELSE x END with x copied, so a lambda over a one-element list reads it once.
    public SqlFragment NullIfZero(SqlFragment expression) => $"list_filter([{expression}], lambda v: v <> 0)[1]";

    public bool AggregatesOfNoRowsAreNull => true;

    // DuckDB orders NaN above every number and equal to itself; isnan(NULL) is NULL, which the filter drops too.
    public SqlFragment NullIfNaN(SqlFragment expression) => $"list_filter([{expression}], lambda v: NOT isnan(v))[1]";

    public SqlFragment IsNaN(SqlFragment expression) => $"isnan({expression})";

    public SqlFragment NullIfNotFinite(SqlFragment expression) => $"list_filter([{expression}], lambda v: isfinite(v))[1]";

    public SqlFragment Remainder(SqlFragment left, SqlFragment right) => $"list_transform([[{left}, {right}]], lambda p: p[1] - p[2] * trunc(p[1] / p[2]))[1]";

    // DuckDB compares UUIDs by their bytes.
    public string UuidOrder(string expression) => expression;

    public SqlFragment ToLower(SqlFragment text) => $"lower({text})";

    public SqlFragment ToUpper(SqlFragment text) => $"upper({text})";

    // length counts code points (length_grapheme counts what readers see as characters).
    public SqlFragment Length(SqlFragment text) => $"CAST(length({text}) AS DOUBLE)";

    // strlen counts bytes; a JSON value (in the hot table or a segment) is measured as its text.
    public string ByteLength(string text) => $"CAST(strlen(CAST({text} AS VARCHAR)) AS BIGINT)";

    public string MapByteLength(string column) =>
        $"CAST(coalesce(list_sum(list_transform(map_entries({column}), lambda tql_m: strlen(tql_m.key) + strlen(tql_m.value))), 0) AS BIGINT)";

    public SqlFragment Substring(SqlFragment text, string start, string? length) =>
        length is null ? (SqlFragment)$"substring({text}, {start})" : $"substring({text}, {start}, {length})";

    // instr counts code points from 1, and is 0 when search isn't there.
    public SqlFragment IndexOf(SqlFragment text, SqlFragment search) => $"CAST(instr({text}, {search}) - 1 AS DOUBLE)";

    public SqlFragment StartsWith(SqlFragment text, SqlFragment prefix) => $"starts_with({text}, {prefix})";

    public SqlFragment EndsWith(SqlFragment text, SqlFragment suffix) => $"suffix({text}, {suffix})";

    // Timestamps are microseconds here: their difference is exact.
    public string IntervalAtMost(string start, string end, TimeSpan length) =>
        $"(epoch_us({end}) - epoch_us({start}) <= {(length.Ticks / TimeSpan.TicksPerMicrosecond).ToString(System.Globalization.CultureInfo.InvariantCulture)})";

    // From the microseconds since the epoch, so the session's time zone (TIMESTAMPTZ parts use it) plays no part; the
    // remainder is made non-negative for times before 1970 (defensive: ingest refuses them).
    public string HourOfDay(string timestamp) =>
        $"CAST((epoch_us({timestamp}) % {MicrosecondsPerDay} + {MicrosecondsPerDay}) % {MicrosecondsPerDay} // 3600000000 AS DOUBLE)";

    // 1970-01-01 was a Thursday (4).
    public string DayOfWeek(string timestamp) =>
        $"CAST((((epoch_us({timestamp}) - (epoch_us({timestamp}) % {MicrosecondsPerDay} + {MicrosecondsPerDay}) % {MicrosecondsPerDay}) // {MicrosecondsPerDay} + 4) % 7 + 7) % 7 AS DOUBLE)";

    public string JsonTypeName(string column, string path) =>
        $"CASE json_type({column}, {path}) WHEN 'VARCHAR' THEN 'string' WHEN 'BIGINT' THEN 'number' WHEN 'UBIGINT' THEN 'number' "
        + "WHEN 'HUGEINT' THEN 'number' WHEN 'DOUBLE' THEN 'number' WHEN 'BOOLEAN' THEN 'boolean' WHEN 'NULL' THEN 'null' "
        + "WHEN 'OBJECT' THEN 'object' WHEN 'ARRAY' THEN 'array' END";

    public string JsonArrayLength(string column, string path) =>
        $"CASE WHEN json_type({column}, {path}) = 'ARRAY' THEN CAST(json_array_length({column}, {path}) AS DOUBLE) END";

    public string JsonTextArrayLength(string text) => JsonArrayLength(text, "'$'");

    public string JsonTextTypeName(string text) => JsonTypeName(text, "'$'");

    // json_type and the other JSON functions read a path where it is used.
    public SqlFragment ReadEach(IReadOnlyList<JsonRead> values, string name, Func<IReadOnlyList<JsonRead>, SqlFragment> body) => body(values);

    // list_bool_or/and of an empty list is NULL; so is the list of a value that isn't an array.
    public SqlFragment AnyElement(string column, string path, string element, SqlFragment condition) =>
        $"coalesce(list_bool_or(list_transform({Elements(column, path)}, lambda {element}: {condition})), false)";

    public SqlFragment EveryElement(string column, string path, string element, SqlFragment condition) =>
        $"(coalesce(json_type({column}, {path}), '') = 'ARRAY' AND coalesce(list_bool_and(list_transform({Elements(column, path)}, lambda {element}: {condition})), true))";

    // The elements of the JSON array at path, each a JSON value that keeps its type (1.0 stays a double, null stays JSON
    // null: a cast to JSON[] would make it SQL NULL); NULL when the value isn't an array.
    private static string Elements(string column, string path) =>
        $"CASE WHEN json_type({column}, {path}) = 'ARRAY' THEN json_extract(json_extract({column}, {path}), '$[*]') END";

    private const string MicrosecondsPerDay = "86400000000";

    // The key of double d: an integral value in the 64-bit integer range as integer text (so 1.0 groups with 1),
    // infinity as the largest finite double, anything else as its double text (shortest round trip).
    private static string NumberKey(string d) =>
        $"CASE WHEN isinf({d}) THEN CASE WHEN {d} > 0 THEN '{ISqlDialect.MaxDouble}' ELSE '-{ISqlDialect.MaxDouble}' END "
        + $"WHEN {d} = trunc({d}) AND {d} >= {ISqlDialect.MinInt64} AND {d} < {ISqlDialect.MaxInt64Exclusive} THEN CAST(CAST({d} AS BIGINT) AS VARCHAR) "
        + $"WHEN {d} = trunc({d}) AND {d} >= 0 AND {d} < {ISqlDialect.MaxUInt64Exclusive} THEN CAST(CAST({d} AS UBIGINT) AS VARCHAR) "
        + $"ELSE CAST({d} AS VARCHAR) END";

    // Makes every character literal in a LIKE ... ESCAPE '\' pattern.
    private static string EscapeLike(string text) => text
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
