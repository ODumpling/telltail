using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// Computed fields (<c>$name</c>): each store runs a field's definition inline and live tail in memory, and both match
/// the same events, in filters, aggregates and group by.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly Batch[] ComputedData =
    [
        """
        [
          { "timestamp": "2026-12-03T10:00:00Z", "message": "a: login user=alice ok", "Bytes": 2048, "Http": { "Route": "/login" }, "StatusCode": 200 },
          { "timestamp": "2026-12-03T10:01:00Z", "message": "b: order 42 placed by user=bob", "Bytes": 512, "Http": { "Route": "/orders" }, "StatusCode": 201 }
        ]
        """,
        """
        [
          { "timestamp": "2026-12-03T10:02:00Z", "message": "c: order 7 failed user=alice", "Bytes": 3072, "Http": { "Route": "/orders" }, "StatusCode": 500 },
          { "timestamp": "2026-12-03T10:03:00Z", "message": "d: nobody here", "Bytes": "big", "StatusCode": 503 },
          { "timestamp": "2026-12-03T10:04:00Z", "message": "e: user=Carol_1 logout", "StatusCode": 200 }
        ]
        """,
    ];

    /// <summary>The fields <see cref="ComputedData"/>'s tests use, as created through the API (kind, then its inputs).</summary>
    private static readonly (string Name, object Input, string Definition)[] ComputedDefinitions =
    [
        ("user", new { kind = "regex", source = "@Message", pattern = @"user=(\w+)" }, ComputedFields.RegexDefinition("@Message", @"user=(\w+)")),
        ("order_id", new { kind = "regex", source = "@Message", pattern = @"order (\d+)" }, ComputedFields.RegexDefinition("@Message", @"order (\d+)")),
        ("kb", new { kind = "expression", expression = "Bytes / 1024" }, "Bytes / 1024"),
        ("route", new { kind = "expression", expression = "Http.Route" }, "Http.Route"),
        ("outcome", new { kind = "expression", expression = "if StatusCode >= 500 then 'error' else 'ok'" }, "if StatusCode >= 500 then 'error' else 'ok'"),
        ("lower_user", new { kind = "expression", expression = @"lower(extract(@Message, 'user=(\w+)'))" }, @"lower(extract(@Message, 'user=(\w+)'))"),
    ];

    private static readonly ComputedFields Computed = new(ComputedDefinitions.Select(d => (d.Name, d.Definition)));

    [Theory]
    [InlineData("$user = 'alice'", "a,c")]
    [InlineData("$user != 'alice'", "b,d,e")]
    [InlineData("has($user)", "a,b,c,e")]
    [InlineData("$user = null", "d")]
    [InlineData("$user like 'a%'", "a,c")]
    [InlineData("$user ci_contains 'CAROL'", "e")]
    [InlineData("$user matches '^[a-c]'", "a,b,c")]
    [InlineData("$user in ['bob', 'Carol_1']", "b,e")]
    [InlineData("$user not in ['bob', 'Carol_1']", "a,c,d")]
    [InlineData("lower($user) = 'carol_1'", "e")]
    [InlineData("$lower_user = 'carol_1'", "e")]
    [InlineData("length($user) = 5", "a,c")]
    [InlineData("$order_id = '42'", "b")]
    [InlineData("$kb >= 2", "a,c")]
    [InlineData("$kb < 1", "b")]
    [InlineData("$kb >= StatusCode / 100", "a")]
    [InlineData("$route = '/orders'", "b,c")]
    [InlineData("$route like '/o%'", "b,c")]
    [InlineData("$route in ['/login']", "a")]
    [InlineData("has($route)", "a,b,c")]
    [InlineData("$outcome = 'error'", "c,d")]
    [InlineData("$outcome = 'ok' and $user = 'alice'", "a")]
    [InlineData("not ($outcome = 'ok')", "c,d")]
    [InlineData("$route = $route", "a,b,c")]
    [InlineData("$route != $route", "d,e")]
    [InlineData("$route = $route and not ($route != $ROUTE)", "a,b,c")]
    [InlineData("$user = $user", "a,b,c,e")]
    [InlineData("$user != $user", "d")]
    [InlineData("$outcome = $outcome and $kb = $kb", "a,b,c")]
    [InlineData("$kb != $kb", "d,e")]
    public async Task Computed_fields_filter_like_the_definitions_written_out(string filter, string expected)
    {
        var data = await ComputedDatasetAsync();
        var parsed = TqlParser.Parse(filter, computed: Computed);
        var stored = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);
        var live = data.Committed.ToArray().Where(EventPredicate.Compile(parsed, await data.Query.CaseMappingAsync(Ct)));
        Assert.Equal(expected.Split(','), Tags(stored));
        Assert.Equal(expected.Split(','), Tags(live));

        // Through the API, with the fields as stored.
        var page = await data.Client.GetFromJsonAsync<JsonElement>($"/api/events?limit=1000&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(expected.Split(','), page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()![..1]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Computed_fields_aggregate_and_group()
    {
        var data = await ComputedDatasetAsync();

        async Task<JsonElement> Query(string query, params int[] signals)
        {
            var response = await data.Client.PostAsJsonAsync("/api/query", new { query, signals }, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }

        var users = await Query("select count(*) group by $user");
        Assert.Equal("$user", users.GetProperty("columns")[0].GetProperty("name").GetString());
        Assert.Equal(["Carol_1|1", "alice|2", "bob|1", "null|1"], ComputedRows(users).Order(StringComparer.Ordinal));

        var outcomes = await Query("select count(*), sum($kb) group by $outcome");
        Assert.Equal(["error|2|3", "ok|3|2.5"], ComputedRows(outcomes).Order(StringComparer.Ordinal));

        var orders = await Query("select count(*) where $route = '/orders' group by $order_id");
        Assert.Equal(["42|1", "7|1"], ComputedRows(orders).Order(StringComparer.Ordinal));

        var routes = await Query("select count(*) group by $route");
        Assert.Equal(["/login|1", "/orders|2", "null|2"], ComputedRows(routes).Order(StringComparer.Ordinal));

        var totals = await Query("select count(distinct $user), max($kb), min($kb), count($route)");
        Assert.Equal(["3|3|0.5|3"], ComputedRows(totals));

        var having = await Query("select count(*) group by $user having count(*) > 1");
        Assert.Equal(["alice|2"], ComputedRows(having));

        // A signal's filter may use them too.
        var created = await data.Client.PostAsJsonAsync("/api/signals", new { title = $"alice {Guid.NewGuid()}", filter = "$user = 'alice'" }, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var signal = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        Assert.Equal(["2"], ComputedRows(await Query("select count(*)", signal)));
        var page = await data.Client.GetFromJsonAsync<JsonElement>($"/api/events?limit=1000&signals={signal}", Ct);
        Assert.Equal(["a", "c"], page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()![..1]).Order(StringComparer.Ordinal));
        Assert.Equal(HttpStatusCode.NoContent, (await data.Client.DeleteAsync($"/api/signals/{signal}", Ct)).StatusCode);
    }

    private static readonly Batch[] ExtractData =
    [
        """
        [
          { "timestamp": "2026-12-03T11:00:00Z", "message": "a", "Text": "key=v" },
          { "timestamp": "2026-12-03T11:01:00Z", "message": "b", "Text": "Zoë 😀 ÄBC" },
          { "timestamp": "2026-12-03T11:02:00Z", "message": "c", "Text": "line1\nline2 user=bob" },
          { "timestamp": "2026-12-03T11:03:00Z", "message": "d", "Text": "<a><b>" },
          { "timestamp": "2026-12-03T11:04:00Z", "message": "e", "Text": "b" },
          { "timestamp": "2026-12-03T11:05:00Z", "message": "f", "Text": "ERROR id=7 Error id=8" },
          { "timestamp": "2026-12-03T11:06:00Z", "message": "g", "Text": 42 }
        ]
        """,
    ];

    /// <summary>
    /// What <c>extract(Text, pattern)</c> gives for each event of <see cref="ExtractData"/> that it matches, as
    /// <c>tag=value</c> (the rest give null): the same in each store and in live tail.
    /// </summary>
    [Theory]
    [InlineData(@"\d+", "c=1;f=7")]
    [InlineData(@"(a)|(b)", "c=;d=a;e=")]
    [InlineData(@"(?:(a)|(b))+", "c=;d=a;e=")]
    [InlineData(@"<(.+)>", "d=a><b")]
    [InlineData(@"<(.+?)>", "d=a")]
    [InlineData(@"(?U)<(.+)>", "d=a")]
    [InlineData(@"(?U)<(.+?)>", "d=a><b")]
    [InlineData(@"line1(.)", "")]
    [InlineData(@"(?s)line1(.)", "c=\n")]
    [InlineData(@"(.+)", "a=key=v;b=Zoë 😀 ÄBC;c=line1;d=<a><b>;e=b;f=ERROR id=7 Error id=8")]
    [InlineData(@"^(line\d)$", "")]
    [InlineData(@"(?m)^(line\d)$", "c=line1")]
    [InlineData(@"(?m)(\w+)$", "a=v;b=BC;c=line1;e=b;f=8")]
    [InlineData(@"Zo(.)", "b=ë")]
    [InlineData(@"(.) Ä", "b=😀")]
    [InlineData(@"(\p{So}+)", "b=😀")]
    [InlineData(@"(?i)(äbc)", "b=ÄBC")]
    [InlineData(@"(?i)(error) id=(\d)", "f=ERROR")]
    [InlineData(@"(?i)error id=(\d)", "f=7")]
    [InlineData(@"Error id=(\d)", "f=8")]
    [InlineData(@"(k|key)", "a=k")]
    [InlineData(@"(k|key)=", "a=key")]
    [InlineData(@"id=(7|7 E)", "f=7")]
    [InlineData(@"(a*)?", "a=;b=;c=;d=;e=;f=")]
    [InlineData(@"user(?:=(\w*))?", "c=bob")]
    [InlineData(@"(?:(\w)\d)+", "c=e")]
    public async Task Extract_gives_the_same_text_everywhere(string pattern, string expected)
    {
        var data = await Backend.DatasetAsync("extract", ExtractData);
        var want = expected.Split(';', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToArray();
        var extract = $"extract(Text, {new StringLiteral(pattern, default)})";

        // The stores, as a group by key.
        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = $"select count(*) where {extract} != null group by @Message, {extract}" }, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var rows = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray()
            .Select(r => $"{r[0].GetString()}={r[1].GetString()}").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(want, rows);

        // Live tail, as a filter.
        var live = data.Committed.ToArray();
        var mapping = await data.Query.CaseMappingAsync(Ct);
        foreach (var e in live)
        {
            var value = want.FirstOrDefault(w => w[0] == e.Message[0])?[2..];
            var filter = value is null ? $"{extract} = null" : $"{extract} = {new StringLiteral(value, default)}";
            Assert.True(EventPredicate.Compile(TqlParser.Parse(filter), mapping)(e), $"{e.Message}: {filter}");

            // The stores, as a filter.
            var page = await data.Client.GetFromJsonAsync<JsonElement>($"/api/events?limit=1000&filter={Uri.EscapeDataString(filter)}", Ct);
            Assert.Contains(page.GetProperty("events").EnumerateArray(), m => m.GetProperty("message").GetString() == e.Message);
        }
    }

    private async Task<Dataset> ComputedDatasetAsync()
    {
        var data = await Backend.DatasetAsync("computed", ComputedData);

        // Created once per dataset (its tests run one at a time).
        var existing = (await data.Client.GetFromJsonAsync<JsonElement>("/api/computed-fields", Ct))
            .EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, input, _) in ComputedDefinitions.Where(d => !existing.Contains(d.Name)))
        {
            var body = JsonSerializer.SerializeToElement(input);
            var fields = body.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.GetString());
            fields["name"] = name;
            var response = await data.Client.PostAsJsonAsync("/api/computed-fields", fields, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        }

        return data;
    }

    private static string[] Tags(IEnumerable<LogEvent> events) =>
        [.. events.Select(e => e.Message[..1]).Order(StringComparer.Ordinal)];

    private static string[] ComputedRows(JsonElement result) =>
    [
        .. result.GetProperty("rows").EnumerateArray().Select(row => string.Join('|', row.EnumerateArray().Select(v => v.ValueKind switch
        {
            JsonValueKind.Null => "null",
            JsonValueKind.Number => v.GetDouble().ToString(CultureInfo.InvariantCulture),
            _ => v.ToString(),
        }))),
    ];
}
