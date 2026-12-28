using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TellTail.Core.Access;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Metrics;
using TellTail.Core.Profiles;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Data.Users;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// Archived data and callers an access policy applies to (#430): the per-query limit on archived bytes counts whole
/// segments before the caller's scope narrows them, so it never applies to them. By default they read no archived segment
/// (as if not stored); with <c>Storage:Archive:RestrictedReads</c> they read them uncharged. Either way a restricted read
/// is never refused, nor reads differently, for what is archived; callers no policy applies to are limited as before.
/// Every signal: events, spans, metric points, profile samples, and the error groups made of events and spans.
/// </summary>
public sealed class ArchiveAccessStoreTests : IDisposable
{
    private const string Prefix = "telltail/";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    private static readonly DateTimeOffset Old = Now.AddDays(-30);
    private static readonly DateTimeOffset Recent = Now.AddHours(-2);
    private static readonly DateTimeOffset From = Now.AddDays(-40);
    private const string AllowedTrace = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string HiddenTrace = "0af7651916cd43dd8448eb211c80319c";
    private const string RecentTrace = "a3ce929d0e0e47364bf92f3577b34da6";
    private const string Fingerprint = "0123456789abcdef";

    private static readonly AccessScope ApiOnly = AccessScope.Of([new AccessRule(1, "API only", "@Service = 'api'", [])]);

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-archive-access-").FullName;
    private readonly FakeSegmentArchive _archive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task By_default_a_restricted_caller_reads_no_archived_segment_and_is_never_refused_for_them()
    {
        await ArchiveAsync();
        // Room for no archived segment at all: a caller no policy applies to is refused, as before.
        using var store = Open(maxQueryBytes: 1);
        var reads = Scoped(store, ApiOnly);

        // Events: only the recent (local) one, from the archived range too; no download, no refusal.
        Assert.Equal(["recent api"], (await reads.Events.SearchAsync(new EventSearch { From = From, Limit = 100 }, Ct)).Select(e => e.Message));
        Assert.Equal(["recent api"], (await reads.Events.SearchAsync(new EventSearch { Limit = 100 }, Ct)).Select(e => e.Message));
        Assert.Equal(["1"], Cells(await reads.Events.AggregateAsync(Count(From), Ct)));
        // A range whose only data is archived (the hidden service's and the caller's own) reads as if nothing were stored.
        Assert.Empty(await reads.Events.SearchAsync(new EventSearch { From = Old.AddDays(-1), To = Old.AddDays(1), Limit = 100 }, Ct));
        Assert.Equal(["0"], Cells(await reads.Events.AggregateAsync(Count(Old.AddDays(-1), Old.AddDays(1)), Ct)));
        // Spans: the archived trace isn't found, the recent one is.
        Assert.Empty(await reads.Traces.GetTraceAsync(AllowedTrace, cancellationToken: Ct));
        Assert.Single(await reads.Traces.GetTraceAsync(RecentTrace, cancellationToken: Ct));
        Assert.Equal([RecentTrace], (await reads.Traces.ListTracesAsync(new TraceSearch { From = From }, Ct)).Select(t => t.TraceId));

        // Metrics: the archived points aren't read; the recent one is.
        Assert.Equal("1", await MetricAsync(reads.Metrics, "metric count(requests)"));
        Assert.Equal(["requests"], (await reads.Metrics.ListMetricsAsync(new MetricListQuery { From = From }, Ct)).Select(m => m.Name));
        Assert.Empty(await reads.Metrics.ListMetricsAsync(new MetricListQuery { From = Old.AddDays(-1), To = Old.AddDays(1) }, Ct));

        // Profiles: the recent sample only.
        Assert.Equal(1, (await reads.Profiles.ReadStacksAsync(Profile(From), 100, long.MaxValue, Ct)).Total);
        Assert.Equal([1L], (await reads.Profiles.ListProfileTypesAsync(new ProfileTypeQuery { From = From }, Ct)).Select(p => p.Total));

        // Error groups (events and spans): the recent occurrence only.
        Assert.Equal([1L], (await reads.ErrorGroups.ListErrorGroupsAsync(Errors(From), Ct)).Groups.Select(g => g.Count));

        // The other reads too (each would be refused at a limit of one byte were it charged, council r1).
        Assert.Single((await reads.Traces.GetServiceMapAsync(new ServiceMapQuery { From = From, To = Now }, Ct)).Nodes);
        Assert.Single(await new ScopedServicePerformanceQuery(store, new FixedAccessScope(ApiOnly)).GetServicesAsync(new ServicePerformanceQuery { From = From, To = Now }, Ct));
        Assert.Equal(1, (await reads.Profiles.ReadSeriesAsync(Profile(From), TimeSpan.FromDays(1), Ct)).Sum(p => p.Value));
        Assert.Empty((await reads.Metrics.ListMetricAttributesAsync(new MetricAttributeQuery("requests", From, Now), Ct)).Attributes);
        Assert.Equal(1, (await reads.ErrorGroups.ErrorGroupTrendAsync(
            new ErrorGroupTrendQuery { Fingerprints = [Fingerprint], From = From, To = Now, Bucket = TimeSpan.FromDays(1) }, Ct)).Sum(b => b.Count));

        Assert.Equal(0, _archive.Downloads);

        // The same store refuses a caller no policy applies to, as before (archived events are what an aggregate reads first).
        var refused = await Assert.ThrowsAsync<ArchivedDataLimitException>(() => store.AggregateAsync(Count(From), Ct));
        Assert.Contains("Storage:Archive:MaxQueryBytes", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, _archive.Downloads);
    }

