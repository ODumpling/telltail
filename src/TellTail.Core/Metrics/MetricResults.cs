using System.Globalization;
using System.Text.Json;
using TellTail.Core.Events;
using TellTail.Query;
using TellTail.Query.Sql;

namespace TellTail.Core.Metrics;

/// <summary>
/// One row a store read for a <see cref="SqlTranslator.TranslateMetric"/> statement: the group values (typed as in an
/// <see cref="AggregateResult"/>), then the raw columns <c>r0</c>.. (numbers as doubles, arrays as lists; null when absent).
/// </summary>
public sealed record MetricRawRow(object?[] Groups, object? R0, object? R1 = null, object? R2 = null, object? R3 = null);

/// <summary>Turns the raw rows of a metric query into its result, the same for every store.</summary>
public static class MetricResults
{
    /// <summary>
    /// The result of <paramref name="aggregation"/> from the rows read (at most <see cref="MetricAggregation.RowsToRead"/>,
    /// in the statement's order): per-second values divided by the bucket width (without <c>time()</c>, the range's;
    /// none without one), ratios divided, and histogram buckets merged per group (rows with other bounds rebucketed onto
    /// the bounds of them all) and read as a percentile. Values that aren't finite are null.
    /// </summary>
    public static AggregateResult Build(MetricAggregation aggregation, MetricRawShape shape, IReadOnlyList<MetricRawRow> rows)
    {
        var query = aggregation.Query;
        var seconds = query.GroupBy.OfType<TimeBucket>().FirstOrDefault() is { } bucket ? bucket.Width.TotalSeconds
            : aggregation.From is { } from && aggregation.To is { } to && to > from ? (to - from).TotalSeconds
            : (double?)null;

        // A histogram group's rows (one per bounds) are adjacent; when the read was capped, the last group may be cut short.
        var read = rows;
        var capped = rows.Count >= aggregation.RowsToRead;
        if (shape == MetricRawShape.Buckets && capped && rows.Count > 0)
        {
            var last = Key(rows[^1].Groups);
            var keep = rows.Count;
            while (keep > 0 && Key(rows[keep - 1].Groups) == last)
            {
                keep--;
            }

            read = keep == 0 ? rows : [.. rows.Take(keep)];
        }

        var result = new List<object?[]>();
        var truncated = capped;
        for (var i = 0; i < read.Count;)
        {
            var group = read[i].Groups;
            var j = i + 1;
            if (shape == MetricRawShape.Buckets)
            {
                var key = Key(group);
                while (j < read.Count && Key(read[j].Groups) == key)
                {
                    j++;
                }
            }

            if (result.Count == aggregation.Limit)
            {
                truncated = true;
                break;
            }

            var row = read[i];
            var value = shape switch
            {
                MetricRawShape.Value => Number(row.R0),
                MetricRawShape.PerSecond => seconds is { } s ? Number(row.R0) / s : null,
                MetricRawShape.Ratio => Number(row.R1) is > 0 and var count ? Number(row.R0) / count : null,
                _ => Percentile(query.Percentile ?? 50, Merge(read.Skip(i).Take(j - i).ToList())),
            };
            result.Add([.. group, Finite(value)]);
            i = j;
        }

        return new AggregateResult(query.Columns, result, truncated);
    }

    /// <summary>
    /// The percentile of observations counted in <paramref name="histogram"/>'s buckets, interpolated linearly within
    /// the bucket it falls in. The first bucket starts at the smallest observation if known, else at 0 (or its upper
    /// bound, if negative); the last ends at the largest if known, else at the last bound. Null without observations.
    /// </summary>
    public static double? Percentile(double percentile, Histogram histogram)
    {
        var (bounds, counts, min, max) = histogram;
        var total = counts.Sum();
        if (total <= 0)
        {
            return null;
        }

        var rank = percentile / 100 * total;
        long below = 0;
        for (var k = 0; k < counts.Count; k++)
        {
            var count = counts[k];
            if (count <= 0 || below + count < rank)
            {
                below += Math.Max(count, 0);
                continue;
            }

            var lower = k == 0 ? min ?? (bounds.Count > 0 ? Math.Min(0, bounds[0]) : 0) : bounds[k - 1];
            var upper = k < bounds.Count ? bounds[k] : max ?? (bounds.Count > 0 ? bounds[^1] : lower);
            if (min is { } smallest && smallest > lower)
            {
                lower = smallest;
            }

            if (max is { } largest && largest < upper)
            {
                upper = largest;
            }

            if (upper < lower)
            {
                upper = lower;
            }

            return lower + (upper - lower) * ((rank - below) / count);
        }

        return max ?? (bounds.Count > 0 ? bounds[^1] : null);
    }

    /// <summary>Bucket counts with their upper bounds (one fewer: the last bucket is unbounded) and the extremes, if known.</summary>
    public sealed record Histogram(IReadOnlyList<double> Bounds, IReadOnlyList<long> Counts, double? Min, double? Max);

    // One group's rows: bucket counts summed onto the bounds of them all (each bucket's count goes to the bucket of the
    // union that ends where it ends), the least min and the largest max.
    private static Histogram Merge(List<MetricRawRow> rows)
    {
        var parts = rows.Select(r => (Counts: Longs(r.R0), Bounds: Doubles(r.R1), Min: Number(r.R2), Max: Number(r.R3))).ToList();
        var bounds = parts.SelectMany(p => p.Bounds).Distinct().Order().ToList();
        var counts = new long[bounds.Count + 1];
        foreach (var part in parts)
        {
            for (var k = 0; k < part.Counts.Count; k++)
            {
                var index = k < part.Bounds.Count ? bounds.BinarySearch(part.Bounds[k]) : bounds.Count;
                counts[index < 0 ? bounds.Count : index] += part.Counts[k];
            }
        }

        var mins = parts.Select(p => p.Min).OfType<double>().ToList();
        var maxes = parts.Select(p => p.Max).OfType<double>().ToList();
        return new Histogram(bounds, counts, mins.Count > 0 ? mins.Min() : null, maxes.Count > 0 ? maxes.Max() : null);
    }

    private static string Key(object?[] groups) => JsonSerializer.Serialize(groups);

    // DuckDB sums BIGINTs as HUGEINT (a BigInteger).
    private static double? Number(object? value) => value switch
    {
        null or DBNull => null,
        System.Numerics.BigInteger big => (double)big,
        _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
    };

    private static double? Finite(double? value) => value is not { } v || !double.IsFinite(v) ? null : v == 0 ? 0 : v;

    private static List<long> Longs(object? value) => value is System.Collections.IEnumerable items and not string
        ? [.. items.Cast<object?>().Select(i => i switch { null => 0, System.Numerics.BigInteger big => (long)big, _ => Convert.ToInt64(i, CultureInfo.InvariantCulture) })]
        : [];

    private static List<double> Doubles(object? value) => value is System.Collections.IEnumerable items and not string
        ? [.. items.Cast<object?>().Select(i => Number(i) ?? 0)]
        : [];
}
