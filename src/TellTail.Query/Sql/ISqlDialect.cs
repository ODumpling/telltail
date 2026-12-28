namespace TellTail.Query.Sql;

/// <summary>Value types a translated filter binds and compares.</summary>
public enum SqlType
{
    String,
    Number,
    Boolean,
    Integer,
    Timestamp,
    Uuid,
}

/// <summary>
/// The JSON value at <paramref name="Path"/> (a placeholder) in <paramref name="Column"/>, as the JSON functions of
/// <see cref="ISqlDialect"/> take them; <paramref name="Keys"/> are the path's keys when it is also read with
/// <see cref="ISqlDialect.JsonInteger"/>, else null (see <see cref="ISqlDialect.ReadEach"/>).
/// </summary>
public sealed record JsonRead(string Column, string Path, IReadOnlyList<string>? Keys);

/// <summary>
/// The backend-specific SQL that <see cref="SqlTranslator"/> needs. Everything else (boolean structure,
/// comparison semantics, the column layout of the logical event schema) is shared.
/// </summary>
/// <remarks>
/// SQL that can hold a TQL expression or condition, of any size, is a <see cref="SqlFragment"/> (as an argument, and
/// the result of a method that takes one), so the SQL of a filter is copied once rather than at each level it nests
/// (#322). Names, placeholders, values to bind and other SQL are text.
/// </remarks>
public interface ISqlDialect
{
    /// <summary>
    /// SQL that reads the bound parameter <paramref name="name"/> holding a <paramref name="type"/> value: its placeholder, or
    /// an expression of it (ClickHouse reads a number as <c>toFloat64</c> of its text, see <see cref="ParameterValue"/>).
    /// </summary>
    string Parameter(string name, SqlType type);

    /// <summary>
    /// What to bind to <see cref="Parameter"/>'s placeholder for <paramref name="value"/> of <paramref name="type"/>
    /// (ClickHouse sends a number as text, to read it exactly).
    /// </summary>
    object ParameterValue(object value, SqlType type);

    /// <summary>
    /// A timestamp <paramref name="placeholder"/> holding <paramref name="value"/>, as compared with a timestamp column.
    /// </summary>
    string TimeBound(string placeholder, DateTimeOffset value);

    /// <summary>
    /// The path value (bound as a <see cref="SqlType.String"/> parameter, never inlined) that addresses
    /// <paramref name="keys"/>, outermost first, inside a JSON column.
    /// </summary>
    string JsonPath(IReadOnlyList<string> keys);

    /// <summary>
    /// SQL expression for the JSON value at <paramref name="path"/> (a placeholder) in <paramref name="column"/>
    /// as <paramref name="type"/>; NULL when the path is missing or holds another JSON type.
    /// </summary>
    string JsonValue(string column, string path, SqlType type);

    /// <summary>
    /// The value to bind (as a <see cref="SqlType.String"/> parameter, never inlined) for the top-level member named
    /// <paramref name="key"/> of a JSON object, read with <see cref="JsonMemberString"/>.
    /// </summary>
    string JsonMember(string key);

    /// <summary>
    /// SQL expression for the string value of a top-level member of the JSON object in <paramref name="column"/>
    /// (<paramref name="member"/> a placeholder bound to <see cref="JsonMember"/>'s value); NULL when the member is
    /// missing or isn't a JSON string. The same as <see cref="JsonValue"/> as a <see cref="SqlType.String"/> at the path
    /// of that one key, without the walk a path of any length takes: far less to plan where many are read in one query.
    /// </summary>
    string JsonMemberString(string column, string member);

    /// <summary>
    /// SQL expression: the text value of <paramref name="key"/> (a placeholder bound to a <see cref="SqlType.String"/>)
    /// in the text-to-text map <paramref name="column"/>; NULL when the key is missing.
    /// </summary>
    string MapValue(string column, string key);

    /// <summary>SQL condition: the path is missing from <paramref name="column"/> or holds JSON null.</summary>
    string JsonIsNull(string column, string path);

    /// <summary>
    /// SQL condition: the JSON object in <paramref name="column"/> has none of the top-level <paramref name="keys"/>
    /// (placeholders, each bound to a <see cref="SqlType.String"/> key: never inlined), whatever their values, a JSON null
    /// too. One read of the object's keys per row, however many keys
    /// (<see cref="AttributesAbsent"/>). Keys compare ordinally, as the object's unescaped member names.
    /// </summary>
    string JsonHasNoKey(string column, IReadOnlyList<string> keys);

