<img src="assets/icon.svg" width="64" height="64" alt="">

# TellTail

Self-hosted structured logs and traces. One process, one data folder. Send logs over HTTP or OpenTelemetry, search them with a small query language, and get alerted when something breaks.

## Features

- **Ingest**: CLEF and JSON over HTTP, OpenTelemetry logs and traces over HTTP or gRPC. API keys with per-key minimum level, applied properties and redaction rules.
- **Query**: TQL filters with typed comparisons, text search and nested properties; aggregates with `group by` and time buckets.
- **Traces**: span list filtered by TQL, waterfall view, log ↔ trace navigation.
- **Watch**: live tail, saved signals, dashboards of aggregate panels, HTTP health checks, alerts to email, Slack, Teams or a signed webhook.
- **Plugins**: add inputs, forwarding outputs and alert notifiers as separate processes in any language (newline-delimited JSON-RPC over stdio), with a .NET SDK.
- **Run it your way**: Docker, a Linux or Windows service package, or several nodes on ClickHouse, PostgreSQL and Redis (Compose or Helm). Embedded mode keeps events in DuckDB + Parquet and metadata in SQLite.
- **Operations**: retention and compaction, online migration to ClickHouse, OIDC sign-in, roles, audit log, and [several isolated tenants](docs-site/operations/tenants.md) in one server.

## Quick start

Needs Docker. There is no published image yet, so build it:

```sh
git clone https://github.com/ODumpling/telltail.git
cd telltail
docker build --pull -t telltail .
docker run -d --name telltail -p 5341:80 -p 4317:4317 -v telltail:/data telltail
```

- `5341`: web UI, API and HTTP ingest
- `4317`: OpenTelemetry gRPC ingest
- `/data`: everything TellTail stores

Open <http://localhost:5341>, create the admin account, then create an API key under **Settings › API keys** and send an event:

```sh
curl -X POST http://localhost:5341/ingest/clef \
  -H "Authorization: Bearer $TELLTAIL_KEY" \
  --data-binary '{"@t":"2026-12-03T10:00:00Z","@l":"Error","@mt":"Payment {OrderId} failed after {Elapsed} ms","OrderId":"A-17","Elapsed":812}'
```

Find it in **Events**:

```
@Level = 'Error' and Elapsed > 500
select count(*) group by time(1h), @Level
```

Full walkthrough: [Quick start](docs-site/guide/getting-started.md).

## Documentation

| Topic | |
| --- | --- |
| [Install](docs-site/guide/install.md) | Docker, systemd, Windows service, from source, reverse proxy |
| [Ingest](docs-site/ingest/index.md) | [HTTP](docs-site/ingest/http.md), [OpenTelemetry](docs-site/ingest/otlp.md), [examples](docs-site/ingest/examples.md), [redaction](docs-site/ingest/redaction.md) |
| [Query language](docs-site/query/index.md) | [TQL reference](docs-site/query/reference.md) |
| Features | [Traces](docs-site/features/traces.md), [live tail & signals](docs-site/features/live-tail-signals.md), [dashboards & alerts](docs-site/features/dashboards-alerts.md), [HTTP checks](docs-site/features/http-checks.md), [plugins](docs-site/features/plugins.md) |
| Operations | [Security](docs-site/operations/security.md), [retention](docs-site/operations/retention.md), [scaling](docs-site/operations/scaling.md), [tenants](docs-site/operations/tenants.md), [migration](docs-site/operations/migration.md) |
| Reference | [Configuration](docs-site/reference/configuration.md), [HTTP API](docs-site/reference/api.md), [writing plugins](docs-site/reference/plugin-authoring.md) |

Run the docs site locally: `pnpm -C docs-site install && pnpm -C docs-site dev`.

## Development

Needs the .NET SDK pinned in `global.json`, Node and pnpm.

```sh
pnpm -C web install
dotnet run --project src/TellTail.AppHost        # server + Vite dev server (Aspire)
dotnet test                                      # .NET tests
pnpm -C web test && pnpm -C web lint && pnpm -C web typecheck
dotnet publish src/TellTail.Server -c Release -o out   # also builds the web UI
```

Layout:

- `src/TellTail.Server`: ASP.NET Core host, API, auth, ingest pipeline, serves the SPA
- `src/TellTail.Query`: TQL lexer, parser and SQL translation
- `src/TellTail.Ingest`: CLEF, JSON and OTLP parsers
- `src/TellTail.Storage.Embedded` / `src/TellTail.Storage.ClickHouse`: event stores
- `src/TellTail.Data`: metadata store (SQLite or PostgreSQL)
- `src/TellTail.Alerts`: alert rules, evaluator, notifiers
- `web/`: React 19 + TypeScript UI
- `packaging/`: service packages, Docker, Helm, scaled Compose
- `bench/`: benchmarks and load tests

## License

[MIT](LICENSE)
