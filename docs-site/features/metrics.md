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

Anyone who can sign in can use the explorer; a [read API key](/ingest/#api-keys) can call `GET /api/metrics` and `POST /api/query` too.

On ClickHouse, a query of increases (`rate`, `increase`, and a histogram's `count`, `sum`, `avg` and `percentile`) reads each series' points in time order, each with the point before it, and holds no more of a series than those two at a time, however many points it has in the range. Its sort of the points by series and time, a `last` query's aggregation by series and every query's aggregation by group spill to disk past 512 MiB, the sort at that limit whatever memory the server has free, as [trace search](/features/traces#trace-list)'s does. ClickHouse can often read the points already in that order (the table is sorted by metric name, series and time), and then has little to sort.

## On dashboards and in alerts

A metric query is a [dashboard panel](/features/dashboards-alerts#dashboards) query and an [alert rule](/features/dashboards-alerts#alerts) query like any aggregate query. Signals don't apply to metrics: a dashboard's signals leave its metric panels alone, and a metric panel opens in the explorer rather than in Events. An alert on a metric query fires with a link to the explorer over the alert's window.

## Retention

Metric data points have their own age limit under **Settings › Retention** (`metricsDays`; kept forever by default); see [Retention](/operations/retention).
