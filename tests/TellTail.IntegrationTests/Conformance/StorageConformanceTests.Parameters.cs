using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Events;
using TellTail.Data.Signals;
using TellTail.Query;
using TellTail.Query.Sql;
using TellTail.Storage.ClickHouse;
using static TellTail.IntegrationTests.FilterCases;

namespace TellTail.IntegrationTests;

/// <summary>
/// Filters of many different values: ClickHouse 26.1 and later refuse a request of more than 1,000 fields, and each bound
/// value is one, so past that the store packs values into arrays (<see cref="ClickHouseParameters"/>, #327). Every store
/// runs these alike.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    // n: numbers inside and around 0 to 999, and values of other types.
    private static readonly Batch[] FieldData =
    [
        """
        [
          { "timestamp": "2026-12-03T10:00:00Z", "message": "n0", "n": 0 },
          { "timestamp": "2026-12-03T10:00:01Z", "message": "n1", "n": 1 },
          { "timestamp": "2026-12-03T10:00:02Z", "message": "n249", "n": 249 },
          { "timestamp": "2026-12-03T10:00:03Z", "message": "n250", "n": 250.0 },
          { "timestamp": "2026-12-03T10:00:04Z", "message": "n998", "n": 998 },
          { "timestamp": "2026-12-03T10:00:05Z", "message": "n999", "n": 999 },
          { "timestamp": "2026-12-03T10:00:06Z", "message": "n1000", "n": 1000 },
          { "timestamp": "2026-12-03T10:00:07Z", "message": "n-1", "n": -1 },
          { "timestamp": "2026-12-03T10:00:08Z", "message": "n1.5", "n": 1.5 },
          { "timestamp": "2026-12-03T10:00:09Z", "message": "n'5'", "n": "5" },
          { "timestamp": "2026-12-03T10:00:10Z", "message": "n20000", "n": 20000 },
          { "timestamp": "2026-12-03T10:00:11Z", "message": "none" }
        ]
        """,
    ];

    /// <summary>The filter #327 reports: four <c>in</c> lists covering 0 to 999, 3,926 characters, 1,001 different values.</summary>
    private static string FourLists() => string.Join(" or ", Enumerable.Range(0, 4)
        .Select(l => $"n in [{string.Join(',', Enumerable.Range(l * 250, 250))}]"));

    /// <summary>
    /// The filter #327 reports, of 1,001 different values (the path and 0 to 999) in 3,926 characters, runs on every
    /// store: searched, exported, counted, and through the API as the Events page sends it.
    /// </summary>
    [Fact]
    public async Task Filters_of_a_thousand_different_values_run_on_the_store()
    {
        var data = await Backend.DatasetAsync("fields", FieldData);
        var filter = FourLists();
        Assert.Equal(3926, filter.Length);
        Assert.Equal(1001, SqlTranslator.Translate(TqlParser.Parse(filter), ClickHouseDialect.Instance).Parameters.Count);
        string[] expected = ["n0", "n1", "n249", "n250", "n998", "n999"];

        Assert.Equal(expected, (await MessagesAsync(data, filter)).Order(StringComparer.Ordinal));
        var counted = await data.Query.AggregateAsync(new EventAggregation { Query = TqlParser.ParseAggregate($"select count(*) where {filter}") }, Ct);
        Assert.Equal((double)expected.Length, Assert.Single(counted.Rows)[0]);

        var page = await data.Client.GetFromJsonAsync<JsonElement>($"/api/events?limit=1000&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(expected, page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).Order(StringComparer.Ordinal));

        // Not in the lists: everything else, including the events without n.
        var negated = $"not ({filter})";
        Assert.Equal(["n'5'", "n-1", "n1.5", "n1000", "n20000", "none"], (await MessagesAsync(data, negated)).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// As many signals as can be selected, each of values of its own (1,250 together), run with a filter through the API:
    /// search and an aggregate query (#327).
    /// </summary>
    [Fact]
    public async Task Signals_of_different_values_run_together()
    {
        var data = await Backend.DatasetAsync("fields", FieldData);
        var group = $"Values {Guid.NewGuid()}";
        var ids = new List<int>();
        for (var s = 0; s < Signal.MaxSelected; s++)
        {
            var values = Enumerable.Range(s * 25, 25).Select(v => v.ToString(CultureInfo.InvariantCulture));
            var created = await SignalTests.CreateAsync(data.Client, $"Values {s} {Guid.NewGuid()}", $"n in [{string.Join(", ", values)}]", group);
            ids.Add(created.Id);
        }

        const string filter = "n != 1";
        var page = await data.Client.GetFromJsonAsync<JsonElement>(
            $"/api/events?limit=1000&signals={string.Join(',', ids)}&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(
            ["n0", "n1000", "n249", "n250", "n998", "n999"],
            page.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("message").GetString()!).Order(StringComparer.Ordinal));

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = $"select count(*) where {filter}", signals = ids }, Ct);
        response.EnsureSuccessStatusCode();
        Assert.Equal("[[6]]", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").GetRawText());
    }

    /// <summary>
    /// A filter of as many different values as the term cap lets selected signals and a filter come to together
    /// (<see cref="SignalFilter.MaxCombinedSize"/>), on the store: about ten thousand, which ClickHouse takes in arrays of
    /// 16 (#327).
    /// </summary>
    [Fact]
    public async Task Filters_of_different_values_up_to_the_term_cap_run_on_the_store()
    {
        var data = await Backend.DatasetAsync("fields", FieldData);
        Predicate? filter = null;
        for (var start = 0; ; start += TqlParser.MaxListLength)
        {
            var list = TqlParser.Parse($"n in [{string.Join(',', Enumerable.Range(start, TqlParser.MaxListLength))}]");
            var next = filter is null ? list : new OrPredicate(filter, list, default);
            if (next.Size() > SignalFilter.MaxCombinedSize)
            {
                break;
            }

            filter = next;
        }

        var parameters = SqlTranslator.Translate(filter!, ClickHouseDialect.Instance).Parameters.Count;
        Assert.True(parameters > 9000, $"{parameters} parameters");

        var watch = Stopwatch.StartNew();
        var stored = await data.Query.SearchAsync(new EventSearch { Filter = filter, Limit = EventSearch.MaxLimit }, Ct);
        var elapsed = watch.ElapsedMilliseconds;
        string[] expected = ["n0", "n1", "n1000", "n249", "n250", "n998", "n999"];
        Assert.Equal(expected, stored.Select(e => e.Message).Order(StringComparer.Ordinal));
        Assert.Equal(expected, data.Committed.ToArray().Where(EventPredicate.Compile(filter!, await data.Query.CaseMappingAsync(Ct)))
            .Select(e => e.Message).Order(StringComparer.Ordinal));

        var counted = await data.Query.AggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate("select count(*)") with { Where = filter } }, Ct);
        Assert.Equal((double)expected.Length, Assert.Single(counted.Rows)[0]);

        if (data.Query is ClickHouseEventStore)
        {
            ClickHouseQueryLog.Note("Different values up to the term cap on ClickHouse (#327)", $"{filter!.Size():N0} terms, {parameters:N0} values: {elapsed:N0} ms");
        }
    }

    /// <summary>
    /// Every filter case, run on ClickHouse with all its values packed into arrays (as values past the field limit are),
    /// matches what it matches sent one by one: a packed value reads the same wherever the SQL places it (#327).
    /// </summary>
    [Fact]
    public async Task Filters_with_their_values_packed_match_as_they_do_alone()
    {
        if ((await Backend.DatasetAsync("live", LiveEvents)).Query is not ClickHouseEventStore)
        {
            Assert.Skip("ClickHouse only: the other stores take any number of values.");
        }

        var differ = new List<string>();
        foreach (var (name, events, cases) in new (string, LogEvent[], IEnumerable<ITheoryDataRow>)[]
        {
            ("live", LiveEvents, FilterCases.Live),
            ("integers", IntegerEvents, FilterCases.Integers),
            ("comparisons", ComparisonEvents, FilterCases.Comparisons),
            ("regex", RegexEvents, FilterCases.Regex),
            ("functions", FunctionEvents, FilterCases.Functions),
            ("arrays", ArrayEvents, FilterCases.Arrays),
        })
        {
            var data = await Backend.DatasetAsync(name, events);
            foreach (var row in cases)
            {
                var filter = (string)row.GetData()[0]!;
                var parsed = TqlParser.Parse(filter);
                var alone = await data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct);
                var packed = await PackedAsync(() => data.Query.SearchAsync(new EventSearch { Filter = parsed, Limit = EventSearch.MaxLimit }, Ct));
                if (!alone.Select(e => e.Id).SequenceEqual(packed.Select(e => e.Id)))
                {
                    differ.Add($"{name}: {filter}");
                }
            }
        }

        // Aggregates bind values of their own: a time bucket's width, a percentile's fraction.
        var aggregate = await Backend.DatasetAsync("aggregate", AggregateData);
        foreach (var query in new[]
        {
            "select count(*) group by time(1h)",
            "select percentile(Elapsed, 95), percentile(Elapsed, 50) group by @Service",
            "select count(*) where Status in [200, 404] and @Message != 'x' group by Status order by Status limit 2",
            "select count(*) where substring(@Message, 0, 1) = 'a' or extract(@Message, '([a-c])') = 'b'",
        })
        {
            var parsed = TqlParser.ParseAggregate(query);
            var alone = await aggregate.Query.AggregateAsync(new EventAggregation { Query = parsed }, Ct);
            var packed = await PackedAsync(() => aggregate.Query.AggregateAsync(new EventAggregation { Query = parsed }, Ct));
            if (JsonSerializer.Serialize(alone.Rows) != JsonSerializer.Serialize(packed.Rows))
            {
                differ.Add($"aggregate: {query}");
            }
        }

        Assert.Empty(differ);
    }

    // What read returns with the store packing every value it can (ClickHouseEventStore.PackAllParameters), in a flow
    // of its own.
    private static async Task<T> PackedAsync<T>(Func<Task<T>> read)
    {
        return await Task.Run(async () =>
        {
            ClickHouseEventStore.PackAllParameters();
            return await read();
        });
    }

    /// <summary>
    /// Where the server refuses a request for its fields (#327): measured with the driver as the store uses it, reported
    /// per release (ClickHouse 26.1 and later refuse more than 1,000, earlier ones far more), and never within what the
    /// store sends (<see cref="ClickHouseParameters.MaxFields"/>, of which the driver's own fields take at most
    /// <see cref="ClickHouseParameters.DriverFields"/>).
    /// </summary>
    [Fact]
    public async Task The_field_limit_is_past_what_the_store_sends()
    {
        var data = await Backend.DatasetAsync("fields", FieldData);
        if (data.Query is not ClickHouseEventStore)
        {
            Assert.Skip("ClickHouse only: the other stores take any number of values.");
        }

        var fields = new FieldCounter();
        using var http = new HttpClient(fields);
        var connection = ClickHouseQueryLog.ConnectionString(data);
        using var client = new ClickHouseClient(new ClickHouseClientSettings(new ClickHouseClientSettings(connection)) { HttpClient = http });

        async Task<string?> RefusalAsync(int count)
        {
            var parameters = new ClickHouseParameterCollection();
            for (var i = 0; i < count; i++)
            {
                parameters.AddParameter($"p{i}", 1);
            }

            var sql = count == 0 ? "SELECT 0" : $"SELECT length([{string.Join(',', Enumerable.Range(0, count).Select(i => $"{{p{i}:UInt8}}"))}])";
            try
            {
                using var reader = await client.ExecuteReaderAsync(sql, parameters, null, Ct);
                Assert.True(await reader.ReadAsync(Ct));
                Assert.Equal(count, Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
                return null;
            }
            catch (ClickHouseServerException e)
            {
                return e.Message.Split('\n')[0];
            }
        }

        Assert.Null(await RefusalAsync(0));
        var own = fields.Last;
        Assert.InRange(own, 1, ClickHouseParameters.DriverFields);

        // The fewest parameters refused, up to 4,000.
        var (taken, refused) = (0, 4000);
        var refusal = await RefusalAsync(refused);
        if (refusal is not null)
        {
            while (refused - taken > 1)
            {
                var middle = (taken + refused) / 2;
                if (await RefusalAsync(middle) is { } message)
                {
                    (refused, refusal) = (middle, message);
                }
                else
                {
                    taken = middle;
                }
            }
        }

        var version = await ClickHouseQueryLog.VersionAsync(data, Ct);
        ClickHouseQueryLog.Note(
            $"Request fields on ClickHouse {version} (#327)",
            refusal is null
                ? $"{refused + own:N0} fields taken ({refused:N0} parameters and the driver's {own})"
                : $"{taken + own:N0} fields taken, {refused + own:N0} refused ({own} the driver's): {refusal}");
        Assert.True(refusal is null || taken + own >= ClickHouseParameters.MaxFields, $"{taken + own} fields taken");
    }

    // Counts the fields of the last request's URL, then sends it on.
    private sealed class FieldCounter() : DelegatingHandler(new SocketsHttpHandler())
    {
        public int Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request.RequestUri!.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Length;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