    /// <summary>
    /// The value to bind for a TQL <c>like</c> pattern, in which <c>%</c> matches any run of characters and every
    /// other character only itself (so this escapes the backend's other wildcard and escape characters).
    /// </summary>
    string LikePattern(string pattern);

    /// <summary>SQL condition: text <paramref name="expression"/> matches <paramref name="pattern"/>, a placeholder bound to a <see cref="LikePattern"/> value; case-sensitive.</summary>
    SqlFragment Like(SqlFragment expression, string pattern);

    /// <summary>SQL condition: text <paramref name="expression"/> contains the text bound at <paramref name="text"/>, ignoring case; no wildcards.</summary>
    SqlFragment ContainsIgnoreCase(SqlFragment expression, string text);

    /// <summary>
    /// SQL expression: the words of text <paramref name="text"/> for a word search (<see cref="SearchQuery"/>): lower-cased
    /// as <see cref="ContainsIgnoreCase"/> lower-cases it, with each run of <see cref="SearchQuery.Separators"/> replaced
    /// by one space, as <see cref="SearchQuery.Words"/> writes it. NULL when the text is.
    /// </summary>
    SqlFragment SearchWords(SqlFragment text);

    /// <summary>
    /// SQL condition: <paramref name="words"/> (a <see cref="SearchWords"/> value, as a name) holds the words of the term
    /// bound at <paramref name="term"/> (text, made words the same way) one after another, each a whole word, or with
    /// <paramref name="prefix"/> the last one only the start of one. NULL or false when the term has no word.
    /// </summary>
    SqlFragment SearchPhrase(string words, string term, bool prefix);

    /// <summary>
    /// SQL condition: <paramref name="words"/> (a <see cref="SearchWords"/> value, as a name; NULL counts as no words)
    /// holds a word at most <paramref name="distance"/> (1 or 2, ours) edits from the term bound at
    /// <paramref name="term"/> (one word of up to <see cref="SearchQuery.MaxFuzzyLength"/> characters, made a word the same
    /// way): the Levenshtein distance in code points. False when the term has no word. Names it binds start with
    /// <paramref name="name"/>, which no other call around it uses.
    /// </summary>
    SqlFragment SearchFuzzy(string words, string term, int distance, string name);

    /// <summary>
    /// The value to bind for a TQL <c>matches</c> pattern (RE2 syntax already checked by <see cref="TqlRegex"/>), set up
    /// so the backend reads it with RE2's defaults: <c>.</c> doesn't match <c>\n</c>, <c>^</c>/<c>$</c> only at the ends.
    /// </summary>
    string RegexPattern(string pattern);

    /// <summary>
    /// SQL condition: the RE2 regular expression bound at <paramref name="pattern"/> (a <see cref="RegexPattern"/> value)
    /// matches somewhere in text <paramref name="expression"/>.
    /// </summary>
    SqlFragment Matches(SqlFragment expression, string pattern);

    /// <summary>
    /// SQL expression: what the RE2 regular expression bound at <paramref name="pattern"/> (a <see cref="RegexPattern"/>
    /// value of a TQL pattern) extracts from text
    /// <paramref name="expression"/>: of its first match, the TQL pattern's capturing group <paramref name="group"/> (1
    /// for the first; empty text when that group didn't take part), or the whole match when it has none (0); NULL when it
    /// doesn't match or the text is NULL. It must read <paramref name="expression"/> once (see <see cref="NullIfZero"/>);
    /// names it binds start with <paramref name="name"/>, which no other call around it uses.
    /// </summary>
    SqlFragment Extract(SqlFragment expression, string pattern, int group, string name);

    /// <summary>
    /// SQL expression: the JSON value at <paramref name="path"/> in <paramref name="column"/> as canonical JSON text,
    /// equal for equal values (so it groups and counts distinct values); NULL when the path is missing or holds JSON null.
    /// A JSON integer keeps its digits; any other number is keyed by its double value: integer text when it's integral
    /// and in the 64-bit integer range (so <c>1.0</c> and <c>1e0</c> are <c>1</c>), <see cref="MaxDouble"/> of its sign
    /// when infinite, else the backend's text for the double (callers normalize that text).
    /// </summary>
    string JsonText(string column, string path);

    // Double literals both backends read as DOUBLE / Float64, for JsonText's number keys.
    internal const string MaxDouble = "1.7976931348623157e308";
    internal const string MinInt64 = "-9.223372036854775808e18";
    internal const string MaxInt64Exclusive = "9.223372036854775808e18";
    internal const string MaxUInt64Exclusive = "1.8446744073709551616e19";

