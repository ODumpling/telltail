# Service performance

**Services** (in the sidebar) shows, from stored [trace](/features/traces) spans, how each service handles its requests: how many and how fast they come in, how many fail, and how long they take, each next to its change since the period as long just before the range. Pick a service for its operations, charts over time and a latency histogram whose bars open the matching traces. A user whose [access policies](/operations/access-policies) filter rows sees only the requests they may read.

## What counts as a request

A request is:

- a span of kind `Server` or `Consumer` (an incoming call or a consumed message), or
- a root span of any kind: one without a parent, or naming itself as its parent.

A request belongs to its span's service (`service.name`), and its **operation** is its span name, such as `GET /orders/{id}`. Its latency is the span's duration, and it failed when its status is `Error`.

Services whose spans carry no kind (every span `Unspecified` or `Internal`) count their root spans only. A child span with a parent in another service would be an entry into the service too, but telling that takes a join over the trace, which these one-pass queries don't make. Spans without a service are listed as **unknown**, and spans whose service name is empty as **(empty)**; neither has a page of its own.

The [service map](/features/service-map) counts a service's requests differently, so its numbers can differ from these: it links each span to its parent and counts entry spans of any kind (a root, a span whose parent isn't stored or is in another service, or a server or consumer span called by a client or producer span of its own service). A server or consumer span whose parent is another span of its own service (an internal span, say) is a request here but not there; an internal or client span whose parent is in another service is one there but not here.

A request sent more than once (an export retried after a lost response) counts once, as its first stored copy, like the trace list and waterfall. A service's page filters by service (and operation) before it picks the copy, so if a request's copies differ in service or name, the page counts the copy that matches, where the **Services** list (`GET /api/traces/services`) counts the first. A caller whose [access policies](/operations/access-policies) filter rows has them applied first too: of a request's copies, the first they may read counts, where the trace list and waterfall show a span only when its first stored copy is one they may read (so a request counted here from a later copy can be missing from the traces its latency bar opens).

## Numbers

| Number | Meaning |
| --- | --- |
| Requests | Requests starting in the range |
| Rate | Requests per second over the range |
| Errors, error rate | Failed requests, and their share of the requests |
| p50, p95, p99 | Exact percentile durations, interpolated linearly between the closest ranks |

Each number shows its change since the **previous period**, the same length just before the range: `+12%` or `−3.4%` (red when for the worse: more errors, a higher error rate or longer latency; green when for the better), `×15` past eleven times as much, `new` when the previous period had none, `none now` when the range has none. Hover over it for the previous value. A service or operation with requests in the previous period only is listed last, with no rate or percentiles.

Without a range, the pages read the last hour (or `Query:MaxRange` when shorter) and show which; the previous period is read too, but isn't counted toward `Query:MaxRange`.

## Services and operations

The services list is sorted by requests, busiest first; click a column header to sort by errors, error rate or a percentile instead (the greatest first). Ties go to the busier previous period, then by name.

A service's page shows:

- its numbers against the previous period;
- **Request rate**, **Error rate** and **Latency** (p50, p95, p99) over the range, per step (the shortest of 1 second to 7 days giving at most 60 steps). A step without requests is a zero rate and a gap in the other two;
- the **latency histogram** (below);
- its **operations**, with the same numbers: **Busiest**, **Slowest** (by p95) or **Most errors** first, or sorted by any column. Click an operation to narrow the numbers, charts and histogram to it, and **Traces** for its traces, slowest first. **Slowest traces** at the top does the same for the service (or chosen operation).

At most 1000 services or operations are listed (or `Query:MaxRows`), and the page says when more were left out.

## Latency histogram

Requests per duration on a log scale, three buckets per decade (1, 2 and 5 of each unit) from 1 µs to 1000 s, plus one below 1 µs and one from 1000 s up; only the buckets from the fastest to the slowest with a request are shown. Bars show the share of the range's requests in each bucket, and a line on each the previous period's share, so a busier period doesn't dwarf the other.

Clicking a bar opens **Traces** over the same range, slowest first, filtered to the bucket:

```tql
@Service = 'checkout' and @Name = 'GET /orders/{id}' and @Duration >= 20 and @Duration < 50
```

A bucket includes its lower bound and excludes its upper one, as the filter does. The trace list shows traces with any matching span: one whose request is in the bucket, but also one where another span of the service (an internal or client span with the same name) is.

## API

