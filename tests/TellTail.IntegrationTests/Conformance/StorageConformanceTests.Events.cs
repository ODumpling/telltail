using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static TellTail.IntegrationTests.FilterCases;

namespace TellTail.IntegrationTests;

/// <summary>Stored fields, lookups by id, click-to-filter clauses and autocomplete.</summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    [Fact]
    public async Task Stores_every_field()
    {
        var data = Backend.New();
        await Backend.SeedAsync(data,
            """
            [
              { "timestamp": "2026-12-03T10:00:01.1234567Z", "level": "Error", "messageTemplate": "Order {Id} failed",
                "message": "Order 7 failed", "Id": 7, "Customer": { "Tier": "gold", "Tags": ["a", 1, true, null] },
                "exception": "System.Exception: boom", "service": "orders", "environment": "prod",
                "traceId": "4bf92f3577b34da6a3ce929d0e0e4736", "spanId": "00f067aa0ba902b7", "resource": { "host.name": "h1" } },
              { "timestamp": "2026-12-03T10:00:02Z", "message": "second" }
            ]
            """);

        var page = await data.PageAsync("");

        Assert.Equal(["second", "Order 7 failed"], page.Events.Select(e => e.Message));
        Assert.Null(page.Next);
        var e = page.Events[1];
        // Timestamps are kept to the microsecond.
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T10:00:01.123456Z", CultureInfo.InvariantCulture), e.Timestamp);
        Assert.Equal(("Error", "Order {Id} failed", "System.Exception: boom"), (e.Level, e.MessageTemplate, e.Exception));
        Assert.Equal(("orders", "prod"), (e.Service, e.Environment));
        Assert.Equal(("4bf92f3577b34da6a3ce929d0e0e4736", "00f067aa0ba902b7"), (e.TraceId, e.SpanId));
        Assert.Equal(7, e.Attributes["Id"].GetInt32());
        Assert.Equal("""{"Tier":"gold","Tags":["a",1,true,null]}""", e.Attributes["Customer"].GetRawText());
        Assert.Equal("h1", e.Resource["host.name"]);
        var second = page.Events[0];
        Assert.Equal((null, null, null, "Information"), (second.Exception, second.Service, second.TraceId, second.Level));
        Assert.Empty(second.Attributes);
        Assert.Empty(second.Resource);
    }

    [Fact]
    public async Task Gets_events_by_id()
    {
        var (data, copies, other) = await PropertyFilterAsync();

        foreach (var id in copies.Append(other))
        {
            var response = await data.Client.GetAsync($"/api/events/{id}", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(id, (await response.Content.ReadFromJsonAsync<EventDto>(Ct))!.Id);
        }

        // Any UUID spelling works.
        var e = await data.Client.GetFromJsonAsync<EventDto>($"/api/events/{copies[0].ToString().ToUpperInvariant()}", Ct);
        Assert.Equal("Zürich", e!.Attributes["Customer"].GetProperty("Address").GetProperty("City").GetString());
        Assert.Contains("\n   at Checkout.Pay()", e.Exception, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await data.Client.GetAsync($"/api/events/{Guid.CreateVersion7()}", Ct)).StatusCode);
    }

    /// <summary>Every include clause the web app generates matches the event; its exclude clause doesn't.</summary>
    [Theory]
    [MemberData(nameof(FilterCases.PropertyFilterIncludes), MemberType = typeof(FilterCases))]
    public async Task Generated_include_and_exclude_filters_match(string include)
    {
        var (data, copies, other) = await PropertyFilterAsync();
        var clause = PropertyFilters.GetProperty("cases").EnumerateArray().First(c => c.GetProperty("include").GetString() == include);

        var included = (await FilterAsync(data, include)).Select(e => e.Id).ToList();
        Assert.All(copies, id => Assert.Contains(id, included));
        // `= null` also matches events without the property, such as the other one.
        if (clause.GetProperty("value").ValueKind != JsonValueKind.Null)
        {
            Assert.DoesNotContain(other, included);
        }

        var excluded = (await FilterAsync(data, clause.GetProperty("exclude").GetString()!)).Select(e => e.Id).ToList();
        Assert.All(copies, id => Assert.DoesNotContain(id, excluded));
    }

    [Fact]
    public async Task Combined_filters_match_as_expected()
    {
        var (data, copies, _) = await PropertyFilterAsync();
        foreach (var c in PropertyFilters.GetProperty("combined").EnumerateArray())
        {
            var filter = c.GetProperty("expected").GetString()!;
            var ids = (await FilterAsync(data, filter)).Select(e => e.Id).ToList();
            Assert.All(copies, id => Assert.True(c.GetProperty("matches").GetBoolean() == ids.Contains(id), filter));
        }
    }

    [Fact]
    public async Task Lists_properties_from_every_batch()
    {
        var data = Backend.New(new Dictionary<string, string> { ["Query:Properties:CacheDuration"] = "00:00:00" });
        await Backend.SeedAsync(data,
            """[{ "message": "old", "timestamp": "2026-01-01T09:00:00Z", "http.method": "GET", "Old": 1, "resource": { "host.name": "web-1" } }]""",
            """[{ "message": "new", "timestamp": "2026-01-01T10:00:00Z", "http.method": "POST", "Customer": { "Tier": "gold" }, "resource": { "host.name": "web-2" } }]""");

        var catalog = await data.Client.GetFromJsonAsync<JsonElement>("/api/properties", Ct);

        Assert.Equal(2, catalog.GetProperty("sampled").GetInt32());
        var attributes = catalog.GetProperty("attributes").EnumerateArray()
            .ToDictionary(a => string.Join('.', a.GetProperty("path").EnumerateArray().Select(p => p.GetString())), a => a.GetProperty("values").GetRawText());
        // Newest first.
        Assert.Equal("""["POST","GET"]""", attributes["http.method"]);
        Assert.Equal("[1]", attributes["Old"]);
        Assert.Equal("""["gold"]""", attributes["Customer.Tier"]);
        Assert.Equal(
            """[{"key":"host.name","values":["web-2","web-1"]}]""",
            catalog.GetProperty("resource").GetRawText());
    }

    // The click-to-filter event twice (embedded: once sealed, once hot) and an unrelated event.
    private async Task<(Dataset Data, Guid[] Copies, Guid Other)> PropertyFilterAsync()
    {
        var json = PropertyFilters.GetProperty("event").GetRawText();
        var data = await Backend.DatasetAsync("property-filter",
            $"[{json}]", $$"""[{{json}}, { "timestamp": "2026-12-03T09:00:00Z", "message": "other", "Retry": false }]""");
        var all = await data.AllAsync();
        return (data, [.. all.Where(e => e.Message != "other").Select(e => e.Id)], Assert.Single(all, e => e.Message == "other").Id);
    }
}