    /// <summary>
    /// SQL expression: the start of the fixed-width bucket holding <paramref name="timestamp"/>, a timestamp
    /// expression; <paramref name="widthMilliseconds"/> is a placeholder bound to an <see cref="SqlType.Integer"/>.
    /// Buckets are aligned to whole multiples of the width counted in UTC.
    /// </summary>
    string TimeBucket(string timestamp, string widthMilliseconds);

    /// <summary>
    /// SQL aggregate: the <paramref name="fraction"/> (<see cref="Parameter"/> of a 0-1 <see cref="SqlType.Number"/>)
    /// quantile of numeric <paramref name="expression"/>, interpolated linearly between values; NULLs are skipped.
    /// </summary>
    SqlFragment Percentile(SqlFragment expression, string fraction);

    /// <summary>
    /// SQL aggregate: <paramref name="value"/> of the row with the smallest (<paramref name="last"/>: largest)
    /// <paramref name="order"/> (a row of values, compared in turn) among those where it isn't NULL; NULL when there are none.
    /// It must read <paramref name="value"/> once (see <see cref="NullIfZero"/>); a name it binds is <paramref name="name"/>,
    /// which nothing else in the statement uses.
    /// </summary>
    SqlFragment FirstValue(SqlFragment value, string order, bool last, string name);

    /// <summary>
    /// SQL window expression: <paramref name="expression"/> in the previous row of the window partitioned by
    /// <paramref name="partition"/> and ordered by <paramref name="order"/> (column lists). What the first row of a
    /// partition reads is unspecified (NULL or the type's default): callers tell the first row apart with <c>row_number()</c>.
    /// </summary>
    string Previous(string expression, string partition, string order);

    /// <summary>
    /// The frame of a metric query's windows over a series' points (<see cref="Previous"/> on ClickHouse, and the row
    /// numbers beside it): the previous row and this one, so a window holds no more of a series in memory.
    /// </summary>
    const string PreviousFrame = "ROWS BETWEEN 1 PRECEDING AND CURRENT ROW";

    /// <summary>
    /// SQL expression: integer array <paramref name="left"/> minus <paramref name="right"/> element by element, as long
    /// as <paramref name="left"/>; an element <paramref name="right"/> doesn't have counts 0. Each side is a column.
    /// </summary>
    string SubtractArrays(string left, string right);

    /// <summary>
    /// SQL query: the rows of relation <paramref name="source"/> grouped by the columns <paramref name="keys"/> and
    /// <paramref name="layout"/> (a column that can be a long list, such as bucket bounds), selecting the keys and the
    /// layout, then <c>tql_sum</c>: the element-by-element sum of the integer arrays <paramref name="array"/> (an
    /// expression of a row's columns; a shorter array counts 0 past its end) as doubles, so no sum overflows, as long as
    /// the longest (NULL or empty without elements); then <c>tql_min</c> and <c>tql_max</c>, the least of column
    /// <paramref name="min"/> and the largest of column <paramref name="max"/>. Memory is bounded by the groups and
    /// their arrays' length, not by the rows.
    /// </summary>
    string SumArrays(string source, IReadOnlyList<string> keys, string layout, string array, string min, string max);

    /// <summary>SQL expression: JSON <paramref name="text"/> as a number when it is one, else NULL.</summary>
    string JsonTextNumber(string text);

    /// <summary>SQL expression: numeric <paramref name="expression"/> as a 64-bit float (DOUBLE / Float64).</summary>
    SqlFragment Double(SqlFragment expression);

    /// <summary>
    /// SQL expression: the JSON value at <paramref name="path"/> in <paramref name="column"/> as an exact 128-bit integer
    /// when it is an integer in the 64-bit range (signed or unsigned: the JSON types a backend reads as an integer), else
    /// NULL. <paramref name="path"/> is a placeholder like <see cref="JsonValue"/>'s, bound to the path of
    /// <paramref name="keys"/> (which may shape the SQL, never appear in it).
    /// </summary>
    string JsonInteger(string column, string path, IReadOnlyList<string> keys);

    /// <summary>SQL expression: <paramref name="text"/>, a placeholder bound to an integer's decimal text, as <see cref="JsonInteger"/>'s type.</summary>
    string ExactInteger(string text);

