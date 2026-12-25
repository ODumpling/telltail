# Traces

TellTail stores OpenTelemetry spans next to log events. Send them with any OTLP exporter to `/v1/traces` or gRPC port 4317 (see [OTLP](/ingest/otlp)); log events that carry the same trace id are linked to the trace.

## Trace list

**Traces** lists traces that have at least one span starting in the time range and matching the filter, newest first or, sorted by duration, longest first. Each row shows the root span's name and service, the trace's start and duration, its span count and how many spans failed. The root is the span without a parent that starts first, or, in a trace without one, the span that starts first; of several that start at the same time, the one with the lowest span id, so the row is the same on every search and on both stores.

A span sent more than once (for example an export retried after a lost response) counts once, as its first stored copy: the list, its filter and the waterfall all use that copy (but for copies stored in the same microsecond and alike in what follows, below). Within one request, a repeated span (same trace and span id) is stored once, as first sent. Copies stored at the same instant count as the one with the earliest start, then the shortest duration, then by status, parent, name and service. Copies alike in all of those are summarized the same in the list; the waterfall shows the one first by kind, status message, environment, API key, error group, attributes, events, links, then resource, the same on both stores. Attributes are compared as stored (JSON text), with one difference between the stores: an integer past 64 bits, or a number past the range of a double, is kept as sent on the embedded store but rewritten as a double on ClickHouse (`100000000000000000000` as `1E+20`), so of copies differing only in such a value, the two stores may show different ones. The list doesn't sort copies by those columns (it would sort every span's attributes), so a filter on one of them can find a trace through such a copy that the waterfall doesn't show.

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

### Memory on ClickHouse

