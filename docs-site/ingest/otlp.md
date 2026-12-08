# OpenTelemetry (OTLP)

TellTail is an OTLP endpoint for **logs**, **traces**, **metrics** and (in development upstream) **profiles**. Point an OpenTelemetry SDK or Collector at it over HTTP or gRPC and send the API key as a header.

## OTLP/HTTP

- `POST /v1/logs`, `POST /v1/traces` and `POST /v1/metrics` on the main port (`5341`). Profiles go to `POST /v1development/profiles`, the path OTLP/HTTP exporters use while the signal is in development.
- Binary protobuf (`Content-Type: application/x-protobuf`) or OTLP/JSON (`application/json`), optionally `Content-Encoding: gzip`.
- Responses follow the OTLP/HTTP spec in the request's encoding: `200` with an export response (with `partial_success` when some records were rejected), or an error with a `google.rpc.Status` body: `400` malformed, `413` too large, `415` unsupported content type or encoding, `429`/`503` + `Retry-After` when the ingest queue is full or the server is stopping.

SDKs append `/v1/logs`, `/v1/traces` and `/v1/metrics` to a base endpoint, so give them the server root:

```sh
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5341
OTEL_EXPORTER_OTLP_HEADERS=Authorization=Bearer%20tt_...
OTEL_SERVICE_NAME=checkout
```

The space in `Bearer <token>` is written `%20`: header values in `OTEL_EXPORTER_OTLP_HEADERS` are URL-encoded.

A raw OTLP/JSON request, for testing:

```sh
curl -X POST http://localhost:5341/v1/logs \
  -H "Authorization: Bearer $TELLTAIL_KEY" -H "Content-Type: application/json" \
  -d '{"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"checkout"}}]},
       "scopeLogs":[{"logRecords":[{"timeUnixNano":"1764756000000000000","severityNumber":17,
       "body":{"stringValue":"Card declined"}}]}]}]}'
```

## OTLP/gRPC

- Port `4317`, plaintext HTTP/2 (put a gRPC-capable TLS proxy in front for TLS, or use an `https` URL with a configured certificate). With `Kestrel:Endpoints` configured, the listener is added to those endpoints.
- The logs, trace, metrics and profiles `Export` methods; gzip compression is supported.
- The API key goes in the `authorization` metadata (`Bearer tt_...`).
- `Ingest:OtlpGrpcUrl` sets the listener (default `http://*:4317`); an empty value turns gRPC ingest off. Docker images must publish the port (`-p 4317:4317`).

```sh
OTEL_EXPORTER_OTLP_PROTOCOL=grpc
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
OTEL_EXPORTER_OTLP_HEADERS=Authorization=Bearer%20tt_...
```

Status codes: malformed request → `INVALID_ARGUMENT`; too large → `RESOURCE_EXHAUSTED`; queue full or stopping → `UNAVAILABLE` (exporters retry); missing or invalid key → `UNAUTHENTICATED`; key without ingest permission → `PERMISSION_DENIED`.

## OpenTelemetry Collector

```yaml
receivers:
  otlp:
    protocols:
      grpc:
      http:

exporters:
  otlphttp/telltail:
    endpoint: http://telltail:5341
    headers:
      Authorization: Bearer ${env:TELLTAIL_KEY}

service:
  pipelines:
    logs:
      receivers: [otlp]
      exporters: [otlphttp/telltail]
    traces:
      receivers: [otlp]
      exporters: [otlphttp/telltail]
    metrics:
      receivers: [otlp]
      exporters: [otlphttp/telltail]
```

