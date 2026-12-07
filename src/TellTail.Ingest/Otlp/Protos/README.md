# Vendored protos

Unmodified copies, compiled by `Grpc.Tools` (see `TellTail.Ingest.csproj`). Apache License 2.0, headers kept.

- `opentelemetry/proto/**` — [open-telemetry/opentelemetry-proto](https://github.com/open-telemetry/opentelemetry-proto) `v1.11.1`. Logs, traces, metrics and profiles (`logs/v1`, `trace/v1`, `metrics/v1`, `profiles/v1development`, `collector/{logs,trace,metrics}/v1`, `collector/profiles/v1development`); add other signals' files from the same tag. Profiles are still in development upstream: their messages change between releases, so update them only together with `OtlpProfileNormalizer` (and its tests), and note the change in the changelog, as clients built on the older version stop matching.
- `google/rpc/status.proto` — [googleapis/googleapis](https://github.com/googleapis/googleapis) `ebd1d23`. OTLP error response body.
