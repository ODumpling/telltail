# Traces

TellTail stores OpenTelemetry spans next to log events. Send them with any OTLP exporter to `/v1/traces` or gRPC port 4317 (see [OTLP](/ingest/otlp)); log events that carry the same trace id are linked to the trace.

## Trace list

**Traces** lists traces that have at least one span starting in the time range and matching the filter, newest first or, sorted by duration, longest first. Each row shows the root span's name and service, the trace's start and duration, its span count and how many spans failed. The root is the span without a parent that starts first, or, in a trace without one, the span that starts first; of several that start at the same time, the one with the lowest span id, so the row is the same on every search and on both stores.

A span sent more than once (for example an export retried after a lost response) counts once, as its first stored copy: the list, its filter and the waterfall all use that copy (but for copies stored in the same microsecond and alike in what follows, below). Within one request, a repeated span (same trace and span id) is stored once, as first sent. Copies stored at the same instant count as the one with the earliest start, then the shortest duration, then by status, parent, name and service. Copies alike in all of those are summarized the same in the list; the waterfall shows the one first by kind, status message, environment, API key, error group, attributes, events, links, then resource, the same on both stores. Attributes are compared as stored (JSON text), with one difference between the stores: an integer past 64 bits, or a number past the range of a double, is kept as sent on the embedded store but rewritten as a double on ClickHouse (`100000000000000000000` as `1E+20`), so of copies differing only in such a value, the two stores may show different ones. The list doesn't sort copies by those columns (it would sort every span's attributes), so a filter on one of them can find a trace through such a copy that the waterfall doesn't show.

