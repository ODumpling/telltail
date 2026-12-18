# Live tail and signals

## Live tail

On the Events page, **Live** streams events as they are stored, newest at the top, filtered by the current query and selected signals. A user an [access policy](/operations/access-policies) restricts sees only the events it allows, without the attributes it hides; if the policy's filter can't keep up with the events arriving, their stream ends with an error rather than slow ingest or say how many events it left out.

- Only events committed after you start watching arrive; a new filter starts a new stream.
- Live is off for an invalid filter, a `select` query, or a time range with a fixed end.
- **Pause** holds new arrivals (with a count of those waiting); **Resume** shows them. Rows you are looking at stay put while new ones arrive.
- The page keeps the newest 1000 rows.

A viewer that falls behind never slows ingest. Each viewer has a buffer (`LiveTail:BufferSize`, default 1000 events); when it is full the oldest waiting events are dropped and the page reports how many were missed. Drops are counted before filtering, so with a filter the number is an upper bound.

Limits: at most 4 live tails per browser connection, `LiveTail:MaxSubscriptionsPerClient` (default 25) per user or API key on each node, and `LiveTail:MaxSubscriptions` (default 100) per server. A viewer's sign-in is re-checked every `LiveTail:RecheckInterval` (default 10 s), even while no new events match, so disabled or deleted users, and users who lost the Viewer role, stop receiving events. See [Configuration](/reference/configuration#livetail).

Live tail uses a WebSocket on `/hubs/tail`. Behind a reverse proxy, allow WebSocket upgrades there and pass the original `Host` header through: the browser's `Origin` must match the host. With several nodes, events reach viewers on every node through Redis (see [Scaling](/operations/scaling)).

## Signals

A signal is a saved, named filter that everyone shares, for things you look at often: "Checkout errors", "Slow requests", "Production only".

- They appear in the sidebar of the Events page. Select one or more to narrow the results; the query box is ANDed on the end. Selected signals are in the URL (`?signals=1,4`).
- Viewers use signals; Editors and Admins create, edit and delete them.
- A signal's filter is read each time a search runs, so editing it changes every search that uses it. Unknown ids are ignored.
- Signals also narrow aggregate queries, live tail, [dashboards](/features/dashboards-alerts#dashboards) and [alert rules](/features/dashboards-alerts#rules).

### Groups

A signal can belong to a **group**, such as "Level" or "Service". Selected signals combine like this:

- Selected signals in the same group are **ORed**: any of them matches.
- The groups are **ANDed** with each other, and with each selected ungrouped signal.
- The query box is ANDed on the end.

So selecting **Error** and **Warning** (group "Level") and **api** (group "Service") shows events at either level from the api service. Without groups every selected signal is ANDed, as before.

The sidebar lists ungrouped signals first, then each group under its heading, and a line under the title says how the selection combines (`Level: Error or Warning · Service: api`). Group names are compared ignoring case: a signal put in a group that differs from an existing one only by case takes the existing spelling, while changing only the case of a signal's own group renames the group for all its signals. If two spellings ever exist (two saves at once), the group is named by its oldest signal (lowest id). A group name has at most 100 characters; leave it empty for none. The URL holds only ids (`?signals=1,4`): each signal's group comes from the signal, so moving a signal to another group changes what every link and alert that selects it matches.

A signal that an alert rule uses can't be deleted (the rule would silently match more): remove it from those rules first. Editing it is allowed and changes those rules.

### Size limit

Each signal's filter can be up to 4,000 characters, and the query box's up to 4,096, but up to 50 selected signals and the query together run as one filter. So that this stays within what every store will take (ClickHouse limits how large a query it parses), together they can have at most **10,000 terms**: each property, value, comparison, `and`, `or`, `not`, operator, function call and `if` counts one, a property path one per key (`a.b.c` is 3), and a computed field counts the terms of its definition each time it is used. In an aggregate query, its aggregates, `group by`, `having` and `order by` count too. A long text value is one term, so this is about how much a filter compares, not how long it is. The signals' values are capped separately: every value they compare with (text, times, ids and numbers) and every property path is sent to the store apart from the query, where there is less room (ClickHouse takes them in the request's URL), and together the selected signals' values can take at most **512 KB** as sent (as URL text, where each character is a byte). Most ASCII letters and digits take 1 character there, and other characters 3 for each byte they take in UTF-8: 9 for a character of Chinese or Japanese in a value, and 11 in a property path's key (paths are sent as JSON, which writes such a character as `\uXXXX`). A backslash in a `like` pattern takes 12, a time or an id about 40, and each value about 15 more for its name. That is fourteen signals at the length limit that are one long value in Chinese or Japanese, and any 50 of mostly English text. The query's own values (from dashboard variables and ad-hoc filters too) don't count toward this, but the signals and the query together can take at most 960 KB: past that they are refused, the message saying how much of it is the signals'.

That is dozens of everyday signals (`@Level = 'Error'` is 3 terms), or usually two filters at the length limit that compare hundreds of properties (fewer when they use computed fields, which count their definitions at each use). Beyond a limit, searches, exports, aggregate queries, dashboards and live tail are refused before they run with "The selected signals and the filter are too large to run together: … Select fewer signals, or shorten their filters or the filter." (for an aggregate query or an alert rule, "the query"), or, for the signals' values, "The selected signals are too large to run together: their values take … KB as sent to the store, at most 512 KB. Select fewer signals, or shorten their filters." (with the query's, "The selected signals and the query are too large to run together: their values take … KB as sent to the store (… KB of it the signals'), at most 960 KB. …"). The query box on its own is never refused for this.

Within the limit a selection still runs under the usual limits: one that compares thousands of properties can take tens of seconds on ClickHouse, and about 1 GB of its memory to parse and plan (more than the events it reads), and may stop at `Query:Timeout` (30 seconds), or at `Query:AlertTimeout` (10 seconds) when an alert rule evaluates it. Select fewer signals, or a shorter time range, if it does.

An alert rule can't be saved with signals past the limits. If a signal it uses is edited larger later, the rule's evaluations fail with the same message (in its history), an anomaly rule's baselines and chart can't be learned or drawn, and the rule can't be saved again, even for another change, until its signals (or the signals' filters) are trimmed back within the limits.

API: `/api/signals` (see the [API reference](/reference/api#signals)); `signals` ids are accepted by `GET /api/events?signals=1,4`, `GET /api/events/export`, the `POST /api/query` body, live tail, and alert rules' `signalIds`.
