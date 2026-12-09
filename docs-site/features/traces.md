# Traces

TellTail stores OpenTelemetry spans next to log events. Send them with any OTLP exporter to `/v1/traces` or gRPC port 4317 (see [OTLP](/ingest/otlp)); log events that carry the same trace id are linked to the trace.

## Trace list

**Traces** lists traces that have at least one span starting in the time range and matching the filter, newest first or, sorted by duration, longest first. Each row shows the root span's name and service, the trace's start and duration, its span count and how many spans failed.

A span sent more than once (for example an export retried after a lost response) counts once, as its first stored copy: the list, its filter and the waterfall all use that copy. Within one request, a repeated span (same trace and span id) is stored once, as first sent.

On ClickHouse, the list sorts every span of the traces that have a matching span in the range (every span in the range without a filter) to keep each span's first copy, then summarizes each trace. That includes the spans of those traces outside the range, since a trace that straddles the range is summarized whole. Rather than hold those spans in memory, the sort and the summary's aggregation spill to disk by 512 MiB at the latest (the aggregation sooner on a server with less than 1 GiB free, from ClickHouse 25.1). The waterfall's sort of a trace's spans spills at the same limit. The sorts spill at that limit whatever memory the server has free, as the [service map's](/features/service-map#how-calls-are-found) does: TellTail sets `max_bytes_ratio_before_external_sort` to 0, with the same fallback on a server that rejects it.

A spilled sort is merged back from blocks of about 1 MiB (`prefer_external_sort_block_bytes`, at least 128 rows a block) rather than the default 16 MiB. The merge holds one block per spilled file, and a file is smaller than a block when the limit is shared among many threads. Spilling at 32 MiB on four threads, a search over 1.2 million spans peaked at 444 MiB with 16 MiB blocks and 287 MiB with 1 MiB blocks, against 361 MiB without spilling. Small blocks cost time: that search took 4.7 s, against 1.7 s with 16 MiB blocks and about 0.9 s without spilling. Part of that is the summary's aggregation: once the query is over its limit, it spills after each block it receives, so smaller blocks mean more files to merge (257 against 22 in that search). A server before ClickHouse 24.5 doesn't know the block size setting, and a settings profile may forbid it; TellTail then leaves it out (the same fallback, kept apart from the ratio's), and a spilled sort merges back in 16 MiB blocks.

Some memory still grows with the spans even when the sorts spill: the ids of the matching traces, one key per span to keep only its first copy, and one block per spilled file while they're merged. A search over millions of spans can therefore still need up to about 1 GiB: 888 MiB for 4 million spans at the default limit, measured with 16 MiB blocks (922 MiB with 4 MiB blocks; 1.4 GiB without spilling).

The list's query writes the filter twice: once to find the traces with a matching span, once to test each span's first copy. Near the 4096-character limit, a filter that reads attributes many times can come to a megabyte of SQL or more per copy (`a = b or a = b or ...`, `a % a % ... = b`), and analysing that SQL, not reading spans, is then most of the search on ClickHouse: written twice, `a % a % ... = b` chains took 12.8 s of server time and 1.8 GiB on ClickHouse 26.11, and more than the 30-second [query timeout](/reference/configuration) on 25.8. So a filter whose SQL comes to 512 KiB or more per copy (everyday filters are a few KiB) is *heavy*, and handled in three ways:

- **Written once.** The candidates are every trace with a span in the range, not only those with a matching span, and the filter tests each span's first copy. The search then sorts the spans of every trace in the range, with the same spilling as above.
- **One at a time.** Each TellTail node runs one heavy search at a time; the next waits its turn, within its own query timeout.
- **The old analyzer, for a filter of few paths.** A heavy filter that reads at most 16 different attribute paths asks ClickHouse for its old analyzer (`allow_experimental_analyzer = 0`), which on 25.8 analysed those filters three to seven times faster. Filters that read hundreds of paths (`a0 > a1 or a1 > a2 or ...`) don't ask: it analysed those slower. ClickHouse 26.9 refuses to turn the analyzer off, and so may a settings profile; TellTail then runs the search again without it and leaves it out for 5 minutes, as with the sort settings. From 26.10 the old analyzer is gone, and the setting is ignored.

Measured on the heaviest filters up to the limit, as server time (the query timeout also counts a search's wait for the heavy search before it on its node): on ClickHouse 25.8, 2.2–5.7 s for those that read a few paths (`a[*][?].b[*][?] = 1` 2.2 s, `a = b` 2.8 s, `a % a % ... = b` 5.3–5.7 s) and 4.8–16.3 s for those that read hundreds (`a0 > a1 or a1 > a2 or ...`, `a[*][?].b0[*][?] = 0 or ...`), against 9.4 s to over 30 s before; on 26.11, 1.3–5.7 s, against 2.9–12.8 s written twice on the same machine (a machine half as fast took up to 12.3 s). Their analysis took a measured peak of 0.2–0.94 GiB of memory, whatever the number of spans. A server that gives a query less refuses the search, and the list answers `400` with `code: range_too_large` rather than a server error.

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
