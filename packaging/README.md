# TellTail service install

Self-contained build: no .NET runtime needed. One process; all data in one folder.

## Linux (systemd)

Needs glibc, systemd and ICU (`libicu` package; most server installs have it). LDAP sign-in also needs OpenLDAP's client library (`libldap2` on Ubuntu 24.04 and Debian 13, `libldap-2.5-0` on Debian 12, `openldap` on RHEL). Windows integrated sign-in needs the Kerberos library (`libgssapi-krb5-2` on Debian and Ubuntu, `krb5-libs` on RHEL) and a keytab.

```sh
tar -xzf telltail-<version>-linux-x64.tar.gz
cd telltail-<version>-linux-x64
sudo ./install.sh
```

- App in `/opt/telltail`, data in `/var/lib/telltail`, runs as system user `telltail` (hardened unit, `Type=notify`).
- Listens on port 5341. Settings: `/etc/telltail/telltail.env` (e.g. `ASPNETCORE_HTTP_PORTS=8080`), then `sudo systemctl restart telltail`.
- Status and logs: `systemctl status telltail` · `journalctl -u telltail`.
- Upgrade: run `install.sh` from the newer package; data is kept.
- Uninstall: `sudo ./uninstall.sh` (keeps data) or `sudo ./uninstall.sh --purge` (deletes data, settings and user).

## Windows (service)

In an elevated PowerShell, from the extracted `telltail-<version>-win-x64` folder:

```powershell
Unblock-File .\install.ps1, .\uninstall.ps1   # if downloaded from the internet
.\install.ps1 -OpenFirewall                   # options: -Port, -InstallDir, -DataDir
```

- App in `C:\Program Files\TellTail`, data in `C:\ProgramData\TellTail`, runs as virtual account `NT SERVICE\TellTail`, restarts on failure.
- Listens on port 5341. `-OpenFirewall` adds an inbound rule for it.
- Settings: service environment (`HKLM\SYSTEM\CurrentControlSet\Services\TellTail\Environment`), then `Restart-Service TellTail`.
- Logs: Windows Event Log (Application, source `TellTail.Server`).
- Upgrade: run `install.ps1` from the newer package; data, folders and settings are kept.
- Uninstall: `.\uninstall.ps1` (keeps data) or `.\uninstall.ps1 -RemoveData`.

If PowerShell blocks scripts, run them with `powershell -ExecutionPolicy Bypass -File .\install.ps1`.

## Log shipping agent

To send log files, the systemd journal or the Windows event log from other machines, install the agent there: packages `telltail-agent-<version>-<rid>`, built by `packaging/publish-agent.sh` (install scripts and README in `packaging/agent/`), or the `Dockerfile.agent` image. See the docs site's "Log shipping agent" page.

## Check it

```sh
curl http://localhost:5341/health/ready
```

Then open http://localhost:5341 and create the admin account. Setup runs only once; whoever opens a new server first can do it, so create the admin before exposing the server to others.

## HTTPS

Over plain HTTP, passwords and the sign-in cookie cross the network unencrypted (the sign-in page warns). Use HTTPS for anything beyond `localhost`, either:

- **TLS-terminating reverse proxy** (Caddy, nginx, Traefik, an ingress, ...): set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so TellTail takes the scheme and client IP from `X-Forwarded-Proto` / `X-Forwarded-For` (the sign-in cookie is then `Secure`). Only do this when clients can't reach TellTail except through the proxy: it trusts those headers from anyone.
- **TellTail itself**: `ASPNETCORE_HTTPS_PORTS=5342`, `Kestrel__Certificates__Default__Path=/etc/telltail/tls.pfx` and `Kestrel__Certificates__Default__Password=...` (or `__Path` = PEM certificate + `__KeyPath` = PEM key). Keep or drop the HTTP port with `ASPNETCORE_HTTP_PORTS`.

