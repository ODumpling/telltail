using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Traces;
using TellTail.Server;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary><c>GET /api/traces</c>: the trace list, filtered with span TQL.</summary>
public sealed class TraceListTests(TellTailFactory factory) : IClassFixture<TellTailFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-03T12:00:00Z");

    private readonly HttpClient _client = factory.CreateAuthenticatedClient();

    [Fact]
    public async Task Traces_are_summarized_newest_first()
    {
        var run = NewRun();
        var (slow, fast) = (OtlpTraceTests.NewTraceId(), OtlpTraceTests.NewTraceId());
        await Store(
            // Child first: the root is the parentless span, not the earliest stored.
            Span(slow, "0000000000000002", "0000000000000001", "SELECT orders", T0.AddMilliseconds(10), 100, run, service: "db", status: SpanStatuses.Error),
            Span(slow, "0000000000000001", null, "GET /orders", T0, 400, run, service: "api"),
            Span(fast, "0000000000000003", null, "GET /health", T0.AddSeconds(5), 2, run, service: "api"));

        var list = await List($"run = '{run}'");

        Assert.False(list.Truncated);
        Assert.Equal([fast, slow], list.Traces.Select(t => t.TraceId));
        var summary = list.Traces[1];
        Assert.Equal(("GET /orders", "api", 2, 1, true), (summary.RootName, summary.RootService, summary.SpanCount, summary.ErrorCount, summary.HasRoot));
        Assert.Equal(T0, summary.Start);
        Assert.Equal(400_000_000, summary.DurationNs);
    }

    [Theory]
    [InlineData("@Service = 'db'", "slow")]
    [InlineData("@Status = 'error'", "slow")]
    [InlineData("@Duration > 50", "slow")]
    [InlineData("@Duration <= 5", "fast")]
    [InlineData("@Kind = 'client'", "slow")]
    [InlineData("`http.route` = '/health'", "fast")]
    [InlineData("'health'", "fast")]
    [InlineData("@Name like 'GET%'", "fast,slow")]
    [InlineData("@Resource.host = 'b'", "fast")]
    public async Task Filters_match_traces_with_any_matching_span(string filter, string expected)
    {
        var run = NewRun();
        var ids = new Dictionary<string, string> { ["slow"] = OtlpTraceTests.NewTraceId(), ["fast"] = OtlpTraceTests.NewTraceId() };
        await Store(
            Span(ids["slow"], "0000000000000001", null, "GET /orders", T0, 400, run, service: "api"),
            Span(ids["slow"], "0000000000000002", "0000000000000001", "SELECT orders", T0.AddMilliseconds(10), 100, run, service: "db", status: SpanStatuses.Error, kind: SpanKinds.Client),
            Span(ids["fast"], "0000000000000003", null, "GET /health", T0.AddSeconds(5), 2, run, service: "api", route: "/health", host: "b"));

        var list = await List($"run = '{run}' and ({filter})");

        Assert.Equal(expected.Split(',').Select(k => ids[k]), list.Traces.Select(t => t.TraceId));
    }

    [Fact]
    public async Task Sort_by_duration_and_time_range_and_limit()
    {
        var run = NewRun();
        var ids = Enumerable.Range(0, 3).Select(_ => OtlpTraceTests.NewTraceId()).ToList();
        await Store(
            Span(ids[0], "0000000000000001", null, "a", T0, 10, run),
            Span(ids[1], "0000000000000002", null, "b", T0.AddMinutes(1), 30, run),
            Span(ids[2], "0000000000000003", null, "c", T0.AddMinutes(2), 20, run));

        Assert.Equal([ids[1], ids[2], ids[0]], (await List($"run = '{run}'", "&sort=duration")).Traces.Select(t => t.TraceId));
        var range = $"&from={Uri.EscapeDataString(T0.AddSeconds(30).ToString("O"))}&to={Uri.EscapeDataString(T0.AddMinutes(2).ToString("O"))}";
        Assert.Equal([ids[1]], (await List($"run = '{run}'", range)).Traces.Select(t => t.TraceId));
        var limited = await List($"run = '{run}'", "&limit=2");
        Assert.Equal([ids[2], ids[1]], limited.Traces.Select(t => t.TraceId));
        Assert.True(limited.Truncated);
    }

    [Fact]
    public async Task Sealed_and_hot_spans_of_a_trace_are_summarized_together()
    {
        var run = NewRun();
        var traceId = OtlpTraceTests.NewTraceId();
        await Store(Span(traceId, "0000000000000001", null, "root", T0, 50, run));
        await factory.Services.GetRequiredService<DuckDbEventStore>().SealSpansAsync(Ct);
        await Store(Span(traceId, "0000000000000002", "0000000000000001", "late child", T0.AddMilliseconds(40), 60, run, status: SpanStatuses.Error));

        var summary = Assert.Single((await List($"run = '{run}' and @Status = 'Error'")).Traces);

        Assert.Equal(("root", 2, 1), (summary.RootName, summary.SpanCount, summary.ErrorCount));
        Assert.Equal(100_000_000, summary.DurationNs);
    }

    [Fact]
    public async Task A_root_sealed_before_the_range_still_summarizes_the_trace()
    {
        var run = NewRun();
        var traceId = OtlpTraceTests.NewTraceId();
        // The root has no service: the summary must not take the child's.
        await Store(Span(traceId, "0000000000000001", null, "root", T0, 3000, run, service: null));
        await factory.Services.GetRequiredService<DuckDbEventStore>().SealSpansAsync(Ct);
        await Store(Span(traceId, "0000000000000002", "0000000000000001", "child", T0.AddSeconds(2), 500, run, service: "db", status: SpanStatuses.Error));

        var range = $"&from={Uri.EscapeDataString(T0.AddSeconds(1).ToString("O"))}";
        var summary = Assert.Single((await List($"run = '{run}'", range)).Traces);

        Assert.Equal(("root", null, 2, 1, true), (summary.RootName, summary.RootService, summary.SpanCount, summary.ErrorCount, summary.HasRoot));
        Assert.Equal(3_000_000_000, summary.DurationNs);
    }

    [Theory]
    [InlineData("@Level = 'Error'", "Unknown span property @Level")]
    [InlineData("@Duration > '5'", "@Duration is in milliseconds")]
    [InlineData("a = ", "Query ends too early")]
    public async Task Invalid_filters_are_400_with_a_position(string filter, string message)
    {
        var response = await _client.GetAsync($"/api/traces?filter={Uri.EscapeDataString(filter)}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Contains(message, problem.GetProperty("errors").GetProperty("filter")[0].GetString(), StringComparison.Ordinal);
        Assert.True(problem.TryGetProperty("position", out _));
    }

    [Fact]
    public async Task Bad_sort_is_400_and_anonymous_is_401()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/traces?sort=name", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/traces", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_read_only_api_key_can_list_and_open_traces()
    {
        var run = NewRun();
        var traceId = OtlpTraceTests.NewTraceId();
        await Store(Span(traceId, "0000000000000001", null, "root", T0, 5, run));
        var created = await _client.PostAsJsonAsync("/api/apikeys", new { title = "trace reader", permissions = new[] { "read" } }, Ct);
        var token = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("token").GetString();
        var reader = factory.CreateClient();
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/traces?filter={Uri.EscapeDataString($"run = '{run}'")}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/traces/{traceId}", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_backend_without_trace_listing_is_501()
    {
        await using var custom = TellTailFactory.With(new Dictionary<string, string>(), services => services.AddSingleton<ITraceQuery, NoTraceList>());
        var response = await custom.CreateAuthenticatedClient().GetAsync("/api/traces", Ct);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
    }

    private sealed class NoTraceList : ITraceQuery
    {
        public Task<IReadOnlyList<Span>> GetTraceAsync(string traceId, int limit = ITraceQuery.MaxSpans, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Span>>([]);
    }

    private static string NewRun() => Guid.NewGuid().ToString("N");

    private Task Store(params Span[] spans) => factory.Services.GetRequiredService<ISpanStore>().AppendAsync(spans, Ct);

    private async Task<TraceEndpoints.TraceListDto> List(string filter, string extra = "")
    {
        var response = await _client.GetAsync($"/api/traces?filter={Uri.EscapeDataString(filter)}{extra}", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TraceEndpoints.TraceListDto>(Ct))!;
    }

    private static Span Span(
        string traceId, string spanId, string? parent, string name, DateTimeOffset start, int durationMs, string run,
        string? service = "api", string status = SpanStatuses.Unset, string kind = SpanKinds.Server, string route = "/orders",
        string host = "a") => new()
        {
            TraceId = traceId,
            SpanId = spanId,
            ParentSpanId = parent,
            Name = name,
            Kind = kind,
            Start = start,
            DurationNs = durationMs * 1_000_000L,
            Status = status,
            IngestedAt = DateTimeOffset.UtcNow,
            Service = service,
            Attributes = new Dictionary<string, JsonElement>
            {
                ["run"] = JsonSerializer.SerializeToElement(run),
                ["http.route"] = JsonSerializer.SerializeToElement(route),
            },
            Resource = new Dictionary<string, string> { ["host"] = host },
        };
}
