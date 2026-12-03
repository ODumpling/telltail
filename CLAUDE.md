# TellTail

Self-hosted structured logging + tracing server. .NET 10 backend, React 19 SPA.

## Layout

- `src/TellTail.Server` — ASP.NET Core host: minimal APIs (`/api/*`), health (`/health/live`, `/health/ready`), serves SPA from `wwwroot` with client-route fallback
- Auth (`UserAuthentication`, `AuthEndpoints`, `UserEndpoints`): ASP.NET Core Identity users (`TellTailUser`, `Disabled` flag) in the metadata store, cookie `TellTail.Auth` (HttpOnly, SameSite=Strict). Roles (`Data.Users.Role`, Identity roles, one per user): Admin > Editor > Viewer; named policies `ViewerPolicy`/`EditorPolicy`/`AdminPolicy` — put one on every new endpoint (Viewer reads, Editor manages signals/dashboards/alerts, Admin users/keys/settings). Fallback policy = Viewer; public endpoints say `AllowAnonymous()` (health, `/api/version`, `/api/auth/*`, SPA shell/assets). Ingest uses `ApiKeyAuthentication.IngestPolicy` (key, never cookie); `GET /api/events` uses `ReadPolicy` (user or key with read permission). The user is reloaded every request (security stamp interval 0): role changes apply at once; disable/delete/password reset end sessions. `/api/users` (Admin): no self role change/disable/delete, at least one enabled Admin must remain (user changes serialized by `UserGate`). UI hides what the role can't do (`hasRole`, `RoleGate`); the server enforces. CSRF: state-changing requests carrying the cookie, and all `/api/auth/*` POSTs, need header `X-TellTail-Csrf` (ingest exempt). `/api/auth/setup` creates the first user (Admin) only while none exists; login has lockout (5 tries → 5 min) and a per-IP rate limit. Cookie keys persist in `<data>/keys`
- `src/TellTail.Core` — domain types and abstractions (no ASP.NET deps): `LogEvent`, `IEventStore`, `IEventQuery` (`EventSearch.Filter` = parsed TQL, `After` = `EventCursor` keyset position), `StorageOptions`, `RetentionPolicy` (backend-neutral; `IEventStore.ApplyRetentionAsync`)
- `src/TellTail.Query` — TQL, zero deps: `TqlLexer` → Pratt `TqlParser` → typed AST (`Predicate`, `Comparison`, ...; errors are `TqlException` with a `TextSpan`) → `SqlTranslator` + `ISqlDialect` (`DuckDbDialect`). Literals, `like` patterns and attribute paths are always bound parameters. Semantics: a comparison on a missing or differently typed value is false, `!=` is `not =`, `= null` matches missing/null, `has(x)` = `x != null`; bare `'text'`/`"text"` = `@Message ci_contains`; `like` is case-sensitive with `%` the only wildcard; `@Level` `<`/`>` compare severity. Built-ins (`BuiltIn` enum) map to columns in `SqlTranslator.Column`
- `src/TellTail.Ingest` — format parsers/normalizers → `LogEvent` (one shared `EventNormalizer`; generic JSON: `POST /api/ingest/json`; CLEF compat: `POST /ingest/clef` and `/api/events/raw`, newline-delimited, any content type, bad lines counted and skipped, 400 only if none valid; OTLP/HTTP logs: `POST /v1/logs` → `OtlpEndpoints`, protobuf or JSON, gzip, spec responses with `google.rpc.Status` errors; mapping in `Otlp/OtlpLogNormalizer`). OTLP protos are vendored in `src/TellTail.Ingest/Otlp/Protos` (see its README) and compiled by `Grpc.Tools`; add new signals' `.proto` files there. Unit tests in `tests/TellTail.Ingest.Tests`
- `src/TellTail.Storage.Embedded` — DuckDB hot table `<data>/hot.duckdb` (`DuckDB.NET.Data.Full`); sealed into zstd Parquet `<data>/segments/events/yyyy/MM/dd/seg-<uuidv7>.parquet`, cataloged in hot.duckdb `segments` table (catalog insert + hot delete = one transaction; uncataloged files deleted on open). Background seal: `SegmentSealer` in Server. Search: newest-first `(timestamp DESC, id DESC)`, hot then segments by `max_ts` desc in growing batches, stops once the page is full and the next segment is older (tests prove skips by deleting segment files). `GET /api/events?filter=&from=&to=&after=&limit=` → `{ events, next }`; `next` is an opaque cursor (400 `errors.after` if malformed). Usage (`GetUsageAsync`: hot rows/bytes + catalog) → `GET /api/admin/storage` → Settings › Storage. Retention (`DuckDbEventStore.Retention.cs`): deletes whole segments with `max_ts` < cutoff, catalog row first (under the seal lock), file later via `SegmentFileReaper` once no query that may have listed it is running (failed deletes retried; leftovers deleted on open). Hot rows past the cutoff wait for the next seal
- `src/TellTail.Data` — EF Core metadata store (API keys, retention settings, ...). Provider-neutral `MetadataDbContext`; each provider derives its own context with its own migration set (`SqliteMetadataDbContext` → `<data>/telltail.db`, `Migrations/Sqlite`). Migrated on startup
- `src/TellTail.ServiceDefaults` — OpenTelemetry, health checks, resilience
- `src/TellTail.AppHost` — Aspire dev orchestration (server + Vite dev server)
- `packaging/` — self-contained service packages: `publish.sh`, systemd unit + install scripts (`linux/`), Windows service scripts (`windows/`), end-user `README.md`
- `tests/TellTail.Query.Tests` — golden TQL → tree / SQL tests
- `tests/TellTail.IntegrationTests` — xUnit v3 + `WebApplicationFactory<Program>`; `factory.CreateAuthenticatedClient()` = signed-in admin client (runs setup or logs in) with the CSRF header, `CreateAuthenticatedClient(Role.Viewer)` = a new user with that role; plain `CreateClient()` for ingest/public endpoints
- `web/` — Vite + React 19 + TS, TanStack Router (file routes in `web/src/routes`) + Query, Tailwind v4 + shadcn/ui (`web/src/components/ui`), dark by default. Events: `useInfiniteQuery` + TanStack Virtual list; filter and time range (`?range=1h` or `?from=&to=` ISO) live in the URL; a relative range is resolved once per first page. `validateSearch` must return every key (even `undefined`) or raw values leak through

