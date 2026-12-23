using System.Globalization;
using System.Text.RegularExpressions;
using TellTail.Query.Sql;

namespace TellTail.Query.Tests;

/// <summary>
/// Packing a ClickHouse statement's values into arrays past the fields ClickHouse 26.1+ takes (#327); run for real by
/// the conformance suite on 26.x (<c>Filters_with_their_values_packed_match_as_they_do_alone</c>).
/// </summary>
public sealed partial class ClickHouseParametersTests
{
    // Within the limit with the store's read settings (4) and the driver's fields.
    private const int Max = ClickHouseParameters.MaxFields - ClickHouseParameters.DriverFields - 4;

    private static bool Translated(string name) => Regex.IsMatch(name, "^tql[0-9]+$");

    /// <summary>The filter #327 reports: 3,926 characters, 1,001 different values (the path and 0 to 999).</summary>
    private static string FourLists() => string.Join(" or ", Enumerable.Range(0, 4)
        .Select(l => $"a in [{string.Join(',', Enumerable.Range(l * 250, 250))}]"));

    [Fact]
    public void Statements_within_the_limit_are_sent_as_they_are()
    {
        var tql = SqlTranslator.Translate(TqlParser.Parse("a in [1, 2, 3] and b = 'x'"), ClickHouseDialect.Instance);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, Max, Translated);