    /// <summary>
    /// SQL expression: JSON text <paramref name="text"/> (as <see cref="JsonText"/> writes one) as an exact integer, of
    /// <see cref="JsonInteger"/>'s type, when it is an integer's digits (an optional <c>-</c> then digits) in its range (from
    /// -2^63 to 2^64 - 1, the integers a JSON value holds: a double of 2^64 or more may be written as digits); else NULL.
    /// </summary>
    string JsonTextInteger(string text);

    /// <summary>
    /// SQL expression: the double <paramref name="expression"/>, or NULL when it is 0 (a divisor). It must read
    /// <paramref name="expression"/> once: a repeated one grows exponentially with nesting.
    /// </summary>
    SqlFragment NullIfZero(SqlFragment expression);

    /// <summary>
    /// Whether a sum, minimum, maximum or average of no rows is NULL here, as of a number that can be NULL. Where it isn't
    /// (a number that can't be NULL gives 0), a query over a rollup's rows with none asks the events what theirs would be.
    /// </summary>
    bool AggregatesOfNoRowsAreNull { get; }

    /// <summary>
    /// SQL expression: the double <paramref name="expression"/>, or NULL when it is NaN. It must read
    /// <paramref name="expression"/> once (see <see cref="NullIfZero"/>).
    /// </summary>
    SqlFragment NullIfNaN(SqlFragment expression);

    /// <summary>
    /// SQL expression: whether the double <paramref name="expression"/> is NaN (NULL for NULL), to order NaN above every
    /// number explicitly rather than by each store's own comparison of tuples (#320).
    /// </summary>
    SqlFragment IsNaN(SqlFragment expression);

    /// <summary>
    /// SQL expression: the double <paramref name="expression"/>, or NULL when it is NaN or infinite (a group or count
    /// key, which results can't hold). It must read <paramref name="expression"/> once (see <see cref="NullIfZero"/>).
    /// </summary>
    SqlFragment NullIfNotFinite(SqlFragment expression);

    /// <summary>
    /// SQL expression: <c>l - r * trunc(l / r)</c> on doubles, reading each side once; NaN for a zero or infinite
    /// divisor or an infinite <paramref name="left"/>.
    /// </summary>
    SqlFragment Remainder(SqlFragment left, SqlFragment right);

    /// <summary>
    /// SQL expression that orders like the UUID <paramref name="expression"/>'s bytes (its canonical text), for
    /// <c>@Id</c> ranges and keyset paging; the expression itself where the backend's UUID order already is that.
    /// </summary>
    string UuidOrder(string expression);

    /// <summary>
    /// SQL expression: <paramref name="text"/> lower-cased one code point at a time, as <see cref="ContainsIgnoreCase"/>
    /// lower-cases it (<c>lower()</c>).
    /// </summary>
    SqlFragment ToLower(SqlFragment text);

    /// <summary>SQL expression: <paramref name="text"/> upper-cased one code point at a time (<c>upper()</c>).</summary>
    SqlFragment ToUpper(SqlFragment text);

    /// <summary>SQL expression: the number of code points in <paramref name="text"/>, as a double; NULL for NULL.</summary>
    SqlFragment Length(SqlFragment text);

    /// <summary>
    /// SQL expression: the size of <paramref name="text"/> in bytes as UTF-8 (a JSON column's text too), as a 64-bit
    /// integer; NULL for NULL.
    /// </summary>
    string ByteLength(string text);

    /// <summary>
    /// SQL expression: the total size in bytes as UTF-8 of the keys and values of the text-to-text map
    /// <paramref name="column"/>, as a 64-bit integer; 0 for an empty map.
    /// </summary>
    string MapByteLength(string column);

    /// <summary>
    /// SQL expression: the code points of <paramref name="text"/> from <paramref name="start"/> (a placeholder bound to an
    /// <see cref="SqlType.Integer"/> of 1 or more; 1 is the first), at most <paramref name="length"/> of them (an
    /// <see cref="SqlType.Integer"/> placeholder of 0 or more; all the rest when null); empty past the end.
    /// </summary>
    SqlFragment Substring(SqlFragment text, string start, string? length);

    /// <summary>
    /// SQL expression: where <paramref name="search"/> first starts in <paramref name="text"/>, in code points from 0, as
    /// a double; -1 when it doesn't; 0 for an empty <paramref name="search"/>; NULL when either is NULL.
    /// </summary>
    SqlFragment IndexOf(SqlFragment text, SqlFragment search);

