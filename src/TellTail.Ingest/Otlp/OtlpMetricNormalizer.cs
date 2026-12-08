using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using TellTail.Core.Metrics;
using TellTail.Query;

namespace TellTail.Ingest.Otlp;

/// <summary>Result of normalizing an OTLP metrics request: the valid data points, how many were rejected and why (first error).</summary>
public sealed record OtlpMetricBatch(IReadOnlyList<MetricPoint> Points, int Rejected, string? Error);

/// <summary>Maps OTLP metric data points to <see cref="MetricPoint"/>s. Shared by every OTLP transport.</summary>
/// <remarks>
/// Gauges, sums and histograms are stored as they are; an exponential histogram becomes a histogram whose bounds are
/// all its buckets' edges (negative buckets, the zero bucket, then positive ones, with empty buckets between and around
/// them). Summaries are rejected (counted, with a message). A point flagged as having no recorded value is skipped
/// (neither stored nor rejected). Integer values become doubles (exact up to 2^53). Times: a missing timestamp is the
/// ingest time; a missing start time is unknown (stored as the Unix epoch). Resource attributes → resource, with
/// <c>service.name</c> → service and <c>deployment.environment(.name)</c> → environment; the scope's name and version
/// are kept. Rejected: a point without a value, a value that isn't finite, histogram buckets that don't match their
/// bounds (one count more than bounds), bounds that aren't finite and increasing, more than <see cref="MaxBuckets"/>
/// buckets, a count over 2^63 - 1 or bucket counts that add up to more, bucket counts (with an exponential histogram's
/// zero count) that don't add up to the count, or a zero threshold that is negative or not a finite number.
/// </remarks>
public static class OtlpMetricNormalizer
{
    /// <summary>Most buckets one histogram point may have.</summary>
    public const int MaxBuckets = 1024;

    private const uint NoRecordedValue = (uint)DataPointFlags.NoRecordedValueMask;

    /// <param name="request">The request.</param>
    /// <param name="ingestedAt">When it was received.</param>
    /// <param name="maxRows">Most data points the request may build (the ingest queue's capacity): past it the whole request is refused.</param>
    /// <exception cref="TooManyRowsException">The request builds more than <paramref name="maxRows"/> data points.</exception>
    public static OtlpMetricBatch Normalize(ExportMetricsServiceRequest request, DateTimeOffset ingestedAt, int maxRows = int.MaxValue)
    {
        var points = new List<MetricPoint>();
        var rejected = 0;
        string? error = null;
        void Reject(string message, int count = 1)
        {
            rejected += count;
            error ??= message;
        }

        foreach (var resourceMetrics in request.ResourceMetrics)
        {
            Dictionary<string, string> resource = [];
            string? service = null, environment = null, resourceError = null;
            try
            {
                resource = OtlpValues.ToResource(resourceMetrics.Resource);
                service = resource.GetValueOrDefault("service.name");
                environment = OtlpValues.Environment(resource);
            }
            catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
            {
                resourceError = ex.Message;
            }

            foreach (var scopeMetrics in resourceMetrics.ScopeMetrics)
            {
                foreach (var metric in scopeMetrics.Metrics)
                {
                    MetricPoint template;
                    try
                    {
                        if (resourceError is not null)
                        {
                            throw new InvalidEventException(resourceError);
                        }

                        template = Template(metric, scopeMetrics.Scope, resource, service, environment, ingestedAt);
                    }
                    catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
                    {
                        Reject(ex.Message, PointCount(metric));
                        continue;
                    }

                    foreach (var point in Points(metric))
                    {
                        try
                        {
                            if (point(template) is { } normalized)
                            {
                                TooManyRowsException.ThrowIfFull(points.Count, maxRows, "data points");
                                points.Add(normalized);
                            }
                        }
                        catch (Exception ex) when (ex is InvalidEventException or ArgumentException)
                        {
                            Reject(ex.Message);
                        }
                    }
                }
            }
        }

        return new OtlpMetricBatch(points, rejected, error);
    }

    private static int PointCount(Metric metric) => metric.DataCase switch
    {
        Metric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Count,
        Metric.DataOneofCase.Sum => metric.Sum.DataPoints.Count,
        Metric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Count,
        Metric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Count,
        Metric.DataOneofCase.Summary => metric.Summary.DataPoints.Count,
        _ => 0,
    };