On ClickHouse, the list sorts every span of the traces that have a matching span in the range (every span in the range without a filter) to keep each span's first copy, then summarizes each trace. That includes the spans of those traces outside the range, since a trace that straddles the range is summarized whole. Rather than hold those spans in memory, the sort and the summary's aggregation spill to disk by 512 MiB at the latest (the aggregation sooner on a server with less than 1 GiB free, from ClickHouse 25.1). The waterfall's sort of a trace's spans spills at the same limit. The sorts spill at that limit whatever memory the server has free, as the [service map's](/features/service-map#how-calls-are-found) does: TellTail sets `max_bytes_ratio_before_external_sort` to 0, with the same fallback on a server that rejects it.

A spilled sort is merged back from blocks of about 1 MiB (`prefer_external_sort_block_bytes`, at least 128 rows a block) rather than the default 16 MiB. The merge holds one block per spilled file, and a file is smaller than a block when the limit is shared among many threads. Spilling at 32 MiB on four threads, a search over 1.2 million spans peaked at 444 MiB with 16 MiB blocks and 287 MiB with 1 MiB blocks, against 361 MiB without spilling. Small blocks cost time: that search took 4.7 s, against 1.7 s with 16 MiB blocks and about 0.9 s without spilling. Part of that is the summary's aggregation: once the query is over its limit, it spills after each block it receives, so smaller blocks mean more files to merge (257 against 22 in that search). A server before ClickHouse 24.5 doesn't know the block size setting, and a settings profile may forbid it; TellTail then leaves it out (the same fallback, kept apart from the ratio's), and a spilled sort merges back in 16 MiB blocks.

Some memory still grows with the spans even when the sorts spill: the ids of the matching traces, one key per span to keep only its first copy, and one block per spilled file while they're merged. A search over millions of spans can therefore still need up to about 1 GiB: 888 MiB for 4 million spans at the default limit, measured with 16 MiB blocks (922 MiB with 4 MiB blocks; 1.4 GiB without spilling).

The list's query writes the filter twice: once to find the traces with a matching span, once to test each span's first copy. Near the 4096-character limit, a filter that reads attributes many times can come to a megabyte of SQL or more per copy (`a = b or a = b or ...`, `a % a % ... = b`). Analysing that SQL, not reading spans, is then most of the search on ClickHouse: written twice, `a % a % ... = b` chains took up to 14.2 s of server time and 1.8 GiB on ClickHouse 26.11, and more than the 30-second [query timeout](/reference/configuration) on 25.8. So some filters are *heavy*: those whose SQL comes to 512 KiB or more per copy (everyday filters come to a few KiB), and those of 256 KiB or more that read their attribute paths 8 times each or more on average (such as `a = 1 or a = 2 or ...`, which reads one path hundreds of times). A heavy filter is handled in three ways:

- **Written once.** The candidates are every trace with a span in the range, not only those with a matching span, and the filter tests each span's first copy. Over a range with many traces, a heavy filter that finds few of them therefore sorts and summarizes them all, as a search without a filter does, and tests the filter on the first copy of each of their spans, much as a light filter's first query tests it on each span in the range. The testing is what costs: over 20,002 spans in the range, `a = b or a = b or ...` up to the limit took 12.4 s on ClickHouse 25.8 (9.8 s of it testing the spans) and 12.3 s on 26.9, against 1.8–5.6 s over two spans, and 34 ms for the same range without a filter. Over a wide range, narrow it.
- **One at a time.** Each TellTail node runs one heavy search at a time. The next waits its turn, and its query timeout counts the wait. A heavy search that is cancelled or times out gives up its turn at once, though ClickHouse may still be stopping its query (the kill is asynchronous), so the next heavy search can overlap its end.
- **The old analyzer, for a filter that reads a few paths over and over.** A heavy filter that reads at most 5 different paths, 8 times each or more, asks ClickHouse for its old analyzer (`allow_experimental_analyzer = 0`). On 25.8, with the filter written once, the old analyzer was 3.7 times as fast as the new one on `a = b`, 7.5 times on `a[*][?].b[*][?] = 1` and over 4.4 times on `a % a % ... = b`. Others don't ask: the old analyzer was slower on filters that read most paths once or twice (`a0 > a1 or a1 > a2 or ...`), and far slower on ones that repeat many different expressions (a modulo chain over 17 paths ran past 100 s on it, against 22.6 s on the new one). TellTail doesn't check the server's version. It asks, and a server that refuses gets the search again without the setting; later searches then leave it out for 5 minutes, as with the sort settings. ClickHouse 26.9 refuses it (`SETTING_CONSTRAINT_VIOLATION`), and so may a settings profile. From 26.10 the setting is taken and ignored. Behind a load balancer over servers of mixed versions (during an upgrade to 26.9, say), one refusal leaves the setting out on all of them for those 5 minutes.

Measured as server time on the heaviest filters up to the limit, on CI runners whose speed varies about two-fold (the query timeout also counts a search's wait for the heavy search before it on its node):

- **ClickHouse 25.8:** 1.6–4.4 s for those that read their paths over and over (`a[*][?].b[*][?] = 1` 1.6 s, `a = b` 1.8–2.0 s, `a % a % ... = b` 4.2–4.4 s; up to 6.2 s on a slower runner). For those that read hundreds of paths, 3.9–14.1 s (`a0 > a1 or a1 > a2 or ...` 3.9–4.1 s, `a0[?] = b0 or ...` 8.1 s, `a[*][?].b0[*][?] = 0 or ...` 14.1 s; up to 18.5 s on a slower runner). Before, these took 9.4 s to over 30 s.
- **26.9:** 1.7–9.9 s.
- **26.11:** 1.6–10.1 s. In an experiment on one runner, the heavy shapes took 1.3–5.7 s written once, against 2.9–14.2 s written twice.

Their analysis took a measured peak of 0.19–1.1 GiB of memory on the test data, and 2.5–2.8 GiB for a modulo chain over 17 paths (26.9, 25.8). A server that gives a query less refuses the search, and the list answers `400` with `code: range_too_large` rather than a server error: shorten the filter or narrow the range.

The filter is TQL over **spans**: the shared built-ins (`@Timestamp` is the span's start, `@TraceId`, `@SpanId`, `@Service`, `@Environment`, `@Resource.<key>`), span attributes, and four span built-ins:

| Built-in | Meaning |
| --- | --- |
| `@Name` | Span name |
| `@Kind` | `Unspecified`, `Internal`, `Server`, `Client`, `Producer` or `Consumer` |
| `@Status` | `Unset`, `Ok` or `Error` |
| `@Duration` | Duration in milliseconds |

```tql
@Status = 'Error' and @Service = 'checkout'
@Kind = 'Server' and @Duration > 500
`http.route` = '/pay' and @Resource.service.version = '1.4.2'
'checkout'
```

Bare text searches span names (`@Name ci_contains`). Event-only built-ins such as `@Level` and `@Message` are errors here. See the [query reference](/query/reference) for operators.

## Waterfall

Click a trace to open its waterfall (`/traces/<trace id>`): every span on a shared timeline, nested under its parent and colored by service, with the trace's error count. Selecting a span shows its service, start, duration, span and parent ids, status message, attributes, span events and links, plus the **logs** of that span (events with its span id), which link to the Events page.

A trace with more than 10000 spans shows the earliest 10000.

## Service performance

**Services** shows request rate, errors and latency per service and operation, compared with the previous period, with a latency histogram whose bars open the matching traces. See [Service performance](/features/service-performance).

## Service map

**Service map** draws the services in a time range and the calls between them, with request rate, error rate and latency per service and call. See [Service map](/features/service-map).

## How spans are stored

| OTLP | Stored as |
| --- | --- |
| Trace id, span id, parent span id | Lowercase hex. A trace id must be 16 bytes and a span id 8, not all zero; an empty or all-zero parent means a root span |
| Start and end time | Start and duration (0 when end precedes start; a missing start falls back to the time received). A start after 2149-06-06 is rejected |
| Kind, status code | Canonical names above, plus the status message |
| Attributes, events, links | Kept with their attributes as JSON |
| Resource attributes | `@Resource.<key>`, with `service.name` → `@Service` and `deployment.environment.name` (or `deployment.environment`) → `@Environment` |
| Scope name and version | Attributes `otel.scope.name`, `otel.scope.version` |

An API key's applied properties are added to span attributes too; its minimum level doesn't apply to spans. Spans have their own [retention](/operations/retention) setting.

## API

- `GET /api/traces?filter=&from=&to=&sort=start|duration&limit=` → `{ traces, truncated }`
- `GET /api/traces/{traceId}` → `{ traceId, spans, truncated }` (400 unless 32 hex digits, 404 if unknown)
- `GET /api/traces/services` and `/api/traces/services/{service}/operations|latency|series` (see [Service performance](/features/service-performance#api))
- `GET /api/traces/service-map?from=&to=` → `{ from, to, nodes, edges, truncated }` (see [Service map](/features/service-map))
