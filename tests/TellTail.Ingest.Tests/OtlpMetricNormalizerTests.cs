using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using TellTail.Core.Metrics;
using TellTail.Ingest.Otlp;
using TellTail.Query;

namespace TellTail.Ingest.Tests;

public sealed class OtlpMetricNormalizerTests
{
    private static readonly DateTimeOffset IngestedAt = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const ulong T = 1_796_299_200_000_000_000; // 2026-12-03T12:00:00Z

    [Fact]
    public void Gauges_and_sums_map_their_fields_resource_and_scope()
    {
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true };
        sum.DataPoints.Add(new NumberDataPoint { TimeUnixNano = T + 1_500, StartTimeUnixNano = T - 60_000_000_000, AsInt = 42, Attributes = { Kv("route", "/a") } });
        var gauge = new Gauge();
        gauge.DataPoints.Add(new NumberDataPoint { AsDouble = 0.5 });

        var batch = OtlpMetricNormalizer.Normalize(Request(
            new Metric { Name = "requests", Description = "Requests", Unit = "{request}", Sum = sum },
            new Metric { Name = "cpu", Gauge = gauge }), IngestedAt);

        Assert.Equal((0, null), (batch.Rejected, batch.Error));
        var (requests, cpu) = (batch.Points[0], batch.Points[1]);
        Assert.Equal(
            ("requests", "Requests", "{request}", MetricType.Sum, MetricTemporalities.Cumulative, true, 42.0),
            (requests.Name, requests.Description, requests.Unit, requests.Type, requests.Temporality, requests.Monotonic, requests.Value));
        Assert.Equal((IngestedAt.AddTicks(15), IngestedAt.AddMinutes(-1)), (requests.Timestamp, requests.StartTime));
        Assert.Equal("/a", requests.Attributes["route"].GetString());
        Assert.Equal(("checkout", "prod", "lib", "1.2"), (requests.Service, requests.Environment, requests.ScopeName, requests.ScopeVersion));
        Assert.Equal("checkout", requests.Resource["service.name"]);

