# Searching events

The **Events** page lists events newest first. Everything on it is driven by the query box, the time range and the signals sidebar, and all three live in the URL, so a search can be bookmarked or shared.

## The query box

Type a [filter](/query/reference) and press Enter:

```tql
@Level >= 'Warning' and @Service = 'checkout'
```

- Autocomplete suggests built-ins, keywords and the attribute names and values seen in recent events (`Query:Properties:SampleSize`, default the newest 1000 events, refreshed every minute).
- An invalid query is underlined where the problem is, with the server's message.
- Plain quoted text searches messages case-insensitively: `'payment failed'`.

A query that starts with `select` is an [aggregate query](/query/reference#aggregate-queries). The page then shows its result instead of the event list: a chart when it groups by `time(...)`, otherwise a table.

```tql
select count(*) group by time(5m), @Level
```

## Time range

The range picker offers relative ranges (last 5 minutes to last 30 days) and an absolute from/to range. With no range selected, the search covers all time. In the URL: `?range=1h`, or `?from=...&to=...` as ISO timestamps.

## Event details

Click an event to open its details (`?event=<id>` in the URL): the message, level, timestamp, exception, trace link and a tree of every property and resource attribute. Each value has **include** and **exclude** actions that append `and Name = 'value'` (or `!=`) to the query, quoting names with backticks where needed and using `@Resource.<key>` for resource attributes. An event with a trace id links to its trace.

## Signals

The sidebar lists [signals](/features/live-tail-signals#signals): saved filters shared by everyone. Selecting signals ANDs them with the query box (`?signals=1,4`).

## Live

**Live** streams new events as they are stored, filtered by the current query. See [Live tail](/features/live-tail-signals#live-tail).

## From the API

The same search is `GET /api/events`:

```sh
curl -G http://localhost:5341/api/events \
  -H "Authorization: Bearer $TELLTAIL_KEY" \
  --data-urlencode "filter=@Level = 'Error'" \
  --data-urlencode "from=2026-12-03T00:00:00Z" \
  -d limit=100
```

The key needs the **Read events** permission. The response is `{ "events": [...], "next": "..." }`; pass `next` back as `after` (with the same filter and range) for the next page. `next` is null once a page comes back short; a full last page still has a `next`, whose page is empty. Aggregates are `POST /api/query`; see the [API reference](/reference/api).
