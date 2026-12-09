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

Not included: the metadata (see [Pairing with metadata backups](#pairing-with-metadata-backups)), the archive cache,
an event migration's state, and configuration.

## How a snapshot is consistent

A snapshot holds no lock that ingest, queries, seals, compaction, retention or archiving wait for:

1. It registers with the store's file reaper, the bookkeeping that already keeps a segment file a running query reads
   from being deleted. From then on no file of a segment it may list is deleted until it is done, even if compaction
   merges the segment, retention deletes it or the archive job moves it meanwhile (they delete the files of segments
   they replace once no reader that started before still needs them; archived objects likewise).
2. In **one transaction** of the store's database, it exports the four segment catalogs and the hot tables to Parquet
   and lists the files the catalogs name. A seal moves rows from a hot table into a new segment in one transaction, and
   compaction or retention swaps catalog rows in one, so each is wholly in the snapshot or not at all: no row is missing
   or there twice. This is why snapshots export the hot tables rather than sealing first: sealing would add a small
   segment for every snapshot (until compaction merges them) and take the seal lock, while the export changes nothing
   and takes milliseconds (the hot table is kept small by `Storage:Seal`).
3. The transaction ends, and the files are copied (four at a time), without holding anything but the reaper's
   registration. Files the reaper keeps for it take disk space until it ends, as a long query's do.

## Incremental

Segment files never change once written, and every new segment (a seal, a compaction, a retention rewrite) gets a new
id in its path. So a snapshot copies a file only if the destination doesn't already have it: a file is known by its path
in the data folder (which holds the segment's id) and its size, from a complete earlier snapshot's manifest, with the
SHA-256 recorded when it was first copied. Each snapshot after the first copies only the segments written since, plus
the exported catalogs and hot tables. Hashing every file again on each snapshot would read all the data (and download
every archived segment) every time.

Each snapshot's **manifest** lists every file and table it needs, with its size and SHA-256, so any one snapshot
restores on its own, whichever others have been deleted.

## Where snapshots go

`Snapshots:Destination` (default `snapshots`, in the data folder) is a folder, or `s3://bucket/prefix` for object storage:

```text
<destination>/
  files/segments/events/2026/12/09/seg-<id>.parquet   segment files and sidecars, shared by every snapshot that has them
  snapshots/<id>/catalog/segments.parquet             the catalogs and hot tables of one snapshot
  snapshots/<id>/hot/events.parquet
  manifests/<id>.json                                 written last: a snapshot exists once its manifest does
```

- **A folder** (absolute, or relative to the data folder): a mounted volume, a network share. Each file is written
  under a temporary name, flushed to disk and renamed. On Linux the folders and files are the server user's only. The
  default, inside the data folder, protects against mistakes (a bad retention rule, a deleted segment) but not against
  losing the disk: point it at other storage.
- **Object storage** (`s3://bucket/prefix`): through the same S3-compatible client and connection settings as
  [tiered storage](/operations/tiered-storage): `Storage:Archive:ServiceUrl`, `Region`, `ForcePathStyle`,
  `AccessKeyId` and `SecretAccessKey` (or the usual sources: environment, profile, instance or pod role). Tiered storage
  needn't be on. The credentials need `s3:PutObject`, `s3:GetObject`, `s3:DeleteObject` and `s3:ListBucket` on the
  prefix. Each upload carries its MD5, so the service refuses a body damaged on the way. A separate bucket is best (a
  different failure domain, its own versioning and lifecycle); in the tiered storage bucket, give snapshots and
  `Storage:Archive:Prefix` prefixes of their own, neither inside the other (the server refuses to start otherwise).

A snapshot is only listed once its manifest is written. One that fails (a full disk, the network) deletes what it
uploaded; whatever a crash leaves is deleted by the next snapshot's retention pass. Give each server a destination of
its own: retention deletes every file under it that no kept snapshot names.

### Encryption

Snapshots are **not encrypted by TellTail**; they rely on the destination. They hold the same data as the data folder
and the tiered storage bucket, which TellTail doesn't encrypt either, and none of the credentials a metadata backup
holds (that is why those are always encrypted). Encrypting them would need a passphrase for scheduled snapshots and
would rule out the same file serving many snapshots by its path. Use the bucket's server-side encryption (SSE-S3 or
SSE-KMS) or an encrypted volume, and restrict who can read the destination.

## Taking snapshots

Admins take one under **Settings › Backup** (**Take a snapshot now**), with the [command-line client](/guide/cli#snapshots):

```sh
telltail admin snapshot create --wait
telltail admin snapshot status
```

or the API: `POST /api/admin/snapshots` starts one in the background (`202`; `409` `busy` while one is being taken) and
`GET /api/admin/snapshots` shows it running, the last result and the snapshots in the destination.

### Scheduled snapshots

With `Snapshots:Enabled=true`, the server takes a snapshot every `Snapshots:Interval` (default 1 day). The first is due
an interval after the newest in the destination, so restarts don't skip or repeat them. The job runs on the cluster leader
(on a single node, always that node).

```sh
export Snapshots__Enabled=true
export Snapshots__Destination=s3://telltail-snapshots/prod
export Snapshots__Retain=14
```

### Retention

After each snapshot (scheduled or on request), the newest `Snapshots:Retain` (default 7) are kept and older ones
deleted; with `Snapshots:MaxAge` set, those older than that are deleted too (the one just taken is always kept). Their
manifests go first, so a snapshot being deleted is never listed half-deleted; then every file under `files/` and
`snapshots/` that no kept manifest names. A segment file a kept snapshot still needs stays, however old the snapshot
that first copied it. While a manifest in the destination can't be read, only manifests are deleted (its files might be
among the rest); the last run then shows a warning.

### Failures

A failed snapshot (a damaged archived segment, a full disk, the bucket unreachable) is logged as an error, audit-logged
(`snapshot.create`, failure, as the system), shown under **Settings › Backup**, and turns the `snapshot` health check
`Degraded` (`/health/ready` stays `200`) until one succeeds.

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
`Storage:Archive` connection settings, and `--snapshot` defaults to the newest. In Docker, run it with the server's
image and a new volume (`docker run --rm -v telltail-new:/data -e ... telltail snapshot restore ...`). Exit code: 0
restored, 1 failed or refused, 2 bad arguments.

1. Every file is downloaded and checked against the size and SHA-256 in the manifest. A missing or damaged file stops
   the restore, naming it; what was downloaded is deleted.
2. The catalogs and hot tables are loaded in one transaction. Every segment is restored as **local**, archived ones too:
   with tiered storage configured on the new server, the archive job moves the old ones to its bucket again.
3. Start the server on the folder. Unsealed rows are sealed by the next seal as usual.

A restore is refused, changing nothing, when the data folder holds event data, when it is in use (the server is running),
when the snapshot isn't there, and when it was taken by a newer TellTail (a newer manifest format, or columns this
server doesn't have): restore it with that version or newer.

### Pairing with metadata backups

A new server needs both halves: restore the snapshot (events) into its data folder, start it, then restore a
[metadata backup](/operations/backup#restore) (users, API keys, signals, dashboards, alerts, settings). Take them close
together (for example, schedule both daily): the metadata refers to event data (pinned events by id, error groups by
fingerprint, events to the API key that sent them), so the closer the two were taken, the fewer such references point at
something the other doesn't have. The restored retention policy applies from the next retention pass; to keep
everything the snapshot holds, check it before that pass runs (at startup, then every `Storage:Retention:Interval`).