    /// <summary>SQL condition: <paramref name="text"/> starts with <paramref name="prefix"/> (case-sensitive; NULL for NULL).</summary>
    SqlFragment StartsWith(SqlFragment text, SqlFragment prefix);

    /// <summary>SQL condition: <paramref name="text"/> ends with <paramref name="suffix"/> (case-sensitive; NULL for NULL).</summary>
    SqlFragment EndsWith(SqlFragment text, SqlFragment suffix);

    /// <summary>
    /// SQL condition: <paramref name="end"/> is at most <paramref name="length"/> after <paramref name="start"/> (two
    /// timestamp columns), exactly at the columns' own precision, so a span just over the length never counts as within it.
    /// </summary>
    string IntervalAtMost(string start, string end, TimeSpan length);

    /// <summary>SQL expression: the hour (0 to 23) of <paramref name="timestamp"/> in UTC, as a double.</summary>
    string HourOfDay(string timestamp);

    /// <summary>SQL expression: the day of the week of <paramref name="timestamp"/> in UTC, 0 (Sunday) to 6, as a double.</summary>
    string DayOfWeek(string timestamp);

    /// <summary>
    /// SQL expression: the JSON type of the value at <paramref name="path"/> in <paramref name="column"/>:
    /// <c>'string'</c>, <c>'number'</c>, <c>'boolean'</c>, <c>'null'</c>, <c>'object'</c> or <c>'array'</c>; NULL when the
    /// path is missing.
    /// </summary>
    string JsonTypeName(string column, string path);

    /// <summary>SQL expression: <see cref="JsonTypeName"/> of JSON text <paramref name="text"/> (as <see cref="JsonText"/> writes one).</summary>
    string JsonTextTypeName(string text);

    /// <summary>
    /// SQL expression: the number of elements (a double) of the JSON array at <paramref name="path"/> in
    /// <paramref name="column"/>; NULL when the value there isn't an array (or is missing).
    /// </summary>
    string JsonArrayLength(string column, string path);

    /// <summary>
    /// SQL expression: <see cref="JsonArrayLength"/> of JSON text <paramref name="text"/> (as <see cref="JsonText"/>
    /// writes one): its number of elements when it is an array, else NULL.
    /// </summary>
    string JsonTextArrayLength(string text);

    /// <summary>
    /// SQL expression: <paramref name="body"/>'s value, with each of <paramref name="values"/> read once for it. The body is
    /// given, for each value, a column and path to read it at instead, with <see cref="JsonValue"/>, <see cref="JsonText"/>,
    /// <see cref="JsonIsNull"/>, <see cref="JsonTypeName"/>, <see cref="JsonArrayLength"/> and (for a value with
    /// <see cref="JsonRead.Keys"/>) <see cref="JsonInteger"/> only. A backend that walks a path to read it walks each one
    /// once here, rather than once per read (a comparison reads a value as each type it can be); another may give back
    /// the values as they are. Names the backend gives the values start with <paramref name="name"/>, which no other
    /// call around the body uses.
    /// </summary>
    SqlFragment ReadEach(IReadOnlyList<JsonRead> values, string name, Func<IReadOnlyList<JsonRead>, SqlFragment> body);

    /// <summary>
    /// SQL expression: <paramref name="body"/>'s value, given <paramref name="value"/> (an expression of the row, which may
    /// be NULL) read once, as <paramref name="name"/>: where the body would otherwise write it more than once, a nested
    /// or repeated expression would grow exponentially (#206). No other call around the body uses the name. A column or
    /// a parameter is given to the body as it is.
    /// </summary>
    SqlFragment Let(SqlFragment value, string name, Func<string, SqlFragment> body);

    /// <summary>
    /// SQL condition: whether the value at <paramref name="path"/> in <paramref name="column"/> is a JSON array with an
    /// element for which <paramref name="condition"/> is true; false when it isn't an array. <paramref name="condition"/>
    /// is a condition (never NULL) that reads the element as a JSON column named <paramref name="element"/>: with a path
    /// into it like an attribute's, as <see cref="JsonValue"/> and the other JSON functions take one. It may read other
    /// columns and parameters too.
    /// </summary>
    SqlFragment AnyElement(string column, string path, string element, SqlFragment condition);

    /// <summary>
    /// SQL condition: whether the value at <paramref name="path"/> in <paramref name="column"/> is a JSON array whose every
    /// element makes <paramref name="condition"/> true (an empty array does); false when it isn't an array. The condition
    /// reads the element as in <see cref="AnyElement"/>.
    /// </summary>
    SqlFragment EveryElement(string column, string path, string element, SqlFragment condition);

