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
    public void A_start_time_after_the_points_time_is_stored_as_unknown()
    {
        var sum = new Sum { AggregationTemporality = AggregationTemporality.Cumulative, IsMonotonic = true };
        sum.DataPoints.Add(new NumberDataPoint { TimeUnixNano = T, StartTimeUnixNano = T + 1_000, AsInt = 1 });
        sum.DataPoints.Add(new NumberDataPoint { TimeUnixNano = T, StartTimeUnixNano = ulong.MaxValue, AsInt = 2 });
        sum.DataPoints.Add(new NumberDataPoint { StartTimeUnixNano = T + 1_000, AsInt = 3 }); // no time: ingested at T
        sum.DataPoints.Add(new NumberDataPoint { TimeUnixNano = T, StartTimeUnixNano = T, AsInt = 4 }); // zero-width: kept
        var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative };
        histogram.DataPoints.Add(new HistogramDataPoint { TimeUnixNano = T, StartTimeUnixNano = ulong.MaxValue - 1, Count = 1, ExplicitBounds = { 1 }, BucketCounts = { 1, 0 } });

        var batch = OtlpMetricNormalizer.Normalize(Request(
            new Metric { Name = "requests", Sum = sum },
            new Metric { Name = "latency", Histogram = histogram }), IngestedAt);

        Assert.Equal((0, null), (batch.Rejected, batch.Error));
        Assert.All(batch.Points, p => Assert.Equal(IngestedAt, p.Timestamp));
        Assert.Equal(
            [DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, IngestedAt, DateTimeOffset.UnixEpoch],
            batch.Points.Select(p => p.StartTime));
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
        Assert.NotEqual(points[0].SeriesId, (points[0] with { Monotonic = true }).SeriesId);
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
        // Every edge is a bound; the buckets between and around them are empty.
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
        Assert.Equal([-2.0, -1.0, 0.0, 1.0, 2.0, 4.0], point.Bounds);
        Assert.Equal([0L, 2L, 1L, 0L, 3L, 1L, 0L], point.BucketCounts);
    }

    [Theory]
    [InlineData(0.0, new[] { -8.0, -4.0, -2.0, 0.0, 1.0, 2.0, 4.0, 8.0 }, new[] { 0L, 1L, 1L, 2L, 0L, 1L, 2L, 3L, 0L })]
    [InlineData(0.5, new[] { -8.0, -4.0, -2.0, -0.5, 0.5, 1.0, 2.0, 4.0, 8.0 }, new[] { 0L, 1L, 1L, 0L, 2L, 0L, 1L, 2L, 3L, 0L })]
    public void Exponential_percentiles_fall_in_their_own_buckets(double zeroThreshold, double[] bounds, long[] counts)
    {
        // Scale 0: negative buckets 1 and 2 are [-4, -2) and [-8, -4); 2 in the zero bucket; positive buckets 0..2 are
        // (1, 2], (2, 4] and (4, 8].
        var exponential = new ExponentialHistogram { AggregationTemporality = AggregationTemporality.Delta };
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint
        {
            TimeUnixNano = T,
            Scale = 0,
            Count = 10,
            ZeroCount = 2,
            ZeroThreshold = zeroThreshold,
            Negative = new ExponentialHistogramDataPoint.Types.Buckets { Offset = 1, BucketCounts = { 1, 1 } },
            Positive = new ExponentialHistogramDataPoint.Types.Buckets { Offset = 0, BucketCounts = { 1, 2, 3 } },
        });

        var point = Assert.Single(OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "x", ExponentialHistogram = exponential }), IngestedAt).Points);

        Assert.Equal(bounds, point.Bounds);
        Assert.Equal(counts, point.BucketCounts);
        var histogram = new MetricResults.Histogram(point.Bounds, [.. point.BucketCounts.Select(c => (double)c)], null, null);
        double Percentile(double p) => MetricResults.Percentile(p, histogram)!.Value;
        Assert.InRange(Percentile(5), -8, -4);
        Assert.InRange(Percentile(15), -4, -2);
        Assert.InRange(Percentile(30), zeroThreshold > 0 ? -zeroThreshold : -2, zeroThreshold);
        Assert.InRange(Percentile(45), 1, 2);
        Assert.InRange(Percentile(60), 2, 4);
        Assert.InRange(Percentile(90), 4, 8);
        Assert.Equal(8, Percentile(100));
    }

    [Fact]
    public void An_exponential_edge_past_the_largest_number_is_left_unbounded()
    {
        // Scale -11: base 2^2048, so bucket 0 is (1, +inf) and negative bucket 0 is (-inf, -1): their outer edges are left out.
        var exponential = new ExponentialHistogram();
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint
        {
            Scale = -11,
            Count = 3,
            Negative = new ExponentialHistogramDataPoint.Types.Buckets { Offset = 0, BucketCounts = { 1 } },
            Positive = new ExponentialHistogramDataPoint.Types.Buckets { Offset = 0, BucketCounts = { 2 } },
        });

        var batch = OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "x", ExponentialHistogram = exponential }), IngestedAt);

        var point = Assert.Single(batch.Points);
        Assert.Equal([-1.0, 0.0, 1.0], point.Bounds);
        Assert.Equal([1L, 0L, 0L, 2L], point.BucketCounts);
    }

    [Theory]
    [InlineData(1L, 0L, "positive bucket 1")]
    [InlineData(0L, 1L, "negative bucket 1")]
    public void A_bucket_starting_past_the_largest_number_is_rejected_by_name(long positiveOffset, long negativeOffset, string bucket)
    {
        // Scale -11: base 2^2048, so bucket 1 starts at 2^2048 (or -2^2048), past the largest double.
        var exponential = new ExponentialHistogram();
        var point = new ExponentialHistogramDataPoint { Scale = -11, Count = 1 };
        if (positiveOffset > 0)
        {
            point.Positive = new ExponentialHistogramDataPoint.Types.Buckets { Offset = (int)positiveOffset, BucketCounts = { 1 } };
        }
        else
        {
            point.Negative = new ExponentialHistogramDataPoint.Types.Buckets { Offset = (int)negativeOffset, BucketCounts = { 1 } };
        }

        exponential.DataPoints.Add(point);

        var batch = OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "x", ExponentialHistogram = exponential }), IngestedAt);

        Assert.Equal(1, batch.Rejected);
        Assert.Equal($"An exponential histogram's {bucket} starts past the largest number.", batch.Error);
    }

    [Fact]
    public void Without_negative_buckets_the_zero_bucket_starts_at_zero()
    {
        // Scale 0, zero_threshold 0.5: 4 in the zero bucket, 4 in positive bucket 0, (1, 2]. Nothing is below zero, so
        // no percentile is.
        var exponential = new ExponentialHistogram { AggregationTemporality = AggregationTemporality.Delta };
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint
        {
            TimeUnixNano = T,
            Scale = 0,
            Count = 8,
            ZeroCount = 4,
            ZeroThreshold = 0.5,
            Positive = new ExponentialHistogramDataPoint.Types.Buckets { Offset = 0, BucketCounts = { 4 } },
        });

        var point = Assert.Single(OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "x", ExponentialHistogram = exponential }), IngestedAt).Points);

        Assert.Equal([0.0, 0.5, 1.0, 2.0], point.Bounds);
        Assert.Equal([0L, 4L, 0L, 4L, 0L], point.BucketCounts);
        var histogram = new MetricResults.Histogram(point.Bounds, [.. point.BucketCounts.Select(c => (double)c)], null, null);
        Assert.InRange(MetricResults.Percentile(1, histogram)!.Value, 0, 0.5);
        Assert.InRange(MetricResults.Percentile(40, histogram)!.Value, 0, 0.5);
        Assert.InRange(MetricResults.Percentile(75, histogram)!.Value, 1, 2);
    }

    [Fact]
    public void Histograms_whose_counts_overflow_or_dont_add_up_are_rejected()
    {
        var histogram = new Histogram();
        histogram.DataPoints.Add(new HistogramDataPoint { Count = 2, ExplicitBounds = { 10 }, BucketCounts = { ulong.MaxValue, ulong.MaxValue } });
        histogram.DataPoints.Add(new HistogramDataPoint { Count = long.MaxValue, ExplicitBounds = { 10 }, BucketCounts = { long.MaxValue, 1 } });
        histogram.DataPoints.Add(new HistogramDataPoint { Count = 5, ExplicitBounds = { 10 }, BucketCounts = { 2, 2 } });
        histogram.DataPoints.Add(new HistogramDataPoint { Count = ulong.MaxValue });
        histogram.DataPoints.Add(new HistogramDataPoint { Count = 4, ExplicitBounds = { 10 }, BucketCounts = { 2, 2 } });
        var exponential = new ExponentialHistogram();
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint { Count = 4, ZeroCount = 1, Positive = new() { BucketCounts = { 2 } } });
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint { Count = 3, ZeroCount = long.MaxValue, Positive = new() { BucketCounts = { 2 } } });
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint { Count = 1, ZeroCount = 1, ZeroThreshold = double.NaN });
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint { Count = 1, ZeroCount = 1, ZeroThreshold = -1 });
        exponential.DataPoints.Add(new ExponentialHistogramDataPoint { Count = 3, ZeroCount = 1, Positive = new() { BucketCounts = { 2 } } });

        var batch = OtlpMetricNormalizer.Normalize(Request(
            new Metric { Name = "h", Histogram = histogram }, new Metric { Name = "e", ExponentialHistogram = exponential }), IngestedAt);

        Assert.Equal([4L, 3L], batch.Points.Select(p => p.Count!.Value));
        Assert.Equal(8, batch.Rejected);
        Assert.Equal($"A histogram's 'bucket_counts' can't be over {long.MaxValue}.", batch.Error);
    }

    [Theory]
    [InlineData("zero_threshold")]
    [InlineData("count")]
    [InlineData("add up")]
    public void Invalid_exponential_histograms_say_why(string message)
    {
        var exponential = new ExponentialHistogram();
        exponential.DataPoints.Add(message switch
        {
            "zero_threshold" => new ExponentialHistogramDataPoint { Count = 1, ZeroCount = 1, ZeroThreshold = double.NaN },
            "count" => new ExponentialHistogramDataPoint { Count = ulong.MaxValue },
            _ => new ExponentialHistogramDataPoint { Count = 2, ZeroCount = 1 },
        });

        var batch = OtlpMetricNormalizer.Normalize(Request(new Metric { Name = "e", ExponentialHistogram = exponential }), IngestedAt);

        Assert.Equal(1, batch.Rejected);
        Assert.Contains(message, batch.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Too_many_buckets_are_rejected_before_they_are_copied()
    {
        var histogram = new Histogram();
        var many = new HistogramDataPoint { Count = 0 };
        many.BucketCounts.Add(new ulong[OtlpMetricNormalizer.MaxBuckets + 1]);
        histogram.DataPoints.Add(many);
        var exponential = new ExponentialHistogram();
        var wide = new ExponentialHistogramDataPoint();
        wide.Positive = new ExponentialHistogramDataPoint.Types.Buckets();
        wide.Positive.BucketCounts.Add(new ulong[OtlpMetricNormalizer.MaxBuckets / 2]);
        wide.Negative = new ExponentialHistogramDataPoint.Types.Buckets();
        wide.Negative.BucketCounts.Add(new ulong[OtlpMetricNormalizer.MaxBuckets / 2]);
        exponential.DataPoints.Add(wide);

        var batch = OtlpMetricNormalizer.Normalize(Request(
            new Metric { Name = "h", Histogram = histogram }, new Metric { Name = "e", ExponentialHistogram = exponential }), IngestedAt);

        Assert.Empty(batch.Points);
        Assert.Equal(2, batch.Rejected);
        Assert.Equal($"A histogram can have at most {OtlpMetricNormalizer.MaxBuckets} buckets.", batch.Error);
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
