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

A query that starts with `select` is an [aggregate query](/query/reference#aggregate-queries). The page then shows its result instead of the event list: a chart when it groups by `time(...)`, otherwise a table. A chart plots number aggregates, at most 8 series: the largest, or with `order by`, the first in the query's order.

```tql
select count(*) group by time(5m), @Level
```

### Recent queries

Each query you run is kept in your query history, so you don't have to type it again. Open the clock button in the query box to pick a recent query and run it, or press <kbd>↑</kbd> and <kbd>↓</kbd> in the query box to step through them (Enter runs the one shown). **Clear history** at the bottom of the list deletes them.

- History is per user and follows you across browsers. While sign-in is off, everyone shares one history.
- The Events page recalls event filters and aggregate queries; the Traces page recalls trace filters. Each kind keeps your 50 most recent queries.
- Only queries you run from the query box are kept (not ones built with include/exclude), and only ones that parse; running one again moves it to the top. A query recorded through the API with a line break isn't offered, since the one-line box can't show it as it is.
- Deleting a user deletes their history. The shared history from while sign-in was off stays in the metadata database after sign-in is turned on; nobody sees it then.

## Time range

The range picker offers relative ranges (last 5 minutes to last 30 days) and an absolute from/to range. With no range selected, the search covers all time. In the URL: `?range=1h`, or `?from=...&to=...` as ISO timestamps.

## Rate change

When the event volume jumps, **Compare** on the histogram finds what changed. With it on, drag across the spike instead of zooming (or press **Compare the whole range** to analyse the range shown, then type the spike's start and end under **Spike from** and **to**, to the second, to narrow it from the keyboard). The panel below the histogram lists the property values whose share of the matching events changed most between the spike and a baseline, with each value's events and share in both windows. Pick the baseline: the period as long just before the spike (the default), the window as long from the same local time a day or a week earlier (across a daylight saving change too), or the whole range shown. Click a value to add `Name = 'value'` to the query, as the event details' include action does.

It always compares `@Level`, `@Service`, `@Environment` and `@EventType` (shown by its message template), then up to 12 attributes and 4 resource attributes: the ones whose values shifted most between the windows. Those are judged on a sample of each window: 50 events of each fifth of it and of each of the 5 of its 60 time buckets (minutes, for an hour) with the most events over what the other window's rate would put in them (of buckets as busy, not always the first), so a burst is sampled wherever it falls. Each of those that is a minute or longer is sampled at its own part of the minute: with 10 of them, as for an hour or more, its own 6 seconds (from there on, or up to there when that leaves more of it). So steady traffic is sampled across the minute. The 50 events run from the start of the part (or up to its end), so up to about 500 events a minute for a window of an hour or more (250 for one of 5 minutes to an hour, as only its fifths are a minute long) they cover the whole part, and a value on the same second of every minute is sampled; when busier, they cover only its first (or last) seconds, and what they miss is late (or early) in each part. Shorter ones are sampled newest and oldest first in turn (the newest of the hottest). When the hottest of those buckets holds more than 50 events, its events are counted again in up to 60 finer buckets (whole seconds) and the newest 50 of the hottest one (of seconds as busy, not always the first) are sampled too, so a burst behind newer steady events in its bucket is found; when that finer bucket also holds more than 50, or the hottest bucket is a second already (a spike under a minute long), its oldest 50 are sampled as well, so a burst at the start of a busy second is found. An attribute is ranked by the largest z-score of any of its values' change, or of the change in how many events have it at all, and left out when nothing about it changed at all in the samples, such as an attribute every event has with the same value (a sample sees a change of a point or so only a few times, so the half-point cut is left to the full count). 4 of the 12 places (1 of the 4 for resource attributes) go first to attributes with a value only one window's sample has, such as a new value the sample saw once, which shifts less than attributes whose values vary from event to event. Attributes whose values are each seen in only a short stretch of a sample (in each window's sample with a value seen more than once, the middle one of those spans under a fifth of the time the attribute does there; or none is seen twice) and none of which repeats (is on 3 events and 3 times the middle value's events in a window's sample), such as request ids, also ones on the 4 or 30 log lines of each request, are left out too, unless fewer than 4 of its values are each on 2 or more sampled events and those hold most of its sampled events (two or three error codes, each in a burst of its own, beside one-off codes), or a value on 3 or more events of a window's sample and not on a run of them (below) spans a fifth or more of the time the attribute does there, unless it is spread across the other window's sample too, on 2 or more events spanning a fifth or more of the time the attribute spans there; of a baseline that overlaps the spike and has time outside it (the whole range shown), only the events outside the spike count, and the time between them less the spike's, as the spike's own events are in it too. So a job running away for 18 minutes of the spike among jobs that each run 3 minutes is compared, also when the baseline has some of its run: a baseline of the whole range, however much of it the runaway's stretch of the spike is; a spike dragged up to about a fifth of its length after the runaway started (an 18-minute spike up to about 4 minutes late; at 6 or more, the baseline just before it has enough of the run for it to be spread across both, and the attribute can be left out); or a job id that ran a few minutes normally in the baseline. Not a value spread across both windows' samples, such as a health check's request id or a fallback id logged all along, or a request retried throughout (in windows of an hour, or retried often enough that a shorter window's sample sees it spread out), which says nothing of the other values; an event in both windows (they overlap) counts once. A value on an unbroken run of consecutive events of a sample, between events of other values (or the window's start or end) with every event from the one to the other sampled, so that the sample has all of the run, counts as spanning none of it when the two samples have 4 or more of the attribute's values each on 2 or more events (one-off values don't count) and that window's sample another, so request ids on 12 or 30 lines are left out in a window of a minute too, where a request spans much of it; in a window of 20 seconds it depends on how the requests line up with the window (a 12-line request cut by the window's start can be compared and called significant). Each window is judged on its own, so pods that each ran through the baseline are compared beside ones crash-looping a few minutes each in the spike. An attribute with a value that repeats is compared, such as a client address that one client sends 1% of the spike's requests from while every other request has its own, as is one whose values are seen across the window, such as a user or a region. A request whose lines fill the window (30 lines in 20 seconds) looks the same as a host that replaced another and is compared, as does one whose lines, among other requests', span much of the window (30 lines interleaved with 3 others' in 5 minutes); four or more values each on an unbroken run in turn (error codes one after another, with no other events between) look the same as requests when a sample has their whole runs (shorter than its 50 events) and are left out; with longer runs, the time each spans in the sample decides, so four error codes in back-to-back 20-second runs can be left out of a 5-minute window. A client whose requests each have several log lines, among addresses that each send one request, repeats once its sampled lines are 3 times a request's: with 5 lines to a request, a client sending 2% of a 5-minute spike's requests isn't compared, one sending 3% is. In a small window, an attribute whose values are each on one event looks the same as a request id and is left out. For each property it keeps the 10 values whose share changed most (ties: more spike events, then the value). A value's share is its events over all the window's events, so a value only one window has shows as rising from (or falling to) 0%.

A sample of a few hundred events sees a change of a point or so once or twice, if at all, so a small change is found best when few attributes vary: it is missed when the sample doesn't see it, or when 8 attributes shifted more in the samples and 4 others with a value only one sample has did too. A burst in the middle of a busy second can be missed too: only the newest and oldest 50 events of a second are sampled.

Changes of under half a percentage point are left out. Each change has a two-proportion z-score, and is marked **may be chance** and listed after the others unless one of its two counts is at least 5 events and its z-score is at least 1.96 either way when one value is compared, more the more are: the 5% chance is shared equally among the properties compared that the windows have (not an `@Environment` nothing sets), then among each one's values (2.81 for a property with 10 values when it is the only one compared, 2.87 for one with 2 values of 6 compared, 3.84 for one with 100 values of 4). So a few events between small windows, or one of many values swinging by chance, aren't called significant, and a property with many values, such as a client address, raises the cut for its own values only. A value of an attribute or resource attribute that only one window has is marked may be chance, however large its change, when it is ordinary for the attribute: one more of many values that come and go in both windows, such as a session among sessions. The attribute has to come and go in that window: its values in that window's sample are each seen in only a short stretch (as above) and there are 3 or more of them. One value seen all along beside them, in both windows, doesn't change that: sessions among sessions are may be chance beside a stuck session or a health check's id seen through both windows. It must not be steady in the other window, where one of its values is seen more than once and they aren't each seen in only a short stretch: after a version or pods that ran through the baseline, the turnover is the change itself, so hotfix versions that each ran 10 minutes of the spike, or pods crash-looping in it, are significant, as is the going of the ones they replaced. That holds while what ran through the baseline is most of what it has more than once: when the baseline churns too beside it (hotfixes every 6 to 15 minutes beside the version that ran through it, or pods restarted every 10 minutes or so beside ones that didn't), most of its values come and go, so the spike's turnover reads as may be chance, the same coming and going as the baseline's. Then the value's own counts decide, whether the sample saw it or not: its events are all in at most 3 adjacent tenths of the window (it spans under a fifth of it, as a session does; one spanning 0.3 or more never is), and they are at most 3 times as many as an ordinary value's. That is the most events of one of the attribute's values in that window's sample that doesn't repeat, or, when more, the middle of the values only the other window has, confined so, among the 10 kept: the ones that came and went there. Not the other values only this window has, which are the ones that changed most there, so two bots aren't each other's measure. So when hotfixes come and go in both windows, a bad one in the spike that logs up to 3 times as much as the others did (its errors on top of its usual lines) is may be chance too; its errors still show as a significant change in `@Level`, and it is listed first of its attribute's values that may be chance, having changed most. A version that ran through both windows beside the hotfixes can then show as a significant drop: the bad hotfix's extra lines took share from it. Such as a session, one of many that came and went in both hours, beside a stuck session that repeats. Not: a client sending requests across the spike, even one the sample missed; a burst from one client, or two at once, or several in turn, among clients that each send one request; a new version beside one both windows have; or a host that replaced another. Every value of a compared property counts, not only the 10 kept, as those were picked for changing most: the ones the samples saw and an estimate of the ones they missed (from how many were seen once and twice), at most as many as the windows' events allow 5 events each. When one window has no events there is nothing to compare with, so every value on 5 or more events is significant. A baseline that overlaps the spike (the whole range shown) holds the spike's own events, so each change is judged against the baseline's events outside the spike, each event counted once: the z-score, whether the change is significant, and whether a value is one only one window has (and so can be ordinary) use the baseline's counts less the spike's (for a baseline overlapping only part of the spike, less those in the overlap; for one inside the spike, the spike's counts less the baseline's), and whether the attribute was steady in the baseline is judged on its sampled events outside the spike. The listed counts and shares are each window's own. So a job, a session or a hotfix only the spike has is judged as it would be against the rest of the range, not as a rise from a range that holds it; when the baseline has no events outside the spike, it is as if it had none. A value that spans a window's edge, such as a job or a session the spike's start or end cuts in two, is in both windows, so it is never ordinary, and its share can read as a significant change: more of its events are on one side of the edge than an ordinary value's share. The shorter the windows, the more of their values are cut so, and in windows of 10 or 15 minutes ordinary jobs and sessions of a few minutes often read as significant; against the whole range, a spike has two edges. Then the largest change first. At most 3 values of a property are listed while others are waiting, so one property's many values don't fill the list. The API is `GET /api/events/rate-change` ([reference](/reference/api#events-and-queries)).

Each analysis runs a dozen or more queries: a count of each window's events per time bucket, a sample of each window (at most 12 searches and one finer count each), then one per property compared, each reading only the two windows (with the embedded store, the segments between a spike and a baseline a week earlier aren't read; but two windows inside one large compacted segment are read with everything between them). At most 2 analyses run at once across the server, each 4 queries at a time; one that is still waiting for its turn when half of `Query:Timeout` has passed since the request started is refused as busy (try again in a moment). On a large store, compare windows of minutes to hours rather than days.

## Event details

Click an event to open its details (`?event=<id>` in the URL): the message, level, timestamp, exception, trace link and a tree of every property and resource attribute. Each value has **include** and **exclude** actions that append `and Name = 'value'` (or `!=`) to the query, quoting names with backticks where needed and using `@Resource.<key>` for resource attributes. An event with a trace id links to its trace.

## Surrounding events

When you find an error, the events just before and after it often explain it. **Show context** in the event details opens `/events/<id>/context`: the 25 events either side of it by timestamp, newest at the top, with the event itself highlighted. It ignores the query box, the signals and the time range. **Load newer events** and **Load older events** add 25 more on either side.

To cut out the noise from other services, narrow both sides to the event's:

- **Same service**: events from the same service.
- **Same resource**: events with all of the event's resource attributes (host, process, ...), with the same values. Not offered for an event with more than 64 resource attributes.
- **Same trace**: events with the same trace id.

They combine (`?same=service,trace`), and only the ones the event has are offered. Events with the same timestamp are ordered by id, so paging never skips or repeats one. Each side reaches at most a day from the event (less if `Query:MaxRange` is shorter), so a narrow trace never scans all history. **Refresh** reloads from the event, picking up events stored since the page opened.

The API is `GET /api/events/{id}/context`. It returns `{ event, older, newer, from, to }`: each side a page of events nearest first (`older` newest first, `newer` oldest first), and the window they stay within. To load more on one side, pass `direction=older` (or `newer`) and that side's `next` as `after`; a cursor from the other side, or outside the window, is a `400`. Narrowing on something the event doesn't have is a `400`.

## Signals

The sidebar lists [signals](/features/live-tail-signals#signals): saved filters shared by everyone. Selecting signals ANDs them with the query box (`?signals=1,4`).

## Live

**Live** streams new events as they are stored, filtered by the current query. See [Live tail](/features/live-tail-signals#live-tail).

## Export

**Export** downloads what the page shows:

- **Events**: the events matching the query box, the selected signals and the time range, newest first, as **CSV**, **JSON** or **CLEF** (newline-delimited JSON). A relative range (last hour, ...) is fixed when the list loads, so the file has the same events as the list (in Live mode it is taken afresh when the download starts); a range with no end (all time, or only a start) has no upper bound in the export either. An export holds at most `Query:MaxRows` events (default 10000): narrow the time range to reach older ones.
- **Aggregate results**: the result table as **CSV** or **JSON**, exactly as shown. Each [dashboard](/features/dashboards-alerts#dashboards) panel has the same download.

| Format | Contents |
| --- | --- |
| CSV | A header row, then `timestamp, level, message, exception, service, environment, traceId, spanId, id, messageTemplate, properties, resource`; `properties` and `resource` are JSON objects. A value starting with `=`, `+`, `-`, `@` (or their full-width forms), a tab, a carriage return or a line feed gets a leading `'`, and so does such a start after a `;` or a line break inside a value (spreadsheets in `;` locales split there), so spreadsheets don't run it as a formula |
| JSON | One array of events, each as `GET /api/events` returns it |
| CLEF | One JSON object per line: `@t`, `@mt`, `@m` (left out for a [message template](/features/log-patterns) that came alone, without its message and properties, so it is read back as a template), `@l`, `@x`, `@i`, `@tr`, `@sp` and the properties (a leading `@` doubled). `Service`, `Environment` and `Resource` are added as properties unless one already has that name. The file can be sent back to [`/ingest/clef`](/ingest/http#clef); those three then stay properties (CLEF has no fields for them) |

The download is streamed, a page of events at a time, and runs under `Query:Timeout` like any search: a timeout before the download starts is a `503`, a later one cuts the connection, so the browser reports a failed download rather than saving a short file.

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

Export the same search as a file with `GET /api/events/export` and `format=csv`, `json` or `clef`:

```sh
curl -G http://localhost:5341/api/events/export -o errors.csv \
  -H "Authorization: Bearer $TELLTAIL_KEY" \
  --data-urlencode "filter=@Level = 'Error'" \
  --data-urlencode "from=2026-12-03T00:00:00Z" \
  -d format=csv
```
