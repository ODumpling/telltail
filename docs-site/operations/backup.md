# Backup and restore

TellTail can back up its **metadata** (everything but the events) to an encrypted file, on demand or on a schedule, and
restore it into the same server or another one, on SQLite or PostgreSQL in either direction.

## What a backup holds

Every table of the metadata store, so a restored server is the one you backed up:

- users (with their password hashes and security stamps), roles, single sign-on links, and personal access tokens (hashes)
- API keys (hashes), with their applied properties, redaction rules, ingest filters and parsing pipelines
- lookup tables (with their contents)
- signals, dashboards, workspaces, saved queries and default workspaces, pinned events and query history
- computed fields and [rollup](/features/rollups) definitions (their buckets are in event storage)
- error groups (their titles and statuses; the occurrences are events and spans, in event storage)
- alert rules with their state, groups and history, notification channels (with their secrets and tokens)
- HTTP checks (with their headers and bodies), plugin instances (with their settings), forwarding outputs (with their API keys)
- scheduled reports (with their recipients and when each last ran)
- the default redaction rules, global ingest filters, global parsing pipeline and retention policy

Secrets are included as stored (channel secrets and tokens, forwarding API keys, plugin settings, check headers); passwords, API
keys and access tokens only as hashes, so the same ones keep working after a restore. That is why a backup is always
encrypted: treat the file and its passphrase like the server's credentials.

Not included:

- **Events and spans.** They live in the event store (embedded storage or ClickHouse), not the metadata. On the embedded
  store, take [event data snapshots](/operations/snapshots): consistent while the server runs, incremental, to a folder
  or a bucket, archived segments included. On ClickHouse, use ClickHouse's own backups. To move events between stores
  see [Migration](/operations/migration).
  A copy of the data folder instead needs the server stopped, and with [tiered storage](/operations/tiered-storage) the
  data folder's catalog points at segments in the bucket, which a data folder backup doesn't hold. Restoring a copy taken
  before retention (or a per-filter rewrite) deleted some of those objects leaves catalog entries for objects that are
  gone, and queries over their time range fail. Turn on the bucket's versioning (and keep old versions as long as you
  keep data folder backups), so a deleted object can be restored to its key. Snapshots copy archived segments, so they
  don't have this problem.
