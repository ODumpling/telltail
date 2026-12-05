using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using DuckDB.NET.Data;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// <see cref="CaseMapping.Embedded"/> (live tail <c>ci_contains</c>) lower-cases exactly as the embedded store's <c>lower()</c>,
/// whatever Unicode version the platform has. <c>UPDATE_GOLDEN=1</c> regenerates its table from the store.
/// </summary>
public sealed class CaseMappingTests
{
    [Fact]
    public void Table_matches_the_store_for_every_code_point()
    {
        var (version, store) = StoreLowerCase();

        var wrong = Enumerable.Range(0x80, 0x110000 - 0x80)
            .Where(code => code is < 0xD800 or > 0xDFFF)
            .Select(code => (Code: code, Store: store.GetValueOrDefault(code, code), Table: Lower(CaseMapping.Embedded, code)))
            .Where(p => p.Store != p.Table)
            .Select(p => $"U+{p.Code:X4}: store U+{p.Store:X4}, table U+{p.Table:X4}")
            .Take(20)
            .ToList();

        var path = TablePath();
        var generated = Generate(version, store);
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
    public void Knows_which_filters_lower_case(string filter, bool lowerCases) =>
        Assert.Equal(lowerCases, EventPredicate.LowerCases(TqlParser.Parse(filter)));

    [Fact]
    public void A_store_mapping_lower_cases_only_what_it_lists()
    {
        var mapping = CaseMapping.FromCodePoints(new Dictionary<int, string> { [0x10D50] = "\U00010D70", [0xC4] = "ä", ['B'] = "x" });

        // ASCII is built in (a listed ASCII letter is ignored); anything not listed stays as it is.
        Assert.Equal("garay \U00010D70 ä ö", mapping.ToLower("GARAY \U00010D50 Ä ö"));
        Assert.Equal("b Ö Σ", mapping.ToLower("B Ö Σ"));
        Assert.Equal("\U00010D50", CaseMapping.Embedded.ToLower("\U00010D50"));
        var unchanged = "already lower";
        Assert.Same(unchanged, mapping.ToLower(unchanged));
    }

    // The store's version, and every code point (U+0080 and up; ASCII is built in) its lower() changes.
    private static (string Version, SortedDictionary<int, int> Lower) StoreLowerCase()
    {
        using var duck = new DuckDBConnection("DataSource=:memory:");
        duck.Open();
        using var command = duck.CreateCommand();
        command.CommandText = "SELECT version()";
        var version = (string)command.ExecuteScalar()!;

        command.CommandText = "SELECT i, lower(chr(i::INTEGER)) FROM range(128, 1114112) t(i) WHERE i < 55296 OR i > 57343";
        var lower = new SortedDictionary<int, int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var code = (int)reader.GetInt64(0);
            var lowered = reader.GetString(1);
            var rune = Rune.GetRuneAt(lowered, 0);
            Assert.True(rune.Utf16SequenceLength == lowered.Length, $"U+{code:X4} lower-cases to more than one code point.");
            if (rune.Value != code)
            {
                lower[code] = rune.Value;
            }
        }

        return (version, lower);
    }

    // Runs of (first, last, delta, stride): code points first, first + stride, ... last lower-case to code + delta.
    private static string Generate(string version, SortedDictionary<int, int> lower)
    {
        var runs = new List<(int First, int Last, int Delta, int Stride)>();
        foreach (var (code, lowered) in lower)
        {
            var delta = lowered - code;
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

        var text = new StringBuilder()
            .Append("// <auto-generated>\n")
            .Append(CultureInfo.InvariantCulture, $"// From the embedded store's lower() (DuckDB {version}) by CaseMappingTests: UPDATE_GOLDEN=1 dotnet test.\n")
            .Append("// </auto-generated>\n\n")
            .Append("namespace TellTail.Core.Events;\n\n")
            .Append("public sealed partial class CaseMapping\n{\n")
            .Append("    // Runs of (first, last, delta, stride): code points first, first + stride, ... last lower-case to code + delta.\n")
            .Append("    private static ReadOnlySpan<int> Runs =>\n    [\n");
        foreach (var (first, last, delta, stride) in runs)
        {
            text.Append(CultureInfo.InvariantCulture, $"        0x{first:X4}, 0x{last:X4}, {delta}, {stride},\n");
        }

        return text.Append("    ];\n}\n").ToString();
    }

    // The one code point a mapping lower-cases code to.
    internal static int Lower(CaseMapping mapping, int code)
    {
        var lowered = mapping.ToLower(char.ConvertFromUtf32(code));
        var rune = Rune.GetRuneAt(lowered, 0);
        Assert.True(rune.Utf16SequenceLength == lowered.Length, $"U+{code:X4} lower-cases to more than one code point.");
        return rune.Value;
    }

    private static string TablePath([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "src", "TellTail.Core", "Events", "CaseMapping.Table.cs"));
}
