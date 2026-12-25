using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Errors;
using TellTail.Core.Traces;
using TellTail.Ingest.Errors;
using TellTail.Query;

namespace TellTail.IntegrationTests;

/// <summary>
/// Error groups: the <c>error_group</c> column written at ingest, the <c>@ErrorGroup</c> built-in in filters, aggregates and
/// span filters, and the store's group list and trends (<see cref="IErrorGroupQuery"/>) over hot and sealed rows.
/// </summary>
public abstract partial class StorageConformanceTests<TBackend>
{
    private static readonly DateTimeOffset E0 = DateTimeOffset.Parse("2026-12-04T08:00:00Z");

    private const string PlaceFailed =
        """
        System.InvalidOperationException: Order {0} has no lines
           at Orders.OrderService.Place(Order order) in /src/Orders/OrderService.cs:line {1}
           at Orders.Program.Main(String[] args) in /src/Orders/Program.cs:line 12
        """;

    private static string ErrorEvent(string message, string? exception, DateTimeOffset at, string service, string? tenant = null) => tenant is null
        ? JsonSerializer.Serialize(new { message, level = "Error", exception, timestamp = at, service, environment = "prod" })
        : JsonSerializer.Serialize(new { message, level = "Error", exception, timestamp = at, service, environment = "prod", Tenant = tenant });

    private Task<Dataset> ErrorDataAsync()
    {
        var failingSpan = Span(TraceA, "00f067aa0ba902b7", E0.AddMinutes(25), 3, name: "POST /pay", service: "checkout", status: SpanStatuses.Error) with
        {
            Events = [new SpanEvent("exception", E0.AddMinutes(25), new Dictionary<string, JsonElement>
            {
                ["exception.type"] = JsonSerializer.SerializeToElement("PaymentDeclined"),
                ["exception.message"] = JsonSerializer.SerializeToElement("card 4242 declined"),
            })],
        };
        Span[] spans =
        [
            .. ErrorFingerprints.Assign([failingSpan, Span(TraceA, "53995c3f42cd8ad8", E0.AddMinutes(25), 1, service: "checkout")]),
        ];
        return Backend.DatasetAsync(
            "errors",
            $"[{ErrorEvent("Placing failed", PlaceFailed.Replace("{0}", "1").Replace("{1}", "40"), E0, "orders", "a")},"
                + $"{ErrorEvent("Fine", null, E0.AddMinutes(1), "orders")}]",
            spans,
            $"[{ErrorEvent("Placing failed", PlaceFailed.Replace("{0}", "2").Replace("{1}", "41"), E0.AddMinutes(30), "billing", "a")},"
                + $"{ErrorEvent("Timed out", "System.TimeoutException: Request 7 timed out", E0.AddMinutes(20), "gateway")}]",
            $"[{ErrorEvent("Placing failed", PlaceFailed.Replace("{0}", "3").Replace("{1}", "42"), E0.AddMinutes(50), "orders", "b")}]");
    }

    private static string GroupOf(string exception) =>
        ErrorFingerprints.Of(new Core.Events.LogEvent { Id = Guid.Empty, Timestamp = E0, IngestedAt = E0, Level = "Error", MessageTemplate = "", Message = "", TemplateHash = 0, Exception = exception })!.Fingerprint;

