# CLEF and JSON over HTTP

Two HTTP formats for log events. Both need an [API key](/ingest/#api-keys) unless keys are optional on your server.

## CLEF

CLEF (compact log event format) is newline-delimited JSON: one event object per line. Many structured logging libraries can write it directly.

```sh
curl -X POST http://localhost:5341/ingest/clef \
  -H "Authorization: Bearer $TELLTAIL_KEY" \
  --data-binary @- <<'EOF'
{"@t":"2026-12-03T10:00:00Z","@mt":"User {UserId} signed in from {Ip}","UserId":42,"Ip":"10.0.0.7"}
{"@t":"2026-12-03T10:00:01Z","@l":"Error","@mt":"Payment {OrderId} failed","OrderId":"A-17","@x":"System.Exception: boom"}
EOF
```

- Endpoints: `POST /ingest/clef` and `POST /api/events/raw` (the path existing CLEF clients post to). They behave the same.
- Any content type is accepted.
- Field names are case-sensitive:

| Field | Meaning |
| --- | --- |
| `@t` | Timestamp, ISO 8601: a date, optionally `T` (or a space) and `hh:mm[:ss[.fraction]]`, then an optional `Z` or `±hh[:mm]` offset (none = UTC), from 1970 up to 2149-06-06. Anything else is rejected. **Required** |
| `@m` | Rendered message |
| `@mt` | Message template; `{Name}` holes are filled from the event's properties when `@m` is missing |
| `@l` | Level; missing = `Information` |
| `@x` | Exception text |
| `@i` | Event type: a 32-bit number, or a hex string. Missing = hash of the template |
| `@r` | Client renderings of the template's formatted tokens (those with a `:format`), in order. Used only when `@m` is missing and the count matches those tokens; otherwise the line is still accepted and the server renders the whole message itself |
| `@tr`, `@sp` | Trace id and span id |
| anything else | A property. A name starting with `@@` is stored with a single `@` |

An event needs `@m` or `@mt`.

**Response.** `201` with counts, even when some lines were rejected; `400` (same body) only when lines were sent and none was valid. The first 100 line errors are listed (1-based line numbers); `rejected` counts them all.

```json
{"MinimumLevelAccepted":null,"ingested":2,"rejected":0,"errors":[]}
```

`MinimumLevelAccepted` is the API key's minimum level, or `null`.

### Message templates

`{Name}` holes are replaced with property values. `{@Name}`, `{$Name}` and `{Name,alignment:format}` work too: formats apply to numbers and ISO 8601 dates (invariant culture), and `:j` renders JSON. Top-level strings render unquoted, objects as `Type { A: 1, B: "x" }` (type from `$type`), arrays as `[1, 2]`. <code>&#123;&#123;</code> and <code>&#125;&#125;</code> are literal braces; unknown names stay as written.

## Generic JSON

For anything that can POST JSON: a JSON **array** of event objects.

```sh
curl -X POST http://localhost:5341/api/ingest/json \
  -H "Authorization: Bearer $TELLTAIL_KEY" \
  -H "Content-Type: application/json" \
  -d '[{"timestamp":"2026-12-03T10:00:03Z","level":"warn","messageTemplate":"Disk {Mount} is {Used}% full",
        "service":"worker","environment":"prod","Mount":"/var","Used":91,
        "resource":{"host.name":"box-1"}}]'
```

Recognized fields (case-insensitive):

| Field | Meaning |
| --- | --- |
| `timestamp` | ISO 8601, same forms as CLEF `@t`; missing = time received |
| `level` | Level; missing = `Information` |
| `message` | Rendered message |
| `messageTemplate` | Template; rendered from the properties when `message` is missing |
| `exception` | Exception text |
| `service`, `environment` | `@Service`, `@Environment` |
| `traceId`, `spanId` | Trace and span ids |
| `properties` | An object whose keys become properties |
| `resource` | An object of resource attributes (`@Resource.<key>`); non-string values are stored as their JSON text |
| anything else | A property |

An event needs `message` or `messageTemplate`.

**Response.** All or nothing: `200` with `{"ingested": n}`, or `400` naming the first invalid event (`errors["[3]"]`) and storing none. The body must be an array, even for one event. A `Content-Type` that isn't JSON, or whose `charset` isn't a known encoding, is `415`.
