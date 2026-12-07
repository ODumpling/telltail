# Log patterns

**Patterns** on the events page groups the events a search finds by the shape of their message, so a few thousand lines of `User 42 signed in`, `User 7 signed in`, ... read as one row. Each pattern shows how many events it has, its share of them and how that changed over the time range; click to narrow the search to it, leave it out, or list its events.

## What a pattern is

Every event gets a pattern when it is ingested, stored with it as [`@Pattern`](/query/reference#built-in-properties):

- **An event with a message template** (CLEF `@mt`, `messageTemplate` in JSON, or an OTLP template attribute) has its template as its pattern: `Order {OrderId} shipped to {Country}`. Every event of a template shares a pattern, whatever its values, and with or without them: an event sent with its template alone (no rendered message) whose properties are all missing, so its message reads as its template, keeps the template's pattern. A message that reads as its template and was sent with it (as an export or the agent's CLEF does), or plain text with braces in it (`got status {200}`, `{Method:GET Path:/x}`, `{user.id}`, JSON), is plain text, masked.
- **An event without one** (plain text from syslog, a file or `message` alone) has its message with what varies masked:

| Message | Pattern |
| --- | --- |
| `User 42 signed in` | `User <n> signed in` |
| `Connection from 10.0.0.7:51234 closed` | `Connection from <ip>:<n> closed` |
| `GET https://api.example.com/v1/users/42?expand=true failed` | `GET https://api.example.com/<path> failed` |
| `Opened /var/log/app/2026-12-07.log for writing` | `Opened <path> for writing` |
| `Started at 2026-12-07T10:00:00Z` | `Started at <ts>` |
| `10.0.0.7 - - [07/Dec/2026:10:00:00 +0000] "GET / HTTP/1.1" 200` | `<ip> - - [<ts>] <str> <n>` |
| `Order 3f2504e0-4f89-11d3-9a0c-0305e82c3301 shipped` | `Order <guid> shipped` |
| `Can't open 'report final.pdf': not found` | `Can't open <str>: not found` |
| `status=500 took=12ms id=abc123 host=10.0.0.1:443` | `status=<n> took=<*> id=<*> host=<ip>:<n>` |
| `msg="user 42 signed in" peer="10.0.0.1" user="ada"` | `msg="user <n> signed in" peer="<ip>" user=<str>` |
| `{"status":"ok","user":"ada","agent":"curl/8.4.0"}` | `{"status":"ok","user":<str>,"agent":<str>}` |
| `{"level":"warn","msg":"cache miss","key":"user:42"}` | `{"level":"warn","msg":"cache miss","key":<str>}` |
| `Pod payments-7d9f8c6b5-x2k4p restarted` | `Pod payments-<pod> restarted` |

What is masked:

