using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Events;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// <c>GET /api/events/export</c>: formats, paging past one store page, the row cap and a timeout mid-stream. Range,
/// timeout and disconnect on every store are in <see cref="StorageConformanceTests{TBackend}"/> (Limits).
/// </summary>
public sealed class ExportTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<TellTailFactory> _servers = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var server in _servers)
        {
            await server.DisposeAsync();
        }
    }

    private const string Sample =
        """
        [
          { "timestamp": "2026-12-03T10:00:00Z", "level": "Information", "messageTemplate": "Paid {Amount} for {Order}", "Amount": 12.5, "Order": "A-1", "service": "checkout", "environment": "prod", "resource": { "host.name": "web-1" } },
          { "timestamp": "2026-12-03T10:00:01Z", "level": "Error", "message": "Line one, \"quoted\"\nline two", "exception": "System.Exception: boom\n   at Main()", "traceId": "4bf92f3577b34da6a3ce929d0e0e4736", "spanId": "00f067aa0ba902b7", "@weird": true },
          { "timestamp": "2026-12-03T10:00:02Z", "level": "Warning", "message": "=HYPERLINK(\"http://x\")", "service": "billing", "properties": { "Service": "kept as property" } },
          { "timestamp": "2026-12-03T10:00:03Z", "level": "Debug", "message": "outside the range" }
        ]
        """;

    private const string Range = "from=2026-12-03T10:00:00Z&to=2026-12-03T10:00:03Z";

    [Fact]
    public async Task Csv_has_a_header_quoted_cells_json_properties_and_no_formulas()
    {
        var client = await SeededAsync(Sample);

        using var response = await client.GetAsync($"/api/events/export?format=csv&{Range}", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType.CharSet);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Matches(@"^""?telltail-events-\d{8}T\d{6}Z\.csv""?$", response.Content.Headers.ContentDisposition.FileName);
        var rows = ParseCsv(await response.Content.ReadAsStringAsync(Ct));

        Assert.Equal(
            ["timestamp", "level", "message", "exception", "service", "environment", "traceId", "spanId", "id", "messageTemplate", "properties", "resource"],
            rows[0]);
        var events = rows.Skip(1).Select(r => rows[0].Zip(r).ToDictionary(p => p.First, p => p.Second)).ToList();
        Assert.Equal(["Warning", "Error", "Information"], events.Select(e => e["level"]));

        // Newest first; a formula-like value is defused.
        Assert.Equal("'=HYPERLINK(\"http://x\")", events[0]["message"]);
        Assert.Equal("billing", events[0]["service"]);

        var error = events[1];
        Assert.Equal("2026-12-03T10:00:01.0000000Z", error["timestamp"]);
        Assert.Equal("Line one, \"quoted\"\nline two", error["message"]);
        Assert.Equal("System.Exception: boom\n   at Main()", error["exception"]);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", error["traceId"]);
        Assert.Equal("00f067aa0ba902b7", error["spanId"]);
        Assert.True(Guid.TryParse(error["id"], out _));
        Assert.Equal("", error["service"]);

        var paid = events[2];
        Assert.Equal("Paid 12.5 for A-1", paid["message"]);
        Assert.Equal("Paid {Amount} for {Order}", paid["messageTemplate"]);
        Assert.Equal("checkout", paid["service"]);
        Assert.Equal("prod", paid["environment"]);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"Amount":12.5,"Order":"A-1"}"""), JsonNode.Parse(paid["properties"])));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"host.name":"web-1"}"""), JsonNode.Parse(paid["resource"])));
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+1")]
    [InlineData("-1")]
    [InlineData("@SUM(A1)")]
    [InlineData("\tx")]
    [InlineData("\rx")]
    [InlineData("\nx")]
    [InlineData("\uFF1D1+1")]
    [InlineData("\uFF0B1")]
    [InlineData("\uFF0D1")]
    [InlineData("\uFF20SUM(A1)")]
    public void Csv_defuses_every_formula_start(string message)
    {
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new TellTail.Server.EventExportWriter(TellTail.Server.ExportFormat.Csv, output))
        {
            writer.Write(new LogEvent
            {
                Id = Guid.CreateVersion7(),
                Timestamp = DateTimeOffset.UnixEpoch,
                IngestedAt = DateTimeOffset.UnixEpoch,
                Level = "Information",
                MessageTemplate = "t",
                Message = message,
                TemplateHash = 0,
            });
        }

        var cells = ParseCsv(Encoding.UTF8.GetString(output.WrittenSpan))[0];
        Assert.Equal("'" + message, cells[2]);
    }

    [Theory]
    [InlineData("a;=cmd|' /C calc'!A0;b;\uFF20x")]
    [InlineData("x\n=HYPERLINK(\"http://evil\")")]
    [InlineData("x\r\n+1;-2")]
    [InlineData("a,b;\"=1")]
    [InlineData("a;\"\"@SUM(A1)")]
    public void Csv_has_no_formula_cell_when_read_with_semicolons(string message)
    {
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new TellTail.Server.EventExportWriter(TellTail.Server.ExportFormat.Csv, output))
        {
            writer.Write(new LogEvent
            {
                Id = Guid.CreateVersion7(),
                Timestamp = DateTimeOffset.UnixEpoch,
                IngestedAt = DateTimeOffset.UnixEpoch,
                Level = "Information",
                MessageTemplate = "t",
                Message = message,
                TemplateHash = 0,
            });
        }

        var text = Encoding.UTF8.GetString(output.WrittenSpan);
        // Read as a ';'-separated spreadsheet would: no cell starts a formula.
        var cells = ParseCsv(text, ';').SelectMany(r => r).Where(c => c.Length > 0).ToList();
        Assert.True(cells.Count > 1, "the value should split");
        Assert.DoesNotContain(cells, c => TellTail.Server.EventExportWriter.FormulaStart.Contains(c[0]));
    }

    [Fact]
    public async Task Json_is_the_search_results_as_one_array()
    {
        var client = await SeededAsync(Sample);
        var filter = Uri.EscapeDataString("@Level >= 'Information'");

        using var response = await client.GetAsync($"/api/events/export?format=json&filter={filter}&{Range}", Ct);

        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.EndsWith(".json", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'), StringComparison.Ordinal);
        var exported = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsArray();
        var searched = JsonNode.Parse(await client.GetStringAsync($"/api/events?filter={filter}&{Range}", Ct))!["events"]!.AsArray();
        Assert.Equal(3, exported.Count);
        Assert.True(JsonNode.DeepEquals(searched, exported), $"export:\n{exported}\nsearch:\n{searched}");
    }

    [Fact]
    public async Task Clef_lines_ingest_back_into_the_same_events()
    {
        var client = await SeededAsync(Sample);

        using var response = await client.GetAsync($"/api/events/export?format=CLEF&{Range}", Ct);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType!.MediaType);
        Assert.EndsWith(".clef", response.Content.Headers.ContentDisposition!.FileName!.Trim('"'), StringComparison.Ordinal);
        var clef = await response.Content.ReadAsStringAsync(Ct);
        var lines = clef.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.EndsWith("\n", clef, StringComparison.Ordinal);

        var error = JsonNode.Parse(lines[1])!.AsObject();
        Assert.Equal("2026-12-03T10:00:01.0000000Z", (string?)error["@t"]);
        Assert.Equal("Error", (string?)error["@l"]);
        Assert.Equal("System.Exception: boom\n   at Main()", (string?)error["@x"]);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", (string?)error["@tr"]);
        Assert.Equal("00f067aa0ba902b7", (string?)error["@sp"]);
        Assert.True((bool)error["@@weird"]!);
        Assert.Matches("^[0-9a-f]{8}$", (string?)error["@i"]);

        var paid = JsonNode.Parse(lines[2])!.AsObject();
        Assert.Equal("checkout", (string?)paid["Service"]);
        Assert.Equal("prod", (string?)paid["Environment"]);
        Assert.Equal("web-1", (string?)paid["Resource"]!["host.name"]);
        // A property named Service wins over the event's service.
        Assert.Equal("kept as property", (string?)JsonNode.Parse(lines[0])!["Service"]);

        // Sent back as CLEF: the same events (service, environment and resource come back as properties).
        var original = (await client.GetFromJsonAsync<EventPageDto>($"/api/events?{Range}", Ct))!.Events;
        var other = NewServer().CreateAuthenticatedClient();
        var ingest = await other.PostAsync("/ingest/clef", new StringContent(clef, Encoding.UTF8, "text/plain"), Ct);
        Assert.Equal(HttpStatusCode.Created, ingest.StatusCode);
        var copied = (await other.GetFromJsonAsync<EventPageDto>("/api/events", Ct))!.Events;
        Assert.Equal(original.Count, copied.Count);
        foreach (var (a, b) in original.Zip(copied))
        {
            Assert.Equal(
                (a.Timestamp, a.Level, a.Message, a.MessageTemplate, a.TemplateHash, a.Exception, a.TraceId, a.SpanId),
                (b.Timestamp, b.Level, b.Message, b.MessageTemplate, b.TemplateHash, b.Exception, b.TraceId, b.SpanId));
            foreach (var (name, value) in a.Attributes)
            {
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(value.GetRawText()), JsonNode.Parse(b.Attributes[name].GetRawText())), name);
            }
        }
    }

    [Fact]
    public async Task Pages_through_the_store_up_to_the_row_cap()
    {
        var client = await SeededAsync(Many(2500), new Dictionary<string, string> { ["Query:MaxRows"] = "2200" });

        var all = await ExportIdsAsync(client, "");
        Assert.Equal(2200, all.Count);
        Assert.Equal(2200, all.Distinct().Count());
        // Newest first: message n is the n-th second.
        Assert.Equal(Enumerable.Range(0, 2200).Select(i => $"event {2499 - i}"), all);

        Assert.Equal(Enumerable.Range(0, 1001).Select(i => $"event {2499 - i}"), await ExportIdsAsync(client, "&limit=1001"));
        Assert.Equal(2200, (await ExportIdsAsync(client, "&limit=99999")).Count);
        var filtered = await ExportIdsAsync(client, "&filter=" + Uri.EscapeDataString("N < 1500"));
        Assert.Equal(Enumerable.Range(0, 1500).Select(i => $"event {1499 - i}"), filtered);
    }

    [Theory]
    [InlineData("", "format")]
    [InlineData("format=xml", "format")]
    [InlineData("format=1", "format")]
    [InlineData("format=csv&limit=0", "limit")]
    [InlineData("format=csv&filter=%40Level%20%3D", "filter")]
    [InlineData("format=csv&signals=x", "signals")]
    public async Task Rejects_bad_parameters_before_streaming(string query, string field)
    {
        var client = NewServer().CreateAuthenticatedClient();

        using var response = await client.GetAsync($"/api/events/export?{query}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentDisposition);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.GetRawText());
    }

    [Fact]
    public async Task A_timeout_after_the_first_page_cuts_the_download()
    {
        var client = await SeededAsync(
            Many(1500),
            new Dictionary<string, string> { ["Query:Timeout"] = "00:00:02" },
            services => services.AddSingleton<IEventQuery>(sp => new StallAfterFirstPage(sp.GetRequiredService<DuckDbEventStore>())));

        using var response = await client.GetAsync("/api/events/export?format=json", HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsStringAsync(Ct));
    }

    private TellTailFactory NewServer(IReadOnlyDictionary<string, string>? settings = null, Action<IServiceCollection>? services = null)
    {
        var server = TellTailFactory.With(settings ?? new Dictionary<string, string>(), services);
        _servers.Add(server);
        return server;
    }

    private async Task<HttpClient> SeededAsync(
        string json, IReadOnlyDictionary<string, string>? settings = null, Action<IServiceCollection>? services = null)
    {
        var client = NewServer(settings, services).CreateAuthenticatedClient();
        var response = await client.PostAsync("/api/ingest/json", new StringContent(json, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private static string Many(int count) => JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => new Dictionary<string, object>
    {
        ["timestamp"] = DateTimeOffset.Parse("2026-12-03T00:00:00Z").AddSeconds(i),
        ["message"] = $"event {i}",
        ["N"] = i,
    }));

    private static async Task<List<string>> ExportIdsAsync(HttpClient client, string query)
    {
        var text = await client.GetStringAsync($"/api/events/export?format=clef{query}", Ct);
        return [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => (string)JsonNode.Parse(line)!["@m"]!)];
    }

    /// <summary>
    /// Splits CSV as a spreadsheet does: a quote only opens a field at its start (<c>""</c> inside is a quote), and a line
    /// feed outside quotes ends the row (a CR before it dropped). On the exporter's comma output this is RFC 4180.
    /// </summary>
    private static List<string[]> ParseCsv(string text, char delimiter = ',')
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        var fieldStart = true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    cell.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    cell.Append(c);
                }

                continue;
            }

            if (c == '"' && fieldStart)
            {
                quoted = true;
                fieldStart = false;
            }
            else if (c == delimiter)
            {
                row.Add(cell.ToString());
                cell.Clear();
                fieldStart = true;
            }
            else if (c == '\n')
            {
                if (cell.Length > 0 && cell[^1] == '\r')
                {
                    cell.Length--;
                }

                row.Add(cell.ToString());
                cell.Clear();
                rows.Add([.. row]);
                row.Clear();
                fieldStart = true;
            }
            else
            {
                cell.Append(c);
                fieldStart = false;
            }
        }

        if (row.Count > 0 || cell.Length > 0)
        {
            row.Add(cell.ToString());
            rows.Add([.. row]);
        }

        return rows;
    }

    /// <summary>Answers the first search, then waits on every later one until it is cancelled.</summary>
    private sealed class StallAfterFirstPage(DuckDbEventStore store) : IEventQuery
    {
        private int _searches;

        public async Task<IReadOnlyList<LogEvent>> SearchAsync(EventSearch search, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _searches) > 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return await store.SearchAsync(search, cancellationToken);
        }

        public Task<AggregateResult> AggregateAsync(EventAggregation aggregation, CancellationToken cancellationToken = default) =>
            store.AggregateAsync(aggregation, cancellationToken);

        public Task<PropertyCatalog> ListPropertiesAsync(int sampleSize, CancellationToken cancellationToken = default) =>
            store.ListPropertiesAsync(sampleSize, cancellationToken);
    }
}