    [Fact]
    public async Task A_restricted_read_leaves_out_archived_segments_whatever_they_hold()
    {
        await ArchiveAsync();
        using var store = Open();
        var reads = Scoped(store, ApiOnly);

        // An archived event the caller may read isn't found by id either, while a caller no policy applies to finds it.
        var id = (await store.SearchAsync(new EventSearch { From = Old.AddDays(-1), To = Old.AddDays(1), Limit = 100, Filter = TqlParser.Parse("@Service = 'api'") }, Ct))[0].Id;
        Assert.Empty(await reads.Events.SearchAsync(new EventSearch { Filter = TqlParser.Parse($"@Id = '{id}'"), Limit = 1 }, Ct));
        var downloads = _archive.Downloads;

        // A hidden-attribute-only scope is restricted too: what it hides is archived data the caller can't read.
        var hiding = Scoped(store, AccessScope.Of([new AccessRule(2, "No emails", null, ["Email"])]));
        Assert.Equal(["recent api", "recent secret"], (await hiding.Events.SearchAsync(new EventSearch { From = From, Limit = 100 }, Ct)).Select(e => e.Message).Order(StringComparer.Ordinal));
        Assert.Equal(downloads, _archive.Downloads);

        // Unrestricted, everything is read.
        Assert.Equal(5, (await store.SearchAsync(new EventSearch { From = From, Limit = 100 }, Ct)).Count);
        Assert.Equal(3, (await store.ListTracesAsync(new TraceSearch { From = From }, Ct)).Count);
    }

    [Fact]
    public async Task With_RestrictedReads_a_restricted_caller_reads_archived_segments_with_no_limit_in_bytes()
    {
        await ArchiveAsync();
        using var store = Open(maxQueryBytes: 1, restrictedReads: true);
        var reads = Scoped(store, ApiOnly);

        Assert.Equal(["recent api", "old api"], (await reads.Events.SearchAsync(new EventSearch { From = From, Limit = 100 }, Ct)).Select(e => e.Message));
        Assert.Equal(["2"], Cells(await reads.Events.AggregateAsync(Count(From), Ct)));
        Assert.Single(await reads.Traces.GetTraceAsync(AllowedTrace, cancellationToken: Ct));
        Assert.Empty(await reads.Traces.GetTraceAsync(HiddenTrace, cancellationToken: Ct));
        Assert.Equal([RecentTrace, AllowedTrace], (await reads.Traces.ListTracesAsync(new TraceSearch { From = From }, Ct)).Select(t => t.TraceId));
        Assert.Equal("2", await MetricAsync(reads.Metrics, "metric count(requests)"));
        Assert.Equal(2, (await reads.Profiles.ReadStacksAsync(Profile(From), 100, long.MaxValue, Ct)).Total);
        Assert.Equal([2L], (await reads.ErrorGroups.ListErrorGroupsAsync(Errors(From), Ct)).Groups.Select(g => g.Count));
        Assert.True(_archive.Downloads > 0);

        // A caller no policy applies to is still limited.
        await Assert.ThrowsAsync<ArchivedDataLimitException>(() => store.AggregateAsync(Count(From), Ct));
        await Assert.ThrowsAsync<ArchivedDataLimitException>(() => new StoreReads(store, store, store, store, store, store).Metrics.RunAsync(
            TqlParser.ParseMetric("metric count(requests)"), From, Now, Now, 100, Ct));
    }

