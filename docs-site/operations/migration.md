# Migration

Grow a single-node install into [scaled mode](/operations/scaling) without losing data: move metadata to PostgreSQL and events to ClickHouse. Both moves can be done separately, and both keep the original data untouched.

The server binary has a `migrate` command:

```text
TellTail.Server migrate metadata --to postgres [--connection <connection string>] [--overwrite]
TellTail.Server migrate events --to clickhouse [--connection <connection string>] [--cutover]
```

It reads the same configuration as the server (environment variables, `appsettings.json`), so `Storage__DataPath` must point at the data folder. `--connection` works but puts the password in your shell history; prefer the environment variable. Exit code: 0 success, 1 failed or refused, 2 bad arguments. In Docker, run it with the server's image and volume (`docker run --rm -v telltail:/data -e ... telltail migrate ...`).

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

Then **stop the server** and run the same command with `--cutover`. It seals and copies the rest, compares row counts per segment and per day, and the copies of rows sharing their ids and ingest time (below), and only if they match records the switch. Start the server: it now uses ClickHouse (an explicit `Storage__Provider` still wins). With the server already stopped, `--cutover` alone does everything in one go.

Add `--unknown-frames placeholder` to copy a profile segment whose frames file is lost (see above) with the lost frame names as `<unknown frame …>`; the command lists each segment copied so, with the number of names lost.

The UI and the command line share the same state file, so you can start in one and finish in the other.

The server keeps compacting and rewriting segments (retention rules) until the command records its start; there is no lock between the two processes, so one such rewrite may commit just after the command lists the segments to copy. That is safe: the copy skips the segments the rewrite replaced (unless a search still holds one open, then it copies it), the cutover copies the new segment (every cataloged segment not copied yet), rows already in ClickHouse aren't inserted twice, and the per-day verification has the final word. At worst, events a retention rule had just removed end up in ClickHouse too; the verification then notes more rows in ClickHouse for their days. After that, rewrites wait until the cutover.

A row is already in ClickHouse when one there is alike in every column: an event has an id of its own, and a span, metric point or profile sample is told apart by its ids and ingest time (its light key), then a hash of the rest. So every copy of a span sent twice (a client retry) is copied, also two stored at the same instant that differ in any other column. A row the table already has isn't copied again, whichever way it got there: dual-written by the server, moved by a copy interrupted before its checkpoint (by this version of TellTail or an earlier one), or copied from another segment file, such as one a compaction or retention rewrite retired but hadn't deleted yet when the migration listed the files. Rows alike in every column within one segment (the same request stored twice, or two requests with the same content in the same microsecond) are copied as many times as the segment holds them, counting those the table already has. The same row in two segments still on the catalog ends as one row in ClickHouse, and the cutover refuses it: besides the rows per day, it compares, for every light key more than one row has, how many rows have it in the segments and in ClickHouse, and reports copies missing or stored twice on that day even when another row makes the day's count match. The copy can't tell such a row from a retired file's (copying both would store the retired file's rows twice), so rather than guess, the cutover stops and the embedded store stays in use. A light key more than one row has only in ClickHouse counts as stored twice, so a segment holding such rows (copies, or rows stored at one instant) that retention deleted after its copy fails the cutover too. Attributes ClickHouse can't parse as JSON (integers past 64 bits) are rewritten as ClickHouse stores them on ingest, and the copy stops at a segment if a rewrite can't be matched to its row's attributes rather than store them empty. The comparison reads only the light keys' columns: ClickHouse's aggregation of them spills to disk past 512 MiB, and DuckDB's of the segments' (one file at a time) past 2 GB, to `migration/duckdb` in the data folder, so keep room there for a light key per row. The UI's cutover makes the comparison before it holds ingest, and again, while it holds ingest, only for the days of segments sealed since. A migration started with an earlier version of TellTail counts its copied segments' rows per day again at the cutover, one file at a time, saving each count.

The embedded store locks its data folder (`store.lock`), so `--cutover` refuses to start while a server has the folder open.

### Afterwards

The embedded data (`hot.duckdb` and `segments/` in the data folder) stays untouched. Delete it once you no longer need it. Retention on ClickHouse uses table TTLs and drops whole daily partitions; see [Retention](/operations/retention).