    [Fact]
    public async Task Events_with_an_exception_are_stored_with_their_error_group()
    {
        var data = await ErrorDataAsync();
        var placing = GroupOf(PlaceFailed);

        var events = await data.AllAsync();

        Assert.Equal(
            [("Placing failed", placing), ("Placing failed", placing), ("Timed out", GroupOf("System.TimeoutException: Request 9 timed out")), ("Fine", null), ("Placing failed", placing)],
            events.Select(e => (e.Message, e.ErrorGroup)));
        Assert.Equal(3, (await FilterAsync(data, $"@ErrorGroup = '{placing}'")).Count);
        Assert.Equal(4, (await FilterAsync(data, "has(@ErrorGroup)")).Count);
        Assert.Equal(["Fine"], await MessagesAsync(data, "not has(@ErrorGroup)"));
        Assert.Equal(["Timed out"], await MessagesAsync(data, $"has(@ErrorGroup) and @ErrorGroup != '{placing}'"));

        var response = await data.Client.PostAsJsonAsync("/api/query", new { query = "select count(*) where has(@ErrorGroup) group by @ErrorGroup order by count(*) desc" }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray().Select(r => $"{r[0]}|{r[1]}");
        Assert.Equal([$"{placing}|3", $"{GroupOf("System.TimeoutException: Request 9 timed out")}|1"], rows);
    }

    [Fact]
    public async Task Failed_spans_are_stored_with_their_error_group_and_filter_traces()
    {
        var data = await ErrorDataAsync();
        var spans = await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct);
        var failed = spans.Single(s => s.Name == "POST /pay");

        Assert.Matches("^[0-9a-f]{16}$", failed.ErrorGroup);
        Assert.Null(spans.Single(s => s.Name != "POST /pay").ErrorGroup);
        var list = await data.Traces.ListTracesAsync(new TraceSearch { Filter = TqlParser.Parse($"@ErrorGroup = '{failed.ErrorGroup}'", TqlTarget.Spans) }, Ct);
        Assert.Equal([TraceA], list.Select(t => t.TraceId));
        Assert.Empty(await data.Traces.ListTracesAsync(new TraceSearch { Filter = TqlParser.Parse("@ErrorGroup = '0000000000000000'", TqlTarget.Spans) }, Ct));
    }

    [Fact]
    public async Task Error_groups_list_counts_services_samples_and_trends_over_a_range()
    {
        var data = await ErrorDataAsync();
        var store = data.Server.Services.GetRequiredService<StoreReads>().ErrorGroups;
        var events = await data.AllAsync();
        var placing = GroupOf(PlaceFailed);
        var span = (await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct)).Single(s => s.ErrorGroup is not null);

        var all = await store.ListErrorGroupsAsync(new ErrorGroupSearch { From = E0, To = E0.AddHours(1) }, Ct);

        Assert.False(all.Truncated);
        Assert.Equal([placing, span.ErrorGroup, events[2].ErrorGroup], all.Groups.Select(g => g.Fingerprint));
        var (place, pay, timeout) = (all.Groups[0], all.Groups[1], all.Groups[2]);
        Assert.Equal((3L, 3L, E0, E0.AddMinutes(50)), (place.Count, place.Events, place.FirstSeen, place.LastSeen));
        Assert.Equal(["billing", "orders"], place.Services);
        Assert.Equal(events[0].Id, place.SampleEventId);
        Assert.Equal((1L, 0L, null as Guid?), (pay.Count, pay.Events, pay.SampleEventId));
        Assert.Equal((TraceA, "00f067aa0ba902b7"), (pay.SampleTraceId, pay.SampleSpanId));
        Assert.Equal(["checkout"], pay.Services);
        Assert.Equal((1L, E0.AddMinutes(20)), (timeout.Count, timeout.LastSeen));

        // Narrowed by range, service, environment and fingerprint; the limit says when there were more.
        Assert.Equal([placing], (await store.ListErrorGroupsAsync(new ErrorGroupSearch { From = E0.AddMinutes(40), To = E0.AddHours(1) }, Ct)).Groups.Select(g => g.Fingerprint));
        var billing = Assert.Single((await store.ListErrorGroupsAsync(new ErrorGroupSearch { From = E0, To = E0.AddHours(1), Service = "billing" }, Ct)).Groups);
        Assert.Equal((placing, 1L), (billing.Fingerprint, billing.Count));
        Assert.Empty((await store.ListErrorGroupsAsync(new ErrorGroupSearch { From = E0, To = E0.AddHours(1), Environment = "dev" }, Ct)).Groups);
        Assert.Equal(
            [timeout.Fingerprint],
            (await store.ListErrorGroupsAsync(new ErrorGroupSearch { From = E0, To = E0.AddHours(1), Fingerprints = [timeout.Fingerprint, "0000000000000000"] }, Ct)).Groups.Select(g => g.Fingerprint));
        var limited = await store.ListErrorGroupsAsync(new ErrorGroupSearch { From = E0, To = E0.AddHours(1), Limit = 2 }, Ct);
        Assert.Equal((true, 2), (limited.Truncated, limited.Groups.Count));

