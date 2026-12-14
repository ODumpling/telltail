# Ingest filters

Ingest filters drop noisy events as they arrive, before they are stored, using the same [query language](/query/reference) as the Events page. Use them for health checks, chatty debug output from one service, or to keep only what a key's sender should be sending.

Admins edit them under **Settings › Ingest filters**: the global filters, or one API key's own filters (pick the key in **Filters for**).

## Filters

A filter is a TQL filter and a mode:

- `drop`: events that match are dropped.
- `keep`: only events that match are kept. With several keep filters, an event that matches any of them is kept.

There are two lists, checked in turn:

1. **Global** filters apply to every event, from every format: CLEF and JSON over HTTP, OTLP over HTTP and gRPC, GELF over HTTP, and the [syslog](/ingest/syslog) and [GELF](/ingest/gelf) listeners.
2. **API key** filters apply, after the global ones, to the events sent with that key.

In each list an event is dropped when a `drop` filter matches it, or when the list has `keep` filters and none of them matches it. An event is stored only if both lists keep it. So a global `keep` filter limits every sender, and a key's `keep` filter limits only that key's events further. Drop filters are usually all you need.

Spans are never filtered, only log events.

## When filters run

1. The key's or listener's **minimum level** drops events below it.
2. The key's or listener's **applied properties** are added, so filters can test them.
3. [**Parsing pipelines**](/ingest/pipelines), global then key, so filters can test the fields they extract.
4. **Ingest filters**, global then key.
5. [**Redaction**](/ingest/redaction) masks or drops properties of the events left.

Filters see the event as parsed, before redaction. A dropped event is never stored, redacted, shown in live tail, [forwarded](/operations/forwarding) or counted by alerts. Filtered events still count as accepted: the request gets its usual success response (CLEF's `Ingested` count includes them), so senders don't retry them.

## Examples

```
RequestPath in ['/health', '/ready', '/metrics']
```
(drop) Health and readiness probes.

```
@Level = 'Debug' and @Service = 'checkout'
```
(drop) One service's debug output.

```
@Message like '%heartbeat%'
```
(drop) Heartbeat messages.

```
@Level in ['Warning', 'Error', 'Fatal'] or Audit = true
```
(keep, on a key) Only warnings and errors, and audit events, from that key's sender.

A filter matches exactly the events the same text matches on the Events page (it is tested in memory, like [live tail](/features/live-tail-signals)): a missing property doesn't equal anything, `like` is case-sensitive, and `ci_contains`, `search`, `lower()` and `upper()` change case as the event store does. `now()` is the time the event arrives. A filter must be a condition, not a `select` query.

Filters cost time on every event: prefer `=`, `in`, `like` and `starts_with()` to `matches` on busy servers.

## Changes

Changes apply to new events within about 10 seconds on every node (at once on the node that saved them, and at once for key filters); stored events are not changed.

Filters never fail ingest, and an error never drops an event:

- If a stored filter stops being valid (after an upgrade that changes the query language, say), the server logs a warning once, naming the list and the filter's position (not its text). A broken `drop` filter is skipped: it drops nothing. A broken `keep` filter makes its whole list keep every event (its `drop` filters still apply) until it is fixed, rather than keeping only what the other `keep` filters match.
- A filter that fails while testing an event doesn't drop it: a `drop` filter counts as not matching, a `keep` filter as matching.
- On ClickHouse, `ci_contains`, `search`, `lower()` and `upper()` use the server's case mapping, which is read once when first needed. The first ingest that needs it waits at most 2 seconds for it (once per server process, never again); until it arrives (or if it can't be read), those filters use the embedded store's mapping, which differs only for a few rare characters.

## Limits

At most 50 global filters and 20 per key, each up to 2000 characters.

## Metrics

Meter `TellTail.Ingest`:

| Metric | Meaning |
| --- | --- |
| `telltail.ingest.events.filtered` | Events dropped by ingest filters, by `scope` (`global` or `key`: the list that dropped them) and `mode` (`drop`: a drop filter matched; `keep`: none of the list's keep filters matched) |

The syslog and GELF listeners also count dropped messages in their `messages.dropped` metric with reason `filtered`.

## API

```http
GET /api/ingest-filters
PUT /api/ingest-filters                { "filters": [ { "filter": "RequestPath = '/health'", "mode": "drop" } ] }
PUT /api/apikeys/{id}/ingest-filters   { "filters": [ { "filter": "@Level >= 'Warning'", "mode": "keep" } ] }
```

All three are Admin only and audited (the audit log records how many filters of each mode, not their text). An invalid filter gets `400` with the error under `errors["filters[i]"]`. `GET /api/apikeys` returns each key's `ingestFilters`.
