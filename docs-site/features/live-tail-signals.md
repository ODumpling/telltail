# Live tail and signals

## Live tail

On the Events page, **Live** streams events as they are stored, newest at the top, filtered by the current query and selected signals.

- Only events committed after you start watching arrive; a new filter starts a new stream.
- Live is off for an invalid filter, a `select` query, or a time range with a fixed end.
- **Pause** holds new arrivals (with a count of those waiting); **Resume** shows them. Rows you are looking at stay put while new ones arrive.
- The page keeps the newest 1000 rows.

A viewer that falls behind never slows ingest. Each viewer has a buffer (`LiveTail:BufferSize`, default 1000 events); when it is full the oldest waiting events are dropped and the page reports how many were missed. Drops are counted before filtering, so with a filter the number is an upper bound.

Limits: at most 4 live tails per browser connection and `LiveTail:MaxSubscriptions` (default 100) per server. A viewer's sign-in is re-checked every `LiveTail:RecheckInterval` (default 10 s), even while no new events match, so disabled or deleted users, and users who lost the Viewer role, stop receiving events. See [Configuration](/reference/configuration#livetail).

Live tail uses a WebSocket on `/hubs/tail`. Behind a reverse proxy, allow WebSocket upgrades there and pass the original `Host` header through: the browser's `Origin` must match the host. With several nodes, events reach viewers on every node through Redis (see [Scaling](/operations/scaling)).

## Signals

A signal is a saved, named filter that everyone shares, for things you look at often: "Checkout errors", "Slow requests", "Production only".

- They appear in the sidebar of the Events page. Select one or more and they are ANDed with the query box. Selected signals are in the URL (`?signals=1,4`).
- Viewers use signals; Editors and Admins create, edit and delete them.
- A signal's filter is read each time a search runs, so editing it changes every search that uses it. Unknown ids are ignored.
- Signals also narrow aggregate queries and live tail.

API: `/api/signals` (see the [API reference](/reference/api#signals)); `signals` ids are accepted by `GET /api/events?signals=1,4` and in the `POST /api/query` body.
