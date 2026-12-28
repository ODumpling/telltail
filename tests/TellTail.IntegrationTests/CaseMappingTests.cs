using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DuckDB.NET.Data;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// <see cref="CaseMapping.Embedded"/> (live tail <c>ci_contains</c>, <c>lower()</c>, <c>upper()</c>) changes case exactly as
/// the embedded store's <c>lower()</c> and <c>upper()</c>, whatever Unicode version the platform has. <c>UPDATE_GOLDEN=1</c>
/// regenerates its tables from the store.
/// </summary>
public sealed class CaseMappingTests
{
    // A server store whose Unicode data lower-cases Garay (Unicode 16), as ClickHouse 25.8's does; reversed, the same
    // mapping as read again (after a restart, or by another node), listed in another order.
    internal static CaseMapping Garay(bool reversed = false)
    {
        KeyValuePair<int, string>[] lower = [KeyValuePair.Create(0x10D50, "\U00010D70"), KeyValuePair.Create(0x10D51, "\U00010D71")];
        return CaseMapping.FromCodePoints("clickhouse", reversed ? lower.Reverse() : lower, []);
    }

    [Fact]
    public void A_scopes_key_names_the_store_only_when_its_filters_change_case()
    {
        AccessScope Of(string? filter) => AccessScope.Of([new AccessRule(1, "P", filter, ["Email"])]);
        foreach (var filter in new[] { "@Service ci_contains 'API'", "lower(Tenant) = 'a'", "upper(@Resource.host) = 'H1'", "@Service = 'api' and Tenant search 'a'" })
        {
            var scope = Of(filter);
            Assert.True(scope.ChangesCase, filter);
            Assert.Throws<ArgumentNullException>(() => scope.KeyOn(null));
            Assert.Equal(AccessScope.KeyLength, scope.KeyOn(Garay()).Length);
            Assert.Equal(scope.KeyOn(Garay()), scope.KeyOn(Garay(reversed: true)));
            Assert.Equal(scope.KeyOn(CaseMapping.Embedded), Of(filter).KeyOn(CaseMapping.Embedded));
            Assert.Equal(4, new[] { scope.Key, scope.KeyOn(CaseMapping.Embedded), scope.KeyOn(Garay()), scope.KeyOn(CaseMapping.FromCodePoints("other", [], [])) }.Distinct().Count());
        }

        foreach (var filter in new[] { null, "@Service = 'api'", "Tenant like 'a%' and @Service in ['api', 'web']" })
        {
            var scope = Of(filter);
            Assert.False(scope.ChangesCase, filter);
            Assert.Equal([scope.Key], new[] { scope.KeyOn(null), scope.KeyOn(CaseMapping.Embedded), scope.KeyOn(Garay()) }.Distinct());
        }

        Assert.Equal("", AccessScope.Unrestricted.KeyOn(null));
    }

    [Fact]
    public void A_case_mappings_key_is_its_stores_kind_and_what_it_maps()
    {
        Assert.Matches("^embedded:[0-9a-f]{32}$", CaseMapping.Embedded.Key);
        Assert.Matches("^clickhouse:[0-9a-f]{32}$", Garay().Key);
        Assert.Equal(Garay().Key, Garay(reversed: true).Key);
        // ASCII and code points it doesn't change aren't part of it; what it maps to, the direction and the kind are.
        var plain = CaseMapping.FromCodePoints("clickhouse", [], []);
        Assert.Equal(plain.Key, CaseMapping.FromCodePoints("clickhouse", [KeyValuePair.Create((int)'A', "a")], []).Key);
        string[] keys =
        [
            plain.Key,
            Garay().Key,
            CaseMapping.FromCodePoints("clickhouse", [KeyValuePair.Create(0x10D50, "\U00010D70")], []).Key,
            CaseMapping.FromCodePoints("clickhouse", [KeyValuePair.Create(0x10D50, "\U00010D71")], []).Key,
            CaseMapping.FromCodePoints("clickhouse", [], [KeyValuePair.Create(0x10D50, "\U00010D70")]).Key,
            CaseMapping.FromCodePoints("other", [], []).Key,
        ];
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public void The_embedded_key_is_what_its_tables_map_as_a_stores_mapping_is_hashed()
    {
        // Built from what the tables map, not from how their runs encode it: a store with the same mapping has the same
        // key but for its kind. With the words the store's search reads, as it reads them.
        Dictionary<int, string> lower = [], upper = [];
        foreach (var code in Enumerable.Range(0x80, 0x110000 - 0x80).Where(c => c is < 0xD800 or > 0xDFFF))
        {
            var text = char.ConvertFromUtf32(code);
            if (CaseMapping.Embedded.ToLower(text) is var lowered && lowered != text)
            {
                lower[code] = lowered;
            }

            if (CaseMapping.Embedded.ToUpper(text) is var uppered && uppered != text)
            {
                upper[code] = uppered;
            }
        }

        Assert.Equal(CaseMapping.Embedded.Key, CaseMapping.FromCodePoints("embedded", lower, upper, CaseMapping.WordsKey(StoreWords())).Key);
    }

    [Fact]
    public void Tables_match_the_store_for_every_code_point()
    {
        var (version, lower) = StoreCase("lower");
        var (_, upper) = StoreCase("upper");

        var wrong = Enumerable.Range(0x80, 0x110000 - 0x80)
            .Where(code => code is < 0xD800 or > 0xDFFF)
            .SelectMany(code => new[]
            {
                (Code: code, Function: "lower", Store: lower.GetValueOrDefault(code, code), Table: Single(CaseMapping.Embedded.ToLower, code)),
                (Code: code, Function: "upper", Store: upper.GetValueOrDefault(code, code), Table: Single(CaseMapping.Embedded.ToUpper, code)),
            })
            .Where(p => p.Store != p.Table)
            .Select(p => $"{p.Function} U+{p.Code:X4}: store U+{p.Store:X4}, table U+{p.Table:X4}")
            .Take(20)
            .ToList();

        var path = TablePath();
        var generated = Generate(version, lower, upper, CaseMapping.WordsKey(StoreWords()));
        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(path, generated);
        }

        Assert.Equal(File.ReadAllText(path).ReplaceLineEndings("\n"), generated);
        Assert.Empty(wrong);
    }

