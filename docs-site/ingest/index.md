# Sending data

TellTail accepts structured log events, trace spans, metrics and profiles over these endpoints:

| Format | Endpoint | Signals |
| --- | --- | --- |
| [CLEF](/ingest/http#clef) (newline-delimited compact JSON) | `POST /ingest/clef`, `POST /api/events/raw` | Logs |
| [Generic JSON](/ingest/http#generic-json) | `POST /api/ingest/json` | Logs |
| [OTLP over HTTP](/ingest/otlp#otlp-http) (protobuf or JSON) | `POST /v1/logs`, `POST /v1/traces`, `POST /v1/metrics`, `POST /v1development/profiles` | Logs, traces, metrics, profiles |
| [OTLP over gRPC](/ingest/otlp#otlp-grpc) | port `4317` | Logs, traces, metrics, profiles |
| [pprof](/features/profiles#sending-pprof) (`profile.proto`, gzipped or not) | `POST /ingest/pprof` | Profiles |
| [Syslog](/ingest/syslog) (RFC 5424, RFC 3164) | UDP, TCP or TLS ports you configure (off by default; no API key) | Logs |
| [GELF](/ingest/gelf) (GELF 1.1 JSON) | `POST /ingest/gelf`; UDP (compressed, chunked), TCP or TLS ports you configure (off by default; no API key) | Logs |

TellTail can also pull logs from where they already are:

| Source | Reads | Signals |
| --- | --- | --- |
| [Kafka](/ingest/kafka) (and compatible brokers) | Topics you configure, as a consumer group: JSON or CLEF lines, text, or OTLP log requests (off by default; optional API key) | Logs |
| [Object storage](/ingest/object-storage) (S3 and compatible services) | New objects under a bucket prefix you configure: JSON or CLEF lines or text, plain or gzipped (off by default; optional API key) | Logs |

Every format ends up as the same event model, so queries, alerts and dashboards don't care how an event arrived.

Web pages send logs and traces straight from the browser with a [public API key](/ingest/browser), bound to the pages' origins and rate limited.

For applications that only write log files, and for the systemd journal and the Windows event log, run the [log shipping agent](/ingest/agent) next to them: it reads them and sends them over OTLP or CLEF.

## The event model

| Field | Query as | Notes |
| --- | --- | --- |
| Timestamp | `@Timestamp` | When the event happened (UTC), from 1970 up to 2149-06-06 (the range every storage backend can keep); other times are rejected. Defaults to the time it was received when the format allows it to be missing |
| Level | `@Level` | One of `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`. Common spellings are normalized (`info`, `WARN`, `err`, `critical`, `trc`, ...); unknown values are kept as sent. A missing level is `Information` |
| Message | `@Message` | The rendered message |
| Message template | `@MessageTemplate` | The template before rendering (`User {UserId} signed in`); the message itself when none is sent |
| Event type | `@EventType` | A 32-bit hash of the template, so all events from one log statement share it |
| Pattern | `@Pattern` | The event's [log pattern](/features/log-patterns): its template, or its message with what varies masked, as a key |
| Exception | `@Exception` | Exception text, if any |
| Service, environment | `@Service`, `@Environment` | Which service emitted it, and where |
| Trace and span ids | `@TraceId`, `@SpanId` | Link the event to a [trace](/features/traces) |
| Id | `@Id` | A UUID assigned on arrival |
| Properties | `Name`, `A.B` | Any other fields: strings, numbers, booleans, objects and arrays, kept as JSON (see [numbers](#numbers)) |
| Resource | `@Resource.<key>` | Text attributes of the emitting process (OTLP resource attributes, or JSON `resource`) |

### Numbers

Numbers are kept as sent, with three exceptions that keep every storage backend alike:

- A number beyond the 64-bit floating-point range (such as `1e400`) is stored as the largest finite number of its sign (`±1.7976931348623157E+308`).
- A whole number written as a floating-point number from 2^53 in size up to the 64-bit integer range (such as `1.2e17` or `9223372036854775808.0`) is stored as that number's exact integer (`120000000000000000`). Applies to OTLP double attributes too.
- On ClickHouse, an integer beyond the 64-bit integer range (above 18446744073709551615 or below -9223372036854775808) is stored as its nearest 64-bit floating-point value, because ClickHouse's JSON functions can't read it. The embedded store keeps its digits.

Queries compare numbers as 64-bit floating point (see [values](/query/reference#values)).

## API keys

By default every ingest request needs an API key (`Ingest:RequireApiKey=true`). Admins manage keys under **Settings › API keys**. The token (`tt_...`) is shown once when the key is created; only its SHA-256 hash is stored.

Send it in either header:

```http
Authorization: Bearer tt_...
```

```http
X-Seq-ApiKey: tt_...
```

The second one is the compat API key header that existing CLEF logging clients send. OTLP exporters send the same headers (as gRPC metadata over gRPC).

For clients that can't set headers, ingest endpoints also take the key as a query parameter:

```http
POST /ingest/clef?apiKey=tt_...
```

Headers win when both are sent. Prefer a header where you can: URLs end up in proxy and access logs. Read endpoints never take a key from the query string.

Each key has:

- **Permissions**: `Ingest events` (send to the ingest endpoints) and/or `Read events` (call `GET /api/events`, `/api/events/{id}`, `/api/query`, `/api/traces` and `/api/properties` without signing in).
- **Minimum level** (optional): events below it are dropped on arrival. CLEF responses report it as `MinimumLevelAccepted` so clients that support it raise their own level. Doesn't apply to spans.
- **Applied properties** (optional): name/value pairs added to every event, span and metric data point sent with the key, overriding properties of the same name.
- **Redaction rules** (optional): see [Redaction](/ingest/redaction).
- **Parsing pipeline** (optional): processors that extract fields from the key's events, after the global pipeline; see [Parsing pipelines](/ingest/pipelines).
- **Ingest filters** (optional): TQL filters that drop the key's events, after the global ones; see [Ingest filters](/ingest/filters).

A key is **secret** (the default: for servers, agents and scripts) or **public**: made for web pages, ingest only, used only from the origins it lists, and rate limited. See [Browser apps](/ingest/browser).

A missing, unknown or revoked key gets `401`; a key without ingest permission gets `403`, and so does a public key from an origin it doesn't allow. A key that is sent is always checked, even when `Ingest:RequireApiKey` is `false`.

## Delivery and back-pressure

A request gets its response only after its events are durably stored. Requests are queued and written in batches:

| Response | Meaning |
| --- | --- |
| `200` / `201` | Stored |
| `400` | Invalid request. CLEF: lines were rejected and none was valid (otherwise valid lines are stored and the rest counted; an empty body is `201`). JSON: any invalid event (none stored). OTLP: undecodable body (records rejected while converting are counted in a `200`'s `partial_success`) |
| `413` | The request is larger than the server accepts: by default 30 MB of body, or more records (events, spans, metric data points, profile samples) than `Ingest:QueueCapacity`. None of it is stored. Records count before a key's minimum level or [ingest filters](/ingest/filters) drop any. OTLP logs, traces and metrics are counted on the request's bytes before it is parsed, as sent, records it would reject included ([details](/ingest/otlp#limits)). An OTLP request is also refused, on its bytes, when it would take more memory once parsed than `Ingest:OtlpMaxExpansion` allows (20 times its decompressed body, at least 64 MiB; [details](/ingest/otlp#memory-while-parsing)), counted in `telltail.ingest.requests.too_large_to_parse`. A JSON array is counted on the body before its document or any event is built. CLEF stops at the first valid event past the limit, without reading the rest (invalid lines don't count). Profiles stop at the first sample past it. Each refusal for too many records is counted in `telltail.ingest.requests.too_many_records` (a body over the size limit is not) |
| `429` + `Retry-After` | The ingest queue is full, or a rate limit (`Ingest:MaxRecordsPerSecond`, `Ingest:MaxBytesPerSecond`; title "Ingest rate limit reached") is used up; retry after the given seconds |
| `503` | The server is shutting down |
| `507` | The store holds its limit (`Storage:MaxBytes`); nothing is stored until retention makes room. The agent and event forwarding keep their data and try again; most OTLP exporters drop it |

Tune the queue with the `Ingest:*` [settings](/reference/configuration#ingest).

**Rate limits.** `Ingest:MaxRecordsPerSecond` and `Ingest:MaxBytesPerSecond` (both off by default) cap what a node takes in each second, for example for each [tenant](/operations/tenants#limits). A request is let in while the allowance isn't used up and then takes its whole size from it, so a request larger than one second's allowance gets in, and the requests after it wait: `429` with `Retry-After` set to how long the allowance takes to recover (1 to 60 seconds), gRPC `UNAVAILABLE`; one that arrives while the allowance is used up is refused before its body is read or parsed (one let in alongside others that use the allowance up first is refused once parsed, its bytes counted). Bytes are counted as sent (compressed), over HTTP and gRPC; records over every path. Syslog and GELF listeners, Kafka and object storage inputs and plugins don't get a `429`: they wait, as for a full queue, and try again every `Ingest:RetryAfter`, so a busy input can take the allowance back before an HTTP client that waits out its `Retry-After`. Refusals are counted in `telltail.ingest.requests.throttled`, tagged `limit` (`records` or `bytes`). A public key's request they refuse still counts against the key's own per-minute limits (`Ingest:Browser:*`), which are checked first.
