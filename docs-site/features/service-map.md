# Service map

**Service map** (in the sidebar, or from the Traces page) draws the services that sent [spans](/features/traces) in a time range and the calls between them, from the spans' parent and child links. No setup: it works on the spans you already send, on both storage backends.

## How calls are found

- **Between services**: a span whose parent is in another service is a call from the parent's service to the span's. Its requests, errors and latency are the child span's: on a usual client span → server span pair, the server's view of the call.
- **To something that sends no spans** (a database, a queue, a third-party API, a service without tracing): a `Client` or `Producer` span with no child span stored is a call to the first of these attributes it has, as text:

| Attribute | Node |
| --- | --- |
| `peer.service` | A service of that name (the same node as the service, if it sends spans too) |
| `db.system.name`, then `db.system` | A database, e.g. `postgresql` |
| `messaging.system` | A messaging system, e.g. `kafka` |
| `server.address`, then `net.peer.name` | An external host |

  Those calls are measured by the client span. A client span with a child stored is answered by a service that sends spans, which the first rule already counts; one with none of the attributes isn't shown.

A **node's** numbers are the requests it handled: for a service, its entry spans (spans with no parent, a parent that isn't stored, or a parent in another service); for something that sends no spans, the calls to it. A service that only called others in the range shows without numbers. Spans without a service are one node, **unknown**.

Requests and errors are counts in the range (an error is a span with status `Error`); the rate is requests per second over the range. Latency is the 50th, 95th and 99th percentile duration, interpolated between the closest values.

Calls that start just before the range are still attributed to their caller, and a call at the end of the range is still matched with a child that starts just after it: parents and children are looked up 5 minutes either side of the range. A span sent more than once counts once, as its first stored copy.

## The map

Services are laid out left to right by call depth: callers to the left of what they call. Hover a node or edge to highlight it; click it to see its requests, rate, errors and latency, with links to the matching traces in the same time range:

- a service: traces with a span in it, or a client span naming it in `peer.service` (`` @Service = 'checkout' or `peer.service` = 'checkout' ``);
- a call between services: traces with a span of the called service, or a client span of the caller naming it in `peer.service` (trace search matches one span at a time, so it can't ask for a caller span and a callee span together);
- a call to something that sends no spans: traces with the caller's client or producer spans naming it (`` @Service = 'checkout' and @Kind in ['Client', 'Producer'] and (`db.system.name` = 'postgresql' or `db.system` = 'postgresql') ``);
- with **View failed traces**, only traces where one of those spans failed (`... and @Status = 'Error'`).

The map shows the 1000 busiest nodes and the 1000 busiest edges (or `Query:MaxRows`, if lower) and says when it left others out. Like other queries it stops at `Query:Timeout` and can't cover more than `Query:MaxRange`; if it times out, pick a shorter range.

## API

`GET /api/traces/service-map?from=&to=` (a signed-in user or a read API key). `to` defaults to now and `from` to an hour before `to`; `from` must be before `to`.

```json
{
  "from": "2026-12-03T12:00:00+00:00",
  "to": "2026-12-03T13:00:00+00:00",
  "nodes": [
    { "name": "checkout", "kind": "service", "stats": { "requests": 1200, "errors": 3, "p50Ns": 41000000, "p95Ns": 180000000, "p99Ns": 420000000 } },
    { "name": "postgresql", "kind": "database", "stats": { "requests": 3400, "errors": 0, "p50Ns": 900000, "p95Ns": 5200000, "p99Ns": 11000000 } }
  ],
  "edges": [
    { "source": "checkout", "target": "postgresql", "targetKind": "database", "stats": { "requests": 3400, "errors": 0, "p50Ns": 900000, "p95Ns": 5200000, "p99Ns": 11000000 } }
  ],
  "truncated": false
}
```

`kind` and `targetKind` are `service`, `database`, `messaging` or `external`; `source` is always a service. A `name`, `source` or `target` of `null` is the service of spans without one. A node without calls of its own in the range has `stats: null`. Nodes and edges are busiest first; durations are in nanoseconds.