On ClickHouse, the list sorts every span of the traces that have a matching span in the range (every span in the range without a filter) to keep each span's first copy, then summarizes each trace. That includes the spans of those traces outside the range, since a trace that straddles the range is summarized whole. Rather than hold those spans in memory, the sort and the summary's aggregation spill to disk by 512 MiB at the latest ([`Storage:ClickHouse:TraceSpillBytes`](/reference/configuration#storage); the aggregation sooner on a server with less than 1 GiB free, from ClickHouse 25.1). The waterfall's sort of a trace's spans spills at the same limit. The sorts spill at that limit whatever memory the server has free, as the [service map's](/features/service-map#how-calls-are-found) does: TellTail sets `max_bytes_ratio_before_external_sort` to 0, with the same fallback on a server that rejects it. At `0`, TellTail sends no limit and the server's own settings decide.

How the first copies are kept depends on the server, whose settings TellTail reads when it starts:

- **From ClickHouse 26.8**, `LIMIT 1 BY` over the sorted spans streams (`optimize_limit_by_in_order`): it holds one span at a time, and TellTail uses it.
- **Before 26.8**, `LIMIT 1 BY` holds a key per span until the query ends, spilled or not: about 100 MiB for 1.2 million spans and 800 MiB for 10 million on 25.8. There TellTail keeps each span's first copy with a window over the sorted spans that compares each span with the one before it (`lagInFrame`), which holds nothing per span, and runs the steps after the window on one thread. The two give the same results. Where `LIMIT 1 BY` streams, it stays, since it's faster on everyday searches: over 100,000 spans, the window took 62 ms against 50 on 26.11 (68 against 63 on 25.8).
- **Before 26.9**, an aggregation measures the whole query's memory (a sort before it included), not its own size (26.8 added `use_aggregation_memory_tracker`, off; 26.9 turned it on). Once the query is over its limit, the summary's aggregation, fed by the spilled sort's merge, wrote a file for each block it received (hundreds), and merging them back held part of each. On such a server TellTail has the aggregations spill in batches of 10,000 keys (`group_by_two_level_threshold`), as it does for the [service map](/features/service-map#how-calls-are-found) and the [service performance](/features/service-performance#how-it-s-computed) rankings, until the query has grown to twice its limit (`group_by_two_level_threshold_bytes`), or to half the user's memory cap (`max_memory_usage` or `max_memory_usage_for_user`) or a quarter of the server's memory limit (`max_server_memory_usage`, shared with every query) where that is less, since an aggregation's memory grows in steps of up to as much again as it holds; past that, after each block as before. Where that leaves no room above the limit (a cap up to twice the limit, or a server limit up to four times), it sends no batches, and the server's defaults decide, as before them: at twice the limit, aggregating 7,000 keys of 32 KiB at 96 MiB under a 180 MiB cap failed at the cap on 25.8 where the defaults peaked at 157 MiB, and on a server with 1 GiB, 4,500 keys of 128 KiB at 512 MiB failed where the defaults peaked at 546 to 564 MiB. So an aggregation of fewer, wider keys still spills before the query reaches its cap: a few thousand traces with long root names, or a few operations' latencies over millions of requests. From 26.9 TellTail leaves both to the server, and it sends neither at a limit of `0`. A settings profile that refuses either setting, or the window's one-thread setting, gets the query again without it (the batch settings go together), with the sort settings' fallback.

Measured on 4 cores: over 10 million spans (a million traces of ten) at the default 512 MiB on 25.8, the search peaked at 720 to 830 MiB in 3 to 3.8 s, against 1.8 GiB in 20 s before (830 MiB in 12.5 s with the window alone, 2.9 GiB without a limit); on 26.11, at 716 MiB. Over 1.2 million spans (120,000 traces of ten) spilling at 32 MiB on 25.8, at 185 to 190 MiB in 2 to 2.5 s, against 295 MiB in 2.4 to 2.8 s before (about 355 MiB without spilling): merging the spilled sort's files alone takes the query past twice so small a limit, so there the batches end (kept throughout, 121 MiB in 0.48 s). On 26.11, at about 170 MiB either way (260 without).

A spilled sort is merged back from blocks of about 1 MiB ([`Storage:ClickHouse:SpilledSortBlockBytes`](/reference/configuration#storage), `prefer_external_sort_block_bytes`, at least 128 rows a block) rather than the default 16 MiB. The merge holds one block per spilled file, and a file is smaller than a block when the limit is shared among many threads: in 16 MiB blocks, the search above peaked at 384 to 391 MiB on 25.8 and 275 to 280 MiB on 26.11. The small blocks cost no time of their own: what made such a search slow before (4.7 s against 1.7 s with 16 MiB blocks, on 25.8) was the summary's aggregation writing a file per block, which the batches above end while they last. A server before ClickHouse 24.5 doesn't know the block size setting, and a settings profile may forbid it; TellTail then leaves it out (the same fallback, kept apart from the ratio's), and a spilled sort merges back in 16 MiB blocks.

What still grows with a search even when it spills:

- **The candidate trace ids**, which the search holds as a set to read their spans: one per trace with a matching span in the range (each trace in the range without a filter), a few tens of MiB for 120,000 traces.
- **The merge of a spilled sort**, which holds a block and a read buffer for each spilled file, about 2 MiB a file. The limit is shared among the query's threads, each spilling its own files, so more threads write more, smaller files. That part is bounded by a thread cap: TellTail runs the search and the waterfall on at most as many threads as give each one 64 MiB of the limit, and no fewer than 4 (8 at the default 512 MiB; [`Storage:ClickHouse:SpillThreads`](/reference/configuration#storage)), where the server would run them on more, so past that the files no longer grow with the server's cores. Spilling at 32 MiB on 16 cores (3 runs each), the 1.2-million-span search above peaked at 204 to 209 MiB on 25.8 with the cap (27 sort files) against 256 to 258 MiB without it (63), and the search of 6,000 traces with 32 KiB root names at 232 MiB (36 files) against 533 to 537 MiB (132). On 26.11, 156 to 168 MiB against 189 to 197 MiB, and the long names 159 MiB either way (one sort stream). Fewer threads can make a large search slower, whether it spills or not: spilling, the searches above took 0.7 to 2.3 times as long run for run, on a machine busy with other work, so the times are rough. Raise `SpillThreads` to trade memory for speed.
- **The waterfall's first copies, before 26.8:** it keeps `LIMIT 1 BY` on every server, which there holds a key per span of the trace until the query ends (about 100 bytes a span). A trace's spans are few, and the window took a 10-span trace twice as long on 25.8 (8 ms against 4).

So a search over millions of spans can still need hundreds of MiB: lower `TraceSpillBytes` on a server with less memory to give a query, or narrow the range.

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