    /// <summary>
    /// A trace search reads spans outside its range only for traces matching in it; archived span segments there, which
    /// a restricted read never reads, don't change how it runs (no candidate list read up front for their sidecars), and
    /// are never downloaded (council r1).
    /// </summary>
    [Fact]
    public async Task A_restricted_trace_search_ignores_archived_span_segments_outside_its_range()
    {
        await ArchiveAsync();
        using var store = Open(maxQueryBytes: 1);
        var reads = Scoped(store, ApiOnly);

        Assert.Equal([RecentTrace], (await reads.Traces.ListTracesAsync(new TraceSearch { From = Now.AddDays(-1) }, Ct)).Select(t => t.TraceId));
        Assert.Equal([RecentTrace], (await reads.Traces.ListTracesAsync(new TraceSearch { From = Now.AddDays(-1), Filter = TqlParser.Parse("@Service = 'api'") }, Ct)).Select(t => t.TraceId));
        Assert.Equal(0, _archive.Downloads);
    }

    /// <summary>
    /// A damaged archived object (not the size the catalog records) fails the read with its key, but neither size: a
    /// restricted caller with RestrictedReads (or anyone reading a rollup's build error) mustn't learn a segment's size
    /// from it (council r1).
    /// </summary>
    [Fact]
    public async Task A_damaged_archived_object_is_reported_without_its_size()
    {
        await ArchiveAsync();
        var key = Assert.Single(_archive.Objects.Keys, k => k.StartsWith(Prefix + DuckDbEventStore.SegmentsFolder + "/", StringComparison.Ordinal));
        var size = _archive.Objects[key].Length;
        _archive.Objects[key] = [.. _archive.Objects[key].Take(size - 1)];
        using var store = Open(restrictedReads: true);
        var reads = Scoped(store, ApiOnly);

        var error = await Assert.ThrowsAsync<SegmentArchiveException>(() => reads.Events.SearchAsync(new EventSearch { From = From, Limit = 100 }, Ct));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.Contains("isn't the size the catalog records", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(size.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain((size - 1).ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// How far back restricted reads see, for anomaly rules (council r5): <c>After</c> only while archiving is on and they
    /// leave archived segments out; with archiving off what stays local grows again, and with RestrictedReads they read it all.
    /// </summary>
    [Theory]
    [InlineData(true, false, "Embedded", 3.0)]
    [InlineData(false, false, "Embedded", null)]
    [InlineData(true, true, "Embedded", null)]
    [InlineData(true, false, "ClickHouse", null)]
    public void Restricted_reads_see_back_as_far_as_archiving_keeps_local(bool enabled, bool restrictedReads, string provider, double? days)
    {
        var options = new StorageOptions
        {
            Provider = provider,
            Archive = new ArchiveOptions { Enabled = enabled, Bucket = "bucket", After = TimeSpan.FromDays(3), RestrictedReads = restrictedReads },
        };
        Assert.Equal(days is { } d ? TimeSpan.FromDays(d) : null, options.RestrictedHistory());
        // No bucket: nothing is archived (startup refuses archiving on without one).
        Assert.Null(new StorageOptions { Archive = new ArchiveOptions { Enabled = true, After = TimeSpan.FromDays(3) } }.RestrictedHistory());
    }

    [Fact]
    public async Task The_mark_holds_only_within_its_scope()
    {
        Assert.False(RestrictedReads.Active);
        using (RestrictedReads.EnterFor(AccessScope.Unrestricted))
        {
            Assert.False(RestrictedReads.Active);
        }

        using (RestrictedReads.Enter())
        {
            Assert.True(RestrictedReads.Active);
            using (RestrictedReads.Enter())
            {
                Assert.True(RestrictedReads.Active);
            }

            Assert.True(RestrictedReads.Active);
            await Task.Yield();
            Assert.True(await Task.Run(() => RestrictedReads.Active, Ct));
        }

        Assert.False(RestrictedReads.Active);

        // Entered in an async method that returns without disposing: the caller's context is untouched.
        static async Task Leak()
        {
            await Task.Yield();
            _ = RestrictedReads.Enter();
        }

        await Leak();
        Assert.False(RestrictedReads.Active);
    }

    /// <summary>
    /// What tells a caller whose metric filter reads the time that cumulative points are why their query found none (#433)
    /// reads as their other reads do: by default no archived segment, so it neither refuses for archived points nor tells
    /// them apart from none; with RestrictedReads, those too, uncharged.
    /// </summary>
    [Fact]
    public async Task A_time_conditions_cumulative_check_reads_archived_segments_as_the_callers_reads_do()
    {
        using (var writer = Open())
        {
            await writer.AppendAsync([Jobs(Old, 1), Jobs(Old.AddMinutes(1), 2)], Ct);
            await writer.SealMetricsAsync(Ct);
            Assert.Equal(1, (await writer.ArchiveAsync(Now.AddDays(-7), RetentionPolicy.KeepForever, Now, Ct)).SegmentsArchived);
        }

        var before = AccessScope.Of([new AccessRule(1, "Before", null, [], "@Timestamp < '2026-12-04T00:00:00Z'")]);
        using (var store = Open(maxQueryBytes: 1))
        {
            Assert.Equal("", await MetricAsync(Scoped(store, before).Metrics, "metric increase(jobs)"));
            Assert.Equal(0, _archive.Downloads);
        }

        using (var store = Open(maxQueryBytes: 1, restrictedReads: true))
        {
            var refused = await Assert.ThrowsAsync<CumulativeRefusedException>(() => MetricAsync(Scoped(store, before).Metrics, "metric increase(jobs)"));
            Assert.Equal(AccessScope.CumulativeRefused, refused.Message);
        }

        static MetricPoint Jobs(DateTimeOffset at, double value) => Point(at, "api") with
        {
            Name = "jobs",
            Type = MetricType.Sum,
            Temporality = MetricTemporalities.Cumulative,
            Monotonic = true,
            StartTime = Old.AddHours(-1),
            Value = value,
        };
    }

    /// <summary>
    /// Per signal, an archived segment 30 days old holding the hidden service's rows and one of the caller's (service
    /// <c>api</c>), and a recent local segment with one row of each service.
    /// </summary>
    private async Task ArchiveAsync()
    {
        using var store = Open();
        await store.AppendAsync([Event(Old, "secret", "old secret"), Event(Old.AddMinutes(1), "secret", "old secret"), Event(Old.AddMinutes(2), "api", "old api")], Ct);
        await store.SealAsync(Ct);
        await store.AppendAsync([Event(Recent, "secret", "recent secret"), Event(Recent.AddMinutes(1), "api", "recent api")], Ct);
        await store.SealAsync(Ct);

        await store.AppendAsync([Span(HiddenTrace, "00f067aa0ba902b1", Old, "secret"), Span(AllowedTrace, "00f067aa0ba902b2", Old.AddMinutes(1), "api")], Ct);
        await store.SealSpansAsync(Ct);
        await store.AppendAsync([Span(RecentTrace, "00f067aa0ba902b3", Recent, "api")], Ct);
        await store.SealSpansAsync(Ct);

        await store.AppendAsync([Point(Old, "secret"), Point(Old.AddMinutes(1), "secret"), Point(Old.AddMinutes(2), "api")], Ct);
        await store.SealMetricsAsync(Ct);
        await store.AppendAsync([Point(Recent, "api"), Point(Recent.AddMinutes(1), "secret")], Ct);
        await store.SealMetricsAsync(Ct);

        await store.AppendAsync([Sample(Old, "secret"), Sample(Old.AddMinutes(1), "api")], Ct);
        await store.SealProfilesAsync(Ct);
        await store.AppendAsync([Sample(Recent, "api"), Sample(Recent.AddMinutes(1), "secret")], Ct);
        await store.SealProfilesAsync(Ct);

        var result = await store.ArchiveAsync(Now.AddDays(-7), RetentionPolicy.KeepForever, Now, Ct);
        Assert.Equal(4, result.SegmentsArchived);
        Assert.Equal(0, _archive.Downloads);
    }

    private DuckDbEventStore Open(long? maxQueryBytes = null, bool restrictedReads = false)
    {
        var store = DuckDbEventStore.Open(_dataPath);
        store.UseArchive(_archive, Prefix, ArchiveOptions.DefaultCacheBytes, maxQueryBytes, restrictedReads);
        return store;
    }

    private static (IEventQuery Events, ITraceQuery Traces, IMetricQuery Metrics, IProfileQuery Profiles, IErrorGroupQuery ErrorGroups) Scoped(
        DuckDbEventStore store, AccessScope scope)
    {
        var source = new FixedAccessScope(scope);
        return (new ScopedEventQuery(store, source), new ScopedTraceQuery(store, source), new ScopedMetricQuery(store, source),
            new ScopedProfileQuery(store, source), new ScopedErrorGroupQuery(store, source));
    }

    private static EventAggregation Count(DateTimeOffset from, DateTimeOffset? to = null) =>
        new() { Query = TqlParser.ParseAggregate("select count(*)"), From = from, To = to ?? Now, Limit = 10 };

    private static string[] Cells(AggregateResult result) => [.. result.Rows.SelectMany(r => r).Select(c => Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture)!)];

    private static async Task<string> MetricAsync(IMetricQuery metrics, string query)
    {
        var result = await metrics.RunAsync(TqlParser.ParseMetric(query), From, Now, Now, 100, Ct);
        return string.Join("; ", result.Rows.Select(r => string.Join(" ", r.Select(c => Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture)))));
    }

    private static ProfileFilter Profile(DateTimeOffset from) => new() { Type = "cpu", Unit = "nanoseconds", From = from, To = Now };

    private static ErrorGroupSearch Errors(DateTimeOffset from) => new() { From = from, To = Now, Limit = 100 };

    private static LogEvent Event(DateTimeOffset timestamp, string service, string message) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = LogLevels.Error,
        MessageTemplate = message,
        Message = message,
        TemplateHash = 1,
        Service = service,
        ErrorGroup = Fingerprint,
    };

    private static Span Span(string traceId, string spanId, DateTimeOffset start, string service) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        Name = "op",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_000,
        Status = SpanStatuses.Ok,
        IngestedAt = start,
        Service = service,
        Attributes = new Dictionary<string, JsonElement>(),
    };