    // The metric's fields shared by its points (the type and temporality are set per kind of data).
    private static MetricPoint Template(
        Metric metric, InstrumentationScope? scope, IReadOnlyDictionary<string, string> resource, string? service, string? environment,
        DateTimeOffset ingestedAt) => new()
        {
            Name = metric.Name.Length > 0 ? OtlpValues.NoNul(metric.Name, "name") : throw new InvalidEventException("'name' is required."),
            Description = metric.Description.Length > 0 ? OtlpValues.NoNul(metric.Description, "description") : null,
            Unit = metric.Unit.Length > 0 ? OtlpValues.NoNul(metric.Unit, "unit") : null,
            Type = MetricType.Gauge,
            Timestamp = ingestedAt.ToUniversalTime(),
            IngestedAt = ingestedAt.ToUniversalTime(),
            Service = service,
            Environment = environment,
            Resource = resource,
            ScopeName = scope is { Name.Length: > 0 } ? OtlpValues.NoNul(scope.Name, "scope.name") : null,
            ScopeVersion = scope is { Version.Length: > 0 } ? OtlpValues.NoNul(scope.Version, "scope.version") : null,
        };

    // One mapping per data point, from the metric's template; null skips the point.
    private static IEnumerable<Func<MetricPoint, MetricPoint?>> Points(Metric metric) => metric.DataCase switch
    {
        Metric.DataOneofCase.Gauge => metric.Gauge.DataPoints.Select<NumberDataPoint, Func<MetricPoint, MetricPoint?>>(
            p => t => Number(p, t with { Type = MetricType.Gauge })),
        Metric.DataOneofCase.Sum => metric.Sum.DataPoints.Select<NumberDataPoint, Func<MetricPoint, MetricPoint?>>(
            p => t => Number(p, t with { Type = MetricType.Sum, Temporality = Temporality(metric.Sum.AggregationTemporality), Monotonic = metric.Sum.IsMonotonic })),
        Metric.DataOneofCase.Histogram => metric.Histogram.DataPoints.Select<HistogramDataPoint, Func<MetricPoint, MetricPoint?>>(
            p => t => Histogram(p, t with { Type = MetricType.Histogram, Temporality = Temporality(metric.Histogram.AggregationTemporality), Monotonic = true })),
        Metric.DataOneofCase.ExponentialHistogram => metric.ExponentialHistogram.DataPoints.Select<ExponentialHistogramDataPoint, Func<MetricPoint, MetricPoint?>>(
            p => t => Exponential(p, t with
            {
                Type = MetricType.Histogram,
                Temporality = Temporality(metric.ExponentialHistogram.AggregationTemporality),
                Monotonic = true,
            })),
        Metric.DataOneofCase.Summary => metric.Summary.DataPoints.Select<SummaryDataPoint, Func<MetricPoint, MetricPoint?>>(
            _ => _ => throw new InvalidEventException("Summary metrics aren't supported; send histograms instead.")),
        _ => [],
    };

    private static MetricPoint? Number(NumberDataPoint point, MetricPoint template)
    {
        if ((point.Flags & NoRecordedValue) != 0)
        {
            return null;
        }

        var value = point.ValueCase switch
        {
            NumberDataPoint.ValueOneofCase.AsDouble => point.AsDouble,
            NumberDataPoint.ValueOneofCase.AsInt => point.AsInt,
            _ => throw new InvalidEventException("A data point needs a value (as_double or as_int)."),
        };

        return Times(template, point.TimeUnixNano, point.StartTimeUnixNano) with
        {
            Value = double.IsFinite(value) ? value : throw new InvalidEventException("A data point's value must be a finite number."),
            Attributes = OtlpValues.ToDictionary(point.Attributes),
        };
    }

