# Log patterns

**Patterns** on the events page groups the events a search finds by the shape of their message, so a few thousand lines of `User 42 signed in`, `User 7 signed in`, ... read as one row. Each pattern shows how many events it has, its share of them and how that changed over the time range; click to narrow the search to it, leave it out, or list its events.

## What a pattern is

Every event gets a pattern when it is ingested, stored with it as [`@Pattern`](/query/reference#built-in-properties):

- **An event with a message template** (CLEF `@mt`, or `messageTemplate` in JSON) has its template as its pattern: `Order {OrderId} shipped to {Country}`. Every event of a template shares a pattern, whatever its values.
- **An event without one** (plain text from syslog, a file or `message` alone) has its message with what varies masked:

| Message | Pattern |
| --- | --- |
| `User 42 signed in` | `User <n> signed in` |
| `Connection from 10.0.0.7:51234 closed` | `Connection from <ip>:<n> closed` |
| `GET https://api.example.com/v1/users/42?expand=true failed` | `GET https://api.example.com/<path> failed` |
| `Opened /var/log/app/2026-12-07.log for writing` | `Opened <path> for writing` |
| `Started at 2026-12-07T10:00:00Z` | `Started at <ts>` |
| `Order 3f2504e0-4f89-11d3-9a0c-0305e82c3301 shipped` | `Order <guid> shipped` |
| `Can't open 'report final.pdf': not found` | `Can't open <str>: not found` |
| `status=500 took=12ms id=abc123 host=10.0.0.1:443` | `status=<n> took=<*> id=<*> host=<ip>:<n>` |
| `Pod payments-7d9f8c6b5-x2k4p restarted` | `Pod payments-<pod> restarted` |

What is masked:

| Placeholder | Masks |
| --- | --- |
| `<n>` | Numbers: `42`, `1.5`, `1,024`, also inside a word (`v2` → `v<n>`) |
| `<ts>` | Dates and times: `2026-12-07T10:00:00Z`, `2026/12/07 10:00:00,123`, `10:00:00` (a time needs its seconds) |
| `<ip>` | IPv4 and IPv6 addresses, with a `/prefix` |
| `<mac>` | MAC addresses |
| `<email>` | E-mail addresses |
| `<path>` | Unix paths of two or more segments, Windows and UNC paths, and a URL's path, query and fragment (its scheme and host stay) |
| `<guid>` | GUIDs, with or without braces |
| `<hex>` | `0x1f`, or eight or more hex digits with both a digit and a letter (commit and trace ids) |
| `<id>` | Random-looking ids: twelve or more letters and digits that alternate at least three times, or twenty or more with a digit |
| `<jwt>` | JSON web tokens |
| `<str>` | Quoted text (`'…'`, `"…"`, `` `…` ``, curly quotes) of at most 500 characters on one line, when the quote opens a word |
| `-<pod>` | A Kubernetes pod name's generated suffix |
| `<*>` | The value of a `key=value` pair that is neither a plain word nor one of the above; `status=ok` stays as it is |

Runs of whitespace become one space. Only the first 4096 characters of a message are read, and a pattern is at most 500 characters (then `…`); a template longer than that is cut the same way.

Masking is plain text matching, so it doesn't know what a word means: `retry 3 of 5` and `retry 4 of 5` share a pattern, but `cache hit` and `cache miss` don't, and neither do messages whose words change (a name that is not quoted). Send a message template for full control over what groups together.

`@Pattern` is a key, 16 lowercase hex digits, the same for the same template or masked text on every server and version of the masking (a change to it would come with new keys, not new meanings for old ones). Templated and untemplated patterns never share a key, even when their text is the same.

## The Patterns view

On **Events**, pick **Patterns** next to the time range. The view uses the same filter, signals and time range as the event list, and lists the 50 patterns with the most events:

- **Pattern**: the template or masked message, with what varies highlighted (a template's `{holes}`, a message's `<placeholders>`), and the latest event's message under it. A **Template** badge marks a message template.
- **Events** and **Share**: the pattern's events, and their part of every matching event.
- **Trend**: the pattern's events over the time range, in at most 40 buckets shared by every pattern (without a start, from the first day with events). Each line is scaled to its own peak, so compare shapes, not heights.

Sort by events or by pattern text by clicking a column header. When there are more patterns than listed, the line above the table says how many. Each row has three actions:

- **+** narrows the search to the pattern (adds its `filter`, such as `@Pattern = '9fe6f51291dbbd63'`) and stays on patterns;
- **−** leaves it out (`not (...)`), to see what else is there;
- the list icon shows the pattern's events in the event list.

The event details panel shows an event's **Pattern** too, with the same include and exclude buttons as other fields.

## In queries

`@Pattern` works anywhere a built-in does: in searches, live tail, signals, alerts, dashboards and `select`:

```text
@Pattern = '9fe6f51291dbbd63'
select count(*) group by @Pattern order by count(*) desc limit 10
```

The API serves the view as [`GET /api/events/patterns`](/reference/api#events-and-queries), under the same `Query:*` limits as any search.

## Events stored before patterns

Events stored before your server had patterns have none (`@Pattern = null`). The view groups them by [event type](/query/reference#built-in-properties) (`@EventType`) instead, with an **Event type** badge and a filter such as `@EventType = 7 and @Pattern = null`; their text is the latest event's template, or its message masked. Nothing needs migrating: new events get patterns as they arrive, and older events age out by [retention](/operations/retention). Older embedded segment files keep reading their events without a pattern; compaction and retention rewrite them in the current format, still without one.