    [Theory]
    // Upper and lower case only since Unicode 16 or 17: platforms with newer Unicode data than the store (e.g. ICU 76+)
    // lower-case them, the store doesn't.
    [InlineData("Ꟍ", "ꟍ")] // Latin S with diagonal stroke
    [InlineData("\U00010D50", "\U00010D70")] // Garay
    [InlineData("\U00016EA0", "\U00016EBB")] // Beria Erfe
    [InlineData("İstanbul", "istanbul")]
    [InlineData("ΣΊΣΥΦΟΣ", "σίσυφοσ")]
    [InlineData("ÄRGER", "ärger")]
    public void Ci_contains_matches_what_the_store_matches(string message, string pattern)
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        duck.Open();
        using var command = duck.CreateCommand();
        command.CommandText = "SELECT contains(lower($message), lower($pattern))";
        command.Parameters.Add(new DuckDBParameter("message", message));
        command.Parameters.Add(new DuckDBParameter("pattern", pattern));
        var stored = (bool)command.ExecuteScalar()!;

        var predicate = EventPredicate.Compile(TqlParser.Parse($"'{pattern}'"));
        var live = predicate(new LogEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            IngestedAt = DateTimeOffset.UtcNow,
            Id = Guid.CreateVersion7(),
            Level = "Information",
            MessageTemplate = message,
            Message = message,
            TemplateHash = 0,
        });

        Assert.Equal(stored, live);
    }

    [Theory]
    [InlineData("'x'", true)]
    [InlineData("a ci_contains 'x'", true)]
    [InlineData("@Level = 'Error' and not (a = 1 or b ci_contains 'x')", true)]
    [InlineData("if a ci_contains 'x' then 1 else 0 = 1", true)]
    [InlineData("-(1 + if a ci_contains 'x' then 1 else 2) < b", true)]
    [InlineData("@Level = 'Error' or Path matches '^/api' or a like 'X%'", false)]
    [InlineData("if a = 1 then b else c > 2", false)]
    [InlineData("lower(a) = 'x'", true)]
    [InlineData("length(upper(a)) > 1", true)]
    [InlineData("starts_with(Path, lower(Prefix))", true)]
    [InlineData("starts_with(Path, '/api') and length(Path) > 4", false)]
    public void Knows_which_filters_change_case(string filter, bool changesCase) =>
        Assert.Equal(changesCase, EventPredicate.ChangesCase(TqlParser.Parse(filter)));

    [Fact]
    public void A_store_mapping_changes_only_what_it_lists()
    {
        var mapping = CaseMapping.FromCodePoints(
            "test",
            new Dictionary<int, string> { [0x10D50] = "\U00010D70", [0xC4] = "ä", ['B'] = "x" },
            new Dictionary<int, string> { [0x10D70] = "\U00010D50", [0xDF] = "SS", ['b'] = "x" });

        // ASCII is built in (a listed ASCII letter is ignored); anything not listed stays as it is.
        Assert.Equal("garay \U00010D70 ä ö", mapping.ToLower("GARAY \U00010D50 Ä ö"));
        Assert.Equal("b Ö Σ", mapping.ToLower("B Ö Σ"));
        Assert.Equal("GARAY \U00010D50 STRASSE ä", mapping.ToUpper("garay \U00010D70 straße ä"));
        Assert.Equal("\U00010D50", CaseMapping.Embedded.ToLower("\U00010D50"));
        Assert.Equal("\U00010D70", CaseMapping.Embedded.ToUpper("\U00010D70"));
        var unchanged = "already lower";
        Assert.Same(unchanged, mapping.ToLower(unchanged));
        var upper = "ALREADY UPPER";
        Assert.Same(upper, mapping.ToUpper(upper));
    }

    // The code points (U+0080 and up, without surrogates) the embedded store's search reads as part of a word: those its
    // regular expressions don't take for a separator, as DuckDbDialect.SearchWords splits words.
    internal static List<int> StoreWords()
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        duck.Open();
        using var command = duck.CreateCommand();
        // A literal: a bound pattern is compiled again for every row.
        command.CommandText = $"SELECT i FROM range(128, 1114112) t(i) WHERE (i < 55296 OR i > 57343) AND NOT regexp_matches(chr(i::INTEGER), '{SearchQuery.Separators.Replace("'", "''", StringComparison.Ordinal)}')";
        var words = new List<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            words.Add((int)reader.GetInt64(0));
        }

        Assert.Contains(0xE9, words);
        Assert.DoesNotContain(0xA0, words);
        return words;
    }

    // The store's version, and every code point (U+0080 and up; ASCII is built in) its lower() or upper() changes.
    private static (string Version, SortedDictionary<int, int> Changed) StoreCase(string function)
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        duck.Open();
        using var command = duck.CreateCommand();
        command.CommandText = "SELECT version()";
        var version = (string)command.ExecuteScalar()!;

        command.CommandText = $"SELECT i, {function}(chr(i::INTEGER)) FROM range(128, 1114112) t(i) WHERE i < 55296 OR i > 57343";
        var changed = new SortedDictionary<int, int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var code = (int)reader.GetInt64(0);
            var mapped = reader.GetString(1);
            var rune = Rune.GetRuneAt(mapped, 0);
            Assert.True(rune.Utf16SequenceLength == mapped.Length, $"{function}: U+{code:X4} changes to more than one code point.");
            if (rune.Value != code)
            {
                changed[code] = rune.Value;
            }
        }

        return (version, changed);
    }

    private static string Generate(string version, SortedDictionary<int, int> lower, SortedDictionary<int, int> upper, string words)
    {
        var text = new StringBuilder()
            .Append("// <auto-generated>\n")
            .Append(CultureInfo.InvariantCulture, $"// From the embedded store's lower(), upper() and search words (DuckDB {version}) by CaseMappingTests: UPDATE_GOLDEN=1 dotnet test.\n")
            .Append("// </auto-generated>\n\n")
            .Append("namespace TellTail.Core.Events;\n\n")
            .Append("public sealed partial class CaseMapping\n{\n");
        AppendRuns(text, "lower", "LowerRuns", lower);
        text.Append('\n');
        AppendRuns(text, "upper", "UpperRuns", upper);
        text.Append("\n    // The code points (U+0080 and up) search reads as part of a word (not SearchQuery.Separators), hashed: WordsKey.\n")
            .Append(CultureInfo.InvariantCulture, $"    private const string EmbeddedWords = \"{words}\";\n");
        return text.Append("}\n").ToString();
    }

    // Runs of (first, last, delta, stride): code points first, first + stride, ... last change to code + delta.
    private static void AppendRuns(StringBuilder text, string what, string name, SortedDictionary<int, int> changed)
    {
        var runs = new List<(int First, int Last, int Delta, int Stride)>();
        foreach (var (code, mapped) in changed)
        {
            var delta = mapped - code;
            if (runs.Count > 0 && runs[^1] is var run && run.Delta == delta)
            {
                var step = code - run.Last;
                if (run.First == run.Last ? step is 1 or 2 : step == run.Stride)
                {
                    runs[^1] = run with { Last = code, Stride = step };
                    continue;
                }
            }

            runs.Add((code, code, delta, 1));
        }

        text.Append(CultureInfo.InvariantCulture, $"    // Runs of (first, last, delta, stride): code points first, first + stride, ... last {what}-case to code + delta.\n")
            .Append(CultureInfo.InvariantCulture, $"    private static ReadOnlySpan<int> {name} =>\n    [\n");
        foreach (var (first, last, delta, stride) in runs)
        {
            text.Append(CultureInfo.InvariantCulture, $"        0x{first:X4}, 0x{last:X4}, {delta}, {stride},\n");
        }

        text.Append("    ];\n");
    }

    // The one code point a mapping changes code to.
    internal static int Single(Func<string, string> map, int code)
    {
        var mapped = map(char.ConvertFromUtf32(code));
        var rune = Rune.GetRuneAt(mapped, 0);
        Assert.True(rune.Utf16SequenceLength == mapped.Length, $"U+{code:X4} changes to more than one code point.");
        return rune.Value;
    }

    private static string TablePath([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "src", "TellTail.Core", "Events", "CaseMapping.Table.cs"));
}
