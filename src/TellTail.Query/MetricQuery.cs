using System.Globalization;
using System.Text.Json.Serialization;

namespace TellTail.Query;

/// <summary>
/// A metric query: <c>metric rate(http.server.requests) where http.route = '/api' group by time(1m), @Service</c>. One
/// aggregate of one metric's data points, over the points its <see cref="Where"/> keeps (a filter for
/// <see cref="TqlTarget.Metrics"/>), per group. Its result has the shape of an <see cref="AggregateQuery"/>'s: the group
/// columns, then the aggregate (<see cref="Columns"/>), so it charts and alerts like one.
/// </summary>
/// <param name="Metric">The metric's name, exactly as ingested.</param>
/// <param name="Percentile">For <see cref="MetricFunction.Percentile"/>: 0 to 100.</param>
public sealed record MetricQuery(
    MetricFunction Function, string Metric, double? Percentile, Predicate? Where, IReadOnlyList<GroupKey> GroupBy, TextSpan Span) : TqlNode(Span)
{
    /// <summary>The aggregate column's name: <c>rate(http.server.requests)</c>, <c>percentile('a-b', 95)</c>.</summary>
    public string AggregateName => Function == MetricFunction.Percentile
        ? $"percentile({MetricText}, {Percentile!.Value.ToString("R", CultureInfo.InvariantCulture)})"
        : $"{Function.ToString().ToLowerInvariant()}({MetricText})";

    /// <summary>The metric as written in a query: bare when it is dot-separated plain names, else a quoted string.</summary>
    public string MetricText => IsPlainName(Metric) ? Metric : new StringLiteral(Metric, default).ToString();

    /// <summary>The group columns, then the aggregate (a number).</summary>
    public IReadOnlyList<ResultColumn> Columns =>
    [
        .. GroupBy.Select(g => new ResultColumn(g.ToString()!, g.Type, ColumnKind.Group)),
        new ResultColumn(AggregateName, ColumnType.Number, ColumnKind.Aggregate),
    ];

    /// <summary>Whether the function applies to points of <paramref name="type"/> (see <see cref="MetricFunction"/>).</summary>
    public bool Supports(MetricType type) => Function switch
    {
        MetricFunction.Rate or MetricFunction.Increase => type != MetricType.Gauge,
        MetricFunction.Percentile => type == MetricType.Histogram,
        MetricFunction.Last => type != MetricType.Histogram,
        _ => true,
    };

    /// <summary>
    /// Whether the query on points of <paramref name="type"/> adds up increases between each series' consecutive points
    /// (<see cref="MetricFunction.Rate"/>, <see cref="MetricFunction.Increase"/>, and a histogram's
    /// <see cref="MetricFunction.Avg"/>, <see cref="MetricFunction.Sum"/>, <see cref="MetricFunction.Count"/> and
    /// <see cref="MetricFunction.Percentile"/>), so a cumulative series' point before the range is its baseline.
    /// </summary>
    public bool UsesIncreases(MetricType type) => Function switch
    {
        MetricFunction.Rate or MetricFunction.Increase or MetricFunction.Percentile => true,
        MetricFunction.Avg or MetricFunction.Sum or MetricFunction.Count => type == MetricType.Histogram,
        _ => false,
    };

    public override string ToString() =>
        "metric " + AggregateName
        + (Where is null ? "" : $" where {QueryText.Filter(Where)}")
        + (GroupBy.Count == 0 ? "" : " group by " + string.Join(", ", GroupBy));

    // Each dot-separated part a plain name the lexer reads as one (letters, digits, _; not starting with a digit or a keyword).
    private static bool IsPlainName(string name) =>
        name.Length > 0 && name.Split('.').Select((part, i) => (part, i)).All(p => p.part.Length > 0 && TqlNames.Quote(p.part, first: p.i == 0) == p.part);
}

/// <summary>
/// What a <see cref="MetricQuery"/> computes per group (and time bucket). Gauges and sums: <see cref="Avg"/>,
/// <see cref="Min"/>, <see cref="Max"/>, <see cref="Sum"/> and <see cref="Count"/> of the points' values, and
/// <see cref="Last"/>. Sums and histograms: <see cref="Rate"/> and <see cref="Increase"/>. Histograms: the observations'
/// <see cref="Avg"/>, <see cref="Min"/>, <see cref="Max"/>, <see cref="Sum"/>, <see cref="Count"/> and <see cref="Percentile"/>.
/// </summary>
public enum MetricFunction
{
    Avg,
    Min,
    Max,
    Sum,

    /// <summary>Gauges and sums: data points. Histograms: observations recorded in the range (as <see cref="Increase"/>).</summary>
    Count,

    /// <summary>Each series' latest value in the bucket, added up over the group's series (gauges and sums).</summary>
    Last,

    /// <summary><see cref="Increase"/> per second of the bucket (or of the range, without <c>time()</c>).</summary>
    Rate,

    /// <summary>
    /// How much a sum grew (a histogram: how many observations it recorded) in the bucket: delta points added up;
    /// cumulative ones as the differences between each series' consecutive points, a reset counting from 0.
    /// </summary>
    Increase,

    /// <summary>A histogram's estimated percentile of the observations recorded in the bucket (from its buckets).</summary>
    Percentile,
}

/// <summary>An OTLP metric's data point type. Serialized as lower-case text.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MetricType>))]
public enum MetricType
{
    [JsonStringEnumMemberName("gauge")]
    Gauge,

    [JsonStringEnumMemberName("sum")]
    Sum,

    [JsonStringEnumMemberName("histogram")]
    Histogram,
}