| Placeholder | Masks |
| --- | --- |
| `<n>` | Numbers: `42`, `1.5`, `1,024`, also ending a word (`v2` → `v<n>`, `utf8` → `utf<n>`) or in a word with several runs of digits (`a1b2` → `a<n>b<n>`); the one run of digits inside a name stays (`k8s`, `i18n`, `log4j`) |
| `<ts>` | Dates and times: `2026-12-07T10:00:00Z`, `2026/12/07 10:00:00,123`, `10:00:00` (a time needs its seconds), and with a month name: `07/Dec/2026:10:00:00 +0000` (access logs), `Dec  7 10:00:00` (syslog), `Mon Dec 07 10:00:00 2026`, `Mon, 07 Dec 2026 10:00:00 GMT`, `7 Dec 2026` (a month name without a day and year, or a time, stays) |
| `<ip>` | IPv4 and IPv6 addresses, with a `/prefix` |
| `<mac>` | MAC addresses |
| `<email>` | E-mail addresses |
| `<path>` | Unix paths of two or more segments, Windows and UNC paths, and a URL's path, query and fragment (its scheme and host stay) |
| `<guid>` | GUIDs (braces around one stay: `{<guid>}`) |
| `<hex>` | `0x1f`, or seven or more hex digits with a letter and either two digits or digits and letters interleaved (commit ids, short ones too, and trace ids; a word with one digit after it, `facade1`, is `facade<n>`) |
| `<id>` | Random-looking ids: twelve or more letters and digits that alternate at least three times, or twenty or more with a digit |
| `<jwt>` | JSON web tokens |
| `<str>` | Quoted text (`'…'`, `"…"`, `` `…` ``, curly quotes) of at most 500 characters on one line, when the quote opens a word; but a key (`{"level":`, `{'host' :`) keeps its quotes and has its text masked like any other, and a key's value follows the rule for [keys' values](#keys-values) |
| `-<pod>` | A Kubernetes pod name's generated suffix |
| `<*>` | The value of a `key=value` pair that varies whole (see [keys' values](#keys-values)) |

### Keys' values

A key's value in JSON (`"key":"value"`, also between single quotes) and in `key=value` pairs (quoted or not) follows one rule:

- Under a key that holds a message, an error, a reason or a level (`msg`, `message` or any key ending in `message`, `error`, `err`, `reason`, `description`, `detail`, `event`, `level`, `lvl`, `severity`; any case), the value is masked like any other text, so `{"msg":"request done"}` and `{"msg":"cache miss"}` are two patterns.
- A value that is only placeholders once masked is those: `"host":"10.0.0.1:443"` is `"<ip>:<n>"`, `when=2026-12-07T10:00:00Z` is `when=<ts>`.
- A short plain word (up to 24 letters, with `-` or `_` inside: `ok`, `failed`, `hit`, `miss`, `GET`) stays, so `status=ok` and `{"status":"failed"}` keep what they say; but not under a key that names one of many things. A key is read word by word, split at `.`, `_`, `-` and where upper case starts, so `user.name`, `user_name` and `userName` are the same key (any case). These keys name one of many things:
  - `user`, `username`, `userid`, `uid`, `name`, `id`, `host`, `hostname`, `ip`, `email`, `trace`, `traceparent`, `span`, `session`, `request`;
  - any key whose first word is `user` or `enduser` (`user.email`, `user_agent`, `enduser.id`);
  - any key ending in an id: `user_id`, `trace-id`, `span.id`, `requestId`, or one word of `session`, `request`, `trace`, `span`, `user`, `client`, `device`, `correlation`, `transaction`, `account`, `customer` or `tenant` and `id` (`sessionid`, `requestid`);
  - any key whose last word is `login`, `email`, `ip`, `host`, `hostname`, `owner`, `author`, `actor`, `account` or `customer` (`actor.login`, `client_ip`, `service.host`, `owner`);
  - a person's name: `name` after `user`, `display`, `first`, `last`, `middle`, `full`, `given`, `family`, `nick`, `real`, `owner`, `customer`, `author` or `account` (`display_name`, `firstName`, or as one word, `fullname`). `name` after any other word says what something is and stays: `service.name=checkout`, `table_name=orders`, `queue_name`, `event.name`, `job_name`, `span.name`.

  Only the key itself counts, not the object it is in: `{"user":{"login":"alice"}}` is `{"user":{"login":<str>}}` because of `login`, while `{"user":{"plan":"pro"}}` keeps `"pro"`.
- Anything else varies whole: `<str>` when quoted, `<*>` when not. That is several words (`"user":"Alice Smith"`, and under any key: `"city":"New York"` is `"city":<str>`), a token with digits or `/ ( ; . :` (a user agent, `curl/8.4.0`, `main.go`, a URL) and a user's or host's name, so `user=alice` and `user=bob` share a pattern. An unquoted person's name takes up to two capitalised words after it, so `user_name=Alice Smith signed in` is `user_name=<*> signed in`.
- A number is always `<n>`, whatever its key: `status=500` is `status=<n>` and `{"level":3}` is `{"level":<n>}`.

An unquoted value ends at whitespace, a quote or one of `, ; & | ) ] } > =`, but a closing bracket whose opening one is in the value belongs to it: `route=/api/users/{id}` is `route=<*>`. Only `key=value` (and a quoted key followed by `:`) is a pair: `key: value` and `key:value` are plain text, masked like any other, so `user: alice` keeps `alice`.

Runs of whitespace become one space. Only the first 4096 characters of a message are read, and a pattern is at most 500 characters (then `…`); a template longer than that is cut the same way.

Masking is plain text matching, so it doesn't know what a word means: `retry 3 of 5` and `retry 4 of 5` share a pattern, but `cache hit` and `cache miss` don't, and neither do messages whose words change (a name that is not quoted, or the text of a message in a JSON or `key=value` value). Send a message template for full control over what groups together.

`@Pattern` is a key, 16 lowercase hex digits, the same for the same template or masked text on every server and version of the masking (a change to it would come with new keys, not new meanings for old ones). Templated and untemplated patterns never share a key, even when their text is the same. If working out a pattern ever fails, the event is stored without one rather than refused, counted by the `telltail.ingest.pattern.failed` metric and logged at most once a minute.

## The Patterns view

On **Events**, pick **Patterns** next to the time range. The view uses the same filter, signals and time range as the event list, and lists the 50 patterns with the most events:

- **Pattern**: the template or masked message, with what varies highlighted (a template's `{holes}`, a message's `<placeholders>`), and the latest event's message under it. A **Template** badge marks a message template.
- **Events** and **Share**: the pattern's events, and their part of every matching event.
- **Trend**: the pattern's events over the time range, in at most 40 buckets shared by every pattern (without a start, from the day of the oldest event; without an end, up to now, and events dated later count in the last bucket; a range is clamped to the times events can have, 1970 to 2149-06-06, and one of over 40 years takes buckets of whole days, as many as it needs). The counts and the trends come from separate queries, so events stored in between can make a trend differ from its count by those. Each line is scaled to its own peak, so compare shapes, not heights. Every bucket of every listed pattern is a row, so the buckets are fewer when `Query:MaxRows` is small; when it can't hold two buckets for each pattern, the patterns are listed without trends and the view says so.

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

Events stored before your server had patterns have none (`@Pattern = null`). The view groups them by [event type](/query/reference#built-in-properties) (`@EventType`) instead, with an **Event type** badge and a filter such as `@EventType = 3735928559 and @Pattern = null`; their text is the latest event's template, or its message masked. An event type is a hash of the template, and a plain-text event's template is its message, so older templated events group as their template does, but older plain lines don't cluster: `User 42 signed in` and `User 7 signed in` stored before patterns are two groups of one event each. Nothing needs migrating: new events get patterns as they arrive, and older events age out by [retention](/operations/retention). Older embedded segment files keep reading their events without a pattern; compaction and retention rewrite them in the current format, still without one.