    private static MetricPoint? Histogram(HistogramDataPoint point, MetricPoint template)
    {
        if ((point.Flags & NoRecordedValue) != 0)
        {
            return null;
        }

        // Sizes first: nothing is copied for a point with too many buckets.
        if (point.BucketCounts.Count > MaxBuckets)
        {
            throw new InvalidEventException($"A histogram can have at most {MaxBuckets} buckets.");
        }

        if (point.BucketCounts.Count != 0 && point.BucketCounts.Count != point.ExplicitBounds.Count + 1)
        {
            throw new InvalidEventException("A histogram's bucket_counts must have one more element than its explicit_bounds.");
        }

        var count = Count(point.Count, "count");
        var counts = new List<long>(point.BucketCounts.Count);
        long total = 0;
        foreach (var bucket in point.BucketCounts)
        {
            counts.Add(Count(bucket, "bucket_counts"));
            total = Add(total, counts[^1]);
        }

        if (counts.Count != 0 && total != count)
        {
            throw new InvalidEventException("A histogram's bucket_counts must add up to its count.");
        }

        // No buckets: count and sum only.
        List<double> bounds = counts.Count == 0 ? [] : [.. point.ExplicitBounds];
        for (var i = 0; i < bounds.Count; i++)
        {
            if (!double.IsFinite(bounds[i]) || (i > 0 && bounds[i] <= bounds[i - 1]))
            {
                throw new InvalidEventException("A histogram's explicit_bounds must be finite and increasing.");
            }
        }

        return Times(template, point.TimeUnixNano, point.StartTimeUnixNano) with
        {
            Count = count,
            Sum = point.HasSum ? Finite(point.Sum, "sum") : null,
            Min = point.HasMin ? Finite(point.Min, "min") : null,
            Max = point.HasMax ? Finite(point.Max, "max") : null,
            Bounds = bounds,
            BucketCounts = counts,
            Attributes = OtlpValues.ToDictionary(point.Attributes),
        };
    }

    // Bucket i of scale s holds (base^i, base^(i+1)] with base = 2^(2^-s); negative buckets mirror that below zero, and
    // the zero bucket holds [-zero_threshold, zero_threshold]. As explicit buckets, in ascending order: an empty one up to
    // the lowest negative bucket's lower edge; the negative buckets; an empty one up to -zero_threshold (up to 0 without
    // negative buckets, so the zero bucket's values, all taken as 0 or more, don't interpolate below 0); the zero bucket
    // (up to zero_threshold; with a threshold of 0, one bucket up to 0 takes the place of both); an empty one up to the
    // first positive bucket's lower edge; the positive buckets; an empty one past the last one's upper edge. Every edge is
    // a bound, so values interpolate within their own bucket. An outermost edge past the largest number is left out (the
    // bucket beyond it is unbounded); a bucket whose lower edge is past it is refused; a bucket whose bound isn't above the
    // previous one joins it.
    private static MetricPoint? Exponential(ExponentialHistogramDataPoint point, MetricPoint template)
    {
        if ((point.Flags & NoRecordedValue) != 0)
        {
            return null;
        }

        IList<ulong> negative = point.Negative?.BucketCounts ?? [];
        IList<ulong> positive = point.Positive?.BucketCounts ?? [];
        // Sizes first: nothing is copied for a point with too many buckets.
        if ((long)negative.Count + positive.Count + 1 > MaxBuckets)
        {
            throw new InvalidEventException($"A histogram can have at most {MaxBuckets} buckets.");
        }

        if (!(point.ZeroThreshold >= 0) || double.IsPositiveInfinity(point.ZeroThreshold))
        {
            throw new InvalidEventException("An exponential histogram's zero_threshold must be a finite number, 0 or more.");
        }

        var count = Count(point.Count, "count");
        var zero = Count(point.ZeroCount, "zero_count");
        var total = zero;
        foreach (var bucket in negative.Concat(positive))
        {
            total = Add(total, Count(bucket, "bucket_counts"));
        }

        if (total != count)
        {
            throw new InvalidEventException("An exponential histogram's zero_count and bucket_counts must add up to its count.");
        }

        // base^index = 2^(index * 2^-scale): exact for whole powers of two.
        var step = Math.ScaleB(1, -point.Scale);
        double Bound(long index) => Math.Pow(2, index * step);
        var buckets = new List<(double Upper, long Count)>();
        // starts: the bucket whose edge nearest zero is upper, named for the message when that edge is past the largest number.
        void Bucket(double upper, long count, string starts = "")
        {
            if (!double.IsFinite(upper))
            {
                throw new InvalidEventException($"An exponential histogram's {starts} starts past the largest number.");
            }

            upper = upper == 0 ? 0 : upper; // -0 (a bound too close to zero) is 0
            if (buckets.Count > 0 && upper <= buckets[^1].Upper)
            {
                buckets[^1] = (buckets[^1].Upper, buckets[^1].Count + count);
            }
            else
            {
                buckets.Add((upper, count));
            }
        }

        var unbounded = false;
        if (zero > 0 || negative.Count > 0 || positive.Count > 0)
        {
            if (negative.Count > 0)
            {
                var offset = (long)point.Negative!.Offset;
                if (-Bound(offset + negative.Count) is var lowest && double.IsFinite(lowest))
                {
                    Bucket(lowest, 0);
                }

                for (var i = negative.Count - 1; i >= 0; i--)
                {
                    Bucket(-Bound(offset + i), (long)negative[i], $"negative bucket {offset + i}");
                }
            }

            if (point.ZeroThreshold > 0)
            {
                Bucket(negative.Count > 0 ? -point.ZeroThreshold : 0, 0);
            }

            Bucket(point.ZeroThreshold, zero);
            if (positive.Count > 0)
            {
                var offset = (long)point.Positive!.Offset;
                Bucket(Bound(offset), 0, $"positive bucket {offset}");
                for (var i = 0; i < positive.Count; i++)
                {
                    var upper = Bound(offset + i + 1);
                    if (i == positive.Count - 1 && double.IsPositiveInfinity(upper))
                    {
                        // The last bucket ends past the largest number: it is the unbounded one.
                        buckets.Add((upper, (long)positive[i]));
                        unbounded = true;
                    }
                    else
                    {
                        Bucket(upper, (long)positive[i], $"positive bucket {offset + i + 1}");
                    }
                }
            }

            if (!unbounded)
            {
                buckets.Add((double.PositiveInfinity, 0));
            }

            if (buckets.Count > MaxBuckets)
            {
                throw new InvalidEventException($"A histogram can have at most {MaxBuckets} buckets.");
            }
        }

        return Times(template, point.TimeUnixNano, point.StartTimeUnixNano) with
        {
            Count = count,
            Sum = point.HasSum ? Finite(point.Sum, "sum") : null,
            Min = point.HasMin ? Finite(point.Min, "min") : null,
            Max = point.HasMax ? Finite(point.Max, "max") : null,
            Bounds = buckets.Count == 0 ? [] : [.. buckets.Take(buckets.Count - 1).Select(b => b.Upper)],
            BucketCounts = [.. buckets.Select(b => b.Count)],
            Attributes = OtlpValues.ToDictionary(point.Attributes),
        };
    }