For gRPC use the `otlp` exporter with `endpoint: telltail:4317` and `tls: { insecure: true }`. For a profiles pipeline see [Profiles](/features/profiles#from-an-opentelemetry-collector).

## How OTLP maps to events

| OTLP | TellTail |
| --- | --- |
| Severity number (else severity text) | `@Level`: TRACE → `Verbose`, DEBUG → `Debug`, INFO → `Information`, WARN → `Warning`, ERROR → `Error`, FATAL → `Fatal` |
| Body | `@Message`. A string body is also the template, rendered with the attributes; a .NET `{OriginalFormat}` attribute or, failing that, a `message_template.text` attribute, when present, is the template |
| Time | `@Timestamp`; falls back to observed time, then the time received |
| Attributes | Properties |
| `exception.stacktrace` attribute | `@Exception` |
| Trace id, span id | `@TraceId`, `@SpanId` (lowercase hex). Trace ids must be 16 bytes and span ids 8; OTLP/JSON sends them as hex (base64 is rejected with `400`) |
| Resource attributes | `@Resource.<key>`; `service.name` → `@Service`; `deployment.environment.name` (or the older `deployment.environment`) → `@Environment` |
| Scope name and version, event name | Properties `otel.scope.name`, `otel.scope.version`, `event.name` |

Spans map the same way for service, environment and resource; see [Traces](/features/traces) for span fields. Metrics: see [How OTLP maps to metrics](#how-otlp-maps-to-metrics). Records that can't be stored (for example text containing NUL characters, ids of the wrong length, or a time after 2149-06-06) are rejected and counted in `partial_success`.

## How OTLP maps to metrics

Each data point is stored with its metric's name, description, unit and type, its time and start time (unknown when not given or after the point's time), its attributes, and the resource (`service.name` → `@Service`, `deployment.environment.name` or `deployment.environment` → `@Environment`) and scope (name and version) it came from. Query them in the [metrics explorer](/features/metrics) or with [metric queries](/query/reference#metric-queries).

| OTLP | TellTail |
| --- | --- |
| Gauge | `gauge`: each point's value |
| Sum | `sum`: the value, its temporality (delta or cumulative) and whether it is monotonic |
| Histogram | `histogram`: count, sum, min, max, the explicit bounds and bucket counts, and the temporality |
| Exponential histogram | Stored as a `histogram` with explicit bounds at every bucket edge: each exponential bucket becomes one bucket (negative buckets, the zero bucket from `-zero_threshold` to `zero_threshold`, or from 0 when there are no negative buckets so low percentiles aren't negative, then positive ones), with empty buckets below the lowest edge, in the gaps around the zero bucket and above the highest edge, so its precision is the histogram's scale. With a zero threshold of 0 the zero count is in the bucket ending at 0. An outermost edge past the largest double is left out (that bucket is unbounded); a point with a bucket that starts past it is rejected |
| Summary | **Rejected**, counted in `partial_success`; configure the SDK or Collector to send histograms instead |

Integer values are stored as doubles (exact up to 2^53). A point without a time is stored at the time received; one without a start time has an unknown start (cumulative resets are then only detected by a monotonic value dropping). Points flagged as having no recorded value are skipped (they still count toward a request's [record limit](#limits)). Rejected and counted in `partial_success`: points without a value, with a value (or histogram sum, min or max) that isn't a finite number, histograms whose bucket counts don't match their bounds or whose bounds aren't finite and increasing, histograms with more than 1024 buckets, histograms whose count, or bucket counts added up, are over 2^63 - 1, histograms whose bucket counts (with an exponential histogram's zero count) don't add up to their count, and exponential histograms whose zero threshold is negative or not a finite number, or with a bucket that starts past the largest double (the error names the bucket).

Metric data points share the ingest queue, request limits, [API key settings](/ingest/#api-keys) (applied properties and the key id; a key's minimum level doesn't apply) and [redaction](/ingest/redaction) with logs and spans. [Parsing pipelines](/ingest/pipelines) and [ingest filters](/ingest/filters) are for events only.

## How OTLP maps to profiles

Profiles use the request's shared dictionary (strings, functions, locations, stacks, links, attributes): every sample is resolved through it into a stack of function names, stored as described in [How samples are stored](/features/profiles#how-samples-are-stored).

| OTLP | TellTail |
| --- | --- |
| Profile `sample_type` (type and unit) | The profile type, e.g. `cpu` `nanoseconds`. A profile without one is rejected |
| Sample `stack_index` → locations → lines | The stack, root first: each line's function name (inlined functions are frames of their own); a location without lines is its mapping's file name and address. Each stack is resolved once per request, keeping the 1024 frames nearest the root |
| Sample values | Added up; a sample with timestamps and no values counts one per timestamp. A sample with a negative value, or whose values add up past 2^53, is dropped and counted in `partial_success`'s message |
| Sample `link_index` | The sample's trace and span ids (for [View profile](/features/profiles#from-a-trace)) |
| Profile and sample attributes | Labels (a sample's win); `trace_id`/`span_id` attributes link like a link |
| `time_unix_nano`, `duration_nano` | When the profile started and how long it ran; no time: the time received |
| `profile_id` | Kept to count profiles when it is 16 bytes; generated when empty, all zero or another length |
| `original_payload` with `original_payload_format` `pprof` | Read as pprof when the profile has no samples of its own |
| Resource attributes | `service.name` → service, `deployment.environment.name` (or `deployment.environment`) → environment, the rest kept with each sample |

A profile with a reference past the end of a dictionary table, a malformed `original_payload`, a sample type or unit longer than 256 characters, a stack whose values add up past 2^53, or one that [expands past what the request may store](/features/profiles#limits), is rejected whole and counted in `partial_success` (`rejected_profiles`); the request's other profiles are kept. The request's `original_payload`s are unzipped under one budget, the request body limit (30 MB by default): a payload past what is left is rejected. OTLP/JSON requests follow the same rules as for logs and traces (ids in hex).

### Protocol versions

The profiles protocol is still in development upstream (`v1development`): its messages change between releases, and the path moves to `/v1/profiles` once it is stable. TellTail implements one version at a time, currently that of opentelemetry-proto 1.11.1, and says in the [changelog](https://github.com/ODumpling/telltail/blob/main/CHANGELOG.md) when it moves to another. A client built on another version may send fields TellTail reads differently or not at all, so keep the Collector or profiler on a release that uses the same version (or send pprof, which doesn't change).

## Limits

The request body limit is the server's request body limit (`Kestrel:Limits:MaxRequestBodySize`, 30 MB by default, or over HTTP a [public key](/ingest/browser)'s cap when lower; public keys can't use gRPC). It applies to the body once decompressed too, over HTTP and gRPC, so lowering it also bounds what a gzipped request expands to. With the server's limit removed, OTLP/HTTP still stops decompressing at 30 MB, and gRPC has no limit.

A request with more records (log records, spans or metric data points) than `Ingest:QueueCapacity` is refused as a whole, `413` (gRPC `RESOURCE_EXHAUSTED`). The records are counted on the request's encoded bytes before it is parsed, so a small, highly compressible request of many tiny records is refused without being parsed. (A protobuf request is read through on its bytes first whatever its size, and one that doesn't read as the message, a field of wire type 6 or 7 included, is refused with `400`, gRPC `INVALID_ARGUMENT`.) Records count as sent:
- records rejected in `partial_success` count;
- a span repeated in the request counts each time;
- data points of every metric type count, as do points flagged as having no recorded value, which aren't stored.

Profiles are parsed first, then refused at the first sample past the limit as their rows are built.

Fields the server doesn't know are dropped as they are read. A request within the record limit is parsed whole before its records are converted, so what it takes in memory is bounded by its size: at most `Ingest:OtlpMaxExpansion` (20 by default) times its decompressed body, or 64 MiB, whichever is more. The server works this out on the request's bytes before it parses it, by the message types the request holds:
- each message counts the object it is parsed into (40 to 200 bytes, by its type);
- each string counts twice its length, and each byte string its length;
- each repeated field counts the array its values are kept in (room for 8, doubling as it fills);
- OTLP/JSON counts its message the same way, plus 32 bytes for each property name and value.

A request past it is refused as a whole before it is parsed, `413` (gRPC `RESOURCE_EXHAUSTED`), and it applies to profiles too. Real telemetry sent as protobuf takes 4 to 17 times its size: an SDK's logs and spans about 6, metrics 5 to 12, and records of many one-letter attributes with integer values the most. OTLP/JSON takes less, as it is larger to send. Many tiny nested values take far more. An empty attribute, span event, link, exemplar, array value or profile sample is 2 bytes of protobuf and 50 to 160 bytes parsed, 25 to 80 times. So a 28 MB request of 14 million empty attributes, which took 940 MB to parse, is refused having allocated next to nothing, and no request within the default 30 MB body limit can hold more than about 600 MB once parsed. If a client is refused, have it send smaller requests, or raise the setting (`0` turns the check off).

Parsing allocates more than the parsed request holds, for the collector to reclaim:
- the arrays a repeated field outgrows, up to as much again;
- for OTLP/JSON, the rewritten body (about its size), and short-lived text and tokens of up to about 50 bytes for each byte of it.

