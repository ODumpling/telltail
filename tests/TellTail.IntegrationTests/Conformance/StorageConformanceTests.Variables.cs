using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace TellTail.IntegrationTests;

/// <summary>
/// Dashboard variables and ad-hoc filters through <c>POST /api/query</c>: a value that reads as a number matches the
/// number and the text, and every query as run (All leaving comparisons out, an if folded) is printed back as a query
/// that parses again without variables and gives the same result.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // Status 500 as a number and as text; "slow" and "404x" are text where numbers are elsewhere.
    private static readonly Batch[] VariableData =
    [
        """
        [
          { "timestamp": "2026-12-03T10:01:00Z", "service": "api", "message": "a", "Elapsed": 100, "Status": 500 },
          { "timestamp": "2026-12-03T10:02:00Z", "service": "api", "level": "Error", "message": "b", "Elapsed": 300, "Status": "500" },
          { "timestamp": "2026-12-03T10:03:00Z", "service": "web", "message": "c", "Elapsed": "slow", "Status": 200 }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-03T11:00:00Z", "service": "web", "level": "Error", "message": "d", "Elapsed": 50, "Status": 404 },
          { "timestamp": "2026-12-03T11:30:00Z", "message": "e", "Elapsed": 20, "Status": "404x" }
        ]
        """,
    ];

    [Theory]
    // v set to All (null): the comparisons on it are left out, whatever the operator, under not too.
    [InlineData("select count(*) where not (@Service = {{v}})", null, "select count(*)", "[[5]]")]
    [InlineData("select count(*) where @Service != {{v}} and @Level = 'Error'", null, "select count(*) where (@Level = 'Error')", "[[2]]")]
    [InlineData("select count(*) where not (@Service = {{v}} or @Level = 'Error')", null, "select count(*) where (not (@Level = 'Error'))", "[[3]]")]
    [InlineData("select sum(if @Service = {{v}} then Elapsed else 0)", null, "select sum(Elapsed + 0)", "[[470]]")]
    [InlineData("select count(*) where (if @Service = {{v}} then Elapsed else 0) > 60", null, "select count(*) where ((Elapsed + 0) > 60)", "[[2]]")]
    [InlineData("select count(*) group by if @Service = {{v}} then @Service else 'other'", null, "select count(*) group by @Service", null)]
    [InlineData("select count(*) group by if @Service = {{v}} then Elapsed else 0", null, "select count(*) group by Elapsed + 0", null)]
    // With a value.
    [InlineData("select sum(if @Service = {{v}} then Elapsed else 0)", "api", "select sum(if (@Service = 'api') then Elapsed else 0)", "[[400]]")]
    [InlineData("select count(*) where not (@Service = {{v}} or @Level = 'Error')", "api", null, "[[2]]")]
    [InlineData("select count(*) where @Service != {{v}}", "api", null, "[[3]]")]
    // A value that reads as a number matches the number and the text; a text one only text.
    [InlineData("select count(*) where Status = {{v}}", "500", "select count(*) where (Status in [500, '500'])", "[[2]]")]
    [InlineData("select count(*) where Status in {{v}}", "404x", "select count(*) where (Status in ['404x'])", "[[1]]")]
    [InlineData("select count(*) where Status != {{v}}", "500", null, "[[3]]")]
    [InlineData("select count(*) where Status >= {{v}}", "404", "select count(*) where (Status >= 404)", "[[2]]")]
    // An order by key that is the group key holding a variable: with All folded, with one value and with several (the
    // same in list in both clauses).
    [InlineData("select count(*) group by if @Service = {{v}} then @Service else 'other' order by if @Service = {{v}} then @Service else 'other'", null, "select count(*) group by @Service order by @Service", null)]
    [InlineData("select count(*) group by if @Service = {{v}} then 'a' else 'b' order by if @Service = {{v}} then 'a' else 'b'", "api", null, """[["a",2],["b",3]]""")]
    [InlineData("select count(*) group by if @Service = {{v}} then 'a' else 'b' order by if @Service = {{v}} then 'a' else 'b' desc", "api|web", null, """[["b",1],["a",4]]""")]
    public async Task Variables_run_as_their_printed_query(string query, string? value, string? printed, string? rows)
    {
        var variables = new Dictionary<string, string[]?> { ["v"] = value?.Split('|') };
        var bound = await VariableQueryAsync(new { query, variables });
        var text = bound.GetProperty("query").GetString()!;
        if (printed is not null)
        {
            Assert.Equal(printed, text);
        }

        if (rows is not null)
        {
            Assert.Equal(rows, bound.GetProperty("rows").GetRawText());
        }

        // The query as run, without variables: the same result.
        Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
        var written = await VariableQueryAsync(new { query = text });
        Assert.Equal(bound.GetProperty("columns").GetRawText(), written.GetProperty("columns").GetRawText());
        Assert.Equal(bound.GetProperty("rows").GetRawText(), written.GetProperty("rows").GetRawText());
    }

    // v set to All where folding would leave a value TQL doesn't take on its own: the if stays, always its then value.
    // It runs (not echoed: it prints with the variable).
    [Theory]
    [InlineData("select count(*), sum(if @Service = {{v}} then 1 else 0)", "[[5,5]]")]
    [InlineData("select count(*) where (if @Service = {{v}} then 1 else 0) > 0", "[[5]]")]
    [InlineData("select count(if @Service = {{v}} then null else 'a')", "[[0]]")]
    [InlineData("select count(*) group by if @Service = {{v}} then 'a' else 'b'", """[["a",5]]""")]
    [InlineData("select count(*) group by if @Service = {{v}} then 'a' else 'b' order by if @Service = {{v}} then 'a' else 'b'", """[["a",5]]""")]
    [InlineData("select sum(if @Service = {{v}} then 1 else 0), sum(if not (@Service = {{v}}) then 1 else 0)", "[[5,5]]")]
    public async Task All_keeps_an_if_that_would_leave_a_lone_value(string query, string rows)
    {
        var result = await VariableQueryAsync(new { query, variables = new Dictionary<string, string[]?> { ["v"] = null } });
        Assert.Equal(rows, result.GetProperty("rows").GetRawText());
        Assert.False(result.TryGetProperty("query", out var echoed) && echoed.ValueKind != JsonValueKind.Null);
    }

    // Two ifs whose conditions are partly on All, on different variables: two columns (or group keys), each the rest of
    // its condition. Not echoed: as run, they are the same if twice.
    [Theory]
    [InlineData("select count(*), sum(if @Service = {{v}} and @Level = 'Error' then 1 else 0), sum(if @Level = 'Error' and @Service = {{w}} then 1 else 0)", "[[5,2,2]]")]
    [InlineData("select count(*) group by if @Service = {{v}} and @Level = 'Error' then 'a' else 'b', if @Service = {{w}} or @Level = 'Error' then 'a' else 'b' order by count(*)", """[["a","a",2],["b","b",3]]""")]
    public async Task All_keeps_partly_left_out_ifs_apart(string query, string rows)
    {
        var result = await VariableQueryAsync(new { query, variables = new Dictionary<string, string[]?> { ["v"] = null, ["w"] = null } });
        Assert.Equal(rows, result.GetProperty("rows").GetRawText());
        Assert.False(result.TryGetProperty("query", out var echoed) && echoed.ValueKind != JsonValueKind.Null);
    }

    // One if whose condition is partly on All: echoed as it runs (the rest of its condition), giving the same rows; its
    // column is named as written, with the variable, so only the echo's column name differs.
    [Fact]
    public async Task A_partly_left_out_if_opens_as_it_runs()
    {
        const string Key = "if @Service = {{v}} and @Level = 'Error' then 'a' else 'b'";
        var bound = await VariableQueryAsync(new { query = $"select count(*) group by {Key} order by {Key}", variables = new Dictionary<string, string[]?> { ["v"] = null } });
        Assert.Equal("if ((@Service = {{v}}) and (@Level = 'Error')) then 'a' else 'b'", bound.GetProperty("columns")[0].GetProperty("name").GetString());
        Assert.Equal("""[["a",2],["b",3]]""", bound.GetProperty("rows").GetRawText());

        var text = bound.GetProperty("query").GetString();
        Assert.Equal("select count(*) group by if (@Level = 'Error') then 'a' else 'b' order by if (@Level = 'Error') then 'a' else 'b'", text);
        Assert.Equal(bound.GetProperty("rows").GetRawText(), (await VariableQueryAsync(new { query = text })).GetProperty("rows").GetRawText());
    }

    // A long run of and in an if's condition, every other comparison on All: it runs and is echoed flat, as the rest of
    // it (Gemini r5: the echo nested 67 deep, so it wasn't offered, and the SQL nested once per comparison).
    [Fact]
    public async Task A_long_run_partly_on_all_runs_flat()
    {
        var terms = string.Concat(Enumerable.Range(1000, 65).Select(i => $" and @Service = {{{{v}}}} and Status != {i}"));
        var bound = await VariableQueryAsync(new
        {
            query = $"select count(*) where (if @Level = 'Error'{terms} then 1 else 0) = 1",
            variables = new Dictionary<string, string[]?> { ["v"] = null },
        });
        Assert.Equal("[[2]]", bound.GetProperty("rows").GetRawText());

        var text = bound.GetProperty("query").GetString()!;
        Assert.StartsWith("select count(*) where ((if ((@Level = 'Error') and (Status != 1000) and (Status != 1001) and ", text, StringComparison.Ordinal);
        Assert.Equal("[[2]]", (await VariableQueryAsync(new { query = text })).GetProperty("rows").GetRawText());
    }

    [Theory]
    [InlineData("Status", "=", "500", "[[2]]")]
    [InlineData("Status", "!=", "500", "[[3]]")]
    [InlineData("Status", ">", "300", "[[2]]")]
    [InlineData("Elapsed", "=", "slow", "[[1]]")]
    public async Task Ad_hoc_filters_match_numbers_and_text(string property, string op, string value, string rows)
    {
        var result = await VariableQueryAsync(new { query = "select count(*)", filters = new[] { new { property, @operator = op, value } } });
        Assert.Equal(rows, result.GetProperty("rows").GetRawText());

        var written = await VariableQueryAsync(new { query = result.GetProperty("query").GetString() });
        Assert.Equal(rows, written.GetProperty("rows").GetRawText());
    }

    private async Task<JsonElement> VariableQueryAsync(object body)
    {
        var data = await Backend.DatasetAsync("variables", VariableData);
        var response = await data.Client.PostAsJsonAsync("/api/query", body, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }
}
