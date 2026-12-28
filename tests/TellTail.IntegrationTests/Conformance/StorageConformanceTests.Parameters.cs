using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using ClickHouse.Driver;
using ClickHouse.Driver.ADO;
using ClickHouse.Driver.ADO.Parameters;
using ClickHouse.Driver.Utility;
using TellTail.Core.Access;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Traces;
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
        var export = await data.Client.GetStringAsync($"/api/events/export?format=json&limit=1000&filter={Uri.EscapeDataString(filter)}", Ct);
        Assert.Equal(expected, JsonDocument.Parse(export).RootElement.EnumerateArray().Select(e => e.GetProperty("message").GetString()!).Order(StringComparer.Ordinal));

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
            ("numbers", NumberEvents, FilterCases.Numbers),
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

    /// <summary>
    /// A heavy trace search that asks for the old analyzer finds with all its values packed what it finds sent one by
    /// one, and still runs on the old analyzer where the server has it (25.8): packed values read the same there too (#327).
    /// Each search runs on a store of its own on the dataset's server (so the packed one meets 26.9's refusal of the old
    /// analyzer afresh, and runs again without it), which shows each request it sends: sent one by one, every query of the
    /// search sends its values as they are; packed, every query sends arrays, which hold each value it doesn't send as it
    /// is, within the store's budget.
    /// </summary>
    [Fact]
    public async Task A_trace_search_on_the_old_analyzer_with_its_values_packed_finds_what_it_does_alone()
    {
        var data = await TraceLimitDatasetAsync();
        if (data.Traces is not ClickHouseEventStore)
        {
            Assert.Skip("ClickHouse only: the other stores take any number of values.");
            return;
        }

        var filter = UpToTheLimit(i => $"a = {i}");
        Assert.Equal((true, true), TraceFilterWeight(filter));
        var search = new TraceSearch { Filter = TqlParser.Parse(filter, TqlTarget.Spans) };
        var alone = await TraceSearchRequestsAsync(data, search, packed: false);
        var packed = await TraceSearchRequestsAsync(data, search, packed: true);

        Assert.Equal(new[] { TraceA, TraceB }.Order(), packed.Traces.Select(t => t.TraceId).Order());
        Assert.Equal(JsonSerializer.Serialize(alone.Traces), JsonSerializer.Serialize(packed.Traces));
        await AssertTraceSearchSentAsync(data, filter, packed.Sent);

        // Sent one by one: no arrays, and the same values in every query.
        var values = alone.Requests[0].Scalars;
        Assert.All(alone.Requests, r =>
        {
            Assert.Empty(r.Arrays);
            Assert.Equal(values, r.Scalars);
        });

        // Packed: arrays in every query, which with the values still sent as they are hold the same values (as many
        // times each), within the budget.
        var expected = values.Select(v => v.Value).Order(StringComparer.Ordinal).ToList();
        Assert.All(packed.Requests, r =>
        {
            Assert.NotEmpty(r.Arrays);
            Assert.Subset(values.Select(v => v.Name).ToHashSet(StringComparer.Ordinal), r.Scalars.Select(v => v.Name).ToHashSet(StringComparer.Ordinal));
            var held = r.Scalars.Select(v => v.Value).Concat(r.Arrays.SelectMany(a => a.Values)).Order(StringComparer.Ordinal).ToList();
            Assert.True(expected.SequenceEqual(held, StringComparer.Ordinal),
                $"Query {r.Id}: {held.Count} values for {expected.Count}; missing [{string.Join(", ", expected.Except(held))}], " +
                $"extra [{string.Join(", ", held.Except(expected))}].");
            Assert.True(r.Parameters <= packed.Budget, $"{r.Parameters} parameters, budget {packed.Budget}.");
        });
    }

    /// <summary>
    /// Lists traces on a store of its own on <paramref name="data"/>'s server, with every value packed when
    /// <paramref name="packed"/> (<see cref="PackedAsync"/>): the traces, the trace search queries it sent (as
    /// <c>TraceSearchSent</c> announces them), and the request each sent with the translator's values: its scalar
    /// values' names and values, its arrays' names and elements (<see cref="ArrayElements"/>), and its parameters in
    /// all. A request belongs to the announced query whose id it sends as <c>query_id</c>.
    /// </summary>
    private static async Task<(
        IReadOnlyList<TraceSummary> Traces,
        List<(string Id, IReadOnlyDictionary<string, object> Settings)> Sent,
        List<(string Id, List<(string Name, string Value)> Scalars, List<(string Name, List<string> Values)> Arrays, int Parameters)> Requests,
        int Budget)> TraceSearchRequestsAsync(Dataset data, TraceSearch search, bool packed)
    {
        var log = new List<(string? Id, IReadOnlyDictionary<string, object>? Settings, string? Query)>();
        using var store = ClickHouseEventStore.Connect(ClickHouseQueryLog.ConnectionString(data), request =>
        {
            lock (log)
            {
                log.Add((null, null, request.RequestUri!.Query));
            }
        });
        store.TraceSearchSent = (id, settings) =>
        {
            lock (log)
            {
                log.Add((id, settings, null));
            }
        };
        // The whole range in one query, as the requests are counted (#349).
        store.TraceSearchWindows = false;
        var traces = packed ? await PackedAsync(() => store.ListTracesAsync(search, Ct)) : await store.ListTracesAsync(search, Ct);

        var sent = new List<(string Id, IReadOnlyDictionary<string, object> Settings)>();
        var requests = new List<(string Id, List<(string Name, string Value)> Scalars, List<(string Name, List<string> Values)> Arrays, int Parameters)>();
        foreach (var (id, settings, query) in log)
        {
            if (id is not null)
            {
                sent.Add((id, settings!));
                continue;
            }

            var fields = query!.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(f => f.IndexOf('=', StringComparison.Ordinal) is var at and >= 0
                    ? (Name: Uri.UnescapeDataString(f[..at]), Value: Uri.UnescapeDataString(f[(at + 1)..]))
                    : (Name: Uri.UnescapeDataString(f), Value: ""))
                .ToList();
            var parameters = fields.Where(f => f.Name.StartsWith("param_", StringComparison.Ordinal)).Select(f => (Name: f.Name[6..], f.Value)).ToList();
            var scalars = parameters.Where(p => p.Name.StartsWith("tql", StringComparison.Ordinal) && p.Name.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0).ToList();
            var arrays = parameters.Where(p => p.Name.StartsWith(ClickHouseParameters.ArrayPrefix, StringComparison.Ordinal))
                .Select(p => (p.Name, Values: ArrayElements(p.Value)))
                .ToList();
            if (scalars.Count + arrays.Count > 0)
            {
                var queryId = fields.Where(f => f.Name == "query_id").Select(f => f.Value).SingleOrDefault();
                Assert.True(queryId is not null && sent.Any(s => s.Id == queryId),
                    $"A request of the translator's values with query_id {queryId ?? "(none)"}, not a trace search query announced before it.");
                requests.Add((queryId!, scalars, arrays, parameters.Count));
            }
        }

        Assert.Equal(sent.Select(s => s.Id), requests.Select(r => r.Id));
        return (traces, sent, requests, store.ParameterBudget());
    }

    [Theory]
    [InlineData("[]", "")]
    [InlineData("[1]", "1")]
    [InlineData("[0,1.5,-2e300]", "0|1.5|-2e300")]
    [InlineData("['a,b','c\\',d','']", "a,b|c',d|")]
    [InlineData("['\\\\',']',[1,'2,\\'3']]", "\\|]|[1,'2,\\'3']")]
    public void Array_parameters_hold_their_elements(string array, string elements) =>
        Assert.Equal(elements, string.Join('|', ArrayElements(array)));

    // The elements of an array parameter as the driver sends it (ClickHouse's array text), each as a scalar parameter
    // sends it: split at the commas at its top level, outside quoted strings (in which a backslash escapes the next
    // character), with a quoted string unquoted. A nested array or tuple stays as its text.
    private static List<string> ArrayElements(string array)
    {
        Assert.True(array.StartsWith('[') && array.EndsWith(']'), $"Not an array: {array}");
        var elements = new List<string>();
        var element = new System.Text.StringBuilder();
        var (depth, any) = (0, false);
        for (var i = 1; i < array.Length - 1; i++)
        {
            var c = array[i];
            any |= !char.IsWhiteSpace(c);
            if (c == '\'')
            {
                // At the top level the string is the element, unquoted; nested, it stays as its text.
                var nested = depth > 0;
                element.Append(nested ? "'" : "");
                for (i++; i < array.Length - 1 && array[i] != '\''; i++)
                {
                    if (array[i] == '\\')
                    {
                        element.Append(nested ? "\\" : "");
                        i++;
                    }

                    element.Append(array[i]);
                }

                element.Append(nested ? "'" : "");
            }
            else if (c == ',' && depth == 0)
            {
                elements.Add(element.ToString().Trim());
                element.Clear();
            }
            else
            {
                depth += c is '[' or '(' ? 1 : c is ']' or ')' ? -1 : 0;
                element.Append(c);
            }
        }

        if (any)
        {
            elements.Add(element.ToString().Trim());
        }

        return elements;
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
    /// A read of exactly as many parameters as the store's budget sends them as they are, and one more packs: on a
    /// connection that sets settings of its own (one of them also a read setting) and a role, each a field the driver
    /// sends too, so the budget leaves room for them (#327). Every request stays within
    /// <see cref="ClickHouseParameters.MaxFields"/> and finds what live tail finds.
    /// </summary>
    [Fact]
    public async Task Reads_at_the_field_budget_send_values_as_they_are_and_one_past_it_packs()
    {
        var data = await Backend.DatasetAsync("fields", FieldData);
        if (data.Query is not ClickHouseEventStore)
        {
            Assert.Skip("ClickHouse only: the other stores take any number of values.");
        }

        var admin = ClickHouseQueryLog.ConnectionString(data);
        var database = new ClickHouseClientSettings(admin).Database;
        var name = "u327_" + Guid.NewGuid().ToString("N")[..12];
        var password = Guid.NewGuid().ToString("N");
        using var client = new ClickHouseClient(admin);
        await client.ExecuteNonQueryAsync($"CREATE ROLE {name}_reader", null, null, Ct);
        try
        {
            await client.ExecuteNonQueryAsync($"GRANT SELECT ON `{database}`.* TO {name}_reader", null, null, Ct);
            await client.ExecuteNonQueryAsync($"CREATE USER {name} IDENTIFIED BY '{password}' DEFAULT ROLE NONE", null, null, Ct);
            await client.ExecuteNonQueryAsync($"GRANT {name}_reader TO {name}", null, null, Ct);

            // Five settings of the connection's own, one it shares with the reads, and the role the user reads with.
            var connection = new DbConnectionStringBuilder { ConnectionString = admin };
            connection["Username"] = name;
            connection["Password"] = password;
            connection["Roles"] = $"{name}_reader";
            connection["set_log_comment"] = "telltail-327";
            connection["set_max_threads"] = "4";
            connection["set_use_query_cache"] = "0";
            connection["set_max_result_rows"] = "0";
            connection["set_max_bytes_to_read"] = "0";
            connection["set_max_query_size"] = ClickHouseEventStore.MaxReadQuerySize.ToString(CultureInfo.InvariantCulture);

            var sent = new ConcurrentQueue<string>();
            using var store = ClickHouseEventStore.Connect(connection.ConnectionString, request => sent.Enqueue(request.RequestUri!.Query));
            var budget = store.ParameterBudget();
            Assert.Equal(ClickHouseParameters.MaxFields - ClickHouseParameters.DriverFields - 10 - 1, budget);

            // The fields of the search of n in 0 to count - 1 (lists of 250 on the one path): all, and the parameters.
            async Task<(string[] Fields, string[] Parameters)> SearchAsync(int count)
            {
                var filter = TqlParser.Parse(string.Join(" or ", Enumerable.Range(0, count).Chunk(250).Select(l => $"n in [{string.Join(',', l)}]")));
                sent.Clear();
                var stored = await store.SearchAsync(new EventSearch { Filter = filter, Limit = EventSearch.MaxLimit }, Ct);
                var live = data.Committed.ToArray().Where(EventPredicate.Compile(filter, await data.Query.CaseMappingAsync(Ct)));
                Assert.Equal(live.Select(e => e.Message).Order(StringComparer.Ordinal), stored.Select(e => e.Message).Order(StringComparer.Ordinal));
                var fields = sent.Select(q => q.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)).MaxBy(f => f.Length)!;
                Assert.InRange(fields.Length, 1, ClickHouseParameters.MaxFields);
                Assert.Contains($"role={name}_reader", fields);
                Assert.Contains("log_comment=telltail-327", fields);
                return (fields, [.. fields.Where(f => f.StartsWith("param_", StringComparison.Ordinal))]);
            }

            // The parameters besides the values: the path, and the store's own.
            var others = (await SearchAsync(1)).Parameters.Length - 1;
            var at = await SearchAsync(budget - others);
            Assert.Equal(budget, at.Parameters.Length);
            Assert.DoesNotContain(at.Parameters, p => p.StartsWith("param_" + ClickHouseParameters.ArrayPrefix, StringComparison.Ordinal));

            var past = await SearchAsync(budget - others + 1);
            Assert.Contains(past.Parameters, p => p.StartsWith("param_" + ClickHouseParameters.ArrayPrefix, StringComparison.Ordinal));
            Assert.True(past.Parameters.Length <= budget, $"{past.Parameters.Length} parameters");

            ClickHouseQueryLog.Note(
                $"Request fields at the parameter budget on ClickHouse {await ClickHouseQueryLog.VersionAsync(data, Ct)} (#327)",
                $"budget {budget}: {at.Fields.Length} fields at it ({at.Parameters.Length} parameters), {past.Fields.Length} one past it ({past.Parameters.Length} parameters, packed)");
        }
        finally
        {
            await client.ExecuteNonQueryAsync($"DROP USER IF EXISTS {name}", null, null, CancellationToken.None);
            await client.ExecuteNonQueryAsync($"DROP ROLE IF EXISTS {name}_reader", null, null, CancellationToken.None);
        }
    }

    /// <summary>
    /// A metric query sends spill settings of its own (#320: the sort's and the aggregation's limits, the sort's ratio and
    /// block size, two-level aggregation), each a field of the request, so its budget is smaller than a plain read's: at
    /// it, a filter's values go as they are, in a request within the fields ClickHouse takes; one past it, they are packed.
    /// Both count what live matching counts.
    /// </summary>
    [Fact]
    public async Task A_metric_filter_at_the_field_budget_with_its_spill_settings_sends_values_as_they_are_and_one_past_it_packs()
    {
        var t0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z", CultureInfo.InvariantCulture);
        int[] numbers = [0, 1, 249, 250, 500, 998, 999, 1000];
        var points = numbers.Select((n, i) => new MetricPoint
        {
            Name = "cpu",
            Type = MetricType.Gauge,
            Timestamp = t0.AddSeconds(i),
            Value = 1,
            Attributes = new Dictionary<string, JsonElement> { ["n"] = JsonSerializer.SerializeToElement(n) },
            IngestedAt = t0,
        }).Append(new MetricPoint { Name = "cpu", Type = MetricType.Gauge, Timestamp = t0.AddSeconds(-1), Value = 1, IngestedAt = t0 }).ToArray();
        var data = await Backend.DatasetAsync("metric-fields", points);
        if (data.Query is not ClickHouseEventStore)
        {
            Assert.Skip("ClickHouse only: the other stores take any number of values.");
        }

        var requests = new ConcurrentQueue<string>();
        using var store = ClickHouseEventStore.Connect(ClickHouseQueryLog.ConnectionString(data), request => requests.Enqueue(request.RequestUri!.Query));
        IReadOnlyDictionary<string, object>? sent = null;
        store.MetricQuerySent = (_, settings) => sent = settings;
        store.MetricSpillBytes = 64 * 1024;
        store.ForceTwoLevelAggregation = true;

        // The count of points whose n is 0 to count - 1 (in lists of 250, within TQL's list and length limits), the
        // request's fields and its parameters.
        async Task<(string[] Fields, string[] Parameters)> CountAsync(int count)
        {
            var query = TqlParser.ParseMetric(
                "metric count(cpu) where " + string.Join(" or ", Enumerable.Range(0, count).Chunk(250).Select(l => $"n in [{string.Join(',', l)}]")));
            requests.Clear();
            var result = await store.QueryMetricAsync(new MetricAggregation { Query = query, Type = MetricType.Gauge, From = t0.AddMinutes(-1), To = t0.AddMinutes(1) }, Ct);
            var expected = numbers.Count(n => n < count);
            Assert.Equal(expected, Convert.ToInt32(Assert.Single(Assert.Single(result.Rows)), CultureInfo.InvariantCulture));
            var fields = requests.Select(q => q.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)).MaxBy(f => f.Length)!;
            Assert.InRange(fields.Length, 1, ClickHouseParameters.MaxFields);
            return (fields, [.. fields.Where(f => f.StartsWith("param_", StringComparison.Ordinal))]);
        }

        // The parameters besides the values (the store's own), and the budget with the settings the query sent.
        var others = (await CountAsync(1)).Parameters.Length - 1;
        Assert.NotNull(sent);
        Assert.Contains("max_bytes_before_external_sort", sent.Keys);
        Assert.Contains("max_bytes_before_external_group_by", sent.Keys);
        var budget = store.ParameterBudget(sent);
        Assert.True(budget < store.ParameterBudget(), $"{budget} with the spill settings, {store.ParameterBudget()} without");

        var at = await CountAsync(budget - others);
        Assert.Equal(budget, at.Parameters.Length);
        Assert.DoesNotContain(at.Parameters, p => p.StartsWith("param_" + ClickHouseParameters.ArrayPrefix, StringComparison.Ordinal));

        var past = await CountAsync(budget - others + 1);
        Assert.Contains(past.Parameters, p => p.StartsWith("param_" + ClickHouseParameters.ArrayPrefix, StringComparison.Ordinal));
        Assert.True(past.Parameters.Length <= budget, $"{past.Parameters.Length} parameters");

        ClickHouseQueryLog.Note(
            $"Metric request fields at the parameter budget with spill settings on ClickHouse {await ClickHouseQueryLog.VersionAsync(data, Ct)} (#320)",
            $"budget {budget} (a plain read's {store.ParameterBudget()}): {at.Fields.Length} fields at it, {past.Fields.Length} one past it (packed)");
    }

    /// <summary>
    /// A caller's metric filter of a thousand values, reading the time (#433), runs on every store: in the metric query,
    /// the list and the check of whether cumulative points are why a query found none. On ClickHouse a scope's values are
    /// packed past the field budget as a query's are (council r4).
    /// </summary>
    [Fact]
    public async Task A_policys_metric_filter_of_a_thousand_values_runs_on_the_store()
    {
        var t0 = DateTimeOffset.Parse("2026-12-03T10:00:00Z", CultureInfo.InvariantCulture);
        int[] numbers = [0, 1, 249, 250, 500, 998, 999, 1000];
        var points = numbers.Select((n, i) => new MetricPoint
        {
            Name = "cpu",
            Type = MetricType.Gauge,
            Timestamp = t0.AddSeconds(i),
            Value = 1,
            Attributes = new Dictionary<string, JsonElement> { ["n"] = JsonSerializer.SerializeToElement(n) },
            IngestedAt = t0,
        }).Append(new MetricPoint { Name = "cpu", Type = MetricType.Gauge, Timestamp = t0.AddSeconds(-1), Value = 1, IngestedAt = t0 })
            .Concat(new[] { 1, 2 }.Select(i => new MetricPoint
            {
                Name = "jobs",
                Type = MetricType.Sum,
                Temporality = MetricTemporalities.Cumulative,
                Monotonic = true,
                Timestamp = t0.AddSeconds(i),
                StartTime = t0.AddHours(-1),
                Value = i,
                Attributes = new Dictionary<string, JsonElement> { ["n"] = JsonSerializer.SerializeToElement(500) },
                IngestedAt = t0,
            }))
            // Either side of the filter's cutoff, a microsecond before t0 (council r5: it keeps its fraction, packed or not).
            .Concat(
            [
                Edge("cpu", MetricType.Gauge, null, t0.AddTicks(-20), 1), Edge("cpu", MetricType.Gauge, null, t0.AddTicks(-10), 1),
                Edge("load", MetricType.Sum, t0.AddTicks(-20), t0.AddSeconds(30), 100), Edge("load", MetricType.Sum, t0.AddTicks(-10), t0.AddSeconds(30), 1),
                Edge("early", MetricType.Sum, t0.AddHours(-1), t0.AddTicks(-20), 1, MetricTemporalities.Cumulative),
                Edge("cut", MetricType.Sum, t0.AddHours(-1), t0.AddTicks(-10), 1, MetricTemporalities.Cumulative),
            ]).ToArray();
        var data = await Backend.DatasetAsync("metric-scope-fields", points);
        var filter = $"@Timestamp >= '2026-12-03T09:59:59.999999Z' and ({FourLists()})";
        Assert.True(filter.Length <= TqlParser.MaxLength, $"{filter.Length} characters");
        var metrics = new ScopedMetricQuery(
            data.Metrics, new FixedAccessScope(AccessScope.Of([new AccessRule(1, "P", null, [], filter)])));

        async Task<bool> ReadsAsync()
        {
            Assert.Equal("1", await RunMetricAsync(metrics, "metric increase(load)", t0.AddMinutes(-1), t0.AddMinutes(1)));
            Assert.Equal("8", await RunMetricAsync(metrics, "metric count(cpu)", t0.AddMinutes(-1), t0.AddMinutes(1)));
            Assert.Equal(["cpu 8", "load 1"], (await metrics.ListMetricsAsync(new MetricListQuery { From = t0.AddMinutes(-1), To = t0.AddMinutes(1) }, Ct)).Select(m => $"{m.Name} {m.Points}"));
            Assert.Equal("", await RunMetricAsync(metrics, "metric count(nothing)", t0.AddMinutes(-1), t0.AddMinutes(1)));
            // A cumulative metric of a value in the lists: refused for it, the check's scope packed too (council r5).
            await Assert.ThrowsAsync<CumulativeRefusedException>(() => RunMetricAsync(metrics, "metric increase(jobs)", t0.AddMinutes(-1), t0.AddMinutes(1)));
            // The check tests a cumulative point at its own time against the cutoff, to the microsecond (council r6).
            Assert.Equal("", await RunMetricAsync(metrics, "metric increase(early)", t0.AddMinutes(-1), t0.AddMinutes(1)));
            await Assert.ThrowsAsync<CumulativeRefusedException>(() => RunMetricAsync(metrics, "metric increase(cut)", t0.AddMinutes(-1), t0.AddMinutes(1)));
            return true;
        }

        // Past the field budget only the cheapest values are packed (the numbers, not the cutoff), so again with every value
        // packed, the cutoff too (council r6).
        Assert.True(await ReadsAsync());
        Assert.True(await PackedAsync(ReadsAsync));
    }

    // A point of n = 0 (#433's test of a policy's metric filter of a thousand values): a gauge at its time, or a sum (a delta
    // unless `temporality` says otherwise).
    private static MetricPoint Edge(
        string name, MetricType type, DateTimeOffset? start, DateTimeOffset at, double value, string temporality = MetricTemporalities.Delta) => new()
        {
            Name = name,
            Type = type,
            Temporality = type == MetricType.Gauge ? MetricTemporalities.Unspecified : temporality,
            Monotonic = type != MetricType.Gauge,
            Timestamp = at,
            StartTime = start ?? DateTimeOffset.UnixEpoch,
            Value = value,
            Attributes = new Dictionary<string, JsonElement> { ["n"] = JsonSerializer.SerializeToElement(0) },
            IngestedAt = at,
        };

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
