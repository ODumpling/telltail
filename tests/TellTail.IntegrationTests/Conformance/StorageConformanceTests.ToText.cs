using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>to_text()</c> writes each value the same on every store and in live tail; <c>lookup</c> looks a number up by that
/// text, and with <c>ci</c> ignores case as the store lower-cases (the first row of keys that differ only by case).
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Value V of each event, by message (embedded: a segment, then hot), and its text; S a key to look up ignoring case;
    // Items an array of values and Big a number that overflows when multiplied.
    private static readonly Batch[] ToTextData =
    [
        """
        [
          { "timestamp": "2026-12-04T10:00:00Z", "message": "int", "V": 404, "S": "Checkout", "Items": [1, 2.50, "x", true], "Big": 1e308 },
          { "timestamp": "2026-12-04T10:01:00Z", "message": "whole double", "V": 404.0, "S": "checkout" },
          { "timestamp": "2026-12-04T10:02:00Z", "message": "exponent", "V": 4.04e2, "S": "CHECKOUT" },
          { "timestamp": "2026-12-04T10:03:00Z", "message": "thousand", "V": 1e3, "S": "İ" },
          { "timestamp": "2026-12-04T10:04:00Z", "message": "sum", "V": 0.30000000000000004, "S": "i" },
          { "timestamp": "2026-12-04T10:05:00Z", "message": "half up", "V": 1.0000005, "S": "I" },
          { "timestamp": "2026-12-04T10:06:00Z", "message": "carry", "V": 0.9999995, "S": "Σ" },
          { "timestamp": "2026-12-04T10:07:00Z", "message": "negative zero", "V": -0.0000004, "S": "σ" },
          { "timestamp": "2026-12-04T10:08:00Z", "message": "tiny", "V": 2.5e-7, "S": "x" },
          { "timestamp": "2026-12-04T10:09:00Z", "message": "six decimals", "V": 123456789.123456 }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-04T11:00:00Z", "message": "half", "V": 4503599627370495.5 },
          { "timestamp": "2026-12-04T11:01:00Z", "message": "past 2^53", "V": 9007199254740993 },
          { "timestamp": "2026-12-04T11:02:00Z", "message": "max", "V": 18446744073709551615 },
          { "timestamp": "2026-12-04T11:03:00Z", "message": "past 2^64", "V": 1e20 },
          { "timestamp": "2026-12-04T11:04:00Z", "message": "minus", "V": -1.5 },
          { "timestamp": "2026-12-04T11:05:00Z", "message": "minus zero", "V": -0.0 },
          { "timestamp": "2026-12-04T11:06:00Z", "message": "true", "V": true },
          { "timestamp": "2026-12-04T11:07:00Z", "message": "text", "V": "x" },
          { "timestamp": "2026-12-04T11:08:00Z", "message": "object", "V": {} },
          { "timestamp": "2026-12-04T11:09:00Z", "message": "array", "V": [] },
          { "timestamp": "2026-12-04T11:10:00Z", "message": "null", "V": null },
          { "timestamp": "2026-12-04T11:11:00Z", "message": "missing" }
        ]
        """,
    ];

    // What to_text(V) gives for each event (by message).
    private static readonly Dictionary<string, string?> ToTextOfV = new()
    {
        ["int"] = "404",
        ["whole double"] = "404",
        ["exponent"] = "404",
        ["thousand"] = "1000",
        ["sum"] = "0.3",
        ["half up"] = "1.000001",
        ["carry"] = "1",
        ["negative zero"] = "0",
        ["tiny"] = "0",
        ["six decimals"] = "123456789.123456",
        ["half"] = "4503599627370495.5",
        ["past 2^53"] = "9007199254740993",
        ["max"] = "18446744073709551615",
        ["past 2^64"] = null,
        ["minus"] = "-1.5",
        ["minus zero"] = "0",
        ["true"] = "true",
        ["text"] = "x",
        ["object"] = null,
        ["array"] = null,
        ["null"] = null,
        ["missing"] = null,
    };

    /// <summary>Each value's text, as listed, from the store (a field, a filter, a group key, a stats column) and in memory.</summary>
    [Fact]
    public async Task To_text_writes_each_value_the_same_on_every_store_and_in_memory()
    {
        var data = await Backend.DatasetAsync("to-text", ToTextData);

        Assert.Equal(ToTextOfV.OrderBy(p => p.Key, StringComparer.Ordinal), await TextsAsync(data, "| fields @Message, to_text(V) | limit 100"));
        Assert.Equal(ToTextOfV.OrderBy(p => p.Key, StringComparer.Ordinal), await TextsAsync(data, "| eval t = to_text(V) | fields @Message, t | limit 100"));

        // A filter: the same events on the store as in memory (live tail).
        foreach (var text in ToTextOfV.Values.Distinct())
        {
            var expected = ToTextOfV.Where(p => p.Value == text).Select(p => p.Key).Order(StringComparer.Ordinal);
            var filter = text is null ? "to_text(V) = null" : $"to_text(V) = '{text}'";
            Assert.Equal(expected, (await MessagesAsync(data, filter)).Order(StringComparer.Ordinal));
        }

        // Grouped by it, and of a column of V after stats (V's groups: 404 with 404.0 and 4.04e2, -0.0 with 0).
        var groups = Counts(ToTextOfV.Values.Select(t => (t, 1)));
        Assert.Equal(groups, Counts(Cells(await PipelineOn(data, "| stats count(*) as n by to_text(V) as t | limit 100")).Select(r => (r[0], Count(r[1])))));
        Assert.Equal(groups, Counts(Cells(await PipelineOn(data, "| stats count(*) as n by V | eval t = to_text(V) | fields t, n | limit 100")).Select(r => (r[0], Count(r[1])))));

        static int Count(string? n) => int.Parse(n!, System.Globalization.CultureInfo.InvariantCulture);
        static List<KeyValuePair<string, int>> Counts(IEnumerable<(string? Text, int N)> rows) =>
            [.. rows.GroupBy(r => r.Text ?? "null").Select(g => KeyValuePair.Create(g.Key, g.Sum(r => r.N))).OrderBy(p => p.Key, StringComparer.Ordinal)];
    }

    /// <summary>
    /// A lookup by a number finds the row keyed by its text; with <c>ci</c>, by its lower-cased text (<c>İ</c> as <c>i</c>),
    /// keys that differ only by case giving their first row.
    /// </summary>
    [Fact]
    public async Task Lookups_find_a_number_by_its_text_and_ignore_case_with_ci()
    {
        var data = await Backend.DatasetAsync("to-text", ToTextData);
        foreach (var (name, csv) in new[]
        {
            ("text-codes", "code,name\n404,not found\n1000,thousand\n0.3,third\n18446744073709551615,max\ntrue,yes\nx,ex\n"),
            ("text-keys", "key,row\nCheckout,first\ncheckout,second\nİ,dotted\ni,small\nσ,sigma\nΣ,capital\n"),
        })
        {
            var put = await data.Client.PutAsync($"/api/lookup-tables/{name}", new StringContent(csv, Encoding.UTF8, "text/csv"), Ct);
            put.EnsureSuccessStatusCode();
        }

        var byNumber = await TextsAsync(data, "| lookup `text-codes` on code = V | fields @Message, name | limit 100");
        Assert.Equal(
            ["exponent|not found", "int|not found", "max|max", "sum|third", "text|ex", "thousand|thousand", "true|yes", "whole double|not found"],
            byNumber.Where(p => p.Value is not null).Select(p => $"{p.Key}|{p.Value}"));

        // A value that overflows looks up nothing (rather than failing the query).
        var overflowed = await TextsAsync(data, "has(Big) | lookup `text-codes` on code = Big * 10 | fields @Message, name | limit 100");
        Assert.Equal(["int|null"], overflowed.Select(p => $"{p.Key}|{p.Value ?? "null"}"));

        var exact = await TextsAsync(data, "has(S) | lookup `text-keys` on key = S | fields @Message, row | limit 100");
        var ignoringCase = await TextsAsync(data, "has(S) | lookup `text-keys` on key = S ci | fields @Message, row | limit 100");
        Assert.Equal(
            ["carry|capital", "exponent|null", "half up|null", "int|first", "negative zero|sigma", "sum|small", "thousand|dotted", "tiny|null", "whole double|second"],
            exact.Select(p => $"{p.Key}|{p.Value ?? "null"}"));
        Assert.Equal(
            ["carry|sigma", "exponent|first", "half up|dotted", "int|first", "negative zero|sigma", "sum|dotted", "thousand|dotted", "tiny|null", "whole double|first"],
            ignoringCase.Select(p => $"{p.Key}|{p.Value ?? "null"}"));
    }

    /// <summary>
    /// to_text() of number expressions (an overflow, NaN), of an if's branches, of an array's elements and of text
    /// functions, the same on the store as in memory; after stats, of number and text columns.
    /// </summary>
    [Fact]
    public async Task To_text_of_expressions_elements_and_stats_columns()
    {
        var data = await Backend.DatasetAsync("to-text", ToTextData);

        string[] onlyInt = ["int"];
        Assert.Equal(onlyInt, await MessagesAsync(data, "has(Big) and to_text(Big * 10) = null"));
        Assert.Equal(onlyInt, await MessagesAsync(data, "has(Big) and to_text(Big * 10 - Big * 10) = null"));
        Assert.Equal(onlyInt, await MessagesAsync(data, "to_text(Big / 1e300) = '100000000'"));
        Assert.Equal(onlyInt, await MessagesAsync(data, "to_text(Items[?]) = '2.5'"));
        Assert.Equal(onlyInt, await MessagesAsync(data, "to_text(Items[?]) = 'true'"));
        Assert.Equal(onlyInt, await MessagesAsync(data, "to_text(Items[0]) = '1'"));
        Assert.Equal(["exponent", "int", "whole double"], (await MessagesAsync(data, "to_text(if has(S) then V else 0) = '404'")).Order(StringComparer.Ordinal));
        Assert.Equal(["int", "max", "sum"], (await MessagesAsync(data, "to_text(length(@Message)) = '3'")).Order(StringComparer.Ordinal));
        Assert.Equal(["exponent", "int", "whole double"], (await MessagesAsync(data, "to_text(V + 0) = '404'")).Order(StringComparer.Ordinal));

        // After stats: a sum (-1.5 + 0.30000000000000004), a count's fraction and a text column.
        Assert.Equal(["-1.2"], Cells(await PipelineOn(data, "@Message = 'minus' or @Message = 'sum' | stats sum(V) as a | eval t = to_text(a) | fields t")).Select(r => r[0]));
        Assert.Equal(["7.333333"], Cells(await PipelineOn(data, "| stats count(*) as n | eval t = to_text(n / 3) | fields t")).Select(r => r[0]));
        Assert.Equal(["text"], Cells(await PipelineOn(data, "@Message = 'text' | stats count(*) by @Message as m | eval t = to_text(m) | fields t")).Select(r => r[0]));
    }

    // The rows of a query of a message and one text column, by message.
    private async Task<IEnumerable<KeyValuePair<string, string?>>> TextsAsync(Dataset data, string query) =>
        Cells(await PipelineOn(data, query)).Select(r => KeyValuePair.Create(r[0]!, r[1])).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();

    private static List<string?[]> Cells(JsonElement result) =>
        [.. result.GetProperty("rows").EnumerateArray().Select(r => r.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? null : v.ToString()).ToArray())];

    private static async Task<JsonElement> PipelineOn(Dataset data, string query)
    {
        var response = await data.Client.PostAsJsonAsync("/api/query", new { query }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
