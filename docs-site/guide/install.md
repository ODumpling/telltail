# Install

TellTail is one server process. In its default (embedded) mode it keeps everything in one data folder: events and spans in DuckDB and Parquet files, and users, keys and settings in SQLite. The embedded store allows one server per data folder: a second one on the same folder refuses to start (it locks `store.lock`; the lock needs a filesystem with file locks, so not some NFS or SMB shares). Pick one way to run it:

| Method | Good for |
| --- | --- |
| [Docker](#docker) | Trying it out, container hosts |
| [Linux service (systemd)](#linux-service-systemd) | A VM or bare-metal Linux server |
| [Windows service](#windows-service) | A Windows server |
| [From source](#from-source) | Development, other platforms |
| [Several nodes](/operations/scaling) | High availability, large volumes (Compose or Helm) |

Every method serves the UI, the API and HTTP ingest on one port (`5341` unless you change it) and OpenTelemetry gRPC on port `4317`.

## Docker

There is no published image yet; build it from the repository root:

```sh
docker build --pull -t telltail .
docker run -d --name telltail --restart unless-stopped \
  -p 5341:80 -p 4317:4317 -v telltail:/data telltail
```

- Build with `--pull` so the image gets the current .NET runtime patches, not a cached base image. To upgrade, rebuild it with `--pull` and run it under a new tag (for example `telltail:2026-12-11`): a cluster that pulls `IfNotPresent` (the Helm default) keeps an image it already has under the same tag.
- The container listens on port 80 (`ASPNETCORE_HTTP_PORTS=80`) and stores everything under `/data` (`Storage__DataPath=/data`). Keep `/data` on a volume.
- It runs as a non-root user (uid 1654). A bind-mounted host folder must be writable by that user.
- Configure it with environment variables (`-e Name=value`); see [Configuration](/reference/configuration).
- A startup failure (for example an unreachable PostgreSQL), or a failure to shut down cleanly, exits the container with code 1 instead of hanging.
- The image includes OpenLDAP's client library, which [LDAP sign-in](/operations/security#directory-sign-in-ldap) uses. For a directory whose certificate a private CA issued, mount the CA certificate and set `LDAPTLS_CACERT` to its path.
- The image includes the Kerberos library (GSSAPI) that [Windows integrated sign-in](/operations/security#windows-integrated-sign-in) uses: mount the service's keytab and set `KRB5_KTNAME` to its path.

## Linux service (systemd)

Self-contained packages need no .NET runtime: glibc, systemd and ICU (`libicu`) are enough. [LDAP sign-in](/operations/security#directory-sign-in-ldap) also needs OpenLDAP's client library (`libldap2` on Ubuntu 24.04 and Debian 13, `libldap-2.5-0` on Debian 12, `openldap` on RHEL). [Windows integrated sign-in](/operations/security#windows-integrated-sign-in) needs the Kerberos library (`libgssapi-krb5-2` on Debian and Ubuntu, `krb5-libs` on RHEL) and a keytab. Release packages will be attached to GitHub releases; until then build one (needs the .NET SDK and Node with pnpm):

```sh
packaging/publish.sh linux-x64        # or linux-arm64
# → artifacts/telltail-<version>-linux-x64.tar.gz
```

Copy it to the server and install it (replace `VERSION` with the version in the file name):

```sh
tar -xzf telltail-VERSION-linux-x64.tar.gz
cd telltail-VERSION-linux-x64
sudo ./install.sh
```

- App in `/opt/telltail`, data in `/var/lib/telltail`, runs as system user `telltail` (hardened unit, `Type=notify`).
- Listens on port 5341. Settings go in `/etc/telltail/telltail.env` as environment variables (for example `ASPNETCORE_HTTP_PORTS=8080`); then `sudo systemctl restart telltail`.
- Status and logs: `systemctl status telltail` and `journalctl -u telltail`.
- Upgrade: run `install.sh` from the newer package; data is kept.
- Uninstall: `sudo ./uninstall.sh` keeps data; `sudo ./uninstall.sh --purge` deletes data, settings and the user.

## Windows service

Build the package with `packaging/publish.sh win-x64` (on any OS with bash), copy the zip to the server and extract it. In an elevated PowerShell, from the extracted `telltail-<version>-win-x64` folder:

```powershell
Unblock-File .\install.ps1, .\uninstall.ps1   # if downloaded from the internet
.\install.ps1 -OpenFirewall                   # options: -Port, -InstallDir, -DataDir
```

- App in `C:\Program Files\TellTail`, data in `C:\ProgramData\TellTail`, runs as the virtual account `NT SERVICE\TellTail` and restarts on failure.
- Listens on port 5341; `-OpenFirewall` adds an inbound rule for it (open 4317 yourself if you use OTLP gRPC).
- Settings are service environment variables (`HKLM\SYSTEM\CurrentControlSet\Services\TellTail\Environment`); then `Restart-Service TellTail`.
- Logs go to the Windows Event Log (Application, source `TellTail.Server`).
- Upgrade: run `install.ps1` from the newer package; data, folders and settings are kept.
- Uninstall: `.\uninstall.ps1` keeps data; `.\uninstall.ps1 -RemoveData` deletes TellTail's own files from the data folder, and the folder too unless it holds other files.
- A relative `Storage__DataPath` in the service's registry settings is relative to the app folder, for the service and both scripts. The data folder must be outside the app folder, which upgrades replace.

If PowerShell blocks the scripts, run them with `powershell -ExecutionPolicy Bypass -File .\install.ps1`.

## From source

Needs the .NET SDK pinned in `global.json` and Node with pnpm:

```sh
dotnet publish src/TellTail.Server -c Release -o out   # also builds the web UI
cd out
Storage__DataPath=./data ./TellTail.Server --urls http://0.0.0.0:5341
```

For development, `dotnet run --project src/TellTail.AppHost` starts the server and the Vite dev server together.

## After installing

```sh
curl http://localhost:5341/health/ready   # Healthy
```

Open `http://<host>:5341` and create the admin account. Whoever opens a new server first can create it, so do this before exposing the server to others. Then follow the [quick start](/guide/getting-started#_3-create-an-api-key) from step 3, and set up [HTTPS](/operations/security#https) before using it over a network.

### Ports and URLs

- HTTP: `ASPNETCORE_HTTP_PORTS` (for example `8080`) or `ASPNETCORE_URLS` / `--urls`.
- OTLP gRPC: `Ingest__OtlpGrpcUrl` (default `http://*:4317`; empty turns it off). Its port must differ from the HTTP ports.
- Health: `GET /health/live` (the process is up) and `GET /health/ready` (ready to serve).

### Behind a reverse proxy

- Pass the original `Host` header through: live tail only accepts browser connections whose `Origin` matches the host.
- Allow WebSocket upgrades on `/hubs/`.
- When the proxy terminates TLS, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so the server takes the scheme and client IP from `X-Forwarded-Proto` / `X-Forwarded-For` (the sign-in cookie is then `Secure`, and OIDC redirect URIs use `https`). Only do this when clients can't reach TellTail except through the proxy: it trusts those headers from anyone.
- OTLP gRPC needs HTTP/2 end to end; expose port 4317 directly or through a proxy that speaks gRPC.