## Commands (from repo root)

- Dev (server + web): `dotnet run --project src/TellTail.AppHost`
- Build: `dotnet build` · `pnpm -C web build` (outputs to `src/TellTail.Server/wwwroot`, gitignored). `-c Release` builds the web app too (skip: `-p:SkipWebBuild=true`)
- Test: `dotnet test` · `pnpm -C web test`
- Lint / typecheck: `pnpm -C web lint` · `pnpm -C web typecheck` (.NET: warnings are errors)
- Release run: `dotnet run -c Release --project src/TellTail.Server --no-launch-profile --urls http://127.0.0.1:5136` · publish: `dotnet publish src/TellTail.Server -c Release -o out`
- Web deps: `pnpm -C web install` (pnpm only)
- Service packages: `packaging/publish.sh <linux-x64|linux-arm64|win-x64>` → `artifacts/telltail-<ver>-<rid>.{tar.gz,zip}`. `release.yml` builds all, install-tests on systemd + Windows runners, attaches to a GitHub release on `v*` tags
- Docker: `docker build -t telltail .` · `docker run -p 5341:80 -v telltail:/data telltail` (non-root, data dir via `Storage__DataPath=/data`; CI builds + smoke-tests, no push)
- New SQLite migration: `dotnet ef migrations add <Name> --project src/TellTail.Data --startup-project src/TellTail.Data --context SqliteMetadataDbContext --output-dir Migrations/Sqlite`

## Config

- `Storage:DataPath` — data folder (default `data`, relative to content root; content root is the app folder when running as a Windows service / systemd unit). Services set it: `/var/lib/telltail`, `C:\ProgramData\TellTail`. Tests use a temp dir via `TellTailFactory` (`WithDataPath(path, settings, requireApiKey)` for restarts/overrides).
- `Storage:Seal:Interval` (default `00:15:00`) / `Storage:Seal:MaxRows` (default `1000000`) — seal triggers; set low to force seals.
- Retention policy (events/spans days, null = forever) is saved in the metadata DB via `/api/retention` (Settings › Retention); `RetentionJob` applies it at startup and every `Storage:Retention:Interval` (default `01:00:00`), `POST /api/retention/run` runs it now. Last run (in memory) shows on Settings › Storage. Spans days are stored but unused until spans are.
- `Ingest:RequireApiKey` — default `true`: ingest needs a key with ingest permission (`Authorization: Bearer <key>` or the compat header, `ApiKeyAuthentication.CompatHeader`) else 401. `false` in `appsettings.Development.json` and `TellTailFactory`; a key that is sent is always checked. Keys: `/api/apikeys` (create returns the token once; only its SHA-256 is stored).
- Ingest write path: endpoints → bounded `IngestQueue` (`Ingest:QueueCapacity` events, default 50000; full ⇒ 429 + `Retry-After` = `Ingest:RetryAfter`) → single `BatchWriter` (commits on `Ingest:BatchSize` events or `Ingest:BatchDelay`, defaults 5000 / 50 ms; requests never split) → `IEventStore`. Response only after its batch commits (500 if it failed); shutdown drains. Hook for committed batches: `ICommittedEventsListener`. Metrics: meter `TellTail.Ingest`. Tests swap the store via `TellTailFactory.With(settings, services)`.
- `Auth:*` (read at startup) — `Auth:Enabled` default `true`; `false` opens every API and the UI skips setup/login (local dev only; ingest keys unaffected). `Auth:LoginAttemptsPerMinute` (default 10, per IP, setup + login).

## Conventions

- `web/src/routeTree.gen.ts` is generated by the router Vite plugin; commit it, don't edit it.
- Add shadcn components with `pnpm -C web dlx shadcn@latest add <name>`.
- Unknown `/api/*`, `/health/*`, `/ingest/*` and `/v1/*` paths must 404, never fall back to `index.html`.
- Never name competitor products in code, comments, docs or commits; say "compat" / "CLEF ingest".
- Product plan lives in gitignored `docs/`; never commit it.
