# Service map

**Service map** (in the sidebar, or from the Traces page, for its time range) draws the services that sent [spans](/features/traces) in a time range and the calls between them, from the spans' parent and child links. No setup: it works on the spans you already send, on both storage backends. A user whose [access policies](/operations/access-policies) filter rows sees a map of the spans they may read only, as if the rest weren't stored: a span whose parent they can't read is an entry into its service from no one, and calls are found among the spans they may read by the [rules below](#how-calls-are-found), so a call whose answer they can't read may be drawn to the target its client span names, as one to something that sends no spans.

## How calls are found

- **Between services**: a span whose parent is in another service is a call from the parent's service to the span's. Its requests, errors and latency are the child span's: on a usual client span → server span pair, the server's view of the call.
- **Within a service**: a `Server` or `Consumer` span whose parent is a `Client` or `Producer` span of the same service is a call from the service to itself, drawn as a loop on its node. So a producer whose consumer is in the same service shows as a loop too, and the messaging system between them isn't drawn.
- **To something that sends no spans** (a database, a queue, a third-party API, a service without tracing): a `Client` or `Producer` span is a call to the first of these attributes it has, as text, unless one of its children shows who answered:

| Attribute | Node |
| --- | --- |
| `peer.service` | A service of that name (the same node as the service, if it sends spans too) |
| `db.system.name`, then `db.system` | A database, e.g. `postgresql` |
| `messaging.system` | A messaging system, e.g. `kafka` |
| `server.address`, then `net.peer.name` | An external host |

  Those calls are measured by the client span. A child in another service, a `Server` or `Consumer` child, or a `Client` or `Producer` child that names a target itself (one of the attributes above) hides the call: the service that answered it is counted by the rules above, and of nested client or producer spans (an HTTP client span inside an SDK's client span, say) the innermost that names a target counts. One that names only an address (`server.address` or `net.peer.name`) inside a client or producer span naming `peer.service` is a call to that service, measured by the inner span, when it is in that span's service or has none (a span of another service makes its own call). One without a service is a call from the service of the span around it. `Internal` or unspecified children in the client's own service or without a service, such as connection or DNS lookup spans, don't hide the call, and nor do client or producer children in its own service that name no target. A client span with none of the attributes isn't shown.

  A few shapes still count one call twice, once by the outer client span and once by what is inside it:

  - a client span inside an internal span (a retry, say) inside another client span;
  - a server span of another service inside an internal span inside a client span;
  - a server or consumer span inside a client or producer span that names no target, inside one that names one.

  A client or producer span without a service takes the service of the span around it only as a call to something that sends no spans. Under a span of `s1`, a server span of `s2` inside a client span without a service is a call from **unknown** to `s2`; and a span of `s1` inside a client span without a service (one that answers no call) hides that span's call and is a call from **unknown** to `s1`.

A **node's** numbers are the requests it handled: for a service, its entry spans (spans with no parent, a parent that isn't stored, a parent in another service, or a client or producer parent calling the service itself); for something that sends no spans, the calls to it. A service that only called others in the range shows without numbers. These aren't the requests on **Services** ([service performance](/features/service-performance#what-counts-as-a-request)), which counts every `Server` or `Consumer` span and every root without looking at parents: an internal or client span whose parent is in another service counts here only, and a server or consumer span whose parent is another span of its own service (not a client or producer span) counts there only. Spans without a service are one node, **unknown**; a span without a service under a span of a service is a call into it only when it is a `Server` or `Consumer` span.

Requests and errors are counts in the range (an error is a span with status `Error`); the rate is requests per second over the range. Latency is the 50th, 95th and 99th percentile duration, interpolated between the closest values.

Calls that start just before the range are still attributed to their caller, and a call at the end of the range is still matched with a child that starts just after it: parents and children are looked up 5 minutes either side of the range. A span sent more than once counts once, as its first stored copy among the copies starting in that lookup window (for a user whose access policies filter rows, its first copy they may read). A span that names itself as its parent counts as one without a parent.