To take the UI and API over HTTPS only (plain HTTP redirected or refused, HSTS), set `Auth__RequireHttps=true`; see the docs site's security page.

Sign-in cookie keys live in `keys/` in the data folder (PostgreSQL in scaled mode). Windows encrypts them with DPAPI. Elsewhere the folder is readable only by the service user, and a startup warning says they aren't encrypted: to encrypt them, set `DataProtection__CertificatePath` to a PFX file with a private key (`DataProtection__CertificatePassword`; the same file on every node in scaled mode, e.g. `openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj /CN=telltail-keys -keyout k.pem -out c.pem && openssl pkcs12 -export -inkey k.pem -in c.pem -out keys.pfx`). Keep the certificate: keys it encrypted can't be read without it (users would have to sign in again). Existing keys stay readable.

OTLP: send to `http://<host>:5341/v1/logs` and `/v1/traces` (HTTP), or gRPC on port 4317 (all interfaces; change with `Ingest__OtlpGrpcUrl=http://*:<port>`, empty turns it off; open it in your firewall yourself). Both take an API key as `Authorization: Bearer <key>` (a header, or gRPC metadata).

Behind a reverse proxy, pass the original `Host` header through and allow WebSocket upgrades on `/hubs/`: Events › Live only accepts browser connections whose origin matches the host.

## Single sign-on (OIDC)

Optional. Register TellTail at your provider (Keycloak, Entra ID, Okta, Google, ...) as a confidential web client using the authorization code flow, with redirect URI `https://<your-host>/api/auth/oidc/callback`, then set (env vars shown; `appsettings.json` keys `Auth:Oidc:*` work too; keep the secret out of files you share):

| Setting | Meaning |
| --- | --- |
| `Auth__Oidc__Authority` | Issuer URL, e.g. `https://login.example.com/realms/acme`. Setting it turns OIDC on |
| `Auth__Oidc__ClientId`, `Auth__Oidc__ClientSecret` | Client credentials |
| `Auth__Oidc__DisplayName` | Login button text: "Sign in with …" |
| `Auth__Oidc__AutoProvision` | `true` creates unknown users on first sign-in (default `false`: only existing or linked users sign in) |
| `Auth__Oidc__DefaultRole` | Role for new users, and for mapped users whose claim matches nothing: `Viewer` (default), `Editor` or `Admin` |
| `Auth__Oidc__RoleClaim` | ID token claim with groups/roles (default `groups`) |
| `Auth__Oidc__Roles__Admin__0` (`Editor`, `Viewer`; `__1`, ...) | Claim values granting that role. When set, the provider owns the role of users who sign in with it: each sign-in applies the highest match, else `DefaultRole` (the last enabled Admin is never demoted) |
| `Auth__Oidc__Scope` | Default `openid profile email` |

A first OIDC sign-in whose **verified** email equals a local user's email or user name signs in as that user (create `alice@example.com` in Settings › Users to pre-assign a role). Password sign-in keeps working. Finish setup (the first admin) before using OIDC. Behind a TLS-terminating proxy set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` (see [HTTPS](#https)) so the redirect URI uses `https`.

## PostgreSQL metadata

Optional. Users, API keys, settings, alerts, dashboards and the audit log live in `telltail.db` (SQLite) in the data folder by default; events always stay in the data folder. To keep metadata in PostgreSQL instead, set `Metadata__Provider=Postgres` and `Metadata__ConnectionString=Host=db;Database=telltail;Username=telltail;Password=...` (the schema is created on start).

To move existing metadata, stop the service and copy it (ids kept; refuses a database that already has metadata unless `--overwrite`):

```sh
sudo -u telltail env Storage__DataPath=/var/lib/telltail Metadata__ConnectionString='Host=db;...' /opt/telltail/TellTail.Server migrate metadata --to postgres
```

(`--connection '<connection string>'` works too, but puts the password in your shell history.) Then set both settings above and start the service.

## Moving events to ClickHouse

