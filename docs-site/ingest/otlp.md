# OpenTelemetry (OTLP)

TellTail is an OTLP endpoint for **logs** and **traces** (metrics are not accepted). Point an OpenTelemetry SDK or Collector at it over HTTP or gRPC and send the API key as a header.

## OTLP/HTTP

- `POST /v1/logs` and `POST /v1/traces` on the main port (`5341`).
- Binary protobuf (`Content-Type: application/x-protobuf`) or OTLP/JSON (`application/json`), optionally `Content-Encoding: gzip`.
- Responses follow the OTLP/HTTP spec in the request's encoding: `200` with an export response (with `partial_success` when some records were rejected), or an error with a `google.rpc.Status` body: `400` malformed, `413` too large, `415` unsupported content type or encoding, `429`/`503` + `Retry-After` when the ingest queue is full or the server is stopping.

SDKs append `/v1/logs` and `/v1/traces` to a base endpoint, so give them the server root:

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
- The logs and trace `Export` methods; gzip compression is supported.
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
```

For gRPC use the `otlp` exporter with `endpoint: telltail:4317` and `tls: { insecure: true }`.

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

Spans map the same way for service, environment and resource; see [Traces](/features/traces) for span fields. Records that can't be stored (for example text containing NUL characters, ids of the wrong length, or a time after 2149-06-06) are rejected and counted in `partial_success`.

## Limits

The request body limit is the server's request body limit (30 MB by default); over gRPC it applies to the decompressed message. A request with more records than `Ingest:QueueCapacity` is refused.