- **Other [tenants](/operations/tenants#backups).** A backup holds the metadata of the tenant it is made in. The list of
  tenants and super-admins is in none.
- **GeoIP databases.** The `.mmdb` files [`Enrichment:GeoIp`](/ingest/enrichment#databases) points at are files on
  each node, not metadata: download them again, or back up the data folder.
- **The audit log.** It is the record of what happened on this server, so a restore never rewrites it: the restore itself
  is recorded there (`backup.restore`).
- **The sign-in cookie keys** (in the data folder, or the metadata database in [scaled mode](/operations/scaling)). They
  belong to the deployment, so sessions survive a restore when their user does (see below).
- **The [object storage inputs'](/ingest/object-storage) progress** (which objects each has read). Restoring an older copy
  would read, and store again, every object finished since, so a restore leaves it as it is.
- **[Rollup](/features/rollups) buckets**, which are in event storage, and the hours of late events the rollups are still
  to build again (restoring older ones would forget those noted since). A restored rollup this server still builds
  reads the buckets event storage has for it, and so does one whose buckets an [event data snapshot](/operations/snapshots#rollups)
  restored there (no definition there has built them since); any other (deleted or changed since the backup, so it may
  have missed late events meanwhile, or restored into another server) is built again from the events. How far retention may
  have deleted events (which rollups never build late events in again before) is about the events stored here, so the
  restore keeps it, adding what the restored retention policy's own record says; that includes what an event data
  snapshot restored there carried of the original server's (see [Snapshots](/operations/snapshots#rollups)).
- Configuration (`appsettings.json`, environment variables), installed [plugins](/features/plugins) and TLS certificates.

## Back up

Admins download a backup under **Settings › Backup**, or with the [command-line client](/guide/cli#backups):

```sh
telltail admin backup create --out telltail.ttbackup
```

or the API: `POST /api/admin/backup` with `{ "passphrase": "…" }` returns the file. The passphrase needs at least 12
characters. Keep it: **without it a backup can't be restored**, and there is no way to recover it.

The backup is a consistent snapshot, and making one holds back neither reads nor writes while it is read and
compressed. On PostgreSQL all tables are read in one transaction. On SQLite the database file is first copied with
SQLite's online backup (a page copy that reads the database like any other reader and takes time in proportion to
the file's size, audit log included) into a new folder under `.backup-tmp` beside the database, in the data folder (the same
volume and protection as the database; on Unix only the server's user can read it), the backup is read from the copy,
and the copy is deleted. The copy is of the whole file, so the data folder's volume needs room for it; a copy a crash
left behind is deleted by the next backup once it is an hour old. While the store stays locked, the backup is refused
after about 30 seconds by default, how long a command waits for a lock (`409`, `busy`; try again): the copy can't be
taken, or the backup can't be recorded in the audit log (a backup is never handed out unrecorded). A backup larger than a restore takes
(see below) is refused when it is made (`409`, `too_large`), so you don't find out when restoring it.

## Restore

Under **Settings › Backup** (**Restore a backup**), with the command-line client, or `POST /api/admin/backup/restore` (multipart form:
`archive`, the file, and `passphrase`):

```sh
telltail admin backup restore telltail.ttbackup
```

A restore **replaces all the metadata** with the backup's, in one transaction with its audit entry: if anything fails,
nothing changes. One restore runs at a time; the file can be at most 256 MiB, and its contents 256 MiB uncompressed. Ids are
kept, so dashboards, alert rules and links to them keep working; in PostgreSQL, id sequences move past both the restored
ids and the ones used before, so no id is handed out twice. Afterwards:

- **Sessions and tokens follow the restored users.** Each request checks the user and their security stamp, so a session or
  access token of a user who is in the backup unchanged keeps working, and anyone else's (a user added since the backup,
  or a server's own first admin when restoring into a new server) stops: sign in again with the backup's credentials. API
  keys are the backup's too.
- This node reloads its parsing pipelines, lookup tables, ingest filters, redaction rules, HTTP checks, plugin instances and forwarding outputs at once;
  other nodes pick the changes up on their next refresh (within seconds).
- Alert evaluations, HTTP check runs and scheduled report runs on the node that restores are paused: the restore waits for one that is saving
  its result, and an evaluation or run that read its rule or check before the restore finished doesn't save its result
  (its notifications may already have gone out). In [scaled mode](/operations/scaling) alert evaluations and scheduled
  HTTP check runs happen on the leader only, so the pause covers them only when the restore runs on the leader. Restored
  on another node, an evaluation or run in progress on the leader may still save what it read before the restore (one
  stale result, such as a rule's state or a check's last result); the next one reads the restored rows and corrects it.
  To avoid that, send the restore to the leader itself rather than through the load balancer (for example with
  `kubectl port-forward` to its pod): the leader logs `Node <name> is now the cluster leader` when it takes over.
- The restore is audit-logged with the number of rows and when the backup was taken (never the passphrase); a refused
  or failed restore is audit-logged as a failure (when the store was too busy to take the restore, recording that is
  best effort: if it is still busy a moment later, the refusal is logged instead).

A restore is refused, changing nothing, when:

| Reason | Status |
| --- | --- |
| The passphrase is wrong, or the file was changed or damaged (the encryption can't tell these apart) | `400` |
| The file isn't a TellTail backup | `400` |
| The backup has no enabled Admin (no one could manage the server) | `400` |
| Its rows don't fit the metadata store (such as a value too long for PostgreSQL, or two rows with one key) | `400` |
| It is from a newer TellTail (a newer metadata schema or file format) | `409` |
| It is from a TellTail too old to restore (see [Versions](#versions)) | `409` |
| The file is larger than 256 MiB, or its contents larger than 256 MiB uncompressed | `409` (a request well over the limit may get `413` from the server's request size limit instead) |
| Another restore is running, or the database couldn't take its locks or commit (on PostgreSQL, the restore waits for other user changes, then has the command timeout, about 30 seconds by default, to lock the tables) | `409` (try again) |

### Versions

A backup records the metadata schema it was taken with (the last metadata migration). A server restores backups of its
own schema and of **older** ones back to the last migration that moved or rewrote existing data (currently
`AlertChannelDelivery`): tables and columns added since are left at their defaults (and settings tables get the values
a new install starts with). A backup with a table or column this server doesn't have is refused, so nothing is dropped
silently. It refuses backups from a **newer** schema (upgrade the server first, then restore) and from before that
migration (restore it into the TellTail version it was taken with, upgrade that server, then back up again). Backups
taken on SQLite restore into PostgreSQL and the other way round.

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
crash never leaves a partial backup under that name. A temporary file left by a crash is deleted by a later backup
once it is an interval old (at least an hour), so a newer one, which may be another node's still being written to a shared
folder, is left alone. Files are readable by the server's user only on Linux; on Windows
they inherit the folder's permissions (by default the data folder's), so keep that folder readable by the server's
account and administrators only. After each backup, the newest `Backup:Retain` (default 7) are kept and older ones
deleted; with `Backup:MaxAge` set, backups older than that are deleted too (the one just written is always kept). Every
file in the folder named like a scheduled backup counts, so don't keep downloaded backups there under their original
names; other files are left alone.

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

Only standard algorithms from .NET are used. Anyone with the file and the passphrase can read every secret in it. The
server clears the decrypted document's buffers after use where practical; the restored rows themselves stay in memory
until collected.
