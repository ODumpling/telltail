# Event data snapshots

[Metadata backups](/operations/backup) hold users, keys, dashboards and settings, but not the events. Snapshots are the
backup of the **event data** in the embedded store: events, spans, metric data points and profile samples, sealed or
not, with the segment catalogs that describe them. They are consistent, incremental, and each one restores on its own
into a new server.

Snapshots are for the **embedded store** (`Storage:Provider=Embedded`). On ClickHouse, use ClickHouse's own backups
(`BACKUP ... TO Disk(...)` or `S3(...)`, or a replica): the server refuses to start with `Snapshots:Enabled=true` on
ClickHouse, and the API answers `409` (`not_embedded`).

## What a snapshot holds

- Every **segment file** the catalogs list (events, spans, metric data points, profile samples), with its sidecars: the
  token filter text searches use, and a profile segment's frames file. Segments in [tiered storage](/operations/tiered-storage)
  are downloaded from the bucket (checked against the size and MD5 recorded when they were archived) and copied like
  local ones, so a snapshot doesn't depend on the archive bucket, and stays restorable after retention deletes the
  archived objects.
- The **segment catalogs** and the **hot tables** (what isn't sealed into a segment yet), exported at one point in time.

Everything is copied **as stored**: every attribute and resource of every event, including those that name who sent it
(the id of the ingest API key, the client address when recorded). [Redaction](/ingest/redaction) and masking rules apply
at ingest, so a rule added later doesn't change events stored before it, in the store or in snapshots taken before;
likewise, events retention deletes from the store stay in the snapshots that hold them until those expire. Keep
snapshots under the same access rules as the data folder, and set `Snapshots:Retain` and `MaxAge` with your data
retention obligations in mind.

Not included: the metadata (see [Pairing with metadata backups](#pairing-with-metadata-backups)), the archive cache,
an event migration's state, and configuration.

## How a snapshot is consistent

A snapshot holds no lock that ingest, queries, seals, compaction, retention or archiving wait for:

1. It registers with the store's file reaper, the bookkeeping that already keeps a segment file a running query reads
   from being deleted, before it reads the catalog.
2. In **one transaction** of the store's database, it exports the four segment catalogs and the hot tables to Parquet
   and lists the files the catalogs name. A seal moves rows from a hot table into a new segment in one transaction, and
   compaction or retention swaps catalog rows in one, so each is wholly in the snapshot or not at all: no row is missing
   or there twice. This is why snapshots export the hot tables rather than sealing first: sealing would add a small
   segment for every snapshot (until compaction merges them) and take the seal lock, while the export changes nothing
   and takes milliseconds (the hot table is kept small by `Storage:Seal`).
3. Before it lets go of its registration, it **pins** exactly the files it listed. From then on compaction, retention
   and the archive job work as usual: files of segments they replace are deleted at once, except pinned ones, each of
   which is kept only until the snapshot has copied it (or found it already in the destination). Each file holds disk
   space at most until it is copied, not until the whole snapshot ends; a reused file (most of them, after the first
   snapshot) is let go straight away.
4. The files are copied four at a time.

A first snapshot of a large store, tiered storage especially (each archived segment is downloaded, checked, and uploaded
again), can take hours: at about 100 MB/s, 1 TB takes about three hours. Meanwhile only the segments it hasn't copied yet
are kept from deletion, at most four archived segments are on local disk at once (in `snapshot-tmp` in the data folder),
and every later snapshot copies only what is new.

## Incremental, and checked

Segment files never change once written, and every new segment (a seal, a compaction, a retention rewrite) gets a new
id in its path. So a snapshot copies a file only if the destination doesn't already have it from one of this server's
complete earlier snapshots: known by its path in the data folder (which holds the segment's id) and its size, and in
object storage also by its entity tag, which for a file uploaded in one piece is its MD5 (recorded in the manifest). Each
snapshot after the first copies only the segments written since, plus the exported catalogs and hot tables.

Every file's SHA-256 is recorded when it is copied, and checked on restore. To find damage **before** it is needed,
each snapshot also downloads a share of the files it reuses, those checked longest ago first, and checks them against
their SHA-256: `Snapshots:VerifyPercent` (default `10`) of the reused bytes, so with daily snapshots every file is
checked about every ten days. A damaged or missing one is copied again (from the store, which still has it), which
repairs every snapshot that names it; the run logs a warning naming it. `0` checks none; `100` checks everything on
every snapshot (downloading it all: mind egress costs). To check everything now, run the server's `snapshot verify`
command (see [Checking a destination](#checking-a-destination)).

Each snapshot's **manifest** lists every file and table it needs, with its size and SHA-256, so any one snapshot
restores on its own, whichever others have been deleted.

## Where snapshots go

`Snapshots:Destination` has **no default**: until it is set, no snapshot is taken (the page and the command-line client
say how to set it, and the API answers `409` `not_configured`). It is a folder, or `s3://bucket/prefix` for object
storage:

```text
<destination>/
  files/segments/events/2026/12/09/seg-<id>.parquet   segment files and sidecars, shared by every snapshot that has them
  snapshots/<id>/catalog/segments.parquet             the catalogs and hot tables of one snapshot
  snapshots/<id>/hot/events.parquet
  manifests/<id>.json                                 written last: a snapshot exists once its manifest does
  runs/<id>.json                                      a snapshot in progress (rewritten every minute, deleted when it ends)
```

- **A folder** (absolute, or relative to the data folder): a mounted volume, a network share. Put it on **another
  volume** than the data folder: on the same disk it protects against mistakes (a bad retention rule, a deleted
  segment) but not against losing the disk, and its growth competes with ingest for space. It can't be the data folder
  itself or one of the folders the store keeps files in (`segments`, `snapshot-tmp`, `snapshot-restore`): the server
  refuses to start. Each file is written under a temporary name, flushed to disk and renamed, and the rename is flushed
  too before the manifest is written. On Linux the folders and files are the server user's only. Before copying, a
  snapshot checks the folder's volume has room for what it will copy plus 1 GB to spare, and is refused (`NoSpace`)
  otherwise.
- **Object storage** (`s3://bucket/prefix`): through the same S3-compatible client and connection settings as
  [tiered storage](/operations/tiered-storage): `Storage:Archive:ServiceUrl`, `Region`, `ForcePathStyle`,
  `AccessKeyId` and `SecretAccessKey` (or the usual sources: environment, profile, instance or pod role). Tiered storage
  needn't be on. The credentials need `s3:PutObject`, `s3:GetObject`, `s3:DeleteObject` and `s3:ListBucket` on the
  prefix (and `s3:AbortMultipartUpload` for files over 1 GB, which are uploaded in 128 MB parts). Each upload (each part)
  carries its MD5, so the service refuses a body damaged on the way. A separate bucket is best (a different failure
  domain, its own versioning and lifecycle); in the tiered storage bucket, give snapshots and `Storage:Archive:Prefix`
  prefixes of their own, neither inside the other (the server refuses to start otherwise).

A snapshot is only listed once its manifest is written, and only after checking that every file it names is in the
destination. One that fails (a full disk, the network) deletes the files it added that no snapshot names; whatever a
crash leaves is deleted by a later retention pass.

### Sharing a destination

Each store has an id (kept in `snapshot-store-id` in its data folder; a store restored from a snapshot gets a new one),
recorded in each snapshot's manifest. Several servers can write to one destination, for example a server restored on a
new host while the old one still runs with the same configuration:

- Each server reuses files and applies retention to **its own** snapshots only; the others' are never deleted.
- A file is deleted only when no snapshot of any server names it, never while another snapshot is in progress (its
  `runs/` marker was written in the last 10 minutes), and never if it was written in the last hour (one being uploaded).

A server that is gone for good leaves its snapshots behind: `snapshot list` shows each one's store; delete that store's
`manifests/<id>.json` by hand once you no longer need them, and the next retention pass deletes their files. A copy of
a data folder keeps its store's id: don't run the original and the copy against one destination.

### Encryption

Snapshots are **not encrypted by TellTail**; they rely on the destination. They hold the same data as the data folder
and the tiered storage bucket, which TellTail doesn't encrypt either, and none of the credentials a metadata backup
holds (that is why those are always encrypted). Encrypting them would need a passphrase for scheduled snapshots and
would rule out the same file serving many snapshots by its path.

- In object storage, turn on the bucket's **default encryption**: server-side encryption with service-managed keys
  (`SSE-S3`, `AES256`) or with keys in a key management service (`SSE-KMS`, `aws:kms`, which adds key access control and
  audit). Other S3-compatible services have the same setting (often called server-side or bucket encryption): enable it
  for the bucket, since TellTail doesn't send encryption headers with each upload.
- For a folder, use an encrypted volume or file system.
- Either way, restrict who can read the destination as you would the data folder.

## Taking snapshots

Admins take one under **Settings › Backup** (**Take a snapshot now**), with the [command-line client](/guide/cli#snapshots):

```sh
telltail admin snapshot create --wait
telltail admin snapshot status
```

or the API: `POST /api/admin/snapshots` starts one in the background and answers `202` with its `id` (`409` `busy`
while one is being taken, `not_configured` without a destination). `GET /api/admin/snapshots` shows it as `currentId`
while it runs, then its result as `lastRun` (with the same `id`), and the snapshots in the destination (listed at most a
minute before; each run refreshes the list). `create --wait` follows its own snapshot this way. The embedded store runs
on one server, so every request reaches the one taking it.

### Scheduled snapshots

With `Snapshots:Enabled=true` (and a destination), the server takes a snapshot every `Snapshots:Interval` (default 1
day). The first is due an interval after this server's newest scheduled snapshot in the destination, so restarts don't
skip or repeat them, and snapshots taken on request don't move the schedule.

```sh
export Snapshots__Enabled=true
export Snapshots__Destination=s3://telltail-snapshots/prod
export Snapshots__Retain=14
```

### Retention

After each snapshot (scheduled or on request), retention keeps this server's newest `Snapshots:Retain` (default 7)
**scheduled** snapshots, and apart from them its newest `Snapshots:Retain` taken **on request**, so a few clicks of
**Take a snapshot now** never push out the scheduled ones. With `Snapshots:MaxAge` set, those older than that are
deleted too (the one just taken is always kept). Their manifests go first, so a snapshot being deleted is never listed
half-deleted; then every file under `files/`, `snapshots/` and `runs/` that no snapshot names (subject to the rules in
[Sharing a destination](#sharing-a-destination)). A segment file a kept snapshot still needs stays, however old the
snapshot that first copied it. While a manifest in the destination can't be read, only manifests are deleted (its files
might be among the rest); the last run then shows a warning.

### Failures

A failed snapshot (a damaged archived segment, a full disk, the bucket unreachable) is logged as an error with the
details, audit-logged (`snapshot.create`, failure, as the system; the entry says it failed, not what the destination
said), shown under **Settings › Backup**, and turns the `snapshot` health check `Degraded` (`/health/ready` stays `200`)
until one succeeds. On shutdown the server stops a snapshot in progress and waits (up to two minutes) for it to end
before closing the store.

## Restore

Restoring is a command of the server binary (like [migration](/operations/migration)), run **with the server stopped**,
into a data folder with **no event data**: a new server's, or one whose store is empty. It never replaces or merges
with existing events.

```sh
sudo -u telltail env Storage__DataPath=/var/lib/telltail-new \
  /opt/telltail/TellTail.Server snapshot list --from s3://telltail-snapshots/prod
sudo -u telltail env Storage__DataPath=/var/lib/telltail-new \
  /opt/telltail/TellTail.Server snapshot restore --from s3://telltail-snapshots/prod [--snapshot <id>]
```

It reads the same configuration as the server: `--from` defaults to `Snapshots:Destination`, object storage uses the
`Storage:Archive` connection settings, and `--snapshot` defaults to the newest (refused while a manifest in the
destination can't be read, as it might be the newest: name one then). In Docker, run it with the server's image and a
new volume (`docker run --rm -v telltail-new:/data -e ... telltail snapshot restore ...`). Exit code: 0 restored, 1
failed or refused, 2 bad arguments.

1. The data folder's volume must have room for the whole snapshot (archived segments are restored locally) plus 1 GB.
2. Every file is downloaded and checked against the size and SHA-256 in the manifest. A missing or damaged file stops
   the restore, naming it; what was downloaded is deleted.
3. The catalogs and hot tables are loaded in one transaction, which commits only if every file the loaded catalogs name
   is one the manifest lists (inside the data folder's `segments` folder, and restored). Every segment is restored as
   **local**, archived ones too: with tiered storage configured on the new server, the archive job moves the old ones to
   its bucket again. Once committed, nothing is undone: the files are the store's.
4. Start the server on the folder. Unsealed rows are sealed by the next seal as usual.

A restore is refused, changing nothing, when the data folder holds event data, when it is in use (the server is running),
when the snapshot isn't there, when its manifest lacks a table or names a file outside the segments, and when it was
taken by a newer TellTail (a newer manifest format, or columns this server doesn't have): restore it with that version
or newer.

::: warning Tiered storage on the restored server
Archived segments are stored under `Storage:Archive:Prefix` plus the segment's path, and a restored store has the same
segment paths as the one it came from. If the restored server uses the original's bucket **and** prefix while the
original still runs (or its objects are still needed), each server's retention deletes objects the other relies on. Give
the restored server a `Storage:Archive:Prefix` (or bucket) of its own. The restore command warns when the configured
prefix already holds objects.
:::

### Pairing with metadata backups

A new server needs both halves: restore the snapshot (events) into its data folder, start it, then restore a
[metadata backup](/operations/backup#restore) (users, API keys, signals, dashboards, alerts, settings). Take them close
together (for example, schedule both daily): the metadata refers to event data (pinned events by id, error groups by
fingerprint, events to the API key that sent them), so the closer the two were taken, the fewer such references point at
something the other doesn't have. The restored retention policy applies from the next retention pass; to keep
everything the snapshot holds, check it before that pass runs (at startup, then every `Storage:Retention:Interval`).

## Checking a destination

```sh
/opt/telltail/TellTail.Server snapshot verify [--from <destination>] [--snapshot <id>] [--repair]
```

downloads every file of a snapshot (every snapshot's by default) and checks it against the size and SHA-256 in the
manifest. Exit code 0 when all match, 1 when any is damaged or missing (each named) or a manifest can't be read. With
`--repair`, damaged segment files and sidecars are deleted, so the next snapshot copies them again from the store
(while it still has them), which repairs every snapshot that names them; a damaged exported table can't be repaired,
and that snapshot can't be restored. It can run while the server runs.
