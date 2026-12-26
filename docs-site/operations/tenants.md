# Tenants

One TellTail can host several **tenants**: isolated teams or customers, each with its own events, users and roles, API keys, signals, dashboards, alerts, reports, retention and audit log, at its own host name. Off by default; a server without `Tenants:Enabled` runs as before.

| Address | Who is there |
| --- | --- |
| `logs.example.com` (the base domain) | The **default tenant**: this server's own users and data, unchanged from before tenants were on |
| `acme.logs.example.com` | The tenant `acme` |
| `admin.logs.example.com` | The **console**, where super-admins create, rename, disable and delete tenants |

To its users a tenant is a TellTail of its own: they sign in at its address, and its Admins manage its users, keys and settings. Nothing in it shows that there are others, or where the server keeps its files: an error inside the server (a backup that can't be written, say) is shown there without its details, which are in the server's log.

## How tenants are kept apart

Each tenant runs as a whole TellTail inside the server process, with its own storage, background jobs and caches. There is no tenant column that a query could forget: a tenant's queries, live tails, exports, alerts and jobs have only its own store to read.

| | Embedded store | Scaled mode |
| --- | --- | --- |
| Events, spans, metrics, profiles | A data folder for each tenant: `<data>/tenants/<name>-<id>` | A ClickHouse database for each tenant: `telltail_<name>_<id>` |
| Users, keys, settings | A SQLite file in that folder | A PostgreSQL database for each tenant, same name |
| Database credentials | – | The server's; with [`Tenants:DatabaseUsers`](#database-users), a PostgreSQL and a ClickHouse user for each tenant that can use only its databases, and a Redis user that can use only its channel |
| Live tail between nodes | – | A Redis channel for each tenant |
| Cookie keys | Each tenant's own | Each tenant's own |

- **Only the host name picks the tenant**: no header, path or API key does. An API key, access token or cookie of one tenant is refused by every other.
- A host name that is neither a tenant's, the console's nor the default tenant's gets an empty `404`, the same for a name that never was a tenant as for one that is disabled.
- A tenant that isn't up (the server is starting; its database is gone; its settings are wrong) answers `503`, which agents take as "try again". One that fails is started again after 5 seconds, then ever longer, up to 5 minutes. The others go on.
- API keys are always required in a tenant, also with `Ingest:RequireApiKey=false`.

What tenants share is the machine: CPU, disk, network and the process itself, and in scaled mode the ClickHouse, PostgreSQL and Redis servers. One that ingests or queries heavily can slow the others down. The [limits](#limits) below hold each in bounds: its queries at once, its ingest rate, its ClickHouse query settings, its storage and memory. They bound a tenant, they don't isolate it: the embedded store's threads are a share of the same cores, and customers that must not feel each other at all need servers of their own.

## Turn it on

1. Point DNS for the base domain and everything under it (`logs.example.com` and `*.logs.example.com`) at the server, with a certificate that covers both.
2. Set the base domain and restart:

   ```sh
   Tenants__Enabled=true
   Tenants__BaseDomain=logs.example.com
   ```

3. Add the first super-admin, on the server:

   ```sh
   # Linux service
   sudo -u telltail env Storage__DataPath=/var/lib/telltail \
     /opt/telltail/TellTail.Server tenants super-admin add ann
   # Docker
   docker exec -it <container> dotnet TellTail.Server.dll tenants super-admin add ann
   ```

   It asks for a password (12 characters or more); for scripts, `--password-file <file>` or the variable `TELLTAIL_PASSWORD`. Run it as the user the server runs as and with its settings (with PostgreSQL, `Metadata__Provider` and `Metadata__ConnectionString` too), so it finds the same data and can write to it.

4. Sign in at `https://admin.logs.example.com` and create a tenant: its name in the address, a display name, and the user name and password of its first Admin.

The server may run while the command does. A tenant takes requests as soon as it is created: there is no restart. Other nodes of a cluster answer `404` for it until they next read the list of tenants, within `Tenants:RefreshInterval` (5 seconds).

**Existing installs** need nothing else. What is there becomes the default tenant, in place: no data moves, its address, users, keys and settings stay, and turning tenants off again leaves it as it was. If users or agents reach the server by a name other than the base domain, list it in `Tenants:DefaultHosts`: with tenants on, unknown names are answered with `404`. `localhost` and IP addresses always reach the default tenant.

### Behind a proxy

The proxy must pass the `Host` header on unchanged (`proxy_set_header Host $host;` in nginx; Caddy, Traefik and Kubernetes Ingresses do by default). `X-Forwarded-Host` isn't read. If you set `AllowedHosts`, include `*.logs.example.com`. In the [Helm chart](/operations/scaling#kubernetes-helm), add the base domain and the wildcard host (`*.logs.example.com`) to `ingress.hosts` and `ingress.tls` (and to `otlpGrpcIngress`, if you use it), and the settings to `env`.

Agents and SDKs send to the tenant's address: `https://acme.logs.example.com/v1/logs`, or OTLP/gRPC to the same port as before with the tenant's host name (it picks the tenant there too).

## Names

A tenant's name in the address is 1 to 32 of `a`–`z`, `0`–`9` and `-` (not first or last); `admin` is taken. It can't be changed later; the display name can. Once a tenant is deleted its name is free, and a new tenant of that name shares nothing with the old one: storage is named after the tenant's id.

## Super-admins

Super-admins are accounts of the console, not of any tenant. No Admin of a tenant, the default one included, can become one or add one. They are added in the console, by another super-admin, by the command above, or by [single sign-on](#single-sign-on). `tenants super-admin set-password <name>` gives one who is locked out a new password (and with `--reset-two-factor`, resets their [two-factor sign-in](#two-factor-sign-in)).

**A super-admin can't read a tenant's events**, dashboards or users' names: the console shows status, number of users and events, storage size, ingest rate, the time of the newest event and how many errors it logged, and no more. They can add an Admin to a tenant, though (for one whose Admins are all gone), and sign in as that. Doing so is recorded twice: in the console's audit log, and in the tenant's own, where its Admins see it as `super-admin <name>`.

- Everything super-admins do (sign-ins, failed ones too) is in the console's **Audit log**. What they do to a tenant is also in that tenant's audit log, without the super-admin's IP address.
- 5 wrong passwords in a row lock an account for 5 minutes (as do 5 wrong [two-factor codes](#two-factor-sign-in), counted apart); codes tried at once, on any node, count before they are checked. A session lasts 8 hours; a new password or the account's removal ends it, and its access tokens, at once.
- Access tokens (`tts_…`, created in the console) are for scripts and [`telltail tenants`](/guide/cli#tenants). One can create, rename, disable, enable and delete tenants; it can't manage super-admins or tokens, or add an Admin to an existing tenant.

### Two-factor sign-in

A super-admin with a password can sign in with a code of an authenticator app too (TOTP: any app that reads a QR code, 6 digits every 30 seconds). Under **Two-factor sign-in** in the console, scan the code, or type the key in, and enter the code the app shows. They get 10 **recovery codes**, shown once: each signs in once in place of a code, for a lost phone. Keep them apart from the password.

- After the right password the sign-in asks for the code. Wrong codes are counted apart from wrong passwords: 5 in a row lock the account for 5 minutes, and the right password doesn't end their count: only a right code does. Each lockout wrong codes cause in a row lasts twice as long as the one before, up to a day, until a right code (or a new password, or a reset). Wrong passwords, which anyone who knows the name can make, always lock for 5 minutes, and neither end nor grow that run. A run of `Wrong two-factor code` entries in the **Audit log** means someone has the password: change it. A code signs in once: not again, nor one of an earlier 30 seconds, on any node.
- Setting it up ends all their sessions, and the browser that set it up goes on in a new one: a copy of a cookie of the password alone doesn't get in. Access tokens stay: revoke any you don't know under **Access tokens**. Replacing the app (a new phone) or getting new recovery codes takes a code of the app, or a recovery code, as turning it off does.
- **Lost the app and the recovery codes?** Another super-admin resets it under **Super-admins**, or, on the server, `tenants super-admin set-password <name> --reset-two-factor` gives them a new password and resets it. Then they sign in with the password alone (and set it up again where it is required). Both are in the **Audit log**, as are setting it up, turning it off and wrong codes; codes and keys never are.
- **Require it** with `Tenants:Console:RequireTwoFactor=true`: a super-admin without it is asked to set it up at their next sign-in (a session from before too), and can do nothing else until then. An access token of theirs is refused until then too, one made before the setting included; tokens of super-admins who have it go on working (scripts can't type a code). It can't be turned off then, only replaced. Whoever signs in next with a super-admin's password sets up the app, so turn it on once they have set it up, or after giving them new passwords, and look for `super_admin.two_factor_enable` in the **Audit log**.
- The app's key is kept in the registry, encrypted with the console's key ring, which is kept in the registry too, itself encrypted at rest only as `DataProtection:*` [says](/operations/security#cookie-keys): without a certificate (on Linux, or on a cluster) the ring is stored as is, and a copy of the registry gives away every app's key. Set `DataProtection:CertificatePath` where super-admins use two-factor sign-in, and keep backups of the registry as safe as the server. On Windows without one, the ring is encrypted with DPAPI, bound to the machine: on another (or with the certificate lost) the apps' keys can't be read, and their super-admins sign in with a recovery code, or are reset. A registry [moved to PostgreSQL](/operations/migration#metadata-and-the-registry) leaves the ring behind, and with it the apps' keys, but not the recovery codes: who had two-factor sign-in signs in with the password and one of those, and can only set it up again until they have (or another super-admin resets it, shown as **2FA to set up again** under **Super-admins**).
- A session of one with two-factor sign-in must have been signed in with a code: one a node made with the password alone (an older version, during an upgrade, say) is refused, by nodes of this version: an older node still lets the password alone in, so upgrade every node before anyone sets it up.
- [Single sign-on](#single-sign-on)'s super-admins (OIDC or SAML) don't have it here: they have no password, and their identity provider asks for its own second factor. Access tokens don't use it either.

### Single sign-on

The console can sign super-admins in with an OpenID Connect provider of its own, set in `Tenants:Console:Oidc:*` ([settings](/reference/configuration#tenants)). It is apart from `Auth:Oidc`, the default tenant's and every tenant's: a tenant's identity provider never signs anyone in at the console, nor the console's anyone in at a tenant. Register `https://admin.<base domain>/api/console/oidc/callback` at the provider, and name the groups whose members are super-admins:

```bash
Tenants__Console__Oidc__Authority=https://login.example.com/realms/corp
Tenants__Console__Oidc__ClientId=telltail-console
Tenants__Console__Oidc__ClientSecret=...
Tenants__Console__Oidc__SuperAdminGroups__0=telltail-super-admins
```

- **Only members of `SuperAdminGroups`** (as the ID token's `GroupClaim`, `groups` by default, says) get in, checked at every sign-in. Without a group the server doesn't start: it never lets in everyone the provider knows. Two-factor sign-in, where wanted, is the provider's to ask for.
- Someone's first sign-in makes a super-admin of them, named after their `preferred_username`, else `email`, else `sub` (with `-2` after it when that name is taken). It is never linked to a super-admin with a password, whatever their name or email: that one stays a separate account. The console's **Audit log** records it as made by `single sign-on`.
- Who has left the groups is refused at their next sign-in, and their sessions end then. Until then a session lasts its 8 hours: remove them under **Super-admins** to end it at once (a later sign-in, still in a group, makes them again). What they did meanwhile stays: a super-admin with a password they added, or a password they set, goes on working until removed or changed (the **Audit log** says who did it).
- These super-admins have **no password and no access tokens**: a token would go on working after they left the groups. Scripts use a super-admin with a password, as does `tenants super-admin add` on the server, which still works when the provider is down.

#### With SAML

The console can sign super-admins in with a SAML 2.0 identity provider of its own instead, or as well (a button each), set in `Tenants:Console:Saml:*` ([settings](/reference/configuration#tenants)). It is apart from `Auth:Saml`, the default tenant's and every tenant's, as the OIDC one is from `Auth:Oidc`: the console trusts only its own identity provider's certificates, and only assertions meant for it (its entity ID as the audience, its assertion consumer as the recipient), so an assertion sent to a tenant is refused here, even from the same identity provider. Its entity ID can't be a tenant's (one its `Auth:Saml:EntityId` sets, or without that, the one its `Auth:Saml:BaseUrl` gives): the server doesn't start. Register the console at the identity provider from its metadata, `https://admin.<base domain>/api/console/saml/metadata`, and name the groups whose members are super-admins:

```bash
Tenants__Console__Saml__IdpMetadataUrl=https://login.example.com/realms/corp/protocol/saml/descriptor
Tenants__Console__Saml__SuperAdminGroups__0=telltail-super-admins
```

It works as the tenants' [SAML sign-in](/operations/security#single-sign-on-saml) does (the identity provider's metadata or certificate, signed assertions, encrypted ones with `CertificateFile`, no sign-in the identity provider starts), with what the OIDC one settled for the console:

- **Only members of `SuperAdminGroups`** (as the assertion's `GroupAttribute`, `groups` by default, says) get in, checked at every sign-in; without a group the server doesn't start. An identity provider that leaves the groups out for being too many (Microsoft Entra ID's `groups.link`) gets nobody in: have it send only the groups assigned to the application.
- Each identity (the identity provider's entity ID and the NameID, persistent by default) is a super-admin of its own, made at its first sign-in, named after `UserNameAttribute` when set, else the `email` attribute, else the NameID. Never linked to a super-admin with a password, nor to one the OIDC sign-in made, by name or email. The **Audit log** records it as made by `SAML single sign-on`.
- Who has left the groups is refused at their next sign-in, and their sessions end then; **no password, no access tokens, no two-factor sign-in** of the console's: the identity provider asks for its own second factor.
- `BaseUrl` is the console's address, `https://admin.<base domain>` by default; set it for another scheme or port (`http://admin.logs.example.com:8080`), on the console's host. Each assertion and sign-in request is used once, on any node: they are recorded in the registry until they expire.

## Disable and delete

**Disabling** stops a tenant: its address answers `404`, agents' data is refused, its alerts and reports don't run. Its data stays, and enabling it brings everything back. Other nodes follow within `Tenants:RefreshInterval` (5 seconds); one that can't read the registry in PostgreSQL stops its tenants after a minute, until it can.

**Deleting** removes a disabled tenant with all its data: folder, databases and their [users](#database-users), its own users, keys. There is no undo, so it asks for the tenant's name. A removal that fails or is cut off is finished by deleting the tenant again. A folder or database that holds data but has lost its mark (`tenant.json`, the PostgreSQL database's comment, the ClickHouse table `telltail_tenant`) is never removed: check that it is the tenant's, remove it yourself, then delete the tenant. In scaled mode it is refused for two minutes after the disable, while nodes may still be stopping it, and a node that is down when a tenant is deleted keeps that tenant's folder, `<data>/tenants/<name>-<id>` (data not yet forwarded, caches): remove it by hand. Its settings in the server's configuration (`Tenants:Settings:<tenant>`) stay: remove them, as a new tenant of the same name would get them, its single sign-on and inputs included. What a tenant keeps elsewhere isn't removed either: [backups](/operations/backup), [snapshots](/operations/snapshots) and segments in [object storage](/operations/tiered-storage).

## Settings

A tenant starts from the server's own settings for how things work (query limits, seal and compaction, alert and report limits, live tail, GeoIP databases and so on), but not from those that name the operator's accounts, destinations, inputs or network:

| | In a tenant |
| --- | --- |
| Single sign-on, LDAP, SAML, Windows sign-in | Off until set for it |
| Email server (`Alerts:Email`) | None until set. `Alerts:PublicUrl` is the server's, at the tenant's host name |
| Syslog, GELF, Kafka and object storage inputs | None until set |
| Backups, snapshots, tiered storage, [templates](/features/templates#startup-apply) | Off until set |
| Webhooks, HTTP checks, forwarding and the assistant reaching private networks or the server itself | Refused until set (`Alerts:Webhook`, which forwarding follows too, `HttpChecks`, `Assistant`: `AllowPrivateNetworks`, `AllowLoopback`, `AllowedNetworks`) |
| [Plugins](/features/plugins) | Off until set: they are programs that run with the server's rights |

Change them for every tenant with `Tenants:Defaults:<setting>`, or for one with `Tenants:Settings:<tenant>:<setting>`, which wins. `{tenant}` in a value stands for the tenant's name. Read when a tenant starts: disable and enable it, or restart the server, to apply a change.

```sh
# Every tenant: email through the company's server, at most 100 GiB, scheduled backups to a folder each.
Tenants__Defaults__Alerts__Email__Host=smtp.example.com
Tenants__Defaults__Alerts__Email__From='{tenant} logs <logs@example.com>'
Tenants__Defaults__Storage__MaxBytes=107374182400
Tenants__Defaults__Backup__Enabled=true
Tenants__Defaults__Backup__Directory=/backups
Tenants__Defaults__Backup__Passphrase=...

# One tenant: its own single sign-on, and more room. In a variable's name, - is written _: my-team is MY_TEAM.
Tenants__Settings__acme__Auth__Oidc__Authority=https://login.acme.example
Tenants__Settings__acme__Auth__Oidc__ClientId=telltail
Tenants__Settings__acme__Auth__Oidc__ClientSecret=...
Tenants__Settings__acme__Storage__MaxBytes=1099511627776
```

- Any setting of the [configuration reference](/reference/configuration) can be set, except where the data goes, whether sign-in and API keys are required, `Metadata:*`, `Cluster:*`, `Tenants:*` and how the server listens.
- Sign-in providers, syslog and GELF listeners, Kafka and object storage inputs can be set for one tenant only, not in `Tenants:Defaults`: each would otherwise sign the same users in to, or feed, every tenant.
- A folder, bucket or prefix given to several tenants (`Backup:Directory`, `Snapshots:Destination`, `Storage:Archive`) gets a subfolder for each, by its id.
- LDAP sign-in: `Auth:Ldap:Timeout` holds for the whole process; the last tenant to start decides it.
- A mistake in `Tenants:Defaults` stops the server at startup. One in a tenant's settings fails that tenant, and the console shows why.

## Limits

| | |
| --- | --- |
| How many tenants | `Tenants:MaxTenants`. Unset, with the embedded store: as many as fit in memory; with ClickHouse: no limit |
| Memory of an embedded store | `Tenants:MemoryBytes` (1 GiB) for each tenant; the default tenant's takes 40% of the machine's memory unless `Storage:MemoryBytes` says otherwise (80% without tenants). A tenant given its own `Storage:MemoryBytes` isn't counted in what fits |
| Threads of an embedded store | A quarter of the cores for each tenant, 1 to 4; `Storage:Threads` |
| Storage | `Storage:MaxBytes`, for each tenant or one: past it, ingest is refused (`507`; gRPC `RESOURCE_EXHAUSTED`) until retention makes room. Syslog and GELF messages are dropped and counted; Kafka and object storage inputs wait |
| Queries at once | `Query:MaxConcurrent`: more wait for a turn within `Query:Timeout`, then get `503` (`busy`). Live tail, alerts, reports and rollups aren't counted |
| Ingest rate | `Ingest:MaxRecordsPerSecond` and `Ingest:MaxBytesPerSecond`: past either, ingest gets `429` with `Retry-After` (gRPC `UNAVAILABLE`); listeners and inputs wait ([details](/ingest/#delivery-and-back-pressure)) |
| ClickHouse queries | `Storage:ClickHouse:QuerySettings:<setting>`, sent with each of the tenant's reads: `max_threads`, `priority`, `max_execution_time`, `max_memory_usage`, `workload`, or a settings `profile` made on the server. A setting ClickHouse refuses fails that tenant, and the console shows ClickHouse's message. Quotas aren't settings: put them on a ClickHouse user, one for each tenant with [database users](#database-users) (`CREATE QUOTA … TO telltail_<name>_<id>`); without them every tenant shares the server's user, and its quota |

All of them are off by default, and settable for every tenant (`Tenants:Defaults`) or one (`Tenants:Settings:<tenant>`). They are per node: in scaled mode a tenant on three nodes may take three times its rate and queries.

```sh
# Every tenant: 4 queries at once, 20,000 records and 20 MB a second, ClickHouse reads on 4 threads and at most 4 GB each.
Tenants__Defaults__Query__MaxConcurrent=4
Tenants__Defaults__Ingest__MaxRecordsPerSecond=20000
Tenants__Defaults__Ingest__MaxBytesPerSecond=20000000
Tenants__Defaults__Storage__ClickHouse__QuerySettings__max_threads=4
Tenants__Defaults__Storage__ClickHouse__QuerySettings__max_memory_usage=4000000000
```

An idle tenant costs roughly the memory of its caches and connections, not its limit. Count connections in scaled mode: each tenant holds up to 10 to PostgreSQL on each node, and one more for its leader election.

## Scaled mode

Works as with one tenant: see [Scaling](/operations/scaling). The PostgreSQL user needs the `CREATEDB` right, and the ClickHouse one may create and drop databases (and both may make users, for [database users](#database-users) of tenants). Which node leads is settled for each tenant, so the jobs of many tenants spread over the nodes. The registry of tenants and super-admins is a schema, `telltail_tenants`, in the default tenant's PostgreSQL database.

### Database users

By default every tenant opens its databases with the server's credentials: what keeps it out of the others' is that its container only knows its own databases' names. As defence in depth, each tenant can sign in as a PostgreSQL and a ClickHouse user of its own, which the database servers let use only its databases, and as a [Redis user](#redis) of its own:

```sh
Tenants__DatabaseUsers__Enabled=true
Tenants__DatabaseUsers__Secret=<at least 32 characters, the same on every node>
```

Each user is named as the tenant's databases, `telltail_<name>_<id>`. Their passwords are derived from the secret and the tenant's id, and aren't stored anywhere. The users are made when a tenant is created, and checked before every start, so tenants created before are converted on their next start. A tenant whose users can't be made doesn't start (a new one isn't created), and the console says which right is missing: it never falls back to the server's credentials.

What the server's users need:

| | Right | What it does with it |
| --- | --- | --- |
| PostgreSQL | `CREATEROLE`, besides `CREATEDB` | Makes the tenant's role (`LOGIN`, with a SCRAM-SHA-256 verifier: the password itself is never sent), makes itself a member of it (`GRANT … TO` the server's user, `WITH INHERIT TRUE, SET TRUE` on 16 and later), so it can still mark and drop the database, and makes the role the owner of the database, and of the tables and sequences already in it. Takes `CONNECT` on the database away from `PUBLIC` |
| ClickHouse | `access_management`, and its rights `WITH GRANT OPTION` | Makes the user (`sha256_password`), grants it `ALL` on the tenant's database but dictionaries, and `SELECT` on `system.tables`, `system.parts`, `system.mutations`, `system.settings` and `system.server_settings`; not `system.asynchronous_metrics`, so where the server requires grants on system tables (`select_from_system_db_requires_grant`) a tenant's store goes by `max_server_memory_usage` alone, without its container's memory ([small servers](/features/traces#small-servers)). It may read `system.processes` (to stop its own queries), where a restrictive row policy shows it only its own. Not `KILL QUERY`: a tenant's user can stop its own queries only. `access_management` covers the row policies |

- **A wrong password** (a server restored from a backup, a user changed by hand) is set again when the tenant next starts.
- **A new secret** gives every tenant new passwords. Stop all nodes, change it on each, start them: they set the passwords again as the tenants start. Nodes with different secrets keep setting each other's passwords back.
- **Turn it on or off on all nodes in the same restart.** Turned off again, tenants go back to the server's credentials, which still have every right through the memberships; their users stay until the tenant is deleted. Deleting a tenant drops its users, also with the setting off.
- **Another server's user** (new credentials for the server) isn't a member of the tenants' roles, so it can't open their databases, even with the setting off. Give it each one first, as the old user or a superuser: `GRANT telltail_<name>_<id> TO <it> WITH ADMIN OPTION` (PostgreSQL 16 and later: `WITH ADMIN TRUE, INHERIT TRUE, SET TRUE`). Before dropping the old one, take away the default privileges it set up in each tenant's database, or `DROP ROLE` refuses: there, as the old user, `ALTER DEFAULT PRIVILEGES IN SCHEMA public REVOKE ALL ON TABLES FROM telltail_<name>_<id>`, and the same `ON SEQUENCES`.
- **Settings of the server's user** (a ClickHouse settings profile or quota, PostgreSQL's `ALTER ROLE … SET`, such as `statement_timeout`) aren't the tenants' users': give them theirs, or set limits on the server instead. For ClickHouse reads, `Storage:ClickHouse:QuerySettings` ([limits](#limits)) sends settings, a `profile` among them, without either.
- **ClickHouse with `access_control_improvements.users_without_row_policies_can_read_rows` off** (as older configurations have it), a row policy on a table hides its rows from every user without one, so a policy on `system.processes` would hide the server's own queries from it. There the tenants' users get neither the policy nor `system.processes`, and a cancelled query of a tenant's runs to its end on ClickHouse: keep `max_execution_time` in their settings profile or in `Storage:ClickHouse:QuerySettings` ([limits](#limits)). The server finds out as it starts tenants (and keeps the answer a few minutes), and then takes `system.processes` and its policy from every tenant's user. So after turning the setting off, restart every TellTail node too (a node that still takes it for on may leave a tenant's policy behind, hiding the queries from everyone else until a tenant next starts), or do it yourself for each `telltail_<name>_<id>`: `REVOKE SELECT ON system.processes FROM …`, then `DROP ROW POLICY … ON system.processes`.
- **ClickHouse with replicas**: users are made without `ON CLUSTER`. Keep them in replicated access storage (`user_directories` → `replicated`), or they exist only on the replica the server's connection reached.
- **Connection pools** (PgBouncer and the like) and `pg_hba.conf` must let the tenants' users in: an `auth_query` pool finds them by itself, a `userlist.txt` needs each.

What the users can still reach, by the database servers' defaults:

- PostgreSQL lets `PUBLIC` connect to every database not made by TellTail, the server's own (the default tenant's, with the registry) included, and `postgres` and `template1`. A tenant's user can't read the server's tables there, but it could take the advisory locks the server's nodes take turns with, and, on PostgreSQL 14 and older, make objects in `public` (after which it can't be dropped). Take `CONNECT` away: `REVOKE CONNECT ON DATABASE <each> FROM PUBLIC` (or refuse `telltail_*` users there in `pg_hba.conf`), and on 14 and older `REVOKE CREATE ON SCHEMA public FROM PUBLIC`.
- ClickHouse lets every user read system tables such as `system.query_log` and `system.processes`, which show other tenants' queries, unless `access_control_improvements.select_from_system_db_requires_grant` (and `select_from_information_schema_requires_grant`) are on. Turn them on: what the tenants' users need is granted.

#### Redis

Live tail between nodes goes through a Redis channel for each tenant (`Cluster:Redis`). With the setting on, each tenant signs in to Redis as a user of its own too, named and with a password derived as its database users' are, that may only publish and subscribe to its own channels (live tail, and its client's configuration channel next to it): no keys, no other channel, no pattern over them. A channel prefix in `Cluster:Redis` is in the rules too. Its rules, set with one `ACL SETUSER` (the password as its SHA-256, never itself):

```text
reset on #<sha256> resetchannels &telltail:live-tail:<tenant id> &telltail:live-tail:<tenant id>:config +subscribe +unsubscribe +publish +ping +echo +hello +role +client|setname +client|id +cluster|nodes +cluster|slots
```

`+role` lets its client find the primary among several nodes, and `+cluster|nodes` and `+cluster|slots` a Redis Cluster's slots; the rest is what the client sends as it connects. The tenant's connection turns off what else of the client's it may not run (its tie-breaker key, `CLIENT SETINFO`, `CONFIG` and `INFO`: it tells the primary from replicas by `HELLO` and `ROLE`), and its configuration channel is the tenant's own, so `ACL LOG` shows only what a tenant tried that it may not. Redis 6.2, 7.0, 7.4 and 8 are tested. `Tenants__DatabaseUsers__Redis=false` keeps the database users and leaves Redis to the server's credentials.

- **Found out, not configured.** Not every Redis has users: before 6.2 there are no channel rules, and managed services often take the `ACL` command away. As a node starts its first tenant it tries: where Redis answers that it doesn't know the command, has no channel rules, or doesn't let the server's user run it (`NOPERM`), the node logs one warning saying so, and its tenants sign in with the server's credentials, as without the setting. So it does through Sentinel (`serviceName` in `Cluster:Redis`): the tenant's client would sign in to the Sentinels too, where its user isn't made. Restart the node after fixing that. The server's Redis user needs `ACL SETUSER`, `ACL DELUSER` and `ACL USERS` (`+acl`).
- **Another error is a failure**, and the tenant doesn't start (the console says why) until its user can be made: it never falls back to the server's credentials. So is a node that answers as above after users were made on others, at the same start too.
- **A Redis that can't be reached isn't one**, nor one still loading its data after a restart (`LOADING`, `MASTERDOWN`). Live tail between nodes is down anyway: the tenant starts as its own user, made once Redis answers. Should Redis then turn out not to have users, a warning names the tenants started meanwhile: their live tail between nodes stays off until they start again (restart the node, or disable and enable them).
- **Made on every Redis node the server reaches.** Redis doesn't replicate users. They are made on every node the server's connection is connected to: those `Cluster:Redis` lists (list the replicas there too), and those its client finds from them, such as the other nodes of a Redis Cluster. Every 10 seconds each TellTail node checks that the tenants it runs have their users on each of them, and makes those that are missing: after Redis restarts without an ACL file, on a new or promoted replica. Meanwhile the tenant's live tail between nodes waits, and reconnects. TellTail never runs `ACL SAVE` or `CONFIG REWRITE`. A primary with a replica is tested (6.2 and 7.4); Redis Cluster isn't.
- **Started again**, a tenant's user is set again, rules and password: what was changed by hand goes.
- **Deleted with the tenant**, from every node the server reaches then, also with the setting off. A node that can't be reached may keep it, and so may one that refuses after users were made since the node started: a warning names it. With the setting off, a node that can't be reached is named only if the user was found on another, and one that refuses (as when the server's Redis user lost `+acl` with the setting) is passed over without a word. Drop it there with `ACL DELUSER telltail_<name>_<id>`. Turned off, tenants go back to the server's credentials, and their Redis users stay until the tenant is deleted.

## A tenant stays where it was created

Each tenant's entry in the registry says where its data is: events on the embedded store or ClickHouse, metadata in SQLite or PostgreSQL, as the server's settings were when it was created. A change of `Storage:Provider` or `Metadata:Provider` doesn't move them:

- A tenant whose data isn't where the server's settings say doesn't start, and the console says why. From the embedded store to ClickHouse and from SQLite to PostgreSQL, the server's `migrate` command [moves it](/operations/migration#tenants), with the server running on its new settings, and it starts without a restart; the console names the command. The other way round, change the setting back. From embedded to ClickHouse you can also delete it; the other way round deleting is refused, as its databases are out of the server's reach.
- The registry is kept where metadata is, so after a change of `Metadata:Provider` the server has another one. From SQLite to PostgreSQL, it refuses to start while the old one, `<data>/tenants/registry.db`, lists tenants: [move it](/operations/migration#metadata-and-the-registry) with `migrate registry --to postgres`, change the setting back, or move that file away to go on without them. From PostgreSQL to SQLite it can't tell: the tenants and super-admins are gone from the console until you change it back. Their data stays.

## Backups

Each tenant is backed up by itself, like an install: its Admins export and restore [backups](/operations/backup) of its metadata in **Settings**, and `Tenants:Defaults:Backup:*` schedules them for all. No tenant is backed up until one of the two is set up, whatever the default tenant does.

The registry (tenants, super-admins, the console's audit log and its single sign-on keys) isn't in any of these. Back up `<data>/tenants/registry.db` (with the server stopped, or with `sqlite3 registry.db ".backup …"`), or the PostgreSQL schema `telltail_tenants`. Without its entry a tenant isn't served, though its data is there.

## Bring in a separate install

The server's command `tenants adopt` makes another TellTail install a tenant of this one, with its users, keys, dashboards, alerts and events. It **moves** the data, so take a copy first, and stop the other server.

Both embedded: the server moves the other install's data folder, so it must be on the same disk (in a container, in the same volume), in a folder the server's user can write to, and belong to that user. `<data>/adopt/` is a good place to put it first:

```sh
# Linux service
sudo install -d -o telltail -g telltail /var/lib/telltail/adopt
sudo mv /var/lib/other-telltail /var/lib/telltail/adopt/acme
sudo chown -R telltail:telltail /var/lib/telltail/adopt/acme
sudo -u telltail env Storage__DataPath=/var/lib/telltail \
  /opt/telltail/TellTail.Server tenants adopt acme --data /var/lib/telltail/adopt/acme --name "Acme Inc."

# Docker, with a copy of the other install's data folder
docker exec <container> mkdir -p /data/adopt
docker cp ./other-telltail <container>:/data/adopt/acme
docker exec -u root <container> chown -R app:app /data/adopt/acme
docker exec <container> dotnet TellTail.Server.dll tenants adopt acme --data /data/adopt/acme --name "Acme Inc."
```

Both on the same ClickHouse and PostgreSQL: its databases are renamed. Run it as [above](#turn-it-on), with the server's settings:

```sh
TellTail.Server tenants adopt acme --metadata-database acme_meta --events-database acme_events
```

- Both must keep their data the same way: an embedded install can't become a tenant on ClickHouse in one step. [Migrate](/operations/migration) it first.
- Its users sign in again, at the new address, and its agents send there, with the keys they have.
- Its settings (single sign-on, email, inputs, plugins) were its server's: set them again under `Tenants:Settings:<tenant>`.
- If it is cut off (a crash, a kill), or fails and says that part of the data is moved, run the same command again after 5 minutes, with the same settings: it goes on where it stopped. Until then the console says **Being adopted**, and the tenant can't be deleted.
- Refused, with its data left as it is (though its event store is opened to check it, which brings one written by an older version up to this one's format): an install that is running, is being migrated, has segments in object storage or tenants of its own, or a name that is taken.

## Monitoring

- `/health/live` and `/health/ready` on the base domain (or an IP address) are the server's. A tenant that is down doesn't turn them unhealthy; watch the console, or `GET /api/tenants`.
- A tenant's lines in the server's log start with `[<tenant>]`, and structured logs have it as `telltail.tenant`.
- Metrics and traces of a tenant's requests and jobs are the process's, tagged `telltail.tenant`. A tenant has about 70 metrics, each a series or more of its own: mind what your metrics backend charges for.