    private static MetricPoint Point(DateTimeOffset at, string service) => new()
    {
        Name = "requests",
        Type = MetricType.Gauge,
        Timestamp = at,
        Value = 1,
        Service = service,
        Resource = new Dictionary<string, string> { ["service.name"] = service },
        IngestedAt = at,
    };

    private static ProfileSample Sample(DateTimeOffset at, string service) => new()
    {
        Timestamp = at,
        EndTime = at,
        Service = service,
        Type = "cpu",
        Unit = "nanoseconds",
        Stack = ["main", service],
        Value = 1,
        ProfileId = "p-" + service + at.ToUnixTimeSeconds(),
        IngestedAt = at,
    };
}

/// <summary>Archived data and restricted callers over the API (#430).</summary>
public sealed class ArchiveAccessServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The issue's case: a range whose only archived data is outside the caller's scope. A caller no policy applies to is
    /// refused (and told how much it needs); a restricted one gets the same answer as over a range with nothing archived.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restricted_caller_gets_no_refusal_or_size_for_archived_data_outside_their_scope(bool restrictedReads)
    {
        var archive = new FakeSegmentArchive();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>
            {
                ["Storage:Archive:Enabled"] = "true",
                ["Storage:Archive:Bucket"] = "bucket",
                ["Storage:Archive:After"] = "2.00:00:00",
                ["Storage:Archive:MaxQueryBytes"] = "1",
                ["Storage:Archive:RestrictedReads"] = restrictedReads ? "true" : "false",
            },
            s => s.AddSingleton<ISegmentArchive>(archive));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/access-policies", new { name = "API only", filter = "@Service = 'api'", roles = new[] { Role.Viewer } }, Ct)).EnsureSuccessStatusCode();
        var viewer = server.CreateAuthenticatedClient(Role.Viewer);
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var old = DateTimeOffset.UtcNow.AddDays(-10);
        await store.AppendAsync(
            [new LogEvent { Id = Guid.CreateVersion7(), Timestamp = old, IngestedAt = old, Level = LogLevels.Warning, MessageTemplate = "Disk low", Message = "Disk low", TemplateHash = 7, Service = "db" }],
            Ct);
        await store.SealAsync(Ct);
        await server.Services.GetRequiredService<TellTail.Server.SegmentArchiver>().RunAsync(Ct);
        Assert.Single(archive.Objects);
        var from = Uri.EscapeDataString(old.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(old.AddDays(1).ToString("O"));

        // Unrestricted: refused, with the size, as before.
        var refused = await admin.GetAsync($"/api/events?from={from}&to={to}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Storage:Archive:MaxQueryBytes", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Restricted: an empty page, as over a range with nothing stored, and the same for an aggregate.
        foreach (var range in new[] { (from, to), (Uri.EscapeDataString(old.AddDays(-30).ToString("O")), Uri.EscapeDataString(old.AddDays(-29).ToString("O"))) })
        {
            var page = await viewer.GetAsync($"/api/events?from={range.Item1}&to={range.Item2}", Ct);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal(0, (await page.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("events").GetArrayLength());
        }

        var counted = await viewer.PostAsJsonAsync("/api/query", new { query = "select count(*)", from = old.AddDays(-1), to = old.AddDays(1) }, Ct);
        Assert.Equal(HttpStatusCode.OK, counted.StatusCode);
        var count = (await counted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("rows").EnumerateArray().Single().EnumerateArray().Single();
        Assert.Equal("0", count.ValueKind == JsonValueKind.String ? count.GetString() : count.GetRawText());
        // Without RestrictedReads nothing is downloaded; with it, the segment once (then from the cache).
        Assert.Equal(restrictedReads ? 1 : 0, archive.Downloads);
    }

    /// <summary>
    /// What reads the store unscoped on a restricted caller's behalf reads as for them too (council r1): an Editor's status
    /// change of a group without a row reads every occurrence over all time, which unmarked would be refused for the archived
    /// data outside their scope. Neither it nor their pin (the whole event, by id) is refused or downloads anything.
    /// </summary>
    [Fact]
    public async Task Reads_on_a_restricted_callers_behalf_are_never_refused_for_archived_data()
    {
        var archive = new FakeSegmentArchive();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>
            {
                ["Storage:Archive:Enabled"] = "true",
                ["Storage:Archive:Bucket"] = "bucket",
                ["Storage:Archive:After"] = "2.00:00:00",
                ["Storage:Archive:MaxQueryBytes"] = "1",
            },
            s => s.AddSingleton<ISegmentArchive>(archive));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/access-policies", new { name = "API only", filter = "@Service = 'api'", roles = new[] { Role.Editor } }, Ct)).EnsureSuccessStatusCode();
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var old = DateTimeOffset.UtcNow.AddDays(-10);
        LogEvent Event(Guid id, DateTimeOffset at, string service) => new()
        {
            Id = id,
            Timestamp = at,
            IngestedAt = at,
            Level = LogLevels.Error,
            MessageTemplate = "Boom",
            Message = "Boom",
            TemplateHash = 7,
            Service = service,
            ErrorGroup = "0123456789abcdef",
        };

        // Archived, outside the scope: ids at both ends, so its id range covers any event's.
        await store.AppendAsync([Event(Guid.Parse("00000000-0000-7000-8000-000000000000"), old, "secret"), Event(Guid.Parse("ffffffff-ffff-7fff-bfff-ffffffffffff"), old, "secret")], Ct);
        await store.SealAsync(Ct);
        await server.Services.GetRequiredService<TellTail.Server.SegmentArchiver>().RunAsync(Ct);
        Assert.Single(archive.Objects);
        var recent = Event(Guid.CreateVersion7(), DateTimeOffset.UtcNow.AddMinutes(-5), "api");
        await store.AppendAsync([recent], Ct);

        // As a check: unscoped, the group's whole history is refused at the limit.
        await Assert.ThrowsAsync<ArchivedDataLimitException>(() => store.ListErrorGroupsAsync(
            new TellTail.Core.Errors.ErrorGroupSearch { From = DateTimeOffset.UnixEpoch, To = DateTimeOffset.UtcNow.AddDays(1), Fingerprints = ["0123456789abcdef"], Limit = 1 }, Ct));

        var status = await editor.PutAsJsonAsync("/api/errors/0123456789abcdef/status", new { status = "resolved" }, Ct);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var pin = await editor.PostAsJsonAsync("/api/pins", new { eventId = recent.Id.ToString() }, Ct);
        Assert.True(pin.IsSuccessStatusCode, $"{pin.StatusCode} {await pin.Content.ReadAsStringAsync(Ct)}");
        Assert.Equal(0, archive.Downloads);
    }

    /// <summary>
    /// An anomaly rule run as a restricted user reads no archived data by default, so its baseline learns from no more than
    /// what stays local (council r1, r2): it learns over <c>Storage:Archive:After</c>, and its least history counts for at
    /// most a day less, whatever it is set to. A rule saved as the web form saves it (<c>14d</c>) is accepted and gets ready
    /// on local history. With RestrictedReads it learns from the archived history too.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restricted_users_anomaly_rule_gets_ready_on_the_history_it_reads(bool restrictedReads)
    {
        var archive = new FakeSegmentArchive();
        await using var server = TellTailFactory.With(
            new Dictionary<string, string>
            {
                ["Storage:Archive:Enabled"] = "true",
                ["Storage:Archive:Bucket"] = "bucket",
                ["Storage:Archive:After"] = "8.00:00:00",
                ["Storage:Archive:RestrictedReads"] = restrictedReads ? "true" : "false",
                ["Alerts:Enabled"] = "false",
            },
            s => s.AddSingleton<ISegmentArchive>(archive));
        var admin = server.CreateAuthenticatedClient();
        (await admin.PostAsJsonAsync("/api/access-policies", new { name = "API only", filter = "@Service = 'api'", roles = new[] { Role.Editor } }, Ct)).EnsureSuccessStatusCode();
        var editor = server.CreateAuthenticatedClient(Role.Editor);
        var store = server.Services.GetRequiredService<DuckDbEventStore>();
        var now = DateTimeOffset.UtcNow;
        LogEvent Event(DateTimeOffset at) => new()
        {
            Id = Guid.CreateVersion7(at),
            Timestamp = at,
            IngestedAt = at,
            Level = LogLevels.Information,
            MessageTemplate = "Request",
            Message = "Request",
            TemplateHash = 3,
            Service = "api",
        };
        IEnumerable<LogEvent> Every6Hours(DateTimeOffset from, DateTimeOffset to)
        {
            for (var at = from; at < to; at = at.AddHours(6))
            {
                yield return Event(at);
            }
        }

        // Twenty days of the caller's own traffic: the older twelve archived, the last seven and a half local.
        await store.AppendAsync([.. Every6Hours(now.AddDays(-20), now.AddDays(-9))], Ct);
        await store.SealAsync(Ct);
        await server.Services.GetRequiredService<TellTail.Server.SegmentArchiver>().RunAsync(Ct);
        Assert.NotEmpty(archive.Objects);
        await store.AppendAsync([.. Every6Hours(now.AddDays(-7.5), now)], Ct);
        await store.SealAsync(Ct);

        // As the web form saves it: two weeks' least history, which the restricted user's local history never reaches.
        var created = await editor.PostAsJsonAsync("/api/alerts", new
        {
            title = "Requests",
            query = "select count(*)",
            window = "1h",
            interval = "1m",
            suppressFor = "0s",
            anomaly = new { sensitivity = 3, direction = "both", minHistory = "14d", minDeviation = 0 },
        }, Ct);
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
        await server.Services.GetRequiredService<TellTail.Alerts.AlertRunner>().EvaluateAsync(id, now, Ct);
        using (var scope = server.Services.CreateScope())
        {
            Assert.True(await scope.ServiceProvider.GetRequiredService<TellTail.Alerts.Anomaly.AnomalyBaselines>().RefreshAsync(id, now, Ct));
        }

        var rule = await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct);
        Assert.Equal("14d", rule.GetProperty("anomaly").GetProperty("minHistory").GetString());
        Assert.Equal("ready", rule.GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());
        Assert.Equal(restrictedReads ? JsonValueKind.Null : JsonValueKind.String, rule.GetProperty("anomaly").GetProperty("baseline").GetProperty("needs").ValueKind);
        if (!restrictedReads)
        {
            Assert.Equal("7d", rule.GetProperty("anomaly").GetProperty("baseline").GetProperty("needs").GetString());
        }

        // The chart, and the evaluation that decides whether it fires, judge it by the same history: a band, an expected value.
        var chart = await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}/anomaly?days=3", Ct);
        Assert.Equal("ready", chart.GetProperty("status").GetString());
        await server.Services.GetRequiredService<TellTail.Alerts.AlertRunner>().EvaluateAsync(id, now.AddMinutes(1), Ct);
        var state = (await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}", Ct)).GetProperty("state");
        Assert.Equal(JsonValueKind.Number, state.GetProperty("lastExpected").ValueKind);

        // What it learned from: the local week by default, all twenty days with RestrictedReads.
        using (var scope = server.Services.CreateScope())
        {
            var baseline = Assert.Single(scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().AlertBaselines.Where(b => b.RuleId == id).ToList());
            Assert.Equal(restrictedReads ? 20 : 7, (int)(now - baseline.HistoryFrom).TotalDays);
        }

        if (!restrictedReads)
        {
            Assert.Equal(0, archive.Downloads);
        }
    }

    /// <summary>
    /// With less than 2 days kept local, a rule read under access policies has too little history to learn from at all
    /// (council r3, r4): its refresh drops what it learned before and says why, rather than calling it ready with nothing to
    /// judge by, and so does a preview; once After is raised it is due again at once, not a refresh interval later.
    /// </summary>
    [Fact]
    public async Task A_restricted_users_anomaly_rule_says_why_it_cant_learn_when_too_little_stays_local()
    {
        var path = Directory.CreateTempSubdirectory("telltail-data-").FullName;
        Dictionary<string, string> Settings(string after) => new()
        {
            ["Storage:Archive:Enabled"] = "true",
            ["Storage:Archive:Bucket"] = "bucket",
            ["Storage:Archive:After"] = after,
            ["Alerts:Enabled"] = "false",
        };
        var archive = new FakeSegmentArchive();
        int restricted;
        try
        {
            await using (var server = TellTailFactory.WithDataPath(path, Settings("1.00:00:00"), services: s => s.AddSingleton<ISegmentArchive>(archive)))
            {
                var admin = server.CreateAuthenticatedClient();
                (await admin.PostAsJsonAsync("/api/access-policies", new { name = "API only", filter = "@Service = 'api'", roles = new[] { Role.Editor } }, Ct)).EnsureSuccessStatusCode();
                var editor = server.CreateAuthenticatedClient(Role.Editor);
                var now = DateTimeOffset.UtcNow;
                async Task<int> CreateAsync(HttpClient client)
                {
                    var created = await client.PostAsJsonAsync("/api/alerts", new
                    {
                        title = "Requests",
                        query = "select count(*)",
                        window = "1h",
                        interval = "1m",
                        suppressFor = "0s",
                        anomaly = new { sensitivity = 3, direction = "both", minHistory = "14d", minDeviation = 0 },
                    }, Ct);
                    Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
                    var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetInt32();
                    await server.Services.GetRequiredService<TellTail.Alerts.AlertRunner>().EvaluateAsync(id, now, Ct);
                    return id;
                }

                async Task RefreshAsync(int id)
                {
                    using var scope = server.Services.CreateScope();
                    Assert.True(await scope.ServiceProvider.GetRequiredService<TellTail.Alerts.Anomaly.AnomalyBaselines>().RefreshAsync(id, now, Ct));
                }

                restricted = await CreateAsync(editor);

                // As if learned before (with RestrictedReads on, say): dropped, as they'd be judged by too little history.
                using (var scope = server.Services.CreateScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>();
                    db.AlertBaselines.Add(new TellTail.Data.Alerts.AlertBaseline
                    {
                        RuleId = restricted,
                        SeriesId = "",
                        Basis = new string('b', TellTail.Data.Alerts.AlertBaseline.BasisLength),
                        ComputedAt = now.AddHours(-1),
                        HistoryFrom = now.AddDays(-20),
                        LearnedFrom = now.AddDays(-20),
                        Samples = 480,
                        Slots = new TellTail.Data.Alerts.BaselineSlots(
                            new double?[TellTail.Data.Alerts.BaselineSlots.Count], new double?[TellTail.Data.Alerts.BaselineSlots.Count],
                            new string('-', TellTail.Data.Alerts.BaselineSlots.Count), null, null, null),
                    });
                    await db.SaveChangesAsync(Ct);
                }

                await RefreshAsync(restricted);
                var baseline = (await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{restricted}", Ct)).GetProperty("anomaly").GetProperty("baseline");
                Assert.Equal("error", baseline.GetProperty("status").GetString());
                Assert.Contains("Storage:Archive:RestrictedReads", baseline.GetProperty("error").GetString(), StringComparison.Ordinal);
                using (var scope = server.Services.CreateScope())
                {
                    Assert.False(scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().AlertBaselines.Any(b => b.RuleId == restricted));
                }

                var chart = await editor.GetFromJsonAsync<JsonElement>($"/api/alerts/{restricted}/anomaly?days=3", Ct);
                Assert.Equal("error", chart.GetProperty("status").GetString());
                var preview = await editor.PostAsJsonAsync("/api/alerts/preview", new { query = "select count(*)", window = "1h" }, Ct);
                Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync(Ct));
                var previewed = await preview.Content.ReadFromJsonAsync<JsonElement>(Ct);
                Assert.Equal("error", previewed.GetProperty("status").GetString());
                Assert.Contains("Storage:Archive:RestrictedReads", previewed.GetProperty("message").GetString(), StringComparison.Ordinal);

                // Read unrestricted, the same rule learns as ever.
                var open = await CreateAsync(admin);
                await RefreshAsync(open);
                Assert.NotEqual("error", (await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{open}", Ct)).GetProperty("anomaly").GetProperty("baseline").GetProperty("status").GetString());
                Assert.NotEqual("error", (await (await admin.PostAsJsonAsync("/api/alerts/preview", new { query = "select count(*)", window = "1h" }, Ct))
                    .Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString());

                // Still too little: not due again before its interval.
                Assert.Equal(0, await server.Services.GetRequiredService<TellTail.Alerts.Anomaly.AnomalyBaselineJob>().RefreshDueAsync(Ct));
            }

            // After raised: due at once, and it learns.
            await using (var server = TellTailFactory.WithDataPath(path, Settings("8.00:00:00"), services: s => s.AddSingleton<ISegmentArchive>(archive)))
            {
                Assert.Equal(1, await server.Services.GetRequiredService<TellTail.Alerts.Anomaly.AnomalyBaselineJob>().RefreshDueAsync(Ct));
                using var scope = server.Services.CreateScope();
                var rule = await scope.ServiceProvider.GetRequiredService<TellTail.Data.MetadataDbContext>().AlertRules.FindAsync([restricted], Ct);
                Assert.Null(rule!.BaselineError);
            }
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
