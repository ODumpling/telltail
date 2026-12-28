using System.Globalization;
using System.Text.Json;
using System.Web;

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

    // A number is sent as its text (ParameterValue) and read with toFloat64, which reads it to the nearest double under
    // precise_float_parsing (ClickHouseEventStore.ReadSettings). A Float64 parameter is read with the fast parser whatever
    // that setting on 25.8, which misreads about a third of the numbers written with an exponent (9.8E-05 as
    // 0.00009800000000000001) and reads a subnormal one as 0 (#345). The conversion of a constant is folded before the
    // primary key and partitions are analysed, so they prune as with a Float64 parameter; a packed number
    // (ClickHouseParameters) is read from an Array(String) the same way.
    public string Parameter(string name, SqlType type) =>
        type == SqlType.Number ? $"toFloat64({{{name}:String}})" : $"{{{name}:{ParameterType(type)}}}";

    /// <summary>A number as text (the shortest that reads back as the same double, invariant); any other value as it is.</summary>
    public object ParameterValue(object value, SqlType type) =>
        type == SqlType.Number ? Convert.ToDouble(value, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture) : value;

    /// <summary>
    /// How many characters <paramref name="parameters"/> take in a ClickHouse HTTP request's URL, where the .NET driver
    /// sends them by default (as form data the SQL itself would be capped at <c>http_max_field_value_size</c>, 128 KiB):
    /// <c>&amp;param_name=value</c>, text escaped (backslash, quote, newline, tab) then form-URL-encoded, so a byte of text
    /// takes up to 12 characters (a backslash in a <c>LIKE</c> pattern, escaped there first) and most non-ASCII bytes 3.
    /// At least what is sent: a time counts the most a DateTime64 takes, and values the store packs into arrays past
    /// ClickHouse's field limit (<see cref="ClickHouseParameters.Pack"/>) take fewer characters than this counts for them.
    /// ClickHouse refuses a URL over 1 MiB (<c>http_max_uri_size</c>). Throws for a value of a kind the translator
    /// doesn't bind.
    /// </summary>
    public static long UrlLength(IEnumerable<SqlParameter> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        long length = 0;
        foreach (var parameter in parameters)
        {
            length += "&param_=".Length + parameter.Name.Length + Encoded(Written(parameter.Value));
        }

        return length;
    }

    // A value as the driver writes it in the URL, before encoding (a time as long as the longest).
    private static string Written(object? value) => value switch
    {
        null => "\\N",
        string text => Escaped(text),
        DateTimeOffset or DateTime => new string('x', MaxTimeLength),
        Guid id => id.ToString("D"),
        bool flag => flag ? "true" : "false",
        double or float or long or int or short or byte or ulong or uint or ushort or sbyte or decimal or Int128 or UInt128 =>
            ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
        System.Collections.IEnumerable items =>
            "[" + string.Join(",", items.Cast<object?>().Select(i => i switch
            {
                string t => $"'{Escaped(t)}'",
                Guid => $"'{Written(i)}'",
                _ => Written(i),
            })) + "]",
        _ => throw new ArgumentException($"A parameter value of type {value.GetType()} isn't one the translator binds.", nameof(value)),
    };

    /// <summary>
    /// At least <see cref="UrlLength"/> of the parameters <paramref name="node"/> (a filter or an aggregate query) binds as
    /// translated, without translating it: a walk of its nodes, each counted the most it can bind (a text character 12, a
    /// number 42, a time 56, an id 52, a property path by its keys, a regular expression's prefix 60, a word search's
    /// terms by their names (their text and pieces are at most the search text again), a piped query's lookup by its
    /// rows as sent and the bound of a limit before a later stats as a number, and 20 for any node besides). Cheap where translating
    /// is not (a filter at the term cap: tens of milliseconds and hundreds of MB on ClickHouse), and usually well under
    /// any cap: a translation is then needed only past it.
    /// </summary>
    public static long UrlLengthBound(TqlNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        long length = 0;
        var rowsCounted = new HashSet<LookupRows>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<TqlNode>();
        pending.Push(node);
        while (pending.TryPop(out var next))
        {
            length += AnyNode + next switch
            {
                // As a value or a LIKE pattern; a regular expression's prefix counted where one is built.
                StringLiteral s => Named + Characters(s.Value, TextCharacter),
                TextMatch { Operator: TextMatchOperator.Matches } or FunctionCall { Function: TqlFunction.Extract } => PatternLength,
                // Each term is bound on its own, and its ASCII piece too: the terms' text is at most the search text (counted
                // as a string literal), the pieces at most a character each of it.
                TextMatch { Operator: TextMatchOperator.Search } m => (SearchQuery.Parse(m.Pattern.Value).Count * 2 * Named) + m.Pattern.Value.Length,
                NumberLiteral n => Named + 26 + (n.IsBeyondDouble ? Named + 40 : 0),
                BooleanLiteral => Named + 5,
                UuidLiteral => Named + 36,
                TimestampLiteral or NowLiteral => Named + MaxTimeLength,
                DurationLiteral => Named + 26,
                AttributeProperty a => Path(a.Path),
                ElementProperty e => Path(e.Path),
                ResourceProperty r => Named + Characters(r.Key, TextCharacter),
                Aggregate { Percentile: not null } or Query.TimeBucket => Named + 26,

                // A lookup's rows: their chunks as sent (counted as they were made), each a parameter; once for a table looked up
                // again by the same column (the same rows, the same parameters).
                LookupStage { Rows: { } rows } when rowsCounted.Add(rows) => rows.Length + (rows.Chunks.Count * Named),

                // The bound of each limit before a later stats (its top-N), a number.
                Query.Pipeline p => p.Parts.SkipLast(1).Count(part => part.Limit is not null) * (Named + 26),
                _ => 0,
            };
            foreach (var child in TqlTree.Children(next))
            {
                pending.Push(child);
            }
        }

        return length;
    }

    // Each node may bind a little besides (a level's rank); a parameter's name and its &param_ and =; the most
    // RegexPattern adds to a pattern, as sent.
    private const int AnyNode = 20;
    private const int Named = 16;
    private const int PatternLength = 60;

    // A path as JSON (["a","b"]), its brackets and each key's quotes and comma percent-encoded.
    private static long Path(IReadOnlyList<string> keys) => Named + 6 + keys.Sum(k => 9 + Characters(k, KeyCharacter));

    private static long Characters(string text, Func<char, int> each)
    {
        long length = 0;
        foreach (var c in text)
        {
            length += each(c);
        }

        return length;
    }

    // As text sent: a backslash 12 (doubled for LIKE, again by the driver, then %5C each), _ 7 (escaped for LIKE),
    // ' 6 (\' by the driver), newline and tab 4, other ASCII punctuation 3, a non-ASCII character 9 (three UTF-8 bytes,
    // %XX each; half of a pair's four), and what the URL keeps as is 1.
    private static int TextCharacter(char c) => c switch
    {
        '\\' => 12,
        '_' => 7,
        '\'' => 6,
        '\n' or '\t' => 4,
        _ when char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '.' or '!' or '*' or '(' or ')' => 1,
        _ when char.IsAscii(c) => 3,
        _ => 9,
    };

    // In a JSON path: what JSON writes as \uXXXX (non-ASCII, HTML-sensitive and control characters) or \\ takes up to 12
    // once the driver doubles its backslash and the URL encodes it; letters, digits, space and -_. 1.
    private static int KeyCharacter(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.' ? 1 : 12;

    // 2026-12-03 00:00:00.0000000 with its space and colons encoded, rounded up.
    private const int MaxTimeLength = 40;

    private static string Escaped(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\t", "\\t", StringComparison.Ordinal);

    private static int Encoded(string text) => HttpUtility.UrlEncode(text).Length;

    public string TimeBound(string placeholder, DateTimeOffset value) => Bound(placeholder, value);

    /// <summary>
    /// A timestamp bound, as compared with a column the tables partition by toDate(). Stored times are always in the range
    /// a Date holds (1970-01-01 to 2149-06-06; ingest refuses others), but a bound outside it, such as now() - 36525d,
    /// wraps around in toDate(), and partition pruning would skip every partition that matches. identity() keeps such a
    /// bound out of the pruning; a bound inside the range still prunes.
    /// </summary>
    public static string Bound(string placeholder, DateTimeOffset value) =>
        value >= DateRangeStart && value < DateRangeEnd ? placeholder : $"identity({placeholder})";

    private static readonly DateTimeOffset DateRangeStart = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset DateRangeEnd = new(2149, 6, 7, 0, 0, 0, TimeSpan.Zero);

    public string JsonPath(IReadOnlyList<string> keys) => JsonSerializer.Serialize(keys);

    // Each of these reads the value's raw text once (ReadOnce), and tests it as r.
    public string JsonValue(string column, string path, SqlType type) => ReadOnce(column, path, r => type switch
    {
        SqlType.String => $"if(JSONType({r}) = 'String' AND startsWith({r}, '\"'), JSONExtractString({r}), NULL)",
        SqlType.Number => $"multiIf(JSONType({r}) IN ('Int64', 'UInt64', 'Double'), JSONExtractFloat({r}), {Overflowed(r)}, toFloat64OrNull({r}), NULL)",
        SqlType.Boolean => $"if(JSONType({r}) = 'Bool', JSONExtractBool({r}) = 1, NULL)",
        _ => throw new NotSupportedException($"JSON values are never compared as {type}."),
    });

    // The member's name itself: the JSON functions take a key as an argument and find the first member of that name, as
    // JSONExtractRaw does in a path's walk (Raw). A string has nothing for Repair to change, and a column that isn't an
    // object (or that the parser can't read) has no member ('Null'), where the walk finds nothing (''). As in JsonValue,
    // a string is read only from text that starts with a quote: ClickHouse 26.x calls a whole number too large for 64 bits
    // a string (#327).
    public string JsonMember(string key) => key;

    public string JsonMemberString(string column, string member) =>
        $"if(JSONType({column}, {member}) = 'String' AND startsWith(JSONExtractRaw({column}, {member}), '\"'), JSONExtractString({column}, {member}), NULL)";

    // expression of the raw text at path in column, walked once (a filter at the length limit repeats paths hundreds of
    // times) as tql_r; a value ReadEach read is walked already.
    private static string ReadOnce(string column, string path, Func<string, string> expression) => path switch
    {
        ReadText or ReadExact => expression(Raw(column, path)),
        _ => $"arrayMap(tql_r -> {expression("tql_r")}, [{Raw(column, path)}])[1]",
    };

    // The path of a value ReadEach read (no placeholder is either): its column holds the raw text (ReadText), or
    // (ReadExact) a tuple of the raw text and the value as JsonInteger reads it.
    private const string ReadText = "";
    private const string ReadExact = "()";

    // Each value is walked once, into a lambda parameter (name_0, name_1, ...); one read with JsonInteger is walked with
    // the positions that needs, into (raw text, exact integer or NULL).
    public SqlFragment ReadEach(IReadOnlyList<JsonRead> values, string name, Func<IReadOnlyList<JsonRead>, SqlFragment> body)
    {
        var parameters = values.Select((_, i) => $"{name}_{i}").ToList();
        var read = values.Select((v, i) => new JsonRead(parameters[i], v.Keys is null ? ReadText : ReadExact, v.Keys)).ToList();
        var arrays = values.Select(v => v.Keys is null ? Raw(v.Column, v.Path) : Exact(v.Column, v.Path, v.Keys, integer => $"(tupleElement(t, 1), {integer})"));
        var lambda = parameters.Count == 1 ? parameters[0] : $"({string.Join(", ", parameters)})";
        return $"arrayMap({lambda} -> {body(read)}, {string.Join(", ", arrays.Select(a => $"[{a}]"))})[1]";
    }

    public SqlFragment Let(SqlFragment value, string name, Func<string, SqlFragment> body) =>
        SqlText.IsSimple(value) ? body(value.ToString()) : $"arrayMap({name} -> {body(name)}, [{value}])[1]";

    public string MapValue(string column, string key) => $"if(mapContains({column}, {key}), {column}[{key}], NULL)";

    // A missing path yields empty text, whose JSONType is 'Null' like a JSON null's (but not an Overflowed number's).
    public string JsonIsNull(string column, string path) =>
        ReadOnce(column, path, r => $"JSONType({r}) = 'Null' AND NOT match({r}, '^-?[0-9]+$')");

    // JSONExtractKeys gives the object's member names unescaped. It gives [] for text that isn't a JSON object, and (before
    // 26.x) for one its parser can't read (a number beyond 64 bits or the double range, nesting past 1024), which keeps the
    // row, as JSONExtractRaw's empty text kept it for has() and typeof() before #431: the store writes only text it reads
    // (ClickHouseEventStore.AttributesJson rewrites such numbers; ingest caps nesting).
    public string JsonHasNoKey(string column, IReadOnlyList<string> keys) => keys.Count == 0
        ? "true"
        : $"NOT hasAny(JSONExtractKeys({column}), [{string.Join(", ", keys)}])";

    public string LikePattern(string pattern) => string.Join('%', pattern.Split('%').Select(EscapeLike));

    public SqlFragment Like(SqlFragment expression, string pattern) => $"{expression} LIKE {pattern}";

    public SqlFragment ContainsIgnoreCase(SqlFragment expression, string text) => $"position({Lower(expression)}, {Lower(text)}) > 0";

    // A ClickHouse string literal: its backslashes doubled.
    private static readonly string Separators = "'" + SearchQuery.Separators.Replace("\\", "\\\\", StringComparison.Ordinal) + "'";

    public SqlFragment SearchWords(SqlFragment text) => $"replaceRegexpAll({Lower(text)}, {Separators}, ' ')";

    // The term's words as SearchWords writes them, without a space first or last ('' when it has none).
    private static string TermWords(string term) => $"trimBoth(replaceRegexpAll({Lower(term)}, {Separators}, ' '))";

    // concat of a NULL is NULL, so a term without words matches nothing.
    public SqlFragment SearchPhrase(string words, string term, bool prefix) =>
        $"position(concat(' ', {words}, ' '), concat(' ', nullIf({TermWords(term)}, ''){(prefix ? "" : ", ' '")})) > 0";

    // As DuckDbDialect's (each word written as ASCII, a byte per code point, for editDistance, which counts bytes;
    // editDistanceUTF8 is from ClickHouse 24.6). extractAll(x, '.') takes each code point (ClickHouse's . also matches
    // \n, which words never hold). A NULL value has no words; lengths are signed before they are subtracted.
    public SqlFragment SearchFuzzy(string words, string term, int distance, string name)
    {
        var w = name + "w";
        return Let(TermWords(term), name + "t", t =>
            $"({t} != '' AND arrayExists({w} -> {w} != '' AND abs(toInt64(lengthUTF8({w})) - toInt64(lengthUTF8({t}))) <= {distance} "
            + $"AND editDistance({Positions(w, t, name + "c")}, {Positions(t, t, name + "d")}) <= {distance}, splitByChar(' ', ifNull({words}, ''))))");
    }

    // The ASCII form of word: each code point as char(64 + its first position in term), 64 ('@') when it isn't there.
    private static string Positions(string word, string term, string c) =>
        $"arrayStringConcat(arrayMap({c} -> char(64 + indexOf(extractAll({term}, '.'), {c})), extractAll({word}, '.')))";

    // ClickHouse turns RE2's dot_nl on; (?-s) puts it back (a later (?s) in the pattern still turns it on). Its
    // required-substring analysis (the match prefilter and the message skip index) misreads some patterns ([^]a]a,
    // \x41, \pLé, a multi-byte character before ?) and skips values that match; a never-matching alternative with no
    // text (\b\B) leaves it no required substring, so it is off. It goes first: the analysis can lose its place in
    // the pattern ([^])] reads as the group's end) and never see a later branch.
    public string RegexPattern(string pattern) => $"(?-s)\\b\\B|(?:{pattern})";

    public SqlFragment Matches(SqlFragment expression, string pattern) => $"match({expression}, {pattern})";

    // extract takes the first capturing group, or the whole match without one (RegexPattern adds no group), and
    // regexpExtract the group of its number; they give '' when nothing matches, so whether it matches is tested first, on
    // the text read once. The group number is ours, not query text.
    public SqlFragment Extract(SqlFragment expression, string pattern, int group, string name) =>
        Let(expression, name, text => group <= 1
            ? $"if(match({text}, {pattern}), extract({text}, {pattern}), NULL)"
            : $"if(match({text}, {pattern}), regexpExtract({text}, {pattern}, {group}), NULL)");

    // The pattern is ours (not query text). toFloat64OrNull parses to the nearest double with precise_float_parsing, which
    // the store reads with (ClickHouseEventStore.ReadSettings; 25.8's fast parsing is off for some numbers); one past the
    // range is infinite.
    public SqlFragment ToNumber(SqlFragment expression, string name) => Let(expression, name, text =>
        NullIfNotFinite($"if(match({text}, '^{ISqlDialect.NumberPattern}$'), toFloat64OrNull({text}), NULL)"));

    // As TqlText.Number: a whole number by NumberKey's integer text, any other from its integer part i and fraction f (see
    // TqlText.Number), each converted to an integer first, f's trailing zeros trimmed off. Inside a lambda, multiIf runs
    // every branch on every value, and converting infinity or NaN to an integer is an error, so the conversions read s:
    // the number where it is finite, else 0 (and NULL never, so no infinity is left under a NULL either). A finite one
    // past an integer type converts without an error (to a value no branch it is in gives).
    public SqlFragment NumberText(SqlFragment number, string name) => Let(number, name, d =>
        Let($"if(isFinite({d}), {d}, 0)", name + "s", s =>
        {
            var size = $"abs({s})";
            var integer = $"trunc({size})";
            return Let($"floor(({size} - {integer}) * toFloat64(1000000) + toFloat64(0.5))", name + "f", f =>
                $"multiIf(isNull({d}) OR NOT isFinite({d}), NULL, "
                + $"{d} = trunc({d}), multiIf({d} >= {ISqlDialect.MinInt64} AND {d} < {ISqlDialect.MaxInt64Exclusive}, toString(toInt64({s})), "
                + $"{d} >= 0 AND {d} < {ISqlDialect.MaxUInt64Exclusive}, toString(toUInt64({s})), NULL), "
                + $"concat(if({d} < 0 AND ({integer} > 0 OR {f} > 0), '-', ''), toString(toInt64({integer}) + if({f} = 1000000, 1, 0)), "
                + $"if({f} > 0 AND {f} < 1000000, concat('.', replaceRegexpOne(leftPad(toString(toInt64({f})), 6, '0'), '0+$', '')), '')))");
        }));

    public string IntegerText(string integer) => $"toString({integer})";

    public string UuidText(string expression) => $"toString({expression})";

    public string JsonTextValue(string text, SqlType type) => JsonValue(text, ReadText, type);

    // ClickHouse folds a constant join key (if with a constant condition drops the branch that reads the event) and then
    // can't tell which side it belongs to (INVALID_JOIN_ON_EXPRESSION): the condition on the event's time keeps it the event's.
    public string LookupKey(string value, string timestamp) => $"if({timestamp} = {timestamp}, {value}, NULL)";

    // A left join fills a column that isn't nullable with its type's default (join_use_nulls is off).
    public string Nullable(string value) => $"toNullable({value})";

    // throwIf fails the statement where it is read (its message is the marker); 0 where it doesn't. Read first: and reads
    // its other arguments only where the ones before are true.
    public string Fail(string condition, string marker, string otherwise) =>
        $"throwIf({condition}, '{marker}') = 0" + (otherwise == "true" ? "" : $" AND ({otherwise})");

    // (ClickHouse writes a common table expression out where it is used.)
    public string CommonRelation(string name, string select) => $"{name} AS ({select})";

    // Each chunk read as an array of rows, the arrays joined, one row per element. Ignoring case, each row with its
    // position (ARRAY JOIN of the rows and arrayEnumerate of them, read once), and per lower-cased key the row at the
    // least: argMin of the whole row (an array is never NULL, so no row is skipped).
    public string LookupRelation(IReadOnlyList<string> chunks, int columns, string name, bool ignoreCase)
    {
        const string Type = "'Array(Array(Nullable(String)))'";
        var rows = chunks.Count == 0 ? $"JSONExtract('[]', {Type})" : $"arrayConcat({string.Join(", ", chunks.Select(c => $"JSONExtract({c}, {Type})"))})";
        var key = ignoreCase ? $"{Lower($"{name}_r[1]")} AS {name}_k" : $"{name}_r[1] AS {name}_k";
        var select = string.Join(", ", Enumerable.Range(0, columns).Select(i => $"{name}_r[{i + 2}] AS {name}_{i}").Prepend(key));
        var unnested = ignoreCase
            ? $"(SELECT argMin({name}_e, {name}_i) AS {name}_r FROM (SELECT {rows} AS {name}_l) ARRAY JOIN {name}_l AS {name}_e, arrayEnumerate({name}_l) AS {name}_i "
                + $"GROUP BY {Lower($"{name}_e[1]")})"
            : $"(SELECT arrayJoin({rows}) AS {name}_r)";
        return $"(SELECT {select} FROM {unnested}) AS {name}";
    }

    // JSONExtractRaw re-serializes compactly, so equal values give equal text, and a double that is a whole number
    // becomes an integer (1.0 → 1, -0.0 → -0, written as 0 here); other numbers are keyed like the embedded store's.
    // An object or array holding a whole double of 2^64 to 1e21 has it with a fraction (see Repair).
    public string JsonText(string column, string path) => ReadOnce(column, path, r =>
        $"multiIf(JSONType({r}) = 'Double', {NumberKey($"JSONExtractFloat({r})")}, {Overflowed(r)}, {NumberKey($"toFloat64OrNull({r})")}, "
        + $"JSONType({r}) = 'Null', NULL, JSONType({r}) = 'Int64', toString(JSONExtractInt({r})), {r})");

    // A whole double from 2^64 to 1e21 (1e20) re-serializes as plain digits that no 64-bit integer holds: JSONType reads
    // them as 'Null' up to ClickHouse 25.x, and as 'String' from 26.x (#327), so they are told by their digits and by
    // not being one of its 64-bit integers (JsonValue reads a string only from text that starts with a quote). Missing
    // values and JSON null are never digits.
    private static string Overflowed(string raw) => $"JSONType({raw}) NOT IN ('Int64', 'UInt64') AND match({raw}, '^-?[0-9]+$')";

    // Millisecond intervals are counted from the Unix epoch.
    public string TimeBucket(string timestamp, string widthMilliseconds) =>
        $"toStartOfInterval({timestamp}, toIntervalMillisecond({widthMilliseconds}))";

    // Linear interpolation between the closest ranks, like the SQL standard's percentile_cont, as lo + d * (hi - lo)
    // over the sorted values (bound to s), which rounds like the embedded store. groupArray skips NULLs.
    public SqlFragment Percentile(SqlFragment expression, string fraction)
    {
        var rank = $"(length(s) - 1) * {fraction}";
        var lo = $"s[toUInt64(floor({rank})) + 1]";
        var hi = $"s[toUInt64(ceil({rank})) + 1]";
        return $"arrayMap(s -> if(empty(s), NULL, {lo} + ({rank} - floor({rank})) * ({hi} - {lo})), [arraySort(groupArray({expression}))])[1]";
    }

    // A number Parameter placed is a Float64 already.
    public SqlFragment Double(SqlFragment expression) => IsNumberParameter(expression) ? expression : $"toFloat64({expression})";

    // Whether expression is what Parameter writes for a number: toFloat64 of a bare placeholder.
    private static bool IsNumberParameter(SqlFragment expression)
    {
        if (expression.Length > 128)
        {
            return false;
        }

        var text = expression.ToString();
        return text.StartsWith("toFloat64({", StringComparison.Ordinal) && text.EndsWith(":String})", StringComparison.Ordinal)
            && SqlText.IsSimple(text["toFloat64(".Length..^1]);
    }

    // toNullable: over no rows, -If gives NULL only for a Nullable value (else the type's default, such as ''). An
    // expression is read once, as an alias the condition uses.
    public SqlFragment FirstValue(SqlFragment value, string order, bool last, string name) => SqlText.IsSimple(value)
        ? (SqlFragment)$"{(last ? "argMaxIf" : "argMinIf")}(toNullable({value}), {order}, {value} IS NOT NULL)"
        : $"{(last ? "argMaxIf" : "argMinIf")}(toNullable({value}) AS {name}, {order}, {name} IS NOT NULL)";

    // lagInFrame reads within the frame, so the frame holds the previous row: that row and this one, no more. A frame from
    // the partition's start would keep every row of the partition (a series' points) in memory until its end (#320).
    public string Previous(string expression, string partition, string order) =>
        $"lagInFrame({expression}, 1) OVER (PARTITION BY {partition} ORDER BY {order} {ISqlDialect.PreviousFrame})";

    // Past the end an index reads the type's default, 0.
    public string SubtractArrays(string left, string right) =>
        $"arrayMap(tql_i -> {left}[tql_i] - {right}[tql_i], arrayEnumerate({left}))";

    // sumForEach keeps one running array per group; Int64 sums would wrap, so the elements are summed as Float64.
    public string SumArrays(string source, IReadOnlyList<string> keys, string layout, string array, string min, string max)
    {
        var k = string.Concat(keys.Select(key => key + ", "));
        return $"SELECT {k}{layout}, sumForEach(arrayMap(tql_x -> toFloat64(tql_x), {array})) AS tql_sum, min({min}) AS tql_min, max({max}) AS tql_max "
            + $"FROM {source} GROUP BY {k}{layout}";
    }

    public string JsonTextNumber(string text) => $"toFloat64OrNull({text})";

    // The leaf's type is read from the column itself: JSONExtractRaw writes a whole double as an integer (1.0 → 1),
    // also inside an object or array it returns, so no text it returns tells 9007199254740992.0 (a double) from
    // 9007199254740992. JSONType takes the path as arguments, so each key becomes the position of its value in its
    // parent (an element's index + 1; a member's place among the keys, the first of equal ones), found walking the
    // returned text (which keeps order and keys), and the positions are passed as one argument each (0: missing). The
    // same walk gives the leaf's text, as Raw does.
    public string JsonInteger(string column, string path, IReadOnlyList<string> keys) => path switch
    {
        ReadExact => $"tupleElement({column}, 2)",
        ReadText => throw new InvalidOperationException("A value ReadEach read without its keys is never read as an exact integer."),
        _ => Exact(column, path, keys, integer => integer),
    };

    // result of the exact integer (Int128, or NULL), with the walk as t (its leaf's text as tupleElement(t, 1)).
    private static string Exact(string column, string path, IReadOnlyList<string> keys, Func<string, string> result)
    {
        var walk = $"arrayFold((acc, k) -> ({ExactStep}, arrayPushBack(acc.2, multiIf(JSONType(acc.1) = 'Array', "
            + $"if({IsIndex("k")}, toInt64OrZero(k) + 1, 0), JSONType(acc.1) = 'Object', toInt64(indexOf(JSONExtractKeys(acc.1), k)), 0))), "
            + $"JSONExtract({path}, 'Array(String)'), ({column}, emptyArrayInt64()))";
        var positions = "tupleElement(t, 2)";
        var arguments = string.Concat(Enumerable.Range(1, keys.Count).Select(i => $", {positions}[{i}]"));
        var type = $"if(has({positions}, 0), '', toString(JSONType({column}{arguments})))";
        return $"arrayMap(t -> {result($"if({type} IN ('Int64', 'UInt64'), toInt128OrNull(tupleElement(t, 1)), NULL)")}, [{walk}])[1]";
    }

    public string ExactInteger(string text) => $"toInt128({text})";

    // A double of 2^64 or more is written as its digits (18446744073709552000), so the range is checked too.
    public string JsonTextInteger(string text) =>
        $"if(match({text}, '^-?[0-9]{{1,20}}$') AND toInt128OrNull({text}) BETWEEN toInt128('-9223372036854775808') AND toInt128('18446744073709551615'), toInt128OrNull({text}), NULL)";

    public SqlFragment NullIfZero(SqlFragment expression) => $"nullIf({expression}, 0)";

    // Of a type that can't be NULL, they are its default (0), or NaN (an average); arithmetic inside them may be moved
    // out (min(x + 1) is min(x) + 1: 1).
    public bool AggregatesOfNoRowsAreNull => false;

    // isNaN(NULL) is NULL, which arrayFilter drops; [1] of an empty Array(Nullable(Float64)) is NULL.
    public SqlFragment NullIfNaN(SqlFragment expression) => $"arrayFilter(v -> NOT isNaN(v), [toNullable({expression})])[1]";

    public SqlFragment IsNaN(SqlFragment expression) => $"isNaN({expression})";

    public SqlFragment NullIfNotFinite(SqlFragment expression) => $"arrayFilter(v -> isFinite(v), [toNullable({expression})])[1]";

    // The same steps as the other backends, rather than ClickHouse's own %.
    public SqlFragment Remainder(SqlFragment left, SqlFragment right) =>
        $"arrayMap((a, b) -> a - b * trunc(a / b), [toNullable({left})], [toNullable({right})])[1]";

    // ClickHouse compares UUIDs by their two 64-bit halves in its internal byte order; the text orders by the bytes.
    public string UuidOrder(string expression) => $"toString({expression})";

    public SqlFragment ToLower(SqlFragment text) => Lower(text);

    public SqlFragment ToUpper(SqlFragment text) => Upper(text);

    public SqlFragment Length(SqlFragment text) => $"toFloat64(lengthUTF8({text}))";

    // length counts bytes.
    public string ByteLength(string text) => $"toInt64(length({text}))";

    public string MapByteLength(string column) =>
        $"toInt64(arraySum(tql_k -> length(tql_k), mapKeys({column})) + arraySum(tql_v -> length(tql_v), mapValues({column})))";

    public SqlFragment Substring(SqlFragment text, string start, string? length) =>
        length is null ? (SqlFragment)$"substringUTF8({text}, {start})" : $"substringUTF8({text}, {start}, {length})";

    // positionUTF8 counts code points from 1, and is 0 when search isn't there.
    public SqlFragment IndexOf(SqlFragment text, SqlFragment search) => $"(toFloat64(positionUTF8({text}, {search})) - 1)";

    public SqlFragment StartsWith(SqlFragment text, SqlFragment prefix) => $"startsWith({text}, {prefix})";

    public SqlFragment EndsWith(SqlFragment text, SqlFragment suffix) => $"endsWith({text}, {suffix})";

    // In nanoseconds, the precision of the metric points' DateTime64(9) columns: microseconds, each rounded down, could make
    // a span a little over the length come out at it.
    public string IntervalAtMost(string start, string end, TimeSpan length) =>
        $"(toUnixTimestamp64Nano({end}) - toUnixTimestamp64Nano({start}) <= {(length.Ticks * 100).ToString(CultureInfo.InvariantCulture)})";

    // The timestamp column is in UTC.
    public string HourOfDay(string timestamp) => $"toFloat64(toHour({timestamp}))";

    // toDayOfWeek is 1 (Monday) to 7 (Sunday).
    public string DayOfWeek(string timestamp) => $"toFloat64(toDayOfWeek({timestamp}) % 7)";

    // The raw text is read once: empty when missing, digits JSONType can't read when a whole number overflowed.
    public string JsonTypeName(string column, string path) => ReadOnce(column, path, r =>
        $"multiIf({r} = '', NULL, {Overflowed(r)}, 'number', JSONType({r}) = 'String', 'string', "
        + $"JSONType({r}) IN ('Int64', 'UInt64', 'Double'), 'number', JSONType({r}) = 'Bool', 'boolean', JSONType({r}) = 'Null', 'null', "
        + $"JSONType({r}) = 'Object', 'object', JSONType({r}) = 'Array', 'array', NULL)");

    public string JsonArrayLength(string column, string path) =>
        ReadOnce(column, path, r => $"if(JSONType({r}) = 'Array', toFloat64(JSONLength({r})), NULL)");

    public string JsonTextArrayLength(string text) => JsonArrayLength(text, ReadText);

    public string JsonTextTypeName(string text) => JsonTypeName(text, ReadText);

    // JSONExtractArrayRaw gives each element's raw text ([] for a value that isn't an array). Like JSONExtractRaw, it
    // writes a whole double as an integer (1.0 → 1); ingest stores no whole double that an exact integer comparison
    // (JsonInteger) could then read differently (see EventNormalizer: those of 2^53 to 2^64 in size become integers).
    public SqlFragment AnyElement(string column, string path, string element, SqlFragment condition) =>
        $"arrayExists({element} -> {condition}, {Elements(Raw(column, path))})";

    // The array is read once, as {element}_a: unique at each depth (the condition can hold another [*], or a value read
    // as tql_r), since the old analyzer (allow_experimental_analyzer = 0) binds a lambda inside one of the same name wrongly.
    public SqlFragment EveryElement(string column, string path, string element, SqlFragment condition) =>
        $"arrayMap({element}_a -> JSONType({element}_a) = 'Array' AND arrayAll({element} -> {condition}, {Elements($"{element}_a")}), [{Raw(column, path)}])[1]";

    // The raw text of each element of the array json (none when it isn't one), repaired (see Repair).
    private static string Elements(string json) => $"arrayMap(tql_x -> {RepairedElement}, JSONExtractArrayRaw({json}))";

    // The type of the placeholder a value of type is bound to (a number is sent as text, see Parameter).
    internal static string ParameterType(SqlType type) => type switch
    {
        SqlType.String or SqlType.Number => "String",
        SqlType.Boolean => "Bool",
        SqlType.Integer => "Int64",
        SqlType.Timestamp => TimestampType,
        SqlType.Uuid => "UUID",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    // The raw JSON text at the path (a placeholder holding a JSON array of keys); empty when missing. Like a JSON
    // Pointer, a key steps into an array when it is a canonical index (0, 1, ... without leading zeros);
    // JSONExtractRaw counts array elements from 1.
    private static string Raw(string column, string path) => path switch
    {
        ReadText => column,
        ReadExact => $"tupleElement({column}, 1)",
        _ => Fold(column, $"JSONExtract({path}, 'Array(String)')"),
    };

    // The raw JSON at keys (an Array(String) expression) in column, '' where there is none.
    private static string Fold(string column, string keys) => $"arrayFold((acc, k) -> {FoldStep}, {keys}, {column})";

    // Text every walk of a path writes the same, written once: the repaired element tql_x, and the step of a walk from
    // acc (Fold) or acc.1 (Exact) to key k.
    private static readonly string RepairedElement = Repair("tql_x");
    private static readonly string FoldStep = Step("acc", "k");
    private static readonly string ExactStep = Step("acc.1", "k");

    // The raw JSON at key in the raw JSON json, repaired (see Repair).
    private static string Step(string json, string key) =>
        $"arrayMap(tql_x -> {RepairedElement}, [if(JSONType({json}) = 'Array', if({IsIndex(key)}, JSONExtractRaw({json}, toInt64OrZero({key}) + 1), ''), JSONExtractRaw({json}, {key}))])[1]";

    // JSONExtractRaw (and JSONExtractArrayRaw) re-serialize what they return, and write a whole double from 2^64 to
    // 1e21 in size as plain digits (1e20 → 100000000000000000000; below -2^63, from -1e21), which their JSON parser
    // doesn't read back as that number: up to ClickHouse 25.x an object or array holding one reads as nothing, so a path
    // through it finds nothing (#218); from 26.x it reads, but the number reads as a string ("100000000000000000000"
    // once extracted again, #327). Such a number in an object or array gets a fraction (100000000000000000000.0), which
    // reads as the same double on both; strings (from a quote to the next unescaped quote, as ClickHouse writes them) and
    // every other number are kept. Only an object or array where a value starts (after ':', ',' or '[', as the text is
    // compact) with 20 digits, or '-' and 19, is split up: every one holding such a number, and few others (a UInt64 of
    // 20 digits or an Int64 of -19, such text inside a string), which come out as they went in. Ids of 19 digits, as
    // strings, keys or 64-bit integers, aren't. A bare number is left as it is, for Overflowed.
    private static string Repair(string json) =>
        $$"""if(match({{json}}, '^[\\[{]') AND match({{json}}, '[:,\\[](?:-[0-9]{19}|[0-9]{20})'), arrayStringConcat(arrayMap(tql_t -> if(match(tql_t, '^-?[0-9]{19,}$') AND isNull(if(startsWith(tql_t, '-'), toString(toInt64OrNull(tql_t)), toString(toUInt64OrNull(tql_t)))), concat(tql_t, '.0'), tql_t), extractAll({{json}}, '"(?:[^"\\\\]|\\\\.)*"|-?[0-9][0-9.eE+-]*|[^"0-9-]+'))), {{json}})""";

    // Whether key is an array index: canonical (0, 1, ... without leading zeros), and below 2^31 - 1, since the JSON
    // functions take an index as a 32-bit int (no array has that many elements).
    private static string IsIndex(string key) => $"match({key}, '^(0|[1-9][0-9]{{0,9}})$') AND toInt64OrZero({key}) < 2147483647";

    // The key of double d, exactly as DuckDbDialect's: an integral value in the 64-bit integer range as integer text,
    // infinity as the largest finite double, anything else as its double text.
    private static string NumberKey(string d) =>
        $"multiIf(isInfinite({d}), if({d} > 0, '{ISqlDialect.MaxDouble}', '-{ISqlDialect.MaxDouble}'), "
        + $"{d} = trunc({d}) AND {d} >= {ISqlDialect.MinInt64} AND {d} < {ISqlDialect.MaxInt64Exclusive}, toString(toInt64({d})), "
        + $"{d} = trunc({d}) AND {d} >= 0 AND {d} < {ISqlDialect.MaxUInt64Exclusive}, toString(toUInt64({d})), "
        + $"toString({d}))";

    /// <summary>
    /// Lower-cases text one code point at a time (simple case mapping), as <c>ci_contains</c> does: lowerUTF8 applies the
    /// full mapping, which differs only for U+0130 (to i plus a combining dot) and a word-final capital sigma (to ς).
    /// </summary>
    public static SqlFragment Lower(SqlFragment expression) => $"lowerUTF8(replaceAll(replaceAll({expression}, 'İ', 'I'), 'Σ', 'σ'))";

    /// <summary>
    /// Upper-cases text one code point at a time, as <c>upper()</c> does, with the server's own Unicode data (which may
    /// turn one code point into several).
    /// </summary>
    public static SqlFragment Upper(SqlFragment expression) => $"upperUTF8({expression})";

    // Makes every character literal in a LIKE pattern (backslash is the escape character).
    private static string EscapeLike(string text) => text
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);
}