Copies events and spans from the data folder into an empty ClickHouse database, then switches the server to it. Admins can do it all in the web UI: **Settings › Storage › Move to ClickHouse** tests the connection, copies in the background with progress (pause and resume, also across restarts), then cuts over without stopping the service: ingest waits while the rest is copied and the counts are verified; restart the service afterwards to read from ClickHouse. Or from the command line: start it while the service runs (it copies the sealed segments; from then on the service writes new events and spans to both stores):

```sh
sudo -u telltail env Storage__DataPath=/var/lib/telltail Storage__ClickHouse__ConnectionString='Host=ch;Port=8123;Database=telltail;Username=...;Password=...' /opt/telltail/TellTail.Server migrate events --to clickhouse
```

Then stop the service and run the same command with `--cutover`: it copies the rest, compares row counts per segment and per day, and only if they match switches the service to ClickHouse (recorded in `migration/clickhouse.json` in the data folder; an explicit `Storage__Provider` still wins). Start the service. Both steps can be interrupted and rerun; nothing is copied twice. The embedded data (`hot.duckdb`, `segments/`) stays untouched; delete it once you no longer need it. With the service already stopped, `--cutover` alone does everything.

## Scaled mode (several nodes)

For more than one node: events in ClickHouse, metadata in PostgreSQL, Redis between nodes, a load balancer in front. [`scaled/compose.yaml`](scaled/compose.yaml) runs all of it (3 nodes by default; `TELLTAIL_NODES`, `TELLTAIL_PORT`, `TELLTAIL_OTLP_GRPC_PORT`; set `POSTGRES_PASSWORD` and `CLICKHOUSE_PASSWORD`):

```sh
docker compose -f packaging/scaled/compose.yaml up -d --build
```

Each node needs `Cluster__Enabled=true`, `Cluster__Redis=<host:port>`, `Storage__Provider=ClickHouse` (+ `Storage__ClickHouse__ConnectionString`) and `Metadata__Provider=Postgres` (+ `Metadata__ConnectionString`); a node refuses to start with the embedded store or SQLite. Alerts and retention run on one node at a time (a Postgres lock; another node takes over within seconds if it stops). Sign-in keys are kept in PostgreSQL, so any node accepts any session. The load balancer must keep a browser on one node (sticky cookie) and allow WebSockets on `/hubs/`. Connect to PostgreSQL directly, not through a transaction-pooling proxy. Give each deployment its own Redis (nodes talk over a fixed channel).

## Kubernetes (Helm)

[`helm/telltail`](helm/telltail) runs either mode. Build the image and push it where the cluster can pull it (`docker build --pull -t <registry>/telltail:<tag> .`; use a new tag for each build, as the chart pulls `IfNotPresent`), then:

```sh
# Single node: embedded store on a persistent volume.
helm install telltail packaging/helm/telltail --set image.repository=<registry>/telltail --set image.tag=<tag>

# Scaled: N pods sharing external stores; the Secret holds their connection strings.
kubectl create secret generic telltail-stores --from-literal=clickhouse-connection-string='Host=...' \
  --from-literal=postgres-connection-string='Host=...' --from-literal=redis-connection-string='redis:6379,password=...'
helm install telltail packaging/helm/telltail --set mode=scaled --set replicaCount=3 \
  --set image.repository=<registry>/telltail --set image.tag=<tag> --set existingSecret=telltail-stores
```

Instead of `existingSecret`, set `<store>.connectionString`, or `<store>.bundled.enabled=true` to run that store as one in-cluster pod (small installs; its password is generated unless set). `ingress.enabled` adds an Ingress with cookie affinity for live tail (`ingress.stickySessions`; set for ingress-nginx and Traefik, other controllers need their own annotations). OTLP/gRPC is on the Service's port 4317 (`service.type: LoadBalancer` to expose it). Every setting is in [`values.yaml`](helm/telltail/values.yaml); other configuration goes in `env`.
