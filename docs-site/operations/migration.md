# Migration

Grow a single-node install into [scaled mode](/operations/scaling) without losing data: move metadata to PostgreSQL and events to ClickHouse. Both moves can be done separately, and both keep the original data untouched.

The server binary has a `migrate` command:

```text
TellTail.Server migrate metadata --to postgres [--connection <connection string>] [--overwrite]
TellTail.Server migrate events --to clickhouse [--connection <connection string>] [--cutover]
TellTail.Server migrate metadata --to postgres (--tenant <name> | --all-tenants)
TellTail.Server migrate events --to clickhouse (--tenant <name> | --all-tenants)
TellTail.Server migrate registry --to postgres [--overwrite]
```

The last three move [tenants](#tenants).

It reads the same configuration as the server (environment variables, `appsettings.json`), so `Storage__DataPath` must point at the data folder. `--connection` works but puts the password in your shell history; prefer the environment variable. Exit code: 0 success, 1 failed or refused, 2 bad arguments. In Docker, run it with the server's image and volume (`docker run --rm -v telltail:/data -e ... telltail migrate ...`).

To move a single-node server to another host or volume while staying on the embedded store, restore an
[event data snapshot](/operations/snapshots#restore) into the new data folder (the same binary's `snapshot restore`
command) and a [metadata backup](/operations/backup) into the new server.

## Metadata to PostgreSQL

Users, API keys, settings, alerts, dashboards, signals and the audit log live in `telltail.db` (SQLite) in the data folder by default. To move them, **stop the server** and copy them (ids are kept):

```sh
sudo -u telltail env Storage__DataPath=/var/lib/telltail \
  Metadata__ConnectionString='Host=db;Database=telltail;Username=telltail;Password=...' \
  /opt/telltail/TellTail.Server migrate metadata --to postgres
```

It refuses a database that already has metadata (including settings saved over the defaults, such as a retention policy) unless you pass `--overwrite`. Then set `Metadata__Provider=Postgres` and `Metadata__ConnectionString` for the server and start it; the schema is kept up to date on every start.

To start fresh on PostgreSQL instead, just set those two settings on a new install.

## Events to ClickHouse

Copies events and spans from the data folder into an empty ClickHouse database, then switches the server to it. Progress is recorded in `migration/clickhouse.json` in the data folder, so every step can be interrupted and rerun, and nothing is copied twice.

Only local segment files are copied: while any segment is in [object storage](/operations/tiered-storage), the migration refuses to start and to cut over.

Profile segments store frame ids, with the names in a frames file beside each segment, and ClickHouse stores names. So the copy first writes each profile segment with its names put back to a temporary file in `migration/` in the data folder, one segment at a time, and deletes it once sent. Keep that much free space there: usually about the size of the segment and its frames file, but up to many times more for a segment of many distinct names that vary from stack to stack (at most about the total length of its stacks' frame names, before compression; a test segment of 2 million frames of 20,000 distinct names took 15 MB, against 0.7 MB for the segment and its frames file). A frames file missing beside its segment file, unreadable (cut short or damaged), or lacking a name the segment uses, is lost: the frames file is deleted only after its segment file. A frame's id is a hash of its name, so the copy first looks the missing names up in every other frames file in the data folder, and, when the copy runs in the server (the UI's copy, before the cutover), the hot table; if it finds them all the segment copies as usual. A command-line run can't read the hot table while the server runs, and the cutover seals it first, but each seal moves its names into a frames file: running the copy again after the server's next seal may find more. If some are named nowhere, the copy stops at that segment with an error naming its frames file, rather than leave frames out. Restore that file from a backup of the data folder and run the copy again, or, without a backup, copy the segment with those frames named `<unknown frame xxxxxxxxxxxxxxxx>` (the id in hex), as profile reads already show them: `--unknown-frames placeholder` on the command line, or **Resume with placeholders** in the UI (offered after that error). The choice holds for that run only, and covers every lost frames file the run reaches; the default stays to stop.

### From the UI

Admins: **Settings › Storage › Move to ClickHouse**.

1. Enter the ClickHouse server and database, and **test the connection**.
2. Start the copy. It runs in the background with progress; **pause** and **resume** work, also across restarts. From the start of the copy, the server writes new events and spans to both stores.
3. **Cut over** when the copy has caught up. The server doesn't stop: ingest waits (requests queue) while the rest is copied and the counts are verified, then new data goes to ClickHouse. Retention on the embedded store pauses while the cutover runs.
4. **Restart** the server to read from ClickHouse. Until then, searches, traces, dashboards and alerts still read the embedded store, which gets a best-effort copy of new data; anything it fails to store shows up after the restart. Reads aren't switched live: every store and query service would have to change under running requests.

The wizard is only offered while the server runs on the embedded store (not once it uses ClickHouse, and not in scaled mode).

### From the command line

While the server runs, start the copy of the sealed segments; from then on the server dual-writes new data:

```sh
sudo -u telltail env Storage__DataPath=/var/lib/telltail \
  Storage__ClickHouse__ConnectionString='Host=ch;Port=8123;Database=telltail;Username=...;Password=...' \
  /opt/telltail/TellTail.Server migrate events --to clickhouse
```

The run also counts ClickHouse's rows and fingerprints per day (below) and saves them in the state file, so the cutover needn't count the days it hasn't touched since. Then **stop the server** and run the same command with `--cutover`. It seals and copies the rest, compares row counts per segment and, per day, the rows and a fingerprint of them (below), and records the switch only if ClickHouse holds every row as often as the segments do (rows deleted since their copy only warn). Start the server: it now uses ClickHouse (an explicit `Storage__Provider` still wins). With the server already stopped, `--cutover` alone does everything in one go.

Add `--unknown-frames placeholder` to copy a profile segment whose frames file is lost (see above) with the lost frame names as `<unknown frame …>`; the command lists each segment copied so, with the number of names lost. The segment's checkpoint records which frames it copied so (the ids in a file of their own in `migration/placeholders/`, named by a hash of its content, so the state file stays small however many there are; deleted once the cutover is recorded, or when a migration is started over), and the cutover's check stages it again with those placeholders, whatever the cutover run is told. If that file is lost, the check takes none of the segment's frames for a placeholder unasked: it stops with the same error, and the same choice. A name the copy found elsewhere is never turned into a placeholder unasked: if it is named nowhere by the cutover (the frames file it was found in deleted since by retention) and the check needs the segment again, the cutover stops with the same error, and the same choice. In the UI, which titles such an error **Cutover stopped** (the copy had finished), **Resume with placeholders** after it (nothing left to copy) holds for the cutovers that follow: it is saved in `migration/clickhouse.json`, so it lasts through a restart and a cutover refused for another reason, until a cutover switches, a copy stops at lost frame names (that error offers a choice of its own, for the copy), or the migration is started over. The cutover step says while it holds.

The UI and the command line share the same state file, so you can start in one and finish in the other.

The server keeps compacting and rewriting segments (retention rules) until the command records its start; there is no lock between the two processes, so one such rewrite may commit just after the command lists the segments to copy. That is safe: the copy skips the segments the rewrite replaced (unless a search still holds one open, then it copies it), the cutover copies the new segment (every cataloged segment not copied yet), rows already in ClickHouse aren't inserted twice, and the per-day verification has the final word. At worst, rows a retention rule had just removed end up in ClickHouse too; the verification then notes more rows in ClickHouse for their days, unless the rule removed one version of a span or metric point and kept another sent in the same batch (same ids and ingest time): that refuses the cutover as a row stored differently (see below). After that, rewrites wait until the cutover.

A row is told apart by every column (its identity): an event by its id, which ingest makes its own; a span, metric point or profile sample by its ids and ingest time (its light key) and every other column (a profile sample's stack by its id). So every copy of a span sent twice (a client retry) is copied, also two stored at the same instant that differ in any other column. The copy stores each row of a segment as many times as the segment holds it, less the copies ClickHouse already has, whichever way they got there: dual-written by the server, moved by a copy interrupted before its checkpoint, or copied from another segment file, such as one a compaction or retention rewrite retired but hadn't deleted yet when the migration listed the files. It works on a part of the segment's light keys at a time (a million rows each, the keys held as 128-bit hashes however long a profile sample's labels), counting copies in an aggregation that spills to disk and inserting about a million rows' identities at a time, so a large segment doesn't need its keys in memory at once. Attributes ClickHouse stores otherwise on ingest (integers past 64 bits, numbers past the double range) are rewritten so first, the same way in the copy and in the cutover's check, and the copy stops at a segment if a rewrite can't be matched to its row's attributes rather than store them empty.

A copy cut off (shutdown, a timeout) may go on in ClickHouse; the next run ends it before redoing its segment: it stops its work on the migration's own tables, and waits (up to ten minutes) for its inserts into the real tables, which it never stops, as ClickHouse 26.x may still store a stopped insert's rows. A write of new data the server gave up on the same way may also still run there: the copy and the cutover wait for those (up to a minute) before they copy or count. So do they for any copy or check of the migration's own still running there, whatever its segment (one retention deleted meanwhile is never redone), and the cutover drops the tables such runs left. Past those waits they stop, asking to try again later.

A migration an earlier version of TellTail started is taken over: the segments it may have copied part of (those on disk it hadn't checkpointed) are checked before they are copied, and if ClickHouse holds one of their rows in another form (same ids and ingest time, other columns, as that version may have written it), the copy stops there rather than store the row twice, with how to start over. Its checkpoints get fingerprints by this version's rules, one file at a time, saving each: the command run without `--cutover` does it while the server still runs, otherwise the cutover does.

The cutover never switches with a row of the embedded store missing in ClickHouse, stored there more often than the segments hold it, or stored differently. Each segment's copy records, per day, its rows and a fingerprint of them: two sums of a hash of each row's identity. The cutover makes the same fingerprint of each ClickHouse table per day (one aggregation per table, grouped by day only) and adds up the segments' for the segments on the catalog. A day whose rows and fingerprints match is taken to hold the same rows, as often each: the fingerprint is probabilistic, as two different sets of rows match by a chance of about 2^-128. A day no segment has rows of anymore holds only rows retention deleted after they reached ClickHouse (copied, or dual-written into a segment deleted before its copy): a warning ("more in ClickHouse"), never a refusal. Any other day is checked row by row, in batches of days of about 20 million rows: the segments' rows of those days are staged in ClickHouse again and each row's copies counted on both sides by its full identity (not a hash), then grouped by light key and day (aggregations that spill to disk past 512 MiB; a row's forms share their time, so a day's verdict is the same whatever days share its batch). Copies ClickHouse lacks are copied then, if ClickHouse holds no row of that light key on that day beyond the segments' (the same row in two segments, or a row deleted from ClickHouse), and the day counted again; they stay even if the cutover then refuses, which says how many it copied. The cutover refuses when ClickHouse holds more rows of a light key on a day than the segments, which hold one or more of them: more copies of a row the segments hold ("stored twice"), or a row the segments don't hold beside theirs ("stored differently": another form of the row, such as attributes an earlier version wrote otherwise; copying would store it twice). It names the days and up to five rows of each by light key, with the light key's rows on each side. Rows of light keys the segments don't hold on that day were deleted since their copy and only warn, and so do the other forms of a row on a day whose rows beyond the segments' are exactly those of copied segments retention deleted since (their checkpoints' fingerprints), such as a version of a span sent twice in one batch. The UI's cutover does all this before it holds ingest, and again, while it holds ingest, only for the days of segments sealed since and the days ClickHouse has written, changed or dropped rows of since. The command's cutover counts again only the days of segments sealed since the run without `--cutover`, the days whose rows ClickHouse holds a different number of since (it counts each day's rows again, reading only the time column), and the days ClickHouse has written, changed or dropped rows of since, whatever their count. For the last, both keep each day's version (the highest block number of the day's parts, or the mutation version a part was rewritten to) and the rows its parts hold: inserts, mutations such as `ALTER TABLE … UPDATE` (also one ended part way) and attached or replaced partitions raise the version, a part dropped or detached changes the rows, and merges keep both. A mutation raises a day's version with the first part it rewrites there, so a table a mutation still ran on once its days' versions were read (or began on while they were counted) is counted in full by the cutover. Any cutover refuses while ClickHouse still runs a mutation of one of the tables (it could change rows after the check; the UI's before its checks), naming it: let it finish or end it (the `KILL MUTATION` it gives, by database, table and mutation id), then cut over again. It refuses too, recording nothing, if anything but its own copies changed the tables during its check: a mutation begun (also one ended part way, by the parts it rewrote), or a day's version or rows changed otherwise (rows written, a part dropped), or, on a day it copied rows to, the day's rows other than those it counted right after its copies (it fingerprints those days again: a partition replaced, say). Cut over again.

It finds the parts a mutation rewrote by their version: above the highest of their own partition when the cutover started, and not their first block number, as an insert's is. Per partition, because a `ReplicatedMergeTree` table (one you made so; a `Replicated` database keeps the `MergeTree` TellTail creates as it is) or a cloud service's shared engine numbers blocks and mutations per partition, where a plain `MergeTree` numbers them per table: there a mutation of a day with low block numbers gets a version below another day's blocks. Two short windows stay unchecked: between a batch of the check's copies and its count right after them, and between the last check and writing the switch to the state file (on local disk). Nothing in TellTail writes to the tables then (ingest is held, or the server stopped), so only something else writing to the target in that moment could slip through.

Rows deleted with a lightweight `DELETE FROM` stay in their parts, masked, until a merge purges them, and ClickHouse counts them in its parts' rows until then. A merge that purges them during the check leaves a day with fewer rows in its parts at the same version, as a part dropped does: the cutover fingerprints that day again and goes on if it holds the rows it counted (a part dropped with rows in it refuses it). Between a saved or prepared baseline and the cutover, such a purge only has the day counted again, which takes time. To spare both, before cutting over apply the masks on the target (`ALTER TABLE spans APPLY DELETED MASK`, and the same for `events`, `metric_points` and `profile_samples`; it is a mutation, so let it finish), or let the merges finish.

The cutover's cost is mostly reading every column of each ClickHouse table once (to hash the rows), unless the run without `--cutover` already did; to estimate it, time `SELECT toDate(start) AS d, count(), sum(cityHash64(toString(tuple(*)))) FROM spans GROUP BY d` (and the same for `events`, `metric_points` and `profile_samples` by `timestamp`) on the target. Days that need a row-by-row check add a copy of their segments' rows in ClickHouse, a batch of days at a time, dropped after. A ClickHouse upgrade that writes some type's text otherwise (the fingerprint hashes ClickHouse's text of each row) makes every day differ, and so checks every day row by row: slow, not wrong. With `--cutover` all of it happens while the server is stopped; the UI's cutover holds ingest only for what was sealed since it started and the days ClickHouse changed since, its own checks' copies of missing rows included (their days are counted again).

#### Rollups

The cutover also copies the [rollups](/features/rollups)' buckets and progress (how far each is built, where its expired buckets end, its layout, and the mark of one restored from an [event data snapshot](/operations/snapshots#rollups) that waits for its definition), once the events pass the check and before the switch is recorded. The server on ClickHouse then builds each on from where it was, rather than again from the events: buckets of events retention had deleted still answer as before the cut-over. The late events noted and not yet built in at the copy stay noted in the metadata, and are built in on ClickHouse after the restart. Definitions are metadata and stay where they are. So is how far retention may have deleted events (which rollups never build late events in again before): what an [event data snapshot](/operations/snapshots#rollups) restored into the embedded store carried of it is taken into the metadata before the copy (the UI's cutover does so itself; the command's cutover refuses, with restored rollups, until the server has, at a rollup pass).

Nothing builds rollups while they are copied: with `--cutover` the server is stopped; the UI's cutover pauses the rollup builder before it holds ingest (a pass running then stops after the write in progress; what it wrote stays, and its late-event notes are kept) and, once switched, keeps it paused until the restart, so queries meanwhile read the buckets built until then and the events after them. A cutover that refuses or stops resumes it.

Each rollup goes in as a build of its own that replaces whatever ClickHouse held for its data key, its rows checked by count, and is recorded in `migration/clickhouse.json` as it goes: a cutover that stops part way and runs again copies only the rollups changed since: in the embedded store by their progress, row count and a fingerprint of their rows; in ClickHouse by their build, progress and row count (a change there that keeps all three, such as an `ALTER TABLE … UPDATE` of the rows, goes unseen). It deletes from ClickHouse the rollups the embedded store no longer has, and the rows of imports an earlier run left unfinished, each by its data key and build (so also from rollup tables made `ReplicatedMergeTree` or a cloud service's shared engine, which refuse a delete with a subquery). Each rollup's rows go through a Parquet file in `migration/` in the data folder, deleted once sent. Last before the switch, the cutover checks, the same way, that ClickHouse holds every rollup as it copied it, and only those; otherwise (something built the embedded store's rollups, or wrote ClickHouse's, meanwhile) it refuses, recording nothing: cut over again. The rollup tables aren't the ones the check for outside changes to events, spans, metric points and profile samples looks at, so their copies neither trip it nor hide a change from it. The copy adds to the time the UI's cutover holds ingest: the rollup tables are usually small next to the events.

#### If the cutover refuses

Nothing is switched and the server keeps using the embedded store. The CLI prints each day (embedded / ClickHouse) with what differs and a few of the rows; the UI lists those days first.

- **Missing** rows (rare: the check copies rows ClickHouse lacks, unless it stopped part way): cut over again. Rows the check copied before refusing stay, and the refusal says how many.
- **Something to wait out**: ClickHouse still runs a mutation of one of the tables (end it with the `KILL MUTATION` given, or let it finish), a write or an earlier copy of the migration's still runs there, or the tables or rollups changed during the check. Cut over again once it has passed. In the UI (and its API) these are refusals, `409 Conflict`, as the others; the CLI exits with the message.
- **Stored twice** or **stored differently**: no rerun fixes them, since the migration can't tell which copy to drop. Keep using the embedded store, or start the migration over: drop the ClickHouse database (or name an empty one) and delete `migration/clickhouse.json` in the data folder, then copy again.

The embedded store locks its data folder (`store.lock`), so `--cutover` refuses to start while a server has the folder open.

### Afterwards

The embedded data (`hot.duckdb` and `segments/` in the data folder) stays untouched. Delete it once you no longer need it. Retention on ClickHouse uses table TTLs and drops whole daily partitions; see [Retention](/operations/retention).

## Tenants

With [tenants](/operations/tenants) on, each tenant keeps its data where the server did when it was created, and doesn't start once `Storage:Provider` or `Metadata:Provider` says otherwise. The same commands move tenants, from the embedded store to ClickHouse and from SQLite to PostgreSQL (not the other way round), into a database of each tenant's own there, named after it (`telltail_<name>_<id>`) and marked as its own. Run them with the server's **new** settings, as the server runs after the move: they find each tenant's database from those, so `--connection` isn't taken.

```sh
TellTail.Server migrate events --to clickhouse --tenant acme       # one tenant
TellTail.Server migrate events --to clickhouse --all-tenants       # every tenant, one after the other
TellTail.Server migrate metadata --to postgres --all-tenants
```

- The server may run meanwhile, on its new settings: a tenant whose data isn't moved yet doesn't start (the console says which command moves it), and starts within seconds of its move, without a restart. Tenants move one at a time; one run of these commands at a time (`<data>/tenants/migrate.lock`). A tenant still open in a server on the old settings is refused as in use.
- Each tenant's events are copied, verified and cut over in one go (as `--cutover` does, see [above](#events-to-clickhouse)), without a dual-write phase: the tenant is offline meanwhile. Segments in [object storage](/operations/tiered-storage) are refused, as for an install.
- Only once its data is copied (and, for events, verified) is the move recorded in the registry; then the server starts it. One cut off before that is done again by running the same command: its metadata is copied again, its events go on from `migration/clickhouse.json` in its folder. Once the move is recorded, that file (which holds the server's ClickHouse credentials) is deleted; one left by a run cut off just then is deleted by the next run.
- While that file is in a tenant's folder, a server on the embedded store doesn't start the tenant (the console says why): it would write to ClickHouse too, and after a cutover not recorded, events stored on the embedded store would be missing in ClickHouse. To give up a move of its events and keep the tenant on the embedded store, delete that file and drop the tenant's ClickHouse database; a later move starts over. A move is refused, rather than resumed, when that file names another ClickHouse server than the settings do (set `Storage:ClickHouse:ConnectionString` back, or drop the tenant's database there and delete the file) or when the database it copied into is gone (delete the file, and drop that database if some of it is still there, then run it again). One that can't read that file says so: drop the tenant's ClickHouse database, if it is there, delete the file and run it again.
- A tenant whose data is there already is refused when named with `--tenant`, and skipped with `--all-tenants`. `--all-tenants` goes on past a tenant that fails, prints what was moved, skipped and failed, and exits with `1` if any failed or has something left to do (a move whose database users couldn't be made, say).
- With [database users](/operations/tenants#database-users) on (`Tenants:DatabaseUsers:Enabled`), the data is copied in as the server's own user, and the tenant's users take its new databases over once its move is done (or, should that fail, as it starts), as for a tenant made before the setting was on.
- Each move, done or failed, is in the console's audit log as `tenant.migrate`.
- What was copied from stays (`hot.duckdb` and `segments/` in the tenant's folder, `telltail.db` there): the command says what can be deleted. Keep the folder itself, which holds the tenant's mark and (outside scaled mode) its cookie keys.

### Events

Move the default tenant's events first, as [above](#events-to-clickhouse) (the copy while the server runs, then `--cutover` with it stopped). Then set `Storage__Provider=ClickHouse` and `Storage__ClickHouse__ConnectionString` for the server, start it, and run `migrate events --to clickhouse --all-tenants`: each tenant starts as soon as its events are moved (and, if it waits for that too, its metadata).

### Metadata and the registry

The tenant registry (tenants, super-admins, the console's audit log) is kept where metadata is, so it moves too. With the server stopped, in this order:

1. Move the default tenant's metadata: `migrate metadata --to postgres` ([above](#metadata-to-postgresql)).
2. Set `Metadata__Provider=Postgres` and `Metadata__ConnectionString` for the server.
3. `migrate registry --to postgres` copies the registry from `<data>/tenants/registry.db` into the schema `telltail_tenants` of that database: tenants, super-admins, their access tokens and the audit log (not their sessions: super-admins sign in again), then renames the file to `registry.db.migrated`. It refuses a database whose registry lists tenants already, unless you pass `--overwrite`, which replaces everything there (super-admins and audit log too); one without tenants is replaced without asking.
4. `migrate metadata --to postgres --all-tenants` (this step may also run once the server is started).
5. Start the server.

Until the registry is moved, the server on PostgreSQL refuses to start while `registry.db` lists tenants, and says so.
