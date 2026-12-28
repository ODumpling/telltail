# Metrics

TellTail stores OpenTelemetry metrics next to log events and spans: gauges, sums and histograms (exponential histograms are converted to explicit buckets). Send them with any OTLP exporter to `/v1/metrics` or gRPC port 4317; see [OTLP](/ingest/otlp) for the setup and [how OTLP maps to metrics](/ingest/otlp#how-otlp-maps-to-metrics) for what is kept.

## Metrics explorer

**Metrics** lists the metrics with at least one data point in the time range (the last hour unless you pick another), with their type, temporality and unit (as of their newest data point). Type in the search box to narrow the list by name. At most 1000 are listed; when there are more, the list says so, and a narrower time range shows the others. A name sent with more than one type is listed once per type, and is charted as the type seen last.

Pick a metric to chart it. The explorer starts with the function that suits its type, over time buckets sized for the range (about 60 to 200 points):

| Type | Starts with |
| --- | --- |
| Gauge | `avg` |
| Sum | `rate` |
| Histogram | `percentile`, the 95th |

Then change it with the controls above the chart:

- **Function**: the [functions](/query/reference#functions) that apply to the metric's type.
- **Percentile**: for `percentile`, which one (50 to 99.9).
- **Group by**: one series per value of `@Service`, `@Environment`, one of the metric's attributes or one of its resource attributes (from its newest data points).
- **Every**: the time bucket width.
- **Where**: a filter over the data points, applied with **Filter**.

Every change rewrites the [metric query](/query/reference#metric-queries) in the box below the controls, and the query is kept in the page's URL (`/metrics?query=...`), so a link opens the same chart. You can also type a query there and press **Run**; one the controls can't express (two group keys besides time, or no `time()` bucket) runs from the box alone.

```tql
metric rate(http.server.requests) group by time(1m), @Service
metric percentile(http.server.request.duration, 99) where @Environment = 'prod' group by time(5m)
metric avg(process.memory.usage) where @Resource.host.name = 'web-1' group by time(30s)
```

**Refresh** reloads the list and the chart. The result is charted per time bucket, with a table of every row, as aggregate query results are in Events.

Anyone who can sign in can use the explorer; a [read API key](/ingest/#api-keys) can call `GET /api/metrics` and `POST /api/query` too. A user or key whose [access policies](/operations/access-policies) filter rows, or have a metric filter, sees only the series their policies allow: a policy's [metric filter](/operations/access-policies#metric-filter), written for data points (`tenant = 'a'`, `@Name like 'http.%'`), or else its filter when that reads only `@Service`, `@Environment` and `@Resource.<key>`. A metric filter applies on its own too: `tenant = 'a'` on a policy without a filter limits metrics to tenant `a`'s series, while events and spans are read unfiltered. A policy whose filter reads anything else (`@Timestamp` included) and that has no metric filter keeps metrics from them. A metric filter can read the time as well: then it lets through gauges at the times it allows and delta sums and histograms whose whole interval it allows, and cumulative ones only where it lets their whole series through whatever the time (a branch such as `or @Name = 'jobs.done'`); a query of a metric it lets nothing through of, that has cumulative points at times it allows, is refused ([time conditions](/operations/access-policies#metric-filter-time)). They never see the series that carry an attribute or resource attribute a policy hides.

On ClickHouse, a query of increases (`rate`, `increase`, and a histogram's `count`, `sum`, `avg` and `percentile`) reads each series' points in time order, each with the point before it, holding a block or two of a series at a time rather than all of its points in the range. ClickHouse reads the points in that order from the table (sorted by metric name, series and time), so it has little to sort; the sort still has a 512 MiB limit, past which it would spill whatever memory the server has free, with the same fallback as [trace search](/features/traces#trace-list)'s on a server that rejects that setting. A `last` query's aggregation by series and the aggregations by group spill to disk past 512 MiB, but a `rate`, `increase`, or histogram `count`, `sum` or `avg` not grouped at all, or grouped by time alone over a range with room for at most 100,000 time buckets (a day of `time(1s)`, or 69 days of `time(1m)`), which keeps a few numbers per time bucket, has no such limit: ClickHouse compares the limit with the whole query's memory, which reading the points takes most of, so in tests it spilled a few groups for nothing and took twice as long. Over a wider or open range a time bucket can have any number of groups (a year of `time(1s)`: 31 million), so the limit stays. A histogram `percentile` keeps every bucket's counts per time bucket, and a query grouped by an attribute or resource key has any number of groups, so both have the limit, and near it may pay the same: slower, never wrong.

## On dashboards and in alerts

A metric query is a [dashboard panel](/features/dashboards-alerts#dashboards) query and an [alert rule](/features/dashboards-alerts#alerts) query like any aggregate query. Signals don't apply to metrics: a dashboard's signals leave its metric panels alone, and a metric panel opens in the explorer rather than in Events. An alert on a metric query fires with a link to the explorer over the alert's window.

## Retention

Metric data points have their own age limit under **Settings › Retention** (`metricsDays`; kept forever by default); see [Retention](/operations/retention).