        // No time: ingested now. No start time: unknown (the epoch).
        Assert.Equal((MetricType.Gauge, MetricTemporalities.Unspecified, 0.5), (cpu.Type, cpu.Temporality, cpu.Value));
        Assert.Equal((IngestedAt, DateTimeOffset.UnixEpoch), (cpu.Timestamp, cpu.StartTime));
    }

    [Fact]
    public void The_same_series_gets_the_same_id_whatever_the_attribute_order()
    {
        var gauge = new Gauge();
        gauge.DataPoints.Add(new NumberDataPoint { AsDouble = 1, Attributes = { Kv("a", "1"), Kv("b", "2") } });
        gauge.DataPoints.Add(new NumberDataPoint { AsDouble = 2, Attributes = { Kv("b", "2"), Kv("a", "1") } });
        gauge.DataPoints.Add(new NumberDataPoint { AsDouble = 3, Attributes = { Kv("a", "1"), Kv("b", "3") } });

        var points = OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "g", Gauge = gauge }), IngestedAt).Points;

        Assert.Equal(points[0].SeriesId, points[1].SeriesId);
        Assert.NotEqual(points[0].SeriesId, points[2].SeriesId);
        Assert.NotEqual(points[0].SeriesId, (points[0] with { Name = "h" }).SeriesId);
    }

    [Fact]
    public void Histograms_keep_their_buckets()
    {
        var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Delta };
        histogram.DataPoints.Add(new HistogramDataPoint
        {
            TimeUnixNano = T,
            Count = 6,
            Sum = 400,
            Min = 1,
            Max = 500,
            ExplicitBounds = { 10, 100 },
            BucketCounts = { 2, 3, 1 },
        });
        histogram.DataPoints.Add(new HistogramDataPoint { TimeUnixNano = T, Count = 3, Sum = 9 });

        var batch = OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "latency", Histogram = histogram }), IngestedAt);

        var (point, bare) = (batch.Points[0], batch.Points[1]);
        Assert.Equal((MetricType.Histogram, MetricTemporalities.Delta, 6L, 400.0, 1.0, 500.0), (point.Type, point.Temporality, point.Count, point.Sum, point.Min, point.Max));
        Assert.Equal([10.0, 100.0], point.Bounds);
        Assert.Equal([2L, 3L, 1L], point.BucketCounts);
        Assert.Null(point.Value);
        Assert.Equal((3L, 9.0, null, null), (bare.Count, bare.Sum, bare.Min, bare.Max));
        Assert.Empty(bare.Bounds);
        Assert.Empty(bare.BucketCounts);
    }

    [Fact]
    public void Exponential_histograms_become_explicit_buckets()
    {
        // Scale 0: base 2. Negative bucket 0 is [-2, -1); zero bucket; positive buckets 0 and 1 are (1, 2] and (2, 4].
        var exponential = new ExponentialHistogram { AggregationTemporality = AggregationTemporality.Cumulative };
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint
        {
            TimeUnixNano = T,
            Scale = 0,
            Count = 7,
            Sum = 10,
            ZeroCount = 1,
            Negative = new ExponentialHistogramDataPoint.Types.Buckets { Offset = 0, BucketCounts = { 2 } },
            Positive = new ExponentialHistogramDataPoint.Types.Buckets { Offset = 0, BucketCounts = { 3, 1 } },
        });

        var point = Assert.Single(OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "x", ExponentialHistogram = exponential }), IngestedAt).Points);

        Assert.Equal((MetricType.Histogram, MetricTemporalities.Cumulative, 7L), (point.Type, point.Temporality, point.Count));
        Assert.Equal([-1.0, 0.0, 2.0], point.Bounds);
        Assert.Equal([2L, 1L, 3L, 1L], point.BucketCounts);
    }

    [Fact]
    public void Summaries_and_invalid_points_are_rejected_and_unrecorded_points_skipped()
    {
        var summary = new Summary();
        summary.DataPoints.Add(new SummaryDataPoint { Count = 1 });
        summary.DataPoints.Add(new SummaryDataPoint { Count = 2 });
        var gauge = new Gauge();
        gauge.DataPoints.Add(new NumberDataPoint());
        gauge.DataPoints.Add(new NumberDataPoint { AsDouble = double.NaN });
        gauge.DataPoints.Add(new NumberDataPoint { Flags = (uint)DataPointFlags.NoRecordedValueMask });
        gauge.DataPoints.Add(new NumberDataPoint { AsDouble = 1 });
        var histogram = new Histogram();
        histogram.DataPoints.Add(new HistogramDataPoint { ExplicitBounds = { 10 }, BucketCounts = { 1 } });
        histogram.DataPoints.Add(new HistogramDataPoint { ExplicitBounds = { 10, 5 }, BucketCounts = { 1, 1, 1 } });
        var unnamed = new Gauge();
        unnamed.DataPoints.Add(new NumberDataPoint { AsDouble = 1 });

        var batch = OtlpMetricNormalizer.Normalize(Request(
            new Metric { Name = "s", Summary = summary },
            new Metric { Name = "g", Gauge = gauge },
            new Metric { Name = "h", Histogram = histogram },
            new Metric { Gauge = unnamed }), IngestedAt);

        Assert.Equal(1.0, Assert.Single(batch.Points).Value);
        Assert.Equal(7, batch.Rejected);
        Assert.Equal("Summary metrics aren't supported; send histograms instead.", batch.Error);
    }

    private static ExportMetricsServiceRequest Request(params Metric[] metrics)
    {
        var scope = new ScopeMetrics { Scope = new InstrumentationScope { Name = "lib", Version = "1.2" } };
        scope.Metrics.Add(metrics);
        var resource = new ResourceMetrics
        {
            Resource = new Resource { Attributes = { Kv("service.name", "checkout"), Kv("deployment.environment.name", "prod") } },
        };
        resource.ScopeMetrics.Add(scope);
        return new ExportMetricsServiceRequest { ResourceMetrics = { resource } };
    }

    private static KeyValue Kv(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };
}
