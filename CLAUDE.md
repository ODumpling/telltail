# TellTail

Self-hosted structured logging + tracing server. .NET 10 backend, React 19 SPA.

How features work: the docs site (`docs-site/`: TQL, API, config, operations) and the doc comments on the main types. This file holds only commands, conventions and gotchas.

## Layout

- `src/TellTail.Server` — ASP.NET Core host: minimal APIs, auth, ingest pipeline, background jobs, serves the SPA from `wwwroot`
- `src/TellTail.Core` — domain types and store abstractions (no ASP.NET deps)
- `src/TellTail.Query` — TQL (zero deps): lexer → Pratt parser → AST → `SqlTranslator` + `ISqlDialect`
- `src/TellTail.Ingest` — format parsers → `LogEvent`; vendored OTLP protos in `Otlp/Protos` (see its README)
- `src/TellTail.Shipping` — durable on-disk queue, CLEF/OTLP encoding, HTTP sender and log line parsing shared by event forwarding (Server), the agent and the CLI
- `src/TellTail.Agent` — log shipping agent (files, journal, event log → buffer → OTLP/CLEF); packaged from `packaging/agent`, `Dockerfile.agent`
- `src/TellTail.Cli` — `telltail` command-line client (System.CommandLine; login/profiles, search, tail, query, ingest, resource CRUD); `CliHost` is the seam tests swap (`CliTests`)
- `src/TellTail.Storage.Embedded` — DuckDB hot tables + Parquet segments
- `src/TellTail.Storage.ClickHouse` — ClickHouse store
- `src/TellTail.Data` — EF Core metadata store (SQLite or Postgres)
- `src/TellTail.Migration` — `migrate metadata|events` commands
- `src/TellTail.Alerts` — alert rules, evaluator, notifiers
- `src/TellTail.ServiceDefaults` · `src/TellTail.AppHost` (Aspire dev)
- `tests/` — `TellTail.Query.Tests` (golden TQL), `TellTail.Ingest.Tests`, `TellTail.Agent.Tests`, `TellTail.IntegrationTests` (xUnit v3, `WebApplicationFactory`)
- `web/` — Vite + React 19 + TS, TanStack Router/Query, Tailwind v4 + shadcn/ui
- `docs-site/` (VitePress) · `packaging/` (service packages, Docker, Helm, scaled compose) · `bench/`

## Commands (from repo root)

