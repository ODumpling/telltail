# Parsing pipelines

Plain-text messages are opaque: you can search their text, but there are no fields to filter, group or chart on. A parsing pipeline turns them into structured events as they arrive: it extracts fields from the message, parses JSON or `key=value` pairs embedded in it, sets the timestamp and level from what the text says, and renames, removes or sets properties.

Admins edit pipelines under **Settings › Pipelines**: the global pipeline, or one API key's own pipeline (pick the key in **Pipeline for**). The **Test** pane runs a sample line or event through the pipeline being edited, before you save it, and shows what each processor did.

## Processors

A pipeline is a list of processors, run in order on each log event. Each processor has:

- a **type** (below) and its settings;
- an optional **condition**, a TQL filter written like a search on the Events page: the processor runs only on events that match it (`@Service = 'nginx'`, `@Message like '%=%'`). A processor without a condition runs on every event;
- **ignore failure**: when set, a failure is only counted in the metrics; the event isn't tagged (see [Failures](#failures)).

Processors name the fields they read and write. A field is a built-in, `@Message`, `@MessageTemplate`, `@Level`, `@Exception`, `@Service`, `@Environment`, `@TraceId` or `@SpanId`, or any other name, which is one top-level attribute: `http.status` is one attribute called `http.status`, not a path. `@Timestamp` is set only by a [timestamp](#timestamp) processor. Field values read as text are the text of a string, or the JSON of a number, boolean, object or array.

| Type | What it does | Settings |
| --- | --- | --- |
| [`extract`](#extract) | Extracts fields with a regular expression and named patterns | `field` (default `@Message`), `pattern` |
| [`split`](#split) | Splits text on a delimiter into named columns | `field` (default `@Message`), `delimiter` (default `,`), `columns`, `trim` (default true) |
| [`json`](#json) | Parses a JSON object embedded in text | `field` (default `@Message`), `target` |
| [`kv`](#kv) | Parses `key=value` pairs | `field` (default `@Message`), `pairSeparator` (default white space), `valueSeparator` (default `=`), `prefix` |
| [`rename`](#rename-remove-and-set) | Moves a field's value to another field | `field`, `to` |
| [`remove`](#rename-remove-and-set) | Removes fields | `fields` |
| [`set`](#rename-remove-and-set) | Sets a field to a value, or to another field's value | `field`, `value` or `copyFrom` |
| [`timestamp`](#timestamp) | Sets `@Timestamp` from a field | `field`, `formats` (default `iso8601`), `timeZone` |
| [`level`](#level) | Sets `@Level` from a field | `field` (default `@Level`), `mapping` |

A processor whose field is missing (or null) does nothing; that isn't a failure.

### extract

`pattern` is a regular expression searched for in the field's text (anchor it with `^` and `$` to match the whole text). Each named group sets the attribute of its name, and **named patterns** stand for common pieces of text:

- `%{name}` matches the pattern without capturing it;
- `%{name:field}` captures it into `field`, which may be a built-in (`%{greedy:@Message}` sets the message to the rest of the text);
- `%{name:field:type}` captures it as `number` or `string`, whatever the pattern's default.

```
^%{ip:client} %{word:method} %{uripath:path} %{int:status} %{number:elapsed}
```

On `203.0.113.9 GET /orders?id=7 200 0.25` this sets `client` to `"203.0.113.9"`, `method` to `"GET"`, `path` to `"/orders?id=7"`, `status` to `200` and `elapsed` to `0.25`. A regular group `(?<user>\w+)` captures text: `user=(?<user>\w+)` sets `user`. Groups without a name don't capture. The processor fails when the pattern doesn't match.

Patterns run on a linear-time regular expression engine (.NET's non-backtracking engine), so no pattern can take more time than its text's length allows: lookarounds, backreferences, atomic groups and conditionals aren't supported. A pattern reads only the first 64 KiB (65,536 characters) of its field: text past that is never matched, and `# Parsing pipelines

Plain-text messages are opaque: you can search their text, but there are no fields to filter, group or chart on. A parsing pipeline turns them into structured events as they arrive: it extracts fields from the message, parses JSON or `key=value` pairs embedded in it, sets the timestamp and level from what the text says, and renames, removes or sets properties.

Admins edit pipelines under **Settings › Pipelines**: the global pipeline, or one API key's own pipeline (pick the key in **Pipeline for**). The **Test** pane runs a sample line or event through the pipeline being edited, before you save it, and shows what each processor did.

## Processors

A pipeline is a list of processors, run in order on each log event. Each processor has:

- a **type** (below) and its settings;
- an optional **condition**, a TQL filter written like a search on the Events page: the processor runs only on events that match it (`@Service = 'nginx'`, `@Message like '%=%'`). A processor without a condition runs on every event;
- **ignore failure**: when set, a failure is only counted in the metrics; the event isn't tagged (see [Failures](#failures)).

Processors name the fields they read and write. A field is a built-in, `@Message`, `@MessageTemplate`, `@Level`, `@Exception`, `@Service`, `@Environment`, `@TraceId` or `@SpanId`, or any other name, which is one top-level attribute: `http.status` is one attribute called `http.status`, not a path. `@Timestamp` is set only by a [timestamp](#timestamp) processor. Field values read as text are the text of a string, or the JSON of a number, boolean, object or array.

| Type | What it does | Settings |
| --- | --- | --- |
| [`extract`](#extract) | Extracts fields with a regular expression and named patterns | `field` (default `@Message`), `pattern` |
| [`split`](#split) | Splits text on a delimiter into named columns | `field` (default `@Message`), `delimiter` (default `,`), `columns`, `trim` (default true) |
| [`json`](#json) | Parses a JSON object embedded in text | `field` (default `@Message`), `target` |
| [`kv`](#kv) | Parses `key=value` pairs | `field` (default `@Message`), `pairSeparator` (default white space), `valueSeparator` (default `=`), `prefix` |
| [`rename`](#rename-remove-and-set) | Moves a field's value to another field | `field`, `to` |
| [`remove`](#rename-remove-and-set) | Removes fields | `fields` |
| [`set`](#rename-remove-and-set) | Sets a field to a value, or to another field's value | `field`, `value` or `copyFrom` |
| [`timestamp`](#timestamp) | Sets `@Timestamp` from a field | `field`, `formats` (default `iso8601`), `timeZone` |
| [`level`](#level) | Sets `@Level` from a field | `field` (default `@Level`), `mapping` |

A processor whose field is missing (or null) does nothing; that isn't a failure.

### extract

`pattern` is a regular expression searched for in the field's text (anchor it with `^` and `$` to match the whole text). Each named group sets the attribute of its name, and **named patterns** stand for common pieces of text:

- `%{name}` matches the pattern without capturing it;
- `%{name:field}` captures it into `field`, which may be a built-in (`%{greedy:@Message}` sets the message to the rest of the text);
- `%{name:field:type}` captures it as `number` or `string`, whatever the pattern's default.

```
^%{ip:client} %{word:method} %{uripath:path} %{int:status} %{number:elapsed}
```

On `203.0.113.9 GET /orders?id=7 200 0.25` this sets `client` to `"203.0.113.9"`, `method` to `"GET"`, `path` to `"/orders?id=7"`, `status` to `200` and `elapsed` to `0.25`. A regular group `(?<user>\w+)` captures text: `user=(?<user>\w+)` sets `user`. Groups without a name don't capture. The processor fails when the pattern doesn't match.

 matches the end of that part. A match that takes over 100 ms counts as a failure (and is counted in `telltail.ingest.pipeline.processor.timeouts`). Patterns can be up to 2000 characters, and up to 20,000 with their named patterns expanded. Group names can't start with `_np`.

#### Named patterns

| Name | Matches | Captured as |
| --- | --- | --- |
| `int` | An integer: `42`, `-7` | number |
| `number` | A decimal number: `3.14`, `-2`, `1e6` | number |
| `word` | Letters, digits and `_` | text |
| `notspace` | Anything up to white space | text |
| `space` | Optional white space | text |
| `data` | Anything, as little as possible | text |
| `greedy` | Anything, as much as possible (the rest of the text) | text |
| `quoted` | A double-quoted string, quotes included | text |
| `ipv4` | An IPv4 address | text |
| `ipv6` | An IPv6 address (loosely) | text |
| `ip` | An IPv4 or IPv6 address | text |
| `hostname` | A host name: `api.example.com` | text |
| `host` | An IP address or host name | text |
| `uuid` | A UUID | text |
| `hex` | Hex digits, optionally after `0x` | text |
| `mac` | A MAC address | text |
| `email` | An email address | text |
| `path` | An absolute Unix or Windows path | text |
| `uri` | A URI with a scheme: `https://example.com/a?b=1` | text |
| `uripath` | A URI path and its query: `/orders?id=7` | text |
| `level` | A log level word: `INFO`, `warn`, `Error`, `notice`, ... | text |
| `iso8601` | An ISO 8601 date and time: `2026-12-07T10:30:00.123Z` | text |
| `httpdate` | A web access log time: `07/Dec/2026:10:30:00 +0000` | text |
| `syslogtime` | A BSD syslog time: `Dec  7 10:30:00` | text |

Names ignore case. A number pattern's capture is stored as a JSON number when it reads as one. Only `extract` stores numbers: `split` and `kv` always store text (`"200"`), so to get a number from them, extract it (`%{int:status}`) instead. `GET /api/pipelines/patterns` lists them with their regular expressions.

### split

Splits the text on `delimiter` into as many parts as there are `columns`: each part sets the column of its position (an empty column name skips that part), and the last column takes the rest of the text, delimiters included. With `trim`, white space around each part is removed. Values are text. The processor fails when there are fewer parts than columns; quotes aren't special.

`10.0.0.1 | GET | /orders` with delimiter `|` and the columns `client`, an empty name and `path` sets `client` and `path`.

A processor that fails sets none of its fields: when one part can't be stored (a NUL character in a built-in), the columns before it aren't set either. The same goes for `extract`'s captures.

### json

Parses the JSON object that starts at the first `{` of the text; text after the object is ignored, so `request done {"status":200} (cached)` works. Its keys become attributes (always attributes, even keys like `@m` or `level`), or, with `target`, the whole object becomes that one attribute. The processor fails when there is no `{`, the JSON isn't valid, or the object has more than 256 keys. Numbers are stored as JSON ingest stores them.

### kv

Parses `key=value` pairs. With no `pairSeparator`, pairs are separated by white space: `user=ada status=ok msg="hello world"` sets `user`, `status` and `msg` (a value may be double-quoted, with `\"` and `\\` inside). Words without the value separator are skipped. With a `pairSeparator` (`&`, `;`, `,`), keys and values are trimmed, so `a: 1; b: 2` works with `;` and `:`. `prefix` is put before each key (`kv.` makes `kv.user`). Values are text. At most 256 pairs are read; the processor fails when there are none.

### rename, remove and set

- **rename** moves `field`'s value to `to`, replacing what was there, and removes `field`. Moving an attribute to a built-in (`svc` to `@Service`) makes it the built-in; built-ins take text, so moving an object or array to one fails. `@Message`, `@MessageTemplate` and `@Level` can't be renamed away (they can't be missing): copy them with `set`.
- **remove** removes attributes, and the built-ins that may be missing (`@Exception`, `@Service`, `@Environment`, `@TraceId`, `@SpanId`).
- **set** sets `field` to `value` (a JSON string, number, boolean, or for an attribute any JSON value, up to 4000 characters; `null` isn't a value: use `remove`), or to the value of the field `copyFrom` (doing nothing when it's missing). Setting `@Level` normalizes it (`warn` becomes `Warning`). To set a field only when it's missing, give the processor the condition `not has(field)`.

When a plain-text event's message changes (its message template is its message, as for syslog and plain lines), the template changes with it, so the event type (`@EventType`) follows the new message. Setting `@MessageTemplate` sets the event type too.

### timestamp

Parses `field` and sets `@Timestamp` (and a new `@Id`, since ids are ordered by time), trying each of `formats` in turn:

| Format | Reads |
| --- | --- |
| `iso8601` | `2026-12-07T10:30:00Z`, `2026-12-07 10:30:00.5+01:00`, `2026-12-07` |
| `unix`, `unix_ms`, `unix_us`, `unix_ns` | Seconds, milliseconds, microseconds or nanoseconds since 1970 (seconds may have a fraction) |
| A .NET custom date and time format | `dd/MMM/yyyy:HH:mm:ss zzz` reads `07/Dec/2026:10:30:00 +0000`; `MMM d HH:mm:ss` reads a BSD syslog time |

A time without an offset is read in `timeZone` (an IANA id such as `Europe/Oslo`; UTC when not set). A custom format with a month but no year (`MMM d HH:mm:ss`) reads the time in the current year (in `timeZone`), or in the year before when that would put it more than a day in the future, so December's lines that arrive in January keep their year. When the current year puts it more than 300 days in the past, it is read in the next year if that isn't more than a day ahead: a line stamped `Jan 1 00:10:00` that arrives on December 31st from a clock a little ahead. A custom format with no date at all (`HH:mm:ss`) reads the time on the server's current date in `timeZone`, or on the day before or after when that is nearer now (a line from just before midnight that arrives just after it). The processor fails when no format reads the text, or the time is before 1970 or after 2149-06-06; the event keeps the time it had. One-letter standard formats aren't accepted: write the custom format.

### level

Reads `field` (default `@Level` itself) and sets `@Level`: the value is looked up in `mapping` (ignoring case; numbers as written, so `"30": "Information"` maps a numeric level), else read as a common spelling (`info`, `WARN`, `err`, `critical`, ...). Each mapping value must be a level name or spelling. The processor fails when the value is neither, leaving the level as it was.

```json
{ "type": "level", "field": "severity", "mapping": { "notice": "Information", "alert": "Fatal", "50": "Error" } }
```

## Global and key pipelines

There are two pipelines, run in turn on each event:

1. The **global** pipeline runs on every ingested event, from every format: CLEF and JSON over HTTP, OTLP over HTTP and gRPC, GELF over HTTP, the [syslog](/ingest/syslog) and [GELF](/ingest/gelf) listeners, and plugin inputs. Events the server makes itself, such as [HTTP check](/features/http-checks) results, aren't ingested and don't go through pipelines.
2. An **API key's** pipeline runs after it, on the events sent with that key, and sees what the global pipeline did. Use it for what one sender's format needs. Only keys that can send events have one: a revoked key, or one without the ingest permission, can't be given a pipeline (`409`).

Spans are never processed, only log events.

## When pipelines run

1. The key's or listener's **minimum level** drops events below it (the level as sent, before a pipeline changes it).
2. The key's or listener's **applied properties** are added, so conditions can test them.
3. **Parsing pipelines**, global then key.
4. [**Ingest filters**](/ingest/filters), global then key: they see the fields the pipelines extracted, so `status = 200` can drop what an `extract` processor parsed.
5. [**Redaction**](/ingest/redaction) masks or drops properties, extracted ones included.

So everything after ingest sees the parsed event: storage, live tail, [forwarding](/operations/forwarding) and alerts. Stored events aren't changed when a pipeline changes.

### Pipelines and redaction

Redaction runs after the pipelines and matches properties **by name**, so a pipeline decides which names values end up under:

- Built-ins (`@Message`, `@Exception`, `@Service`, ...) and attributes no rule matches are never redacted by name.
- Renaming a property moves its value out of the rules that match its name: `rename` `password` to `pw` stores the value unredacted.
- Copying a property (`set` with `copyFrom`) leaves the source where it was. Redaction scrubs the values of the properties it masks or drops out of the message, the exception and every text attribute, so `set` `pw` copying from `password` stores `pw` as `[REDACTED]`, as long as `password` is still there when redaction runs. A later processor that renames, removes or overwrites `password` (in the same pipeline or, after a global copy, in a key's pipeline) leaves the copy unredacted. Scrubbing also skips values under 3 characters, numbers stored as numbers, and values nested in objects.

Saving (and the test) warns about a `rename` or a `set` with `copyFrom` whose source the default rules (or, for a key's pipeline, the key's rules over them) mask or drop and whose destination they don't: the pipeline is saved, and the warning shows on that processor. For a copy, the warning says the copy is stored unredacted when a later processor renames, removes or overwrites the source (naming it: `processors[3]`, or for the global pipeline a key's), and otherwise that it is only redacted while the source is kept. Rename to a name a rule matches (`old_password`), or add a rule for the new name.

## Failures

A failing processor never drops the event and never fails the request. The event is kept as the processor found it, the attribute `PipelineError` is added (unless the processor ignores failures), and the next processor runs. `PipelineError` says which processor failed and why, by pipeline and position, such as:

```
global[2] extract: the pattern didn't match
```

Several failures on one event are joined with `; `. Find them with `has(PipelineError)`; later processors' conditions can test it too. Messages never quote the event's values. The attribute only holds this run's failures: a `PipelineError` the event arrived with (sent by a client, or parsed by a `json` processor) is replaced when a processor fails, never added to, so it can't be passed off as part of the pipeline's own; with no failure, it is stored as sent.

What fails: a pattern that doesn't match or times out, fewer parts than columns, no JSON object, no `key=value` pair, a time no format reads, a level that isn't one, and setting a built-in to an object or array. A field that is missing isn't a failure: the processor does nothing.

The pipelines have **250 ms per event** (the global and the key's pipeline together). Once that runs out, the processors left don't run on that event; it is stored as they left it and tagged `global[3]: time budget exceeded, it and later processors didn't run` (and counted in `telltail.ingest.pipeline.budget_exceeded`). With linear-time patterns capped at 64 KiB of text, a pipeline needs many slow processors to get there. The budget is per event, not per request: a batch can spend up to 250 ms × its number of events in the pipelines.

A condition that fails while testing an event counts as not matching (logged once per pipeline and processor). If a saved processor stops being valid (after an upgrade, say, or a time zone the node doesn't know), the server logs a warning once, naming the pipeline, the processor's position and setting (not its text), and skips that processor until it is fixed.

A processor saved by a newer version (during a rolling upgrade, or after rolling back) that this server can't read, because of a type it doesn't know or a setting its type doesn't have here, is handled the same way: the server logs it once and skips it, the rest of the pipeline runs, and ingest isn't affected. It never runs without the setting it doesn't know. It is kept: `GET` returns it with `raw` (the processor as stored, as JSON text), **Settings › Pipelines** shows it read-only, and saving the pipeline with it sent back unchanged keeps it exactly as it was (with a warning). It can be moved or removed, but only edited on a server that can read it. These warnings, and those about invalid processors, are logged again after the pipeline changes.

## Testing

**Test** in **Settings › Pipelines** runs the pipeline being edited, unsaved, on a sample: a line of text (the event's message, as plain-text ingest stores it) or an event as JSON (CLEF when it has `@t`, else [generic JSON](/ingest/http#generic-json)). For a key's pipeline the saved global pipeline runs first, as it would on that key's events. It shows the event before and after, and for each processor whether it ran (`applied`), had nothing to do (`nothing`: its field was missing), was skipped by its condition (`skipped`) or failed, with the fields it changed. Nothing is stored.

## Changes

Changes apply to new events within about 10 seconds on every node (at once on the node that saved them, and at once for key pipelines). Stored events are not changed.

## Limits

At most 50 processors in the global pipeline and 20 per key. Conditions up to 2000 characters, patterns as above, field names, delimiters, separators and time zones up to 200 characters; up to 64 columns, fields to remove, formats or mapping entries per processor.

Pipelines cost time on every event. Conditions skip events cheaply; prefer anchored patterns (`^...`) and specific named patterns (`word`, `notspace`, `int`) to `data` and `greedy` in the middle of a pattern; watch `telltail.ingest.pipeline.processor.duration`.

## Metrics

Meter `TellTail.Ingest`, each tagged `pipeline` (`global` or `key`), `processor` (its position) and `type`:

| Metric | Meaning |
| --- | --- |
| `telltail.ingest.pipeline.processor.runs` | Events the processor ran on (its condition matched, or it has none) |
| `telltail.ingest.pipeline.processor.matches` | Runs that did the processor's work (its pattern matched, its JSON parsed, ...) |
| `telltail.ingest.pipeline.processor.failures` | Runs that failed (tagged, unless the processor ignores failures) |
| `telltail.ingest.pipeline.processor.duration` | Seconds the processor took on one batch, its condition included (histogram) |
| `telltail.ingest.pipeline.processor.timeouts` | Runs whose pattern took over 100 ms (counted as failures too) |
| `telltail.ingest.pipeline.budget_exceeded` | Events whose 250 ms ran out in this pipeline (tagged `pipeline` only) |

Runs that are neither matches nor failures had nothing to do. The `pipeline=key` series add up every key's pipeline: they are counted by position and type, without the key, so `processor=0` is the first processor of whichever key's pipeline ran (this keeps the number of series bounded however many keys there are). Compare a key's processors with the test pane, or give a busy key's format its own position.

## API

```http
GET  /api/pipelines
PUT  /api/pipelines                  { "processors": [ { "type": "kv", "condition": "@Service = 'billing'" } ] }
PUT  /api/apikeys/{id}/pipeline      { "processors": [ { "type": "extract", "pattern": "^%{ip:client} " } ] }
GET  /api/pipelines/patterns
POST /api/pipelines/test             { "processors": [ ... ], "line": "user=ada took=12", "scope": "key", "keyId": 3 }
```

All are Admin only. Saves are audited (the audit log records the processors' types and count, not their settings); the test isn't (nothing is saved). Each processor is an object with `type`, `condition`, `ignoreFailure` and its type's settings, as named in the table above; responses leave out settings the type doesn't use. An invalid processor gets `400` with the error under `errors["processors[i].setting"]` (`processors[2].pattern`, `processors[0].type`). A save returns the pipeline and `warnings`, keyed the same way (a processor kept unread, a value moved out of redaction's reach; see [Pipelines and redaction](#pipelines-and-redaction)). A processor the server can't read comes with `raw`, a string holding its stored JSON (so large numbers and repeated names survive); send it back unchanged to keep it. Each saved one is kept once: sent twice, the second gets `400`. The test takes any `raw` (up to 64 KiB) and skips it. `PUT /api/apikeys/{id}/pipeline` answers `409` for a revoked key or one without the ingest permission. `GET /api/apikeys` returns each key's `pipeline`.

The test takes `processors`, a `line` or an `event` (one of them), `scope` (`global`, or `key` to run the saved global pipeline first) and, with `key`, an optional `keyId` whose redaction rules the warnings use. It returns `input` and `output` (events as `GET /api/events` returns them), `warnings` (as a save returns them) and `steps`: `{ pipeline, index, type, outcome, error, changes: [{ field, before, after }] }`, where `before` or `after` is null when the field was missing.