    /// <summary>
    /// SQL expression: text <paramref name="expression"/> as a number (a double) when the whole of it writes one: digits,
    /// with an optional leading <c>-</c>, <c>.</c> and digits, and exponent (<c>e</c> or <c>E</c>, an optional sign,
    /// digits), parsed to the nearest double; NULL for other text, NULL text, or a number past a double's range. It must
    /// read <paramref name="expression"/> once; names it binds start with <paramref name="name"/>, which no other call
    /// around it uses.
    /// </summary>
    SqlFragment ToNumber(SqlFragment expression, string name);

    /// <summary>
    /// SQL expression: double <paramref name="number"/> as text, exactly as <see cref="TqlText.Number"/> writes it (a whole
    /// number of the 64-bit range by its integer digits, any other finite one to at most 6 decimals, built from integers,
    /// never with the engine's double-to-text); NULL for NULL and as <see cref="TqlText.Number"/> is null. It must read
    /// <paramref name="number"/> once; names it binds start with <paramref name="name"/>, which no other call around it uses.
    /// </summary>
    SqlFragment NumberText(SqlFragment number, string name);

    /// <summary>SQL expression: <paramref name="integer"/>, of <see cref="JsonInteger"/>'s type (or NULL), as its digits.</summary>
    string IntegerText(string integer);

    /// <summary>What <see cref="ToNumber"/> reads as a number (a regular expression for the whole text, with no backslash).</summary>
    const string NumberPattern = "-?[0-9]+([.][0-9]+)?([eE][+-]?[0-9]+)?";

    /// <summary>SQL expression: the UUID <paramref name="expression"/>'s canonical text (lower-case, with hyphens).</summary>
    string UuidText(string expression);

    /// <summary>
    /// SQL expression: the value of JSON text <paramref name="text"/> (as <see cref="JsonText"/> writes one) as
    /// <paramref name="type"/>, as <see cref="JsonValue"/> reads a value of an attribute: NULL when it is of another type
    /// or the text is NULL.
    /// </summary>
    string JsonTextValue(string text, SqlType type);

    /// <summary>
    /// SQL relation (a parenthesized subquery, aliased <paramref name="name"/>): a lookup table's rows, bound as text
    /// parameters <paramref name="chunks"/>, each a JSON array of rows (an array of <paramref name="columns"/> + 1 strings
    /// or nulls, the key first). Its columns are <paramref name="name"/><c>_k</c> (the key) and <paramref name="name"/><c>_0</c>
    /// to <c>_(columns - 1)</c>, all text (NULL for a JSON null); no rows without chunks. With
    /// <paramref name="ignoreCase"/>, the key is <see cref="ToLower"/> of the key cell, and of rows whose keys are then
    /// equal only the first (in the chunks' order) is there, whole.
    /// </summary>
    string LookupRelation(IReadOnlyList<string> chunks, int columns, string name, bool ignoreCase);

    /// <summary>
    /// SQL expression: the text <paramref name="value"/> a lookup joins on (its key compared with it), read from each event
    /// (<paramref name="timestamp"/> is the event's time column), never constant to the store: a store that folds a
    /// value that reads the event only where it doesn't count (<c>if 1 = 1 then 'api' else @Service</c>) can't join on it.
    /// </summary>
    string LookupKey(string value, string timestamp);

    /// <summary>
    /// SQL expression: <paramref name="value"/>, a column of a <c>join</c>'s rows, as one a left join leaves NULL where no
    /// row matches (a store that fills such a column with its type's default makes it nullable).
    /// </summary>
    string Nullable(string value);

    /// <summary>
    /// SQL condition: <paramref name="otherwise"/> while <paramref name="condition"/> isn't true; where it is, the statement
    /// fails with an error whose message holds <paramref name="marker"/> (letters and underscores, written as it is), which
    /// the store turns into the error it stands for (see <c>SqlTranslator.JoinRowsMarker</c>). The condition is read on
    /// every row, whatever <paramref name="otherwise"/> is (so a filter on another column can't skip it).
    /// </summary>
    string Fail(string condition, string marker, string otherwise);

    /// <summary>
    /// A common table expression of a <c>WITH</c> clause: <paramref name="name"/> for the rows of <paramref name="select"/>,
    /// read where each use reads it (its conditions applied to the source there), not held whole.
    /// </summary>
    string CommonRelation(string name, string select);
}