        var trend = await store.ErrorGroupTrendAsync(
            new ErrorGroupTrendQuery { Fingerprints = [placing, span.ErrorGroup!], From = E0, To = E0.AddHours(1), Bucket = TimeSpan.FromMinutes(15) }, Ct);
        Assert.Equal(
            [(placing, 0, 1L), (placing, 2, 1L), (placing, 3, 1L), (span.ErrorGroup!, 1, 1L)],
            trend.Select(b => (b.Fingerprint, b.Index, b.Count)).OrderBy(b => b.Item1 == placing ? 0 : 1).ThenBy(b => b.Item2));
        Assert.Empty(await store.ErrorGroupTrendAsync(new ErrorGroupTrendQuery { Fingerprints = [], From = E0, To = E0.AddHours(1), Bucket = TimeSpan.FromMinutes(1) }, Ct));
    }

    [Fact]
    public async Task Scoped_error_groups_count_only_allowed_occurrences()
    {
        var data = await ErrorDataAsync();
        var store = data.Server.Services.GetRequiredService<StoreReads>().ErrorGroups;
        var placing = GroupOf(PlaceFailed);
        var span = (await data.Traces.GetTraceAsync(TraceA, cancellationToken: Ct)).Single(s => s.ErrorGroup is not null);
        IErrorGroupQuery Scoped(string filter, params string[] hidden) =>
            new ScopedErrorGroupQuery(store, new FixedAccessScope(AccessScope.Of([new AccessRule(1, "Scope", filter, hidden)])));
        var range = new ErrorGroupSearch { From = E0, To = E0.AddHours(1) };
        var trend = new ErrorGroupTrendQuery { Fingerprints = [placing, span.ErrorGroup!], From = E0, To = E0.AddHours(1), Bucket = TimeSpan.FromMinutes(15) };

        // The orders service's events: placing's two (billing's left out), first seen at its first allowed one.
        var orders = Scoped("@Service = 'orders'");
        var place = Assert.Single((await orders.ListErrorGroupsAsync(range, Ct)).Groups);
        Assert.Equal((placing, 2L, 2L, E0, E0.AddMinutes(50)), (place.Fingerprint, place.Count, place.Events, place.FirstSeen, place.LastSeen));
        Assert.Equal(["orders"], place.Services);
        Assert.Equal([(placing, 0, 1L), (placing, 3, 1L)], (await orders.ErrorGroupTrendAsync(trend, Ct)).Select(b => (b.Fingerprint, b.Index, b.Count)).OrderBy(b => b.Item2));

        // A scope on an event attribute (read from the attributes as stored, in segments too): tenant a's two, across services.
        var tenant = Scoped("Tenant = 'a'");
        var placed = Assert.Single((await tenant.ListErrorGroupsAsync(range, Ct)).Groups);
        Assert.Equal((placing, 2L, E0, E0.AddMinutes(30)), (placed.Fingerprint, placed.Count, placed.FirstSeen, placed.LastSeen));
        Assert.Equal(["billing", "orders"], placed.Services.Order(StringComparer.Ordinal));
        Assert.Equal([(placing, 0, 1L), (placing, 2, 1L)], (await tenant.ErrorGroupTrendAsync(trend, Ct)).Select(b => (b.Fingerprint, b.Index, b.Count)).OrderBy(b => b.Item2));

        // A scope on an attribute only spans have: the span's group, from the spans' half alone.
        var routed = Scoped("has(`http.route`)");
        var pay = Assert.Single((await routed.ListErrorGroupsAsync(range, Ct)).Groups);
        Assert.Equal((span.ErrorGroup, 1L, 0L, null as Guid?), (pay.Fingerprint, pay.Count, pay.Events, pay.SampleEventId));
        Assert.Equal([(span.ErrorGroup!, 1, 1L)], (await routed.ErrorGroupTrendAsync(trend, Ct)).Select(b => (b.Fingerprint, b.Index, b.Count)));

        // Nothing allowed: no groups. Hiding what groups are made from: refused, row filter or not.
        Assert.Empty((await Scoped("@Service = 'nobody'").ListErrorGroupsAsync(range, Ct)).Groups);
        await Assert.ThrowsAsync<AccessDeniedException>(() => Scoped("@Service = 'orders'", "`exception.message`").ListErrorGroupsAsync(range, Ct));
        await Assert.ThrowsAsync<AccessDeniedException>(() => Scoped("", "`exception.type`").ErrorGroupTrendAsync(trend, Ct));
    }
}
