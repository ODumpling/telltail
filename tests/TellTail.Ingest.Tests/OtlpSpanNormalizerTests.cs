using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using TellTail.Core.Traces;
using TellTail.Ingest.Otlp;
using OtlpSpan = OpenTelemetry.Proto.Trace.V1.Span;

namespace TellTail.Ingest.Tests;

public sealed class OtlpSpanNormalizerTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Span_maps_ids_timing_kind_status_attributes_events_links_and_resource()
    {
        var span = new OtlpSpan
        {
            TraceId = Id(TraceId.ToUpperInvariant()),
            SpanId = Id("00F067AA0BA902B7"),
            ParentSpanId = Id("53995c3f42cd8ad8"),
            Name = "GET /orders/{id}",
            Kind = OtlpSpan.Types.SpanKind.Server,
            StartTimeUnixNano = 1_796_299_200_123_456_700, // 2026-12-03T12:00:00.1234567Z
            EndTimeUnixNano = 1_796_299_200_123_456_700 + 2_500_000_001,
            Status = new Status { Code = Status.Types.StatusCode.Error, Message = "boom" },
            Attributes = { Kv("http.route", Str("/orders/{id}")), Kv("http.status", new AnyValue { IntValue = 500 }) },
            Events =
            {
                new OtlpSpan.Types.Event
                {
                    Name = "exception",
                    TimeUnixNano = 1_796_299_201_000_000_000,
                    Attributes = { Kv("exception.type", Str("System.InvalidOperationException")) },
                },
                new OtlpSpan.Types.Event { Name = "no time" },
            },
            Links = { new OtlpSpan.Types.Link { TraceId = Id("0af7651916cd43dd8448eb211c80319c"), SpanId = Id("b7ad6b7169203331"), Attributes = { Kv("why", Str("batch")) } } },
        };
        var request = Request(span);
        request.ResourceSpans[0].ScopeSpans[0].Scope = new InstrumentationScope { Name = "Shop.Api", Version = "1.0" };

        var s = Single(request);

        Assert.Equal((TraceId, "00f067aa0ba902b7", "53995c3f42cd8ad8"), (s.TraceId, s.SpanId, s.ParentSpanId));
        Assert.Equal(("GET /orders/{id}", SpanKinds.Server), (s.Name, s.Kind));
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T12:00:00.1234567Z"), s.Start);
        Assert.Equal(2_500_000_001, s.DurationNs);
        Assert.Equal((SpanStatuses.Error, "boom"), (s.Status, s.StatusMessage));
        Assert.Equal(("checkout", "prod"), (s.Service, s.Environment));
        Assert.Equal("host-1", s.Resource["host.name"]);
        Assert.Equal(IngestedAt, s.IngestedAt);
        Assert.Equal("/orders/{id}", s.Attributes["http.route"].GetString());
        Assert.Equal(500, s.Attributes["http.status"].GetInt32());
        Assert.Equal(("Shop.Api", "1.0"), (s.Attributes["otel.scope.name"].GetString(), s.Attributes["otel.scope.version"].GetString()));

        Assert.Equal(["exception", "no time"], s.Events.Select(e => e.Name));
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T12:00:01Z"), s.Events[0].Timestamp);
        Assert.Equal("System.InvalidOperationException", s.Events[0].Attributes["exception.type"].GetString());
        Assert.Equal(s.Start, s.Events[1].Timestamp);

        var link = Assert.Single(s.Links);
        Assert.Equal(("0af7651916cd43dd8448eb211c80319c", "b7ad6b7169203331", "batch"), (link.TraceId, link.SpanId, link.Attributes["why"].GetString()));
    }

    [Theory]
    [InlineData(OtlpSpan.Types.SpanKind.Unspecified, SpanKinds.Unspecified)]
    [InlineData(OtlpSpan.Types.SpanKind.Internal, SpanKinds.Internal)]
    [InlineData(OtlpSpan.Types.SpanKind.Server, SpanKinds.Server)]
    [InlineData(OtlpSpan.Types.SpanKind.Client, SpanKinds.Client)]
    [InlineData(OtlpSpan.Types.SpanKind.Producer, SpanKinds.Producer)]
    [InlineData(OtlpSpan.Types.SpanKind.Consumer, SpanKinds.Consumer)]
    [InlineData((OtlpSpan.Types.SpanKind)42, SpanKinds.Unspecified)]
    public void Kinds_map_to_canonical_names(OtlpSpan.Types.SpanKind kind, string expected) =>
        Assert.Equal(expected, OtlpSpanNormalizer.Kind(kind));

    [Fact]
    public void Root_span_without_status_or_end_gets_defaults()
    {
        var span = Valid();
        span.ParentSpanId = Id("0000000000000000");
        span.EndTimeUnixNano = span.StartTimeUnixNano - 1;

        var s = Single(Request(span));

        Assert.Null(s.ParentSpanId);
        Assert.Equal((SpanStatuses.Unset, null), (s.Status, s.StatusMessage));
        Assert.Equal(0, s.DurationNs);
        Assert.Equal(SpanKinds.Unspecified, s.Kind);
    }

    [Fact]
    public void Missing_start_falls_back_to_ingest_time()
    {
        var span = Valid();
        span.StartTimeUnixNano = 0;

        var s = Single(Request(span));

        Assert.Equal((IngestedAt, 0L), (s.Start, s.DurationNs));
    }

    [Fact]
    public void Invalid_spans_are_rejected_and_counted_with_the_first_error()
    {
        var noTrace = Valid();
        noTrace.TraceId = ByteString.Empty;
        var zeroSpan = Valid();
        zeroSpan.SpanId = Id("0000000000000000");
        var shortTrace = Valid();
        shortTrace.TraceId = Id("4bf92f35");
        var badParent = Valid();
        badParent.ParentSpanId = Id("01");
        var nul = Valid();
        nul.Name = "a\0b";
        var late = Valid();
        late.StartTimeUnixNano = ulong.MaxValue - 1;
        late.EndTimeUnixNano = ulong.MaxValue;
        var badLink = Valid();
        badLink.Links.Add(new OtlpSpan.Types.Link { TraceId = Id("0af76519"), SpanId = Id("b7ad6b7169203331") });

        var batch = OtlpSpanNormalizer.Normalize(Request(noTrace, zeroSpan, shortTrace, badParent, nul, badLink, late, Valid()), IngestedAt);

        Assert.Single(batch.Spans);
        Assert.Equal(7, batch.Rejected);
        Assert.Equal("'trace_id' is required.", batch.Error);
    }

    [Fact]
    public void A_bad_resource_rejects_its_spans_only()
    {
        var request = Request(Valid());
        request.ResourceSpans[0].Resource.Attributes.Add(Kv("bad\0key", Str("x")));
        var other = Valid();
        other.SpanId = Id("00f067aa0ba902b8");
        request.ResourceSpans.Add(Request(Valid(), other).ResourceSpans[0]);

        var batch = OtlpSpanNormalizer.Normalize(request, IngestedAt);

        Assert.Equal((2, 1), (batch.Spans.Count, batch.Rejected));
        Assert.Contains("NUL", batch.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_span_repeated_in_one_request_keeps_its_first_copy()
    {
        var resent = Valid();
        resent.Name = "resent";

        var s = Single(Request(Valid(), resent));

        Assert.Equal("work", s.Name);
    }

    private static Core.Traces.Span Single(ExportTraceServiceRequest request)
    {
        var batch = OtlpSpanNormalizer.Normalize(request, IngestedAt);
        Assert.Equal((0, null), (batch.Rejected, batch.Error));
        return Assert.Single(batch.Spans);
    }

    private static OtlpSpan Valid() => new()
    {
        TraceId = Id(TraceId),
        SpanId = Id("00f067aa0ba902b7"),
        Name = "work",
        StartTimeUnixNano = 1_796_299_200_000_000_000,
        EndTimeUnixNano = 1_796_299_200_001_000_000,
    };

    private static ExportTraceServiceRequest Request(params OtlpSpan[] spans) => new()
    {
        ResourceSpans =
        {
            new ResourceSpans
            {
                Resource = new Resource
                {
                    Attributes = { Kv("service.name", Str("checkout")), Kv("deployment.environment", Str("prod")), Kv("host.name", Str("host-1")) },
                },
                ScopeSpans = { new ScopeSpans { Spans = { spans } } },
            },
        },
    };

    private static ByteString Id(string hex) => ByteString.CopyFrom(Convert.FromHexString(hex));

    private static AnyValue Str(string value) => new() { StringValue = value };

    private static KeyValue Kv(string key, AnyValue value) => new() { Key = key, Value = value };
}