        Assert.Same(tql.Sql, packed.Sql);
        Assert.Same(tql.Parameters, packed.Parameters);
    }

    [Fact]
    public void Four_in_lists_of_different_numbers_fit_and_read_the_same_values()
    {
        var filter = FourLists();
        Assert.Equal(3926, filter.Length);
        var tql = SqlTranslator.Translate(TqlParser.Parse(filter), ClickHouseDialect.Instance);
        Assert.Equal(1001, tql.Parameters.Count);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, Max, Translated);

        Assert.Equal(Max, packed.Parameters.Count);
        Assert.Equal(Unpacked(tql), Unpacked(packed));
        // As few packed as fit, two to an array: each read once.
        var arrays = packed.Parameters.Where(p => p.Name.StartsWith("tql_a", StringComparison.Ordinal)).ToList();
        Assert.Equal(1001 - Max, arrays.Count);
        Assert.All(arrays, a => Assert.Equal(2, ((object?[])a.Value).Length));
        Assert.Contains("toFloat64({tql_a0:Array(String)}[2])", packed.Sql, StringComparison.Ordinal);
        // The path, read by every list, stays a parameter of its own.
        Assert.Contains(packed.Parameters, p => p.Value is "[\"a\"]");
    }

    [Fact]
    public void Values_read_most_stay_parameters_of_their_own()
    {
        // b and its path are read 200 times, each number once.
        var tql = SqlTranslator.Translate(Any([.. Enumerable.Range(0, 200).Select(_ => "b = 'x'"), .. Lists(1000, 250)]), ClickHouseDialect.Instance);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, Max, Translated);

        Assert.Equal(Unpacked(tql), Unpacked(packed));
        Assert.Contains(packed.Parameters, p => p.Value is "x");
        Assert.Contains(packed.Parameters, p => p.Value is "[\"b\"]");
        Assert.DoesNotContain(packed.Parameters.Where(p => p.Value is object?[]).SelectMany(p => (object?[])p.Value), v => v is "x" or "[\"b\"]");
    }

    [Fact]
    public void Each_type_has_arrays_of_its_own()
    {
        var values = Enumerable.Range(0, 400).Select(i => $"s = '{i}' or n = {i} or t = {(i % 2 == 0 ? "true" : "false")} or @Id = '00000000-0000-0000-0000-{i:D12}'");
        var tql = SqlTranslator.Translate(Any(values), ClickHouseDialect.Instance);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, Max, Translated);

        Assert.True(packed.Parameters.Count <= Max, $"{packed.Parameters.Count} parameters");
        Assert.Equal(Unpacked(tql), Unpacked(packed));
        foreach (Match match in ArrayPlaceholder().Matches(packed.Sql))
        {
            var array = (object?[])packed.Parameters.Single(p => p.Name == match.Groups["name"].Value).Value;
            var expected = match.Groups["type"].Value switch
            {
                "String" => typeof(string),
                "UUID" => typeof(Guid),
                var other => throw new InvalidOperationException(other),
            };
            Assert.All(array, v => Assert.IsType(expected, v));
        }

        // A number is sent as text, packed with the text, and read as a number where it was.
        Assert.Contains("toFloat64({tql_a", packed.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Times_are_packed_as_times()
    {
        var times = Enumerable.Range(0, 1000).Select(i => $"@Timestamp = '{DateTimeOffset.UnixEpoch.AddDays(i):yyyy-MM-ddTHH:mm:ssZ}'");
        var tql = SqlTranslator.Translate(Any(times), ClickHouseDialect.Instance);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, Max, Translated);

        Assert.True(packed.Parameters.Count <= Max);
        Assert.Contains("{tql_a0:Array(DateTime64(9, 'UTC'))}[1]", packed.Sql, StringComparison.Ordinal);
        Assert.Equal(Unpacked(tql), Unpacked(packed));
    }

    [Fact]
    public void Many_different_values_fit_in_longer_arrays()
    {
        var tql = SqlTranslator.Translate(Any(Lists(10_000, 250)), ClickHouseDialect.Instance);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, Max, Translated);

        Assert.True(packed.Parameters.Count <= Max, $"{packed.Parameters.Count} parameters");
        Assert.Equal(Unpacked(tql), Unpacked(packed));
        // 2, 4 and 8 to an array save too few fields; 16 is the shortest that fits.
        Assert.Equal(16, packed.Parameters.Max(p => p.Value is object?[] a ? a.Length : 1));
    }

    [Fact]
    public void Arrays_stay_within_the_length_a_field_takes()
    {
        // 1,000 values of 300 three-byte characters: about 2.7 KB each in the URL.
        var texts = Enumerable.Range(0, 1000).Select(i => $"s = '{i}{new string('é', 300)}'");
        var tql = SqlTranslator.Translate(Any(texts), ClickHouseDialect.Instance);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, 0, Translated);

        Assert.Equal(Unpacked(tql), Unpacked(packed));
        var arrays = packed.Parameters.Where(p => p.Value is object?[]).ToList();
        Assert.True(arrays.Count > 1);
        Assert.All(arrays, a => Assert.InRange(ClickHouseDialect.UrlLength([a]), 0, ClickHouseParameters.MaxArrayLength + 100));
    }

    [Fact]
    public void Packed_values_take_fewer_characters_in_the_url()
    {
        var tql = SqlTranslator.Translate(
            Any([FourLists().Replace("a in", "message in", StringComparison.Ordinal), "s in ['x''y', 'z\\', 'é']",
                "@Id in ['00000000-0000-0000-0000-000000000001', '00000000-0000-0000-0000-000000000002']"]),
            ClickHouseDialect.Instance);

        var packed = ClickHouseParameters.Pack(tql.Sql, tql.Parameters, 0, Translated);

        Assert.Equal(Unpacked(tql), Unpacked(packed));
        Assert.True(ClickHouseDialect.UrlLength(packed.Parameters) < ClickHouseDialect.UrlLength(tql.Parameters));
    }

    [Fact]
    public void Only_the_translators_values_of_one_type_are_packed()
    {
        var tql = SqlTranslator.Translate(TqlParser.Parse(FourLists()), ClickHouseDialect.Instance);
        // The caller's own: a limit, a time bound, and a value placed as two types. The path (tql0) is packed with the
        // numbers, which are sent as text.
        var sql = $"SELECT id FROM events WHERE timestamp >= {{from:DateTime64(9, 'UTC')}} AND {tql.Sql} AND {{tql5:Float64}} = 0 LIMIT {{limit:UInt32}}";
        List<SqlParameter> parameters = [.. tql.Parameters, new("from", DateTime.UnixEpoch), new("limit", 10)];

        var packed = ClickHouseParameters.Pack(sql, parameters, 0, Translated);

        Assert.Contains("{from:DateTime64(9, 'UTC')}", packed.Sql, StringComparison.Ordinal);
        Assert.Contains("{limit:UInt32}", packed.Sql, StringComparison.Ordinal);
        Assert.Contains("toFloat64({tql5:String})", packed.Sql, StringComparison.Ordinal);
        Assert.Contains("{tql5:Float64}", packed.Sql, StringComparison.Ordinal);
        Assert.Equal(["from", "limit", "tql5"], packed.Parameters.Select(p => p.Name).Where(n => !n.StartsWith("tql_a", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Array_names_are_new()
    {
        var tql = SqlTranslator.Translate(TqlParser.Parse(FourLists()), ClickHouseDialect.Instance);
        var sql = tql.Sql + " AND {tql_a0:String} = ''";

        var packed = ClickHouseParameters.Pack(sql, [.. tql.Parameters, new("tql_a0", "taken")], 0, Translated);

        Assert.Single(packed.Parameters, p => p.Name == "tql_a0");
        Assert.Contains("{tql_a0:String}", packed.Sql, StringComparison.Ordinal);
        Assert.Contains("toFloat64({tql_a1:Array(String)}[1])", packed.Sql, StringComparison.Ordinal);
    }

    // Any of the terms (a filter past the length limit, parsed in pieces within it).
    private static Predicate Any(IEnumerable<string> terms)
    {
        var pieces = new List<string>();
        var piece = "";
        foreach (var term in terms)
        {
            if (piece.Length > 0 && piece.Length + term.Length + 4 > TqlParser.MaxLength)
            {
                pieces.Add(piece);
                piece = "";
            }

            piece = piece.Length == 0 ? term : $"{piece} or {term}";
        }

        pieces.Add(piece);
        return pieces.Select(p => TqlParser.Parse(p)).Aggregate((left, right) => new OrPredicate(left, right, default));
    }

    // a in lists of count numbers from 0, each of length values.
    private static IEnumerable<string> Lists(int count, int length) =>
        Enumerable.Range(0, count).Chunk(length).Select(values => $"a in [{string.Join(", ", values)}]");

    // The SQL with each placeholder, packed or not, written as the value it reads: the same for a statement packed and not.
    private static string Unpacked(SqlStatement statement) => Unpacked(statement.Sql, statement.Parameters);

    private static string Unpacked(SqlFilter filter) => Unpacked(filter.Sql, filter.Parameters);

    private static string Unpacked(string sql, IReadOnlyList<SqlParameter> parameters)
    {
        var values = parameters.ToDictionary(p => p.Name, p => p.Value);
        var elements = ArrayPlaceholder().Replace(sql, m =>
            Written(((object?[])values[m.Groups["name"].Value])[int.Parse(m.Groups["index"].Value, CultureInfo.InvariantCulture) - 1], m.Groups["type"].Value));
        return ScalarPlaceholder().Replace(elements, m => Written(values[m.Groups["name"].Value], m.Groups["type"].Value));
    }

    private static string Written(object? value, string type) => $"<{type}:{Convert.ToString(value, CultureInfo.InvariantCulture)}>";

    [GeneratedRegex(@"\{(?<name>tql_a[0-9]+):Array\((?<type>[^{}]+)\)\}\[(?<index>[0-9]+)\]")]
    private static partial Regex ArrayPlaceholder();

    [GeneratedRegex(@"\{(?<name>[A-Za-z_][A-Za-z0-9_]*):(?<type>[^{}]+)\}")]
    private static partial Regex ScalarPlaceholder();
}