All take `from` (default an hour before `to`, or `Query:MaxRange` when shorter) and `to` (default now), are read like `GET /api/traces` (a signed-in user or a read key), stop at `Query:Timeout` and refuse a range past `Query:MaxRange` (`range_too_large`). Durations are in nanoseconds; `rate` is per second; `errorRate` and percentiles are null without requests. A service name with a `/` is sent escaped (`%2F`).

- `GET /api/traces/services?from=&to=&sort=&limit=` → `{ from, to, previousFrom, services, truncated }`: each `{ name, current, previous }` with `{ requests, rate, errors, errorRate, p50Ns, p95Ns, p99Ns }`. `sort` is `requests` (default), `errors`, `errorRate`, `p50`, `p95` or `p99`; `limit` 1 to 1000 (default 1000).
- `GET /api/traces/services/{service}/operations?from=&to=&sort=&limit=&operation=` → `{ from, to, previousFrom, service, total, selected, operations, truncated }`: the same per operation, the service's own numbers (`total`) and, given an `operation`, that operation's (`selected`), whether or not it is among those listed (null when it has no requests in either period). A blank `operation` is every operation, here and below.
- `GET /api/traces/services/{service}/latency?from=&to=&operation=` → `{ from, to, previousFrom, service, operation, buckets }`: each `{ minNs, maxNs, current, previous }` (`maxNs` null for the last bucket).
- `GET /api/traces/services/{service}/series?from=&to=&operation=` → `{ from, to, stepSeconds, service, operation, points }`: each `{ start, stats }` for a step with requests (the rate over the part of the step in the range).

## How it's computed

Both stores read the requests of the range and of the previous period in one pass, counting each period with conditional aggregation; a service's operations and its own numbers come from the same pass. On ClickHouse, which orders spans by service, then start, a service's queries read only its spans, and the aggregations that keep one copy of each request and gather the rows spill to disk by 512 MiB at the latest ([`Storage:ClickHouse:ServicePerformanceSpillBytes`](/reference/configuration#storage); sooner on a server with less than 1 GiB free, from ClickHouse 25.1). So does the sort that ranks the rows: one per service for the services list, one per operation for a service's operations (few for most services, but one per request when span names carry URLs or ids). That sort spills at its limit whatever memory the server has free and is merged back from 1 MiB blocks, as the [trace list's](/features/traces#memory-on-clickhouse) is (TellTail sets `max_bytes_ratio_before_external_sort` to 0 and `prefer_external_sort_block_bytes` to 1 MiB, with the [service map's](/features/service-map#how-calls-are-found) fallback on a server that rejects them), and the ranking that follows it holds one row at a time rather than all of them. Spilling doesn't make the query's memory independent of the number of operations: merging an aggregation's spilled parts back holds part of each one. Before ClickHouse 26.9, an aggregation measures the whole query's memory (a sort before it included), not its own size, so once the query is over its limit, the aggregation by operation wrote a part for each block it received; on such a server TellTail has the rankings' aggregations spill in batches of 10,000 keys until the query has grown to twice its limit, as [trace search](/features/traces#memory-on-clickhouse) does (or to half the user's memory cap or a quarter of the server's memory limit, or of nine tenths of its container's memory, where that is less; with none where that leaves no room above the limit, as on a server whose limit is 2 GiB or less, one with 2 GiB of memory included, at the default limit), and after each block past that (so a few operations whose latencies fill gigabytes still spill). For example, ranking 250,000 operations whose names carry 2 KiB query strings (500 MiB of names) at 32 MiB on 4 cores peaked at about 405 MiB in 2.3 to 2.9 s on 25.8 (310 parts), as before the batches: merging the deduplication's spilled files alone takes it past twice so small a limit. With the batches throughout, it peaked at 280 to 305 MiB in 1.3 to 1.7 s (60 parts); on 26.11, at 225 to 300 MiB; without spilling, at about 1.5 GiB. Merging a spilled sort holds a block and a read buffer per file, and the limit, shared among the query's threads, makes more files on more cores: so TellTail runs the rankings on at most as many threads as give each one 64 MiB of the limit, and no fewer than 4 (8 at the default 512 MiB; [`Storage:ClickHouse:SpillThreads`](/reference/configuration#storage)), where the server would run them on more. On 16 cores (3 runs each), the ranking above peaked at 404 to 405 MiB on 25.8 with the cap (64 sort files) against 877 to 878 MiB without it (256), and at 226 to 233 MiB on 26.11 against 437 to 438 MiB (64 files against 128; on a 4-core CI runner, 231 against 304 MiB, 64 files against 85), in roughly the same time (0.6 to 1.5 times as long, on a machine busy with other work). The embedded store's span segments are sorted by trace, then start, so its queries read every span stored in the two periods and keep the service's.
