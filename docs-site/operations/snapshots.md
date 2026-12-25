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
- Each [rollup](/features/rollups)'s **buckets and progress** (how far it is built, where its expired buckets end, and
  its layout), exported at the same point: the buckets are those of the events in the snapshot, including the buckets
  of events retention had already deleted (rollups are meant to outlast the events). Their [sealed buckets'
  files](/features/rollups#in-the-embedded-store) (`segments/rollups`) are copied like segment files, from manifest
  format 4 on. See [Rollups](#rollups) for how they're restored.
- **How far retention may have deleted events** when it was taken (the server's record of it, which rollups never
  build late events in again before, and the retention policy then), read once the tables are exported, in the
  manifest.

Everything is copied **as stored**: every attribute and resource of every event, including those that name who sent it
(the id of the ingest API key, the client address when recorded). [Redaction](/ingest/redaction) and masking rules apply
at ingest, so a rule added later doesn't change events stored before it, in the store or in snapshots taken before;
likewise, events retention deletes from the store stay in the snapshots that hold them until those expire. Keep
snapshots under the same access rules as the data folder, and set `Snapshots:Retain` and `MaxAge` with your data
retention obligations in mind.

Not included: the metadata (see [Pairing with metadata backups](#pairing-with-metadata-backups)), the rollup
definitions among it (the buckets are kept under each definition's data key), the archive cache, an event migration's
state, and configuration.

Snapshots taken before they held rollups (manifest format 1) still restore: their rollups are built again from the
restored events, as then. Those taken before they held how far retention may have deleted events (format 2) still
restore too, with the limit that came with them (see [Rollups](#rollups)), and so do those taken before rollups had
sealed buckets (format 3): every bucket in them is hot, and the restored server seals the old ones out. A snapshot
taken by a newer TellTail (a newer manifest format) is refused, naming the version that took it, rather than restored without what it holds:
restore it with that version or newer.

## How a snapshot is consistent

A snapshot holds no lock that ingest, queries, seals, compaction, retention or archiving wait for:

1. It registers with the store's file reaper, the bookkeeping that already keeps a segment file a running query reads
   from being deleted, before it reads the catalog.
2. In **one transaction** of the store's database, it exports the four segment catalogs, the hot tables and the rollup
   tables to Parquet and lists the files the catalogs name. A seal moves rows from a hot table into a new segment in one transaction, and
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
are kept from deletion, at most four archived segments are on local disk at once (in a new `snapshot-tmp-<random>` folder in the data folder,
deleted when it ends; one a crash leaves is deleted by the next snapshot, retention pass or take-over. Its
contents go first and its mark last, so one only partly deleted, a file in it still held open, is still reclaimed; a
link in it goes itself, never what it points to, and a file system mounted in it is never entered),
and every later snapshot copies only what is new.

## Incremental, and checked

Segment files never change once written, and every new segment (a seal, a compaction, a retention rewrite) gets a new
id in its path. So a snapshot copies a file only if the destination already has it from a complete earlier snapshot,
unchanged since it was copied: known by its path in the data folder (which holds the segment's id), its size, and the
version the destination gave it when it was written, recorded in the manifest. In object storage that is the entity
tag the service answered with (compared tag to tag, so it needn't be the MD5: server-side encryption with `SSE-KMS` or
`SSE-C`, and multipart uploads, are reused like any other); in a folder, its modification time. A file written again
since (by hand, or another tool) is copied again. Each snapshot after the first copies only the segments written since,
plus the exported catalogs, hot tables and rollup tables.

Every file's SHA-256 is recorded when it is copied, and checked on restore. To find damage **before** it is needed,
each snapshot also downloads a share of the files it reuses, those checked longest ago first (by the snapshots' order,
which each numbers after those before it, so a clock set back doesn't skew it), and checks them against
their SHA-256: `Snapshots:VerifyPercent` (default `10`) percent of them, rounded up, so every reused file is checked at
least once every ten snapshots (every `100 / VerifyPercent`). A damaged or missing one is copied again (from the store,
which still has it), which repairs every snapshot that names it; the run logs a warning naming it. `0` checks none;
`100` checks everything on every snapshot (downloading it all: mind egress costs). To check everything now, run the
server's `snapshot verify` command (see [Checking a destination](#checking-a-destination)).

Each snapshot's **manifest** lists every file and table it needs, with its size and SHA-256, so any one snapshot
restores on its own, whichever others have been deleted.

## Where snapshots go

`Snapshots:Destination` has **no default**: until it is set, no snapshot is taken (the page and the command-line client
say how to set it, and the API answers `409` `not_configured`). It is an absolute folder path, or `s3://bucket/prefix`
for object storage:

```text
<destination>/
  telltail-snapshots.json                             the store that owns the destination (see below)
  files/segments/events/2026/12/09/seg-<id>.parquet   segment files and sidecars, shared by every snapshot that has them
  snapshots/<id>/catalog/segments.parquet             the catalogs, hot tables and rollup tables of one snapshot
  snapshots/<id>/hot/events.parquet                   (rollups: hot/rollup_state.parquet, hot/rollup_rows.parquet)
  manifests/<id>.json                                 written last: a snapshot exists once its manifest does
  repairs/<id>.json                                   damaged files snapshot verify --repair found, for the next snapshot
  runs/<id>.json                                      what a snapshot is writing, or retention leaving (see below)
  leases/<store id>.json                              held by the owner while it writes or deletes there (see below)
```

- **A folder**, as an absolute path: a mounted volume, a network share. Put it on **another volume** than the data
  folder: on the same disk it protects against mistakes (a bad retention rule, a deleted segment) but not against losing
  the disk, and its growth competes with ingest for space. It can't be inside the data folder, nor hold it (the data
  folder's parent, or the root of its volume): the server refuses to start. Each file is written under a temporary name,
  flushed to disk and renamed, and each new folder and rename is flushed too before the manifest is written; a flush the
  file system refuses fails the snapshot (one that doesn't support flushing folders, such as some network file systems,
  is accepted). On Linux the folders and files are the server user's only. Before copying, a snapshot checks the
  folder's volume has room for what it will copy plus 1 GB to spare, and is refused (`NoSpace`) otherwise.
- **Object storage** (`s3://bucket/prefix`): through the same S3-compatible client and connection settings as
  [tiered storage](/operations/tiered-storage): `Storage:Archive:ServiceUrl`, `Region`, `ForcePathStyle`,
  `AccessKeyId` and `SecretAccessKey` (or the usual sources: environment, profile, instance or pod role). Tiered storage
  needn't be on. The credentials need `s3:PutObject`, `s3:GetObject`, `s3:DeleteObject` and `s3:ListBucket` on the
  prefix (and `s3:AbortMultipartUpload` for files over 1 GB, which are uploaded in 128 MB parts, larger for a file that
  would need more than 10,000). Each upload (each part) carries its MD5, so the service refuses a body damaged on the
  way. A separate bucket is best (a different failure domain, its own versioning and lifecycle); in the tiered storage
  bucket, give snapshots and `Storage:Archive:Prefix` prefixes of their own, neither inside the other (the server
  refuses to start otherwise).

  An upload (or a part of one) that fails in a way that may pass (a `5xx`, `408`, `429` or `499` answer, a dropped
  connection), or that sends nothing for `Storage:Archive:StallTimeout` (5 minutes), is sent again, up to 3 times in
  all, each retry logged as a warning naming the key, the reason and the attempt. A slow upload that keeps sending is
  never cut off. The server's lease is checked before each attempt, so one that lost it while retrying sends nothing
  more. An attempt given up can still complete at the service later: it carries the same bytes (the service checks each
  body against its MD5), so it leaves the same object; where the service gives that object another entity tag
  (server-side encryption with KMS), the next snapshot finds a version tag it didn't record and copies the file again.

A snapshot is only listed once its manifest is written, and only after checking that every file it names is in the
destination. One that fails (a full disk, the network) deletes the files it added that no snapshot names; whatever a
crash leaves is deleted by a later retention pass.

### One server per destination

Each store has an id (kept in `snapshot-store-id` in its data folder; a store restored from a snapshot gets a new one: a
restore refuses a data folder that still holds an old one).
The first snapshot into a destination claims it, writing that id to `telltail-snapshots.json` only if there is none: in
a folder with a rename that doesn't replace, in object storage with a conditional write (`If-None-Match: *`), so of two
servers claiming one at once, one wins. The storage service must support conditional writes (AWS S3 and most
S3-compatible services do): one that refuses them (501, or a 400 about `If-None-Match`), or ignores them (a second
conditional write of the owner file, made to check, goes through), is refused with an error saying so (`Unsupported`),
and no snapshot is taken there. A service that ignores them keeps the owner file the claim wrote (taking it back only if
it is still this claim's would need a conditional delete, which such a service doesn't offer either): every server is
refused there until you delete it. That check is recorded in the owner file once it passes; until then (a check interrupted by
a dropped connection, say) every snapshot and retention pass makes it again. From then on only
that store's server takes snapshots there, applies retention there or acts on repair reports there; another server's
snapshot fails, naming the owner, and changes nothing. A destination that isn't empty and has no owner file (a folder or
prefix used for something else) is refused too; what a volume or console puts in an empty one doesn't count
(`lost+found`, `System Volume Information`, a recycle bin, a `.snapshot` folder, an object storage "folder" marker), but a
subfolder of its own (`/mnt/backup/telltail-snapshots`) is best. On one server, snapshots, retention and a take-over run
one at a time.

To move a destination to another store, typically a server restored on a new host, **take it over**, with the new
server stopped:

```sh
sudo -u telltail env Storage__DataPath=/var/lib/telltail-new \
  /opt/telltail/TellTail.Server snapshot take-over [--from s3://telltail-snapshots/prod]
```

(or `snapshot restore --take-over`, which does so once the restore succeeds). The new store then owns every snapshot
there: its retention keeps and deletes them as its own. Take over only once the old server is gone for good (or point it
elsewhere): otherwise give the new server a destination of its own. A copy of a data folder keeps its store's id: don't
run the original and the copy against one destination.

#### Leases

While the owner changes anything in the destination (a snapshot, a retention pass), it holds a **lease** there,
`leases/<store id>.json`: which store, on which host, doing what, renewed every 5 minutes and deleted when it's done. A
lease not renewed for 30 minutes is **stale**: its server is taken to be stopped. A lease's age is judged by when the
destination stored it (the storage service's clock, or the file's last-written time), not by the time its server
recorded, so a server whose clock ran ahead doesn't hold the destination up longer. One stored more than 30 minutes in
the future doesn't hold retention up, but a take-over is refused over it too (`InUse`, without `--force`): its server's
clock, or the destination's, is off, and that server may be running. A take-over is refused (`InUse`,
naming the server, what it's doing and when its lease was last renewed) while another store's lease is fresh: stop that
server, and once its lease is let go (it is when the server stops cleanly) or stale, take over. If the old server is
stopped for sure but its lease isn't stale yet (it crashed, or its host is gone), `--force` takes over at once:

```sh
/opt/telltail/TellTail.Server snapshot take-over --force [--from <destination>]
```

**`--force` is your word that the old server is stopped.** Should it still be running after all, it stops at its next
step, before it publishes anything: it reads the owner file again before it writes a snapshot's journal and manifest,
every 100 file writes, and before each batch of 100 deletes (retention, or cleaning up after a failed snapshot), and stops
(`NotOwner`) once another store owns the destination. It also stops on its own once it couldn't renew its lease for 15
minutes (half the time it takes to go stale, so clocks may disagree by a few minutes), before another server could take
the destination over without `--force`: by the machine's monotonic clock or its wall clock, whichever has gone further
(a suspended Linux VM's monotonic clock doesn't count the suspension; its wall clock does). It looks before every file
write and every delete, and before it deletes the journal and repair reports of a snapshot it published or cleaned up after. While another store's lease is fresh, the new owner's retention deletes no file
no snapshot names (the run shows a warning), and files written in the last hour never.

What remains, by design rather than chance: a server paused longer than its lease lasts (a stopped process resumed), or
one still running when `--force` was used, finishes **what it was doing** when it resumes before a check stops it: the
writes under way (up to 4 at once) or one delete. A wall clock set back during the pause hides it from that check;
then the server goes on until its next look at the owner file or its next lease renewal finds the destination taken
over: at most 100 file writes, or one batch of up to 100 deletes. Deletes can only be of files no snapshot it could read named, which the new owner may have just reused; the next snapshot checks every file it names is
there before it is published, and a missing one makes it fail and copy it again. Stop the old server before taking over
(without `--force`) and there is no window at all.

Two writes of the owner file aren't conditional: a take-over's, and the one recording the check above. Two take-overs
run at once, or a take-over landing between a server's last check of the owner file and its recording, can have one
replace the other: a recording delayed past a take-over makes the old store the owner again. That never deletes
anything: the store the file names then owns the destination, and the other's next check refuses it (`NotOwner`), naming
the owner, so you stop that server and take over again. Replacing the file only if unchanged (`If-Match`) would close
this, but S3-compatible services support it far less widely than the `If-None-Match` writes TellTail requires.

### What retention deletes

Nothing in a destination is deleted unless TellTail has a record of writing it. Before a snapshot writes anything, it
writes a **journal** (`runs/<id>.json`) listing every key it may write, and deletes it once its manifest names them (or
it has cleaned up after failing); before retention deletes expired snapshots' manifests, it journals their files. So a
crash at any point leaves files a journal records, and a later retention pass deletes those no snapshot names, once
older than an hour, with the journal. Only journals the owner (or the store it took over from) wrote count, under their
own id; others are ignored and listed by `snapshot verify`. A file nothing records (one copied in by hand, an import,
another tool's) is never deleted, whatever its name, even after a take-over of a destination that held other things;
`snapshot verify` lists those under `files/` and `snapshots/`. A snapshot never writes over such a file either: if
one is just where a segment of the store would go (or would be, on a file system that ignores case, spelled otherwise:
`Files/segments/…`), the snapshot fails (`NotOwner`), naming it, and goes ahead once it is moved away. Nor does it
write over a snapshot of its own id (one given twice), or a run journal of its id (an interrupted run's, the only record
of what it left, or a file TellTail didn't write; spelled otherwise too where case is ignored), nor does its cleanup
delete one.

A failed snapshot deletes what it added that no snapshot names (read again after deleting its manifest, so if the
manifest's write went through and deleting it failed, nothing it names is deleted). If the manifest's write fails but it
is there, whole (the answer was lost on the way), the snapshot succeeded.

A manifest of a format this server doesn't know (a newer server's, before a downgrade) counts as one it can't read:
retention never expires it, and while it is there deletes no segment file (nor the tables of newer kinds it holds, such
as rollup tables to a server that predates them). Snapshots of earlier formats (an older server's) expire as usual.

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
while it runs, then its result as `lastRun` and among `recentRuns` (the last 20, by `id`), and the snapshots in the
destination (listed at most a minute before; each run refreshes the list). `create --wait` follows its own snapshot this
way, even when another starts right after it. The embedded store runs
on one server, so every request reaches the one taking it.

### Scheduled snapshots

With `Snapshots:Enabled=true` (and a destination), the server takes a snapshot every `Snapshots:Interval` (default 1
day). The first is due an interval after the newest scheduled snapshot in the destination, so restarts don't
skip or repeat them, and snapshots taken on request don't move the schedule.

```sh
export Snapshots__Enabled=true
export Snapshots__Destination=s3://telltail-snapshots/prod
export Snapshots__Retain=14
```

### Retention

After each snapshot (scheduled or on request), retention keeps the newest `Snapshots:Retain` (default 7) **scheduled**
snapshots in the destination, and apart from them the newest `Snapshots:Retain` taken **on request**, so a few clicks of
**Take a snapshot now** never push out the scheduled ones. With `Snapshots:MaxAge` set, those older than that are
deleted too (the one just taken is always kept). Their manifests go first, so a snapshot being deleted is never listed
half-deleted; then every file a journal records that no snapshot names and that wasn't written in the last hour (see
[What retention deletes](#what-retention-deletes)). A segment file a kept snapshot still needs stays, however old the
snapshot that first copied it. While a manifest in the destination can't be read, no segment file is deleted (its files
might be among them), only partly written files and the tables of snapshots with no manifest at all; the last run shows
a warning until it is removed or repaired (`snapshot verify` names it).

### Failures

A failed snapshot (a damaged archived segment, a full disk, the bucket unreachable) is logged as an error with the
details, audit-logged (`snapshot.create`, failure, as the system; the entry says it failed, not what the destination
said), shown under **Settings › Backup**, and turns the `snapshot` health check `Degraded` (`/health/ready` stays `200`)
until one succeeds. On shutdown the server stops a snapshot in progress and waits (up to two minutes) for it to end
before closing the store.

## Restore

Restoring is a command of the server binary (like [migration](/operations/migration)), run **with the server stopped**,
into a data folder where the event store hasn't been created: a new server's (its metadata database may be there), with
no `hot.duckdb`, no `hot.duckdb.wal` and no files in a `segments` folder. It never replaces or merges with existing
events, and opening the new store writes nothing that was there and deletes nothing.

```sh
sudo -u telltail env Storage__DataPath=/var/lib/telltail-new \
  /opt/telltail/TellTail.Server snapshot list --from s3://telltail-snapshots/prod
sudo -u telltail env Storage__DataPath=/var/lib/telltail-new \
  /opt/telltail/TellTail.Server snapshot restore --from s3://telltail-snapshots/prod [--snapshot <id>] [--take-over]
```

It reads the same configuration as the server: `--from` defaults to `Snapshots:Destination`, object storage uses the
`Storage:Archive` connection settings, and `--snapshot` defaults to the newest (refused while a manifest in the
destination can't be read, as it might be the newest: name one then). In Docker, run it with the server's image and a
new volume (`docker run --rm -v telltail-new:/data -e ... telltail snapshot restore ...`). Exit code: 0 restored, 1
failed or refused, 2 bad arguments.

1. The data folder's volume must have room for the whole snapshot (archived segments are restored locally) plus 1 GB.
2. Every file is downloaded and checked against the size and SHA-256 in the manifest. A missing or damaged file stops
   the restore, naming it; what was downloaded is deleted.
3. The catalogs, hot tables and rollup tables are loaded in one transaction, which commits only if every file the loaded catalogs name
   is one the manifest lists (inside the data folder's `segments` folder, and restored). Every segment is restored as
   **local**, archived ones too: with tiered storage configured on the new server, the archive job moves the old ones to
   its bucket again. Once committed, nothing is undone: the files are the store's.
4. Start the server on the folder. Unsealed rows are sealed by the next seal as usual; rollups wait for their
   definitions (see [Rollups](#rollups)).

A restore is refused, changing nothing, when the data folder holds an event store (`hot.duckdb` or its write-ahead log,
even an empty one, which could be a hard link to another file, or `snapshot-store-id`, an old server's id, which would
make the restored server that one, owner of its destination: if the store holds nothing you need, stop the server and
remove them and the `segments` folder) or files anywhere in its `segments` folder (any signal's: `events`, `spans`,
`metrics`, `profiles`; opening the store would delete them), when another restore or a server has the folder, when the snapshot isn't there, when its manifest has no format this server knows, lacks a table or a file's size or
SHA-256, or names a file that isn't a plain path in the segments folder (`..`, `.`, empty parts, a part ending in a dot or
space, a device name) or an impossible size, SHA-256 or sequence number, when the data folder has a link where the restore
or the store writes (its `segments` folder itself or anything in it, the lock file `store.lock`: a
symbolic link, junction or mounted folder), and when it was taken by a newer TellTail (a newer manifest format, or columns this
server doesn't have): restore it with that version or newer. Only those paths are looked at: the data folder may itself
be a link, or sit at a volume's root beside `lost+found` or other folders the server can't read. A restore holds the data folder from
its checks to its cleanup, so no other restore or server opens a store there meanwhile. A restore that fails (opening
the store too) removes the store files it created, so the folder can be restored into again. It downloads the tables into
a new folder of its own (`snapshot-restore-<random>`) and deletes only that; one a crash leaves can be deleted.

A `segments` folder on another disk through a link can't be restored into directly: restore first, then (with the server
stopped) move the `segments` folder there and link it. A running store works through such a link like any folder.

The restored store has an id of its own, so it doesn't own the destination it came from: add `--take-over` to take it
over once the restore succeeds (see [One server per destination](#one-server-per-destination)), or give the server a
destination of its own.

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

### Rollups

A snapshot keeps each [rollup](/features/rollups)'s buckets under its **data key**, which belongs to the rollup's
definition, in the metadata. The restore marks them **restored**, and the server then matches them to definitions by
data key:

- A rollup **defined** on the new server with that data key (its metadata database was kept, or a metadata backup is
  restored afterwards) keeps its buckets and its progress (how far it was built, where its expired buckets end), and is
  built on from where the snapshot left it, buckets of events retention had deleted included. A
  [metadata restore](/operations/backup#restore) keeps the data key of each rollup whose buckets were restored (rather
  than giving it a new one, as it does for a rollup the server doesn't build).
- A rollup **changed** between the snapshot and the metadata (another query or interval, or rebuilt) has another data
  key: built again from the restored events, as a new one. One whose layout this version stores differently is built
  again too.
- Restored buckets **no definition claims** are kept for **30 days** from the restore, for the metadata backup that
  defines them, then deleted like any rollup's unused buckets. A rollup made by hand on the new server, even with the
  same query, has a new data key: it is built from the events, and never claims them.

Restore the **snapshot first, then the metadata backup**, within 30 days: a metadata restore keeps only the data keys
of buckets already restored (one run before the snapshot gives every rollup the server doesn't build a new data key,
so the snapshot's buckets are never claimed). Late events sent to the new server before the metadata is restored are
kept for the restored rollups, and built in once their definitions are back.

How far the original server's retention may have deleted the snapshot's events comes with it: the restore keeps it in
the event store, and the server adds it to its own record (before rollups build anything, or an
[event migration](/operations/migration)'s cut-over), where a metadata restore keeps it as it keeps the rest of that
record. So a late event in an hour whose events the original server's retention had deleted isn't built into the
restored rollups' buckets, which still count those events, even when a policy was shortened (and applied) between the
metadata backup and the snapshot. Rollups made, rebuilt or changed on the new server an hour or more after the
snapshot was taken never counted those events, and build such late events in.

Limits: the few late events noted on the original server in the minutes before the snapshot, not yet built in by then,
are missing (their notes are metadata, which backups leave out). And a snapshot taken before snapshots carried how far
retention may have deleted events (manifest format 2) doesn't hold it: a late event in an hour whose events a
retention policy shortened between the metadata backup and the snapshot had deleted is built in from the events left,
dropping what the rollup counted of the deleted ones.

## Checking a destination

```sh
/opt/telltail/TellTail.Server snapshot verify [--from <destination>] [--snapshot <id>] [--repair]
```

downloads every file of a snapshot (every snapshot's by default) and checks it against the size and SHA-256 in the
manifest, changing nothing, so it can run while the server runs. It names each damaged or missing file and the
snapshots that can't be restored as they are; a manifest it can't read (an entry missing a field), one a restore would
refuse (it follows no path such a manifest names), and files whose size or SHA-256 two snapshots disagree on are
reported and not checked. It also lists the files under `files/` and `snapshots/` that no snapshot names and no journal
records, and the journals under `runs/` that don't count (see [What retention deletes](#what-retention-deletes)):
retention never deletes them. Exit code 0 when all
match, 1 otherwise.

With `--repair`, it also records the damaged segment files and sidecars in `repairs/<id>.json`; it deletes nothing. The
server's next snapshot downloads and checks each of them (whatever `VerifyPercent` says) and copies a damaged one again
from the store, which repairs every snapshot that names it, then deletes the report. A report acts only on files a
snapshot names; anything else under `repairs/` is left alone. One the store no longer has (a
segment compaction or retention has since replaced) can't be repaired: the run warns, naming it, and the snapshots that
need it stay unrestorable until retention deletes them. A damaged exported table can't be repaired either: that
snapshot can't be restored.