    // A start time after the point's time means nothing in the OpenTelemetry data model (start = time is a reset with an
    // unknown start): it is stored as unknown (the epoch, as when not given), not rejected, so the series counts as
    // differences. That also bounds it: the time is at most EventNormalizer.MaxTimestamp, so a start near 2^64 ns (past
    // what ClickHouse's DateTime64(9) holds) is unknown too.
    private static MetricPoint Times(MetricPoint template, ulong time, ulong start)
    {
        var timestamp = time != 0 ? OtlpValues.RecordTime(time, "time_unix_nano") : template.IngestedAt;
        var startTime = start != 0 ? OtlpValues.FromUnixNanos(start) : DateTimeOffset.UnixEpoch;
        return template with { Timestamp = timestamp, StartTime = startTime <= timestamp ? startTime : DateTimeOffset.UnixEpoch };
    }

    private static double Finite(double value, string field) =>
        double.IsFinite(value) ? value : throw new InvalidEventException($"A histogram's '{field}' must be a finite number.");

    // Counts are stored as 64-bit signed integers, and so are their sums: larger ones are refused, not clamped.
    private static long Count(ulong value, string field) =>
        value <= long.MaxValue ? (long)value : throw new InvalidEventException($"A histogram's '{field}' can't be over {long.MaxValue}.");

    private static long Add(long total, long count) =>
        total <= long.MaxValue - count ? total + count : throw new InvalidEventException($"A histogram's bucket counts can't add up to over {long.MaxValue}.");

    private static string Temporality(AggregationTemporality temporality) => temporality switch
    {
        AggregationTemporality.Delta => MetricTemporalities.Delta,
        AggregationTemporality.Cumulative => MetricTemporalities.Cumulative,
        _ => MetricTemporalities.Unspecified,
    };
}