On ClickHouse, the map is read in one pass over the lookup window's spans, without a join. Rather than hold every span of a large window in memory, its aggregations and the sort under its window spill to disk by 512 MiB at the latest ([`Storage:ClickHouse:ServiceMapSpillBytes`](/reference/configuration#storage); an aggregation sooner on a server with less than 1 GiB free, from ClickHouse 25.1). The sort spills at that limit whatever memory the server has free, and the limit is shared among the query's threads: at the default 512 MiB the map runs on at most 8 (see below), so where TellTail caps it, each thread's part of the sort spills past 64 MiB, however many cores the server has. To do so, TellTail sets `max_bytes_ratio_before_external_sort` to 0 for the map, so the sort doesn't also wait for the query to use a share of the memory free when it starts. A server before ClickHouse 24.12 doesn't know that setting, and a settings profile may forbid changing it; such a server rejects the map's query, which TellTail then runs again without the setting. Before 24.12 the sort still spills at its limit; otherwise it spills only once the query also uses that share of the memory free when it starts (half, from ClickHouse 25.1). The [trace list and waterfall](/features/traces#memory-on-clickhouse) and the [service performance](/features/service-performance#how-it-s-computed) lists send the same setting for their sorts. The map and they also merge a spilled sort back from 1 MiB blocks (`prefer_external_sort_block_bytes`, 16 MiB by default), which a server before ClickHouse 24.5 doesn't know, and which a settings profile may forbid. TellTail tracks the two settings apart: a rejection of one, by any of these queries, leaves that one out of all of them and keeps the other. So a server from 24.5 to 24.11 (24.8 LTS among them), which knows the block size but not the ratio, still gets the small blocks. After a rejection, TellTail leaves that setting out for 5 minutes, then one query tries it again while the others still leave it out, so a server that keeps rejecting it counts one failed query every 5 minutes (per TellTail node and setting) in its error counters and query log. Until the first rejection, though, every query sends the settings: on such a server, the queries that start before that rejection comes back (a burst when TellTail starts) each fail once (or twice, once per setting) and run again. A settings profile that constrains `max_bytes_before_external_sort` or `max_bytes_before_external_group_by` themselves rejects these queries outright; TellTail has no fallback for that. Behind a load balancer over servers of mixed versions, one rejection leaves the settings out on every server for those 5 minutes.

The merge of a spilled sort holds one block per spilled file, and a file is smaller than a block when the limit is shared among many threads. Over 1.2 million spans spilling at 32 MiB on 4 cores, the map peaked at about 665 MiB on 25.8 and 445 to 570 MiB on 26.11 in 1 MiB blocks, against 1,140 to 1,160 and 1,225 MiB in 16 MiB blocks (1.6 GiB and 740 to 850 MiB without spilling). Before ClickHouse 26.9 an aggregation measures the whole query's memory (a sort before it included), not its own size, so on such a server the map's aggregations spill in batches of 10,000 keys until the query has grown to twice its limit, as [trace search's](/features/traces#memory-on-clickhouse) do (at the default 512 MiB, until 1 GiB, or half the user's memory cap or a quarter of the server's memory limit, or of nine tenths of its container's memory, where that is less; not at all where that leaves no room above the limit, as on a server whose limit is 2 GiB or less (one with 2 GiB of memory included), or at a limit of `0`). Past that they spill after each block they receive. Merging this map's spilled sort alone takes it past twice 32 MiB, so there it wrote about 1,000 aggregation files in 6 s, as without the batches; with them throughout, 76 to 79 files, 350 MiB and 2 s.

The limit is shared among the query's threads, each spilling its own files, so without a cap more cores write more, smaller files, and merging them back peaks higher. TellTail runs the map on at most as many threads as give each one 64 MiB of its limit, and no fewer than 4 (8 at the default 512 MiB; [`Storage:ClickHouse:SpillThreads`](/reference/configuration#storage)), where the server would run it on more. Over the same 1.2 million spans at 32 MiB on 16 cores (3 runs each), the map peaked at 663 to 667 MiB on 25.8 with the cap (100 sort files) against 1,174 to 1,227 MiB without it (400), and at 391 to 605 MiB on 26.11 against 756 to 824 MiB (52 files against 135 to 177). With fewer threads it took longer: 1.2 to 2.1 times as long on 25.8 and about 1.5 times on 26.11 (on a machine busy with other work, so the times are rough). Raise `SpillThreads` to trade memory for speed.

## The map

Services are laid out left to right by call depth: callers to the left of what they call. Hover a node or edge to highlight it; click it to see its requests, rate, errors and latency, with links to the matching traces in the same time range:

- a service: traces with a span in it, or a client span naming it in `peer.service` (`` @Service = 'checkout' or `peer.service` = 'checkout' ``);
- a call between services: traces with a span of the called service, or a client span of the caller (or without a service) naming it in `peer.service` (trace search matches one span at a time, so it can't ask for a caller span and a callee span together);
- a call to something that sends no spans: traces with the caller's client or producer spans naming it, or such spans without a service, which the map counts as the caller's (`` (@Service = 'checkout' or not has(@Service)) and @Kind in ['Client', 'Producer'] and (`db.system.name` = 'postgresql' or `db.system` = 'postgresql') ``);
- with **View failed traces**, only traces where one of those spans failed (`... and @Status = 'Error'`).

Where a link takes spans without a service (`not has(@Service)`), it finds them in any trace in the range, not only under the caller: the search can't check a span's parent.

From the keyboard, Tab to the map and move between nodes with the arrow keys (Home and End for the first and last); Enter opens a node's details, which list its calls to open in turn (focus moves to the call's details), and Escape or **Close details** closes them, returning focus to the map. Each node's name, read out, includes its requests, error rate and p95 latency. Large maps scroll; there's no zoom yet.

The map shows the 1000 busiest nodes, plus the other ends of the kept edges, and the 1000 busiest edges (or `Query:MaxRows`, if lower), and says when it left others out. An end added that way that isn't among the busiest nodes shows **Not among the busiest**, without numbers (unless it is the next busiest, whose numbers the server has). Until you pick a range (also when opened from the Traces page set to **All time**), the page maps the last hour (or `Query:MaxRange`, when that's shorter) and shows the times it covered. Like other queries it stops at `Query:Timeout` and can't cover more than `Query:MaxRange`; if it times out, pick a shorter range.

