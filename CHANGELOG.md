# Changelog

Notable changes, newest first. Breaking changes are marked **Breaking**.

## Unreleased

### Changed

- **Breaking:** the ingest counters `telltail.ingest.events.committed` and `telltail.ingest.events.failed` are now `telltail.ingest.records.committed` and `telltail.ingest.records.failed`. They count log events and spans (split by the `signal` tag, `logs` or `traces`), so the old names were misleading. Update dashboards and alerts that use them.
- CLEF `@t` and JSON `timestamp` accept ISO 8601 only. Values with extra text, such as `2026-12-03 Thursday`, are rejected.
- OTLP/JSON trace and span ids must be hex. A base64 id is rejected with `400`. A log record or span link whose ids are the wrong length (trace ids are 16 bytes, span ids 8) is rejected.
- A JSON number beyond the 64-bit floating-point range is stored as the largest finite number of its sign on every storage backend. Before, the embedded store kept it as infinity and ClickHouse clamped it.
- A whole number written as a floating-point number of 2^53 or more in size, inside the 64-bit integer range (such as `1.2e17`), is stored as its exact integer, so ClickHouse and the embedded store read the same value.
- `group by` and `count(distinct ...)` treat equal numbers as one value: `1`, `1.0` and `1e0` form one group, with the same key on every storage backend.
- The trace list summarizes a span that was sent more than once from its first stored copy, like the trace view.
- A span repeated within one OTLP request is stored once.
- Redaction rules also apply to resource attributes, and to the service and environment taken from them.

### Fixed

- Trace durations no longer overflow for spans after the year 2262.
- The web app shows integers beyond 2^53 exactly in event properties and aggregate results, where the browser supports it.
