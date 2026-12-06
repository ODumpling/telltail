# Backup and restore

TellTail can back up its **metadata** (everything but the events) to an encrypted file, on demand or on a schedule, and
restore it into the same server or another one, on SQLite or PostgreSQL in either direction.

## What a backup holds

Every table of the metadata store, so a restored server is the one you backed up:

- users (with their password hashes and security stamps), roles, single sign-on links, and personal access tokens (hashes)
- API keys (hashes), with their applied properties, redaction rules and ingest filters
- signals, dashboards, workspaces, saved queries and default workspaces, pinned events and query history
- alert rules with their state, groups and history, notification channels (with their secrets)
- HTTP checks (with their headers and bodies), plugin instances (with their settings), forwarding outputs (with their API keys)
- the default redaction rules, global ingest filters and retention policy

Secrets are included as stored (channel secrets, forwarding API keys, plugin settings, check headers); passwords, API
keys and access tokens only as hashes, so the same ones keep working after a restore. That is why a backup is always
encrypted: treat the file and its passphrase like the server's credentials.

Not included:

- **Events and spans.** They live in the event store (embedded storage or ClickHouse), not the metadata. Back up the data
  folder (`Storage:DataPath`) while the server is stopped, or use ClickHouse's own backups; to move events between stores
  see [Migration](/operations/migration).
- **The audit log.** It is the record of what happened on this server, so a restore never rewrites it: the restore itself
  is recorded there (`backup.restore`).
- **The sign-in cookie keys** (in the data folder, or the metadata database in [scaled mode](/operations/scaling)). They
  belong to the deployment, so sessions survive a restore when their user does (see below).
- Configuration (`appsettings.json`, environment variables), installed [plugins](/features/plugins) and TLS certificates.

## Back up

Admins download a backup under **Settings › Backup**, or with the [command-line client](/guide/cli#backups):

```sh
telltail admin backup create --out telltail.ttbackup
```

or the API: `POST /api/admin/backup` with `{ "passphrase": "…" }` returns the file. The passphrase needs at least 12
characters. Keep it: **without it a backup can't be restored**, and there is no way to recover it.

The backup is a consistent snapshot: all tables are read in one transaction.

## Restore

Under **Settings › Backup** (**Restore a backup**), with the command-line client, or `POST /api/admin/backup/restore` (multipart form:
`archive`, the file, and `passphrase`):

```sh
telltail admin backup restore telltail.ttbackup
```

A restore **replaces all the metadata** with the backup's, in one transaction: if anything fails, nothing changes. Ids are
kept, so dashboards, alert rules and links to them keep working; in PostgreSQL, id sequences move past both the restored
ids and the ones used before, so no id is handed out twice. Afterwards:

- **Sessions and tokens follow the restored users.** Each request checks the user and their security stamp, so a session or
  access token of a user who is in the backup unchanged keeps working, and anyone else's (a user added since the backup,
  or a server's own first admin when restoring into a new server) stops: sign in again with the backup's credentials. API
  keys are the backup's too.
- This node reloads its ingest filters, redaction rules, HTTP checks, plugin instances and forwarding outputs at once;
  other nodes pick the changes up on their next refresh (within seconds). An alert evaluation or check run already in
  progress finishes against what it read.
- The restore is audit-logged with the number of rows and when the backup was taken (never the passphrase).

A restore is refused, changing nothing, when:

| Reason | Status |
| --- | --- |
| The passphrase is wrong, or the file was changed or damaged (the encryption can't tell these apart) | `400` |
| The file isn't a TellTail backup | `400` |
| The backup has no enabled Admin (no one could manage the server) | `400` |
| Its rows don't fit the metadata store (such as a value too long for PostgreSQL) | `400` |
| It is from a newer TellTail (a newer metadata schema or file format) | `409` |

### Versions

A backup records the metadata schema it was taken with (the last metadata migration). A server restores backups of its
own schema and of **older** ones: tables and columns added since are left at their defaults (and settings tables get the
values a new install starts with). It refuses backups from a **newer** schema: upgrade the server first, then restore.
Backups taken on SQLite restore into PostgreSQL and the other way round.

## Scheduled backups

With `Backup:Enabled=true`, the server writes a backup every `Backup:Interval` (default 1 day) to `Backup:Directory`
(default `backups` in the data folder), encrypted with `Backup:Passphrase` or the first line of `Backup:PassphraseFile`
(read before each backup, so it can be rotated). The first one is written an interval after the newest in the folder, so
restarts don't skip or repeat them. In scaled mode only the leader writes them; point `Backup:Directory` at storage
you keep (a mounted volume), not a pod's own disk.

```sh
export Backup__Enabled=true
export Backup__PassphraseFile=/run/secrets/telltail-backup
export Backup__Retain=14
```

Each file, named `telltail-metadata-<UTC time>.ttbackup`, is written to a temporary file and renamed when complete, so a
crash never leaves a partial backup under that name. Files are readable by the server's user only (Linux). After each
backup, the newest `Backup:Retain` (default 7) are kept and older ones deleted; with `Backup:MaxAge` set, backups older
than that are deleted too (the newest is always kept). Other files in the folder are left alone.

Failures (an unreadable passphrase file, a full disk, the database down) are logged as errors, audit-logged
(`backup.create`, failure, as the system), shown under **Settings › Backup** with the error, and turn the `backup`
health check `Degraded` (`/health/ready` stays `200`) until a backup succeeds. `GET /api/admin/backup` returns the
schedule, the last run and the files, as seen by the node that answers. See the
[configuration reference](/reference/configuration#backup) for the settings.

With Helm, set them through `env` (for example `Backup__Enabled`) and mount the passphrase file and a volume for the
folder.

## Encryption

A backup file is `TTBACKUP`, a format version and a header followed by the encrypted document:

- The key is derived from the passphrase with **PBKDF2-HMAC-SHA256**, 600,000 iterations and a random 16-byte salt.
- The document (gzip-compressed JSON of every table) is encrypted with **AES-256-GCM** under a random 12-byte nonce;
  the header (version, iteration count, salt, nonce) is authenticated with it, so changing any byte of the file is
  detected.

Only standard algorithms from .NET are used. Anyone with the file and the passphrase can read every secret in it.