- Dev (server + web): `dotnet run --project src/TellTail.AppHost` (ClickHouse: `-- --ClickHouse=true`)
- Build: `dotnet build` · `pnpm -C web build` (outputs to `src/TellTail.Server/wwwroot`, gitignored). `-c Release` builds the web app too (skip: `-p:SkipWebBuild=true`)
- Test: `dotnet test` · `pnpm -C web test`
- Lint / typecheck: `pnpm -C web lint` · `pnpm -C web typecheck` (.NET: warnings are errors)
- Web deps: `pnpm -C web install` (pnpm only)
- Release run: `dotnet run -c Release --project src/TellTail.Server --no-launch-profile --urls http://127.0.0.1:5136` · publish: `dotnet publish src/TellTail.Server -c Release -o out`
- Bench (outside `dotnet test`): `dotnet run -c Release --project bench/TellTail.Benchmarks -- --filter '*' --job short`; see `bench/BASELINE.md`
- Docs site: `pnpm -C docs-site dev` · `pnpm -C docs-site build && pnpm -C docs-site check-links`
- Service packages: `packaging/publish.sh <linux-x64|linux-arm64|win-x64>` (agent: `packaging/publish-agent.sh <rid>`; CLI: `packaging/publish-cli.sh <rid>`, also `osx-arm64`; .NET tool: `dotnet pack src/TellTail.Cli -c Release -o artifacts`)
- Docker: `docker build --pull -t telltail .` · `docker run -p 5341:80 -v telltail:/data telltail`
- New metadata migration (both providers; `PostgresMetadataTests` fails if either is missing): `for p in Sqlite Postgres; do dotnet ef migrations add <Name> --project src/TellTail.Data --startup-project src/TellTail.Data --context ${p}MetadataDbContext --output-dir Migrations/$p; done`
- New tenant registry migration (`PostgresMetadataTests` checks it too): `for p in Sqlite Postgres; do dotnet ef migrations add <Name> --project src/TellTail.Data --startup-project src/TellTail.Data --context ${p}TenantRegistryDbContext --output-dir Migrations/${p}Tenants; done`
- A migration that moves, renames, splits or rewrites existing data (or whose new columns need values other than the model's defaults): set `MetadataBackup.RestorableFrom` to it, or older backups restore with data lost.

## Endpoints

- Every endpoint gets a policy: `ViewerPolicy` (reads) / `EditorPolicy` (signals, dashboards, alerts) / `AdminPolicy` (users, keys, settings); public ones say `AllowAnonymous()`; ingest uses `ApiKeyAuthentication.IngestPolicy` (API key, never cookie; optional while `Ingest:RequireApiKey=false`), event/trace reads `ReadPolicy` (user or read key).
- Every state-changing endpoint records `IAuditLog.RecordAsync` (never passwords, tokens, key hashes); `AuditTests` fails for a new non-GET route without a recipe (exempt: ingest, `RunQuery`).
- Non-GET/HEAD/OPTIONS requests carrying the cookie (`POST /api/query` too), and all `/api/auth/*` POSTs, need header `X-TellTail-Csrf` (ingest exempt).
- Storage query endpoints (events, properties, traces, `/api/query`) use `.WithQueryLimits()`; stores must stop on cancel (DuckDB interrupt, ClickHouse `KillOnCancel`).
- User changes run inside `UserGate.EnterAsync` (last-enabled-Admin checks across nodes).
- Unknown `/api/*`, `/health/*`, `/hubs/*`, `/ingest/*`, `/v1/*` paths must 404, never fall back to `index.html`.
- `/api/tenants` and `/api/console` (`TenantConsole`) are the super-admins' own app at `admin.<base domain>`: not in any tenant's route table, and nothing there reads a tenant's events.
- UI hides what the role can't do (`hasRole`, `RoleGate`); the server enforces.

## Query and storage

- TQL literals, patterns, attribute paths and resource keys are always bound parameters.
- `Core/Events/EventPredicate` (live tail) is the in-memory twin of `SqlTranslator`: change both.
- New dialect features go in `ISqlDialect` for both `DuckDbDialect` and `ClickHouseDialect`.
- Put new query tests in `Conformance/StorageConformanceTests` (runs on embedded, all-sealed, ClickHouse, migrated data).
- Embedded: segment files are written only by `WriteSegmentFileAsync` (rollup segment files only by `WriteRollupSegmentFileAsync`, under `_rollupLock`); rewrites go through `RewriteAsync` (one catalog swap under the seal lock, files reaped later by `SegmentFileReaper`).
- Bloom sidecars: lower-case with DuckDB `lower()`, never .NET (no false negatives).
- ClickHouse schema: append-only steps in `ClickHouseSchema`.
- New leader-only jobs: wrap in `ILeaderElection.RunWhileLeaderAsync`.

## Tenants

- `Tenants:Enabled` runs each tenant as a whole TellTail of its own (`TenantApp`, a nested `WebApplication`) behind `TenantFront`, which picks it by host name. So isolation is the container's: no tenant id in queries, stores or jobs, and nothing static or process-wide that holds a tenant's data.
- A new setting goes in `TenantConfiguration.Copied` (a tenant takes the server's) or `Withheld` (the operator's accounts, destinations, inputs, network reach); `TenantConfigurationTests` fails for one in neither. A new GET endpoint goes in `TenantIsolationFixture.Reads`.
- What must differ in a tenant asks `builder.Tenant()`, or injects `[FromServices] TenantContext?` (null outside one). Endpoints never show a tenant where the server keeps things (`TenantContainer.Shown`), and a caught exception's message that users get to see (a status, an error, an audit entry) goes through `FailureText.Of`.
- Work on a tenant's container from outside it goes through `TenantApp.RunAsync`.

## Tests

- `TellTailFactory`: `CreateAuthenticatedClient()` = admin with CSRF header, `CreateAuthenticatedClient(Role.Viewer)` = new user with that role, `CreateClient()` for ingest/public; `With(settings, services)` swaps services, `WithDataPath(...)` for restarts. Defaults: temp data dir, no API key needed, compaction off. An ingest is acked before the committed-events listeners run: a test that reads what one does in `OnCommitted` (rollups' late-event notes) ingests with `server.IngestJsonAsync(client, events)`, which waits for them to return (one ingest at a time, on the root host, every event stored; listeners that queue work, like error groups, need their own wait). Alert tests set `Alerts:Enabled=false` and call `AlertRunner.EvaluateAsync(id, now)`.
- Testcontainers tests (ClickHouse, Postgres, Keycloak, cluster) skip without Docker; ClickHouse ones fail in CI.
- CI runs the .NET tests in parallel shards (`TEST_SHARDS` in `.github/workflows/ci.yml`): named IntegrationTests classes in their own shards, everything else in `other`. A new slow class can move to a shard (or a new one, added to the matrix too); per-class times are in each shard's `test-results-*` artifact.
- Alert message goldens: `UPDATE_GOLDEN=1`.
- `web/src/lib/property-filter.cases.json` is checked by the web tests and run for real by `StorageConformanceTests`.
- Web: type into `QueryEditor` via `test/editor.ts` (jsdom can't); `@microsoft/signalr` is mocked.

## Docs that tests enforce

- `DocsTests` (API routes, config keys + defaults) and `DocsReferenceTests` (TQL) fail until new code is documented in `docs-site/`.
- Helm: new values must be listed in `packaging/helm/telltail/values.schema.json`.

## Web conventions

- `web/src/routeTree.gen.ts` is generated by the router Vite plugin; commit it, don't edit it.
- Add shadcn components with `pnpm -C web dlx shadcn@latest add <name>`.
- `validateSearch` must return every key (even `undefined`) or raw values leak through.
- A state setter that runs after an `await` or `.then` in a handler or effect, or in a `useMutation` `onError` or `onSettled` (on failure, a throw there escapes `mutate()` as an unhandled rejection), checks the component's own `useMounted()` first (#306, #311; lint `telltail/mutation-callback-setters`). Never gate a parent's callback on the child's mount: the parent guards its own setters, and a form whose request can outlive it hands late results to its parent, which checks whether that form's opening is still the current one (Users page).

## Repo conventions

- Never name competitor products in code, comments, docs or commits; say "compat" / "CLEF ingest".
- Product plan lives in gitignored `docs/`; never commit it.
