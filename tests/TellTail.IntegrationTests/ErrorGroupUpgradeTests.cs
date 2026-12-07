using System.Globalization;
using System.Text.Json;
using TellTail.Core.Errors;
using TellTail.Core.Events;
using TellTail.Core.Storage;
using TellTail.Core.Traces;
using TellTail.Ingest.Errors;
using TellTail.Query;
using TellTail.Storage.Embedded;

namespace TellTail.IntegrationTests;

/// <summary>
/// The embedded store upgraded under data written before <c>error_group</c> existed: segment files of format 0 (no such
/// column, written through <see cref="DuckDbEventStore.WriteFormat"/>) next to current ones and hot rows. Old rows read
/// NULL everywhere (filters, aggregates, the group list, trace lists and traces), and compaction and retention rewrite
/// them into the current format without losing a row or giving them a group.
/// </summary>
public sealed class ErrorGroupUpgradeTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T12:00:00Z", CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset Old = Now.AddDays(-2);
    private static readonly DateTimeOffset New = Now.AddHours(-3);
    private const long MaxRows = 1_000_000;
    private const string OldTrace = "0af7651916cd43dd8448eb211c80319c";
    private const string NewTrace = "4bf92f3577b34da6a3ce929d0e0e4736";
    private const string Failure = "System.InvalidOperationException: Order 7 has no lines\n   at Orders.OrderService.Place() in /src/Orders/OrderService.cs:line 40";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dataPath = Directory.CreateTempSubdirectory("telltail-upgrade-").FullName;

    public void Dispose() => Directory.Delete(_dataPath, recursive: true);

    [Fact]
    public async Task Rows_from_before_error_groups_read_null_through_queries_compaction_and_retention()
    {
        using var store = DuckDbEventStore.Open(_dataPath);
        var group = ErrorFingerprints.Of(Event(Now, Failure))!.Fingerprint;

        // Before the upgrade: two old event segments (an hour apart, so compaction merges them) and a span segment.
        store.WriteFormat = 0;
        await SealAsync(store, Event(Old, Failure), Event(Old.AddMinutes(1), null));
        await SealAsync(store, Event(Old.AddMinutes(30), Failure));
        await store.AppendAsync(ErrorFingerprints.Assign([FailedSpan(OldTrace, "00f067aa0ba902b7", Old)]), Ct);
        await store.SealSpansAsync(Ct);

        // After: a current segment, current spans, and hot rows.
        store.WriteFormat = SegmentInfo.CurrentFormat;
        await SealAsync(store, Event(New, Failure), Event(New.AddMinutes(1), null));
        await store.AppendAsync(ErrorFingerprints.Assign([FailedSpan(NewTrace, "53995c3f42cd8ad8", New)]), Ct);
        await store.SealSpansAsync(Ct);
        await store.AppendAsync(ErrorFingerprints.Assign([Event(New.AddMinutes(30), Failure)]), Ct);

        Assert.Equal([0, 0, SegmentInfo.CurrentFormat], (await store.ListSegmentsAsync(Ct)).OrderBy(s => s.MinTimestamp).Select(s => s.Format));
        await AssertReadsAsync(store, group, oldEvents: 3);

        // Compaction merges the old segments into one of the current format: the old rows keep reading NULL.
        var compacted = await store.CompactAsync(RetentionPolicy.KeepForever, Now, MaxRows, Ct);
        Assert.Equal(2, compacted.SegmentsMerged);
        Assert.All(await store.ListSegmentsAsync(Ct), s => Assert.Equal(SegmentInfo.CurrentFormat, s.Format));
        await AssertReadsAsync(store, group, oldEvents: 3);

        // A per-filter rule rewrites old segments (a filter on @ErrorGroup matches none of their rows) ...
        var policy = new RetentionPolicy(null, null) { EventRules = [new(TqlParser.Parse("has(@ErrorGroup) or @Message = 'Fine'"), TimeSpan.FromDays(1))] };
        await store.ApplyRetentionAsync(policy, Now, Ct);
        await AssertReadsAsync(store, group, oldEvents: 2);

        // ... and age drops them whole.
        await store.ApplyRetentionAsync(new RetentionPolicy(TimeSpan.FromDays(1), TimeSpan.FromDays(1)), Now, Ct);
        await AssertReadsAsync(store, group, oldEvents: 0);
        Assert.Empty(await store.GetTraceAsync(OldTrace, cancellationToken: Ct));
    }

    // The old rows (oldEvents of them, and the old trace while it is kept) have no group; the new ones (two events and a
    // span) have theirs.
    private static async Task AssertReadsAsync(DuckDbEventStore store, string group, int oldEvents)
    {
        var all = await store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit, Now = Now }, Ct);
        Assert.Equal(oldEvents + 3, all.Count);
        Assert.All(all.Where(e => e.Timestamp < New), e => Assert.Null(e.ErrorGroup));
        Assert.Equal(2, all.Count(e => e.ErrorGroup == group));

        Assert.Equal(2, (await SearchAsync(store, $"@ErrorGroup = '{group}'")).Count);
        Assert.Equal(oldEvents + 1, (await SearchAsync(store, "not has(@ErrorGroup)")).Count);

        var counts = await store.AggregateAsync(
            new EventAggregation { Query = TqlParser.ParseAggregate("select count(*) group by @ErrorGroup"), Now = Now, Limit = 10 }, Ct);
        Assert.Equal(
            new Dictionary<string, long> { [group] = 2, ["(none)"] = oldEvents + 1 },
            counts.Rows.ToDictionary(r => r[0]?.ToString() ?? "(none)", r => Convert.ToInt64(r[^1], CultureInfo.InvariantCulture)));

        // The group list: the new events' group and the new span's, first seen after the upgrade.
        var listed = (await store.ListErrorGroupsAsync(new ErrorGroupSearch { From = Old.AddDays(-1), To = Now }, Ct)).Groups.ToDictionary(g => g.Fingerprint);
        Assert.Equal(2, listed.Count);
        Assert.Equal((2L, 2L, New), (listed[group].Count, listed[group].Events, listed[group].FirstSeen));
        var span = listed.Values.Single(g => g.Fingerprint != group);
        Assert.Equal((1L, 0L, New), (span.Count, span.Events, span.FirstSeen));

        var failing = await store.ListTracesAsync(new TraceSearch { Filter = TqlParser.Parse("has(@ErrorGroup)", TqlTarget.Spans), Now = Now }, Ct);
        Assert.Equal([NewTrace], failing.Select(t => t.TraceId));
        var oldTrace = await store.GetTraceAsync(OldTrace, cancellationToken: Ct);
        Assert.All(oldTrace, s => Assert.Null(s.ErrorGroup));
        Assert.NotNull(Assert.Single(await store.GetTraceAsync(NewTrace, cancellationToken: Ct)).ErrorGroup);
    }

    private static Task<IReadOnlyList<LogEvent>> SearchAsync(DuckDbEventStore store, string filter) =>
        store.SearchAsync(new EventSearch { Limit = EventSearch.MaxLimit, Filter = TqlParser.Parse(filter), Now = Now }, Ct);

    private static async Task SealAsync(DuckDbEventStore store, params LogEvent[] events)
    {
        await store.AppendAsync(ErrorFingerprints.Assign(events), Ct);
        await store.SealAsync(Ct);
    }

    private static LogEvent Event(DateTimeOffset timestamp, string? exception) => new()
    {
        Id = Guid.CreateVersion7(timestamp),
        Timestamp = timestamp,
        IngestedAt = timestamp,
        Level = exception is null ? LogLevels.Information : LogLevels.Error,
        MessageTemplate = exception is null ? "Fine" : "Placing failed",
        Message = exception is null ? "Fine" : "Placing failed",
        TemplateHash = 1,
        Service = "orders",
        Exception = exception,
    };

    private static Span FailedSpan(string traceId, string spanId, DateTimeOffset start) => new()
    {
        TraceId = traceId,
        SpanId = spanId,
        Name = "POST /pay",
        Kind = SpanKinds.Server,
        Start = start,
        DurationNs = 1_000,
        Status = SpanStatuses.Error,
        StatusMessage = "card declined",
        Service = "checkout",
        IngestedAt = start,
        Events = [new SpanEvent("exception", start, new Dictionary<string, JsonElement>
        {
            ["exception.type"] = JsonSerializer.SerializeToElement("PaymentDeclined"),
            ["exception.message"] = JsonSerializer.SerializeToElement("card declined"),
        })],
    };
}