## API

`GET /api/traces/service-map?from=&to=` (a signed-in user or a read API key). `to` defaults to now and `from` to an hour before `to` (or `Query:MaxRange` before it, when that's shorter); `from` must be before `to`.

```json
{
  "from": "2026-12-03T12:00:00+00:00",
  "to": "2026-12-03T13:00:00+00:00",
  "nodes": [
    { "name": "checkout", "kind": "service", "stats": { "requests": 1200, "errors": 3, "p50Ns": 41000000, "p95Ns": 180000000, "p99Ns": 420000000 }, "truncated": false },
    { "name": "postgresql", "kind": "database", "stats": { "requests": 3400, "errors": 0, "p50Ns": 900000, "p95Ns": 5200000, "p99Ns": 11000000 }, "truncated": false }
  ],
  "edges": [
    { "source": "checkout", "target": "postgresql", "targetKind": "database", "stats": { "requests": 3400, "errors": 0, "p50Ns": 900000, "p95Ns": 5200000, "p99Ns": 11000000 } }
  ],
  "truncated": false
}
```

`kind` and `targetKind` are `service`, `database`, `messaging` or `external`; `source` is always a service. A `name`, `source` or `target` of `null` is the service of spans without one. A node added only as the other end of a kept edge has `stats: null` (unless it is the next busiest node past the limit, which keeps its `stats`): with `truncated: true` when the map has more nodes than the limit and it isn't among the busiest (any calls it has are left out), otherwise because it has no calls of its own in the range (it only calls others). Nodes and edges are busiest first; durations are in nanoseconds.
