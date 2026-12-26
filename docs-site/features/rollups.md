# Rollups

A dashboard panel over the last 90 days reads every event of those 90 days on each refresh. A **rollup** keeps the
answer's building blocks instead: for each time bucket (5 minutes, an hour, a day) and each group, the counts, sums,
minimums and maximums of a `select` query. Queries over long ranges that the rollup can answer add those up rather than
reading the events.

Rollups are under **Settings › Rollups** (Editors create and change them; everyone can see them), through the
[API](/reference/api#rollups) and the [CLI](/guide/cli) (`telltail rollups`), and can be defined as code
([below](#rollups-as-code)).

## Defining a rollup

A rollup is a name, a `select` query and an **interval**, the bucket width:

```sql
select count(*), avg(Elapsed), max(Elapsed) group by @Service, @Level
```

with an interval of `5m` keeps, for every 5 minutes and every service and level, the number of events, and the sum,
count, minimum and maximum of `Elapsed`.

- **Aggregates**: `count(*)`, `count(p)`, `sum`, `avg`, `min` and `max`, of a property or a number expression. These add
  up exactly from bucket to bucket (an average is kept as a sum and a count). `count(distinct ...)`, `percentile()`,
  `first()` and `last()` don't, so a rollup can't keep them, and queries using them read the events.
- **`where`** (optional): only the events it selects are rolled up.
- **`group by`**: up to 7 keys (properties, resource attributes, expressions). Leave `time()` out: the interval is the
  rollup's time bucket.
- No `having`, `order by` or `limit`: those belong to the queries that read it. No computed fields or dashboard
  variables either, and no `now()` anywhere: it changes as time passes.
- **Interval**: whole minutes, from `1m` to `1d`. Buckets start at the Unix epoch, as `time()` buckets do.
- **Keep for** (optional): how many days of buckets are kept (1–3650). Empty keeps them for good.

At most 50 rollups. Each costs a little work as events arrive and a little storage per bucket and group: a rollup
grouped by a key with millions of values (a user id, a trace id) keeps a row for each, every bucket.

## Which queries read a rollup

A `select` query sent to `POST /api/query` (the Events chart, dashboard panels, `telltail query`) or run by a
[scheduled report](/features/reports) reads a rollup when every part of it is one the rollup has:

- its **aggregates** (in `select`, `having` and `order by`) are ones the rollup keeps: `count(*)`, a `count(p)` it has,
  or `sum`, `avg`, `min` or `max` of a value it has any of these of;
- its **group keys** are the rollup's keys (or fewer of them), plus `time()` of a whole number of the rollup's interval
  (`time(1h)` over a `5m` rollup, not `time(7m)`);
- its **`where`** has every condition of the rollup's `where` (each `and`-ed condition, compared as written:
  `@Level = 'Error'` doesn't match a rollup of `'Error' = @Level`), and any other condition reads only the rollup's
  built-in and resource keys (`@Service = 'api'` over a rollup grouped by `@Service`), never an attribute or the time. The query's [signals](/features/live-tail-signals), dashboard variables and ad-hoc filters are part of
  its `where`.

A [piped query](/query/reference#piped-queries) reads one too when it asks what such a `select` does: a filter and
`where` stages, then one `stats` (no other stage before it: no `eval`, `parse`, `lookup` or `fields`; and no later `stats`). It is read as the `select` of the `stats`
aggregates, `where` the filter and those stages `and`-ed, `group by` its keys:
`@Level = 'Error' | where @Service = 'api' | stats count(*) by time(1h)` reads a rollup as
`select count(*) where @Level = 'Error' and @Service = 'api' group by time(1h)` would. The stages after `stats` (`where`, `sort`, `limit`, `eval`, `fields`) and its `as` names work on its
rows, which are the same either way, so they may follow (not a `join`, which reads events of its own). Other piped queries read the events.

Over a range, the rollup answers for the whole buckets inside it that it has built and still keeps; the events answer
for the rest (the partial buckets at either end, the buckets it hasn't built yet, and those past its retention), and
both are added up into the query's rows. While retention has deleted none of the events, the rows are
the ones the events give (once late events are built in; over times retention has emptied, see [Retention](#retention)),
up to floating-point rounding in sums and averages of fractional numbers (which may also decide a `having` or an
`order by` with `limit` comparing such a sum within that rounding, as reading the events in another order may).

Of several rollups that match, the one that counted the most events of the query's `where` over the range answers: an
older one may still count events [retention has deleted](#retention) since, a newer one may count
[late events](#how-rollups-are-built) left out of an older. Of those that counted as many, the one covering the most of
the range answers, then the one with the longer interval.

To choose, the query first counts the events in each, up to the 5 covering the most (a `count(*)` over its buckets, and
over the events of a part of a day at either end it doesn't cover), unless the range is within the last day. One that
leaves more than two days of what another covers to the events (kept for less, still building, or failing for days) is
first counted over its own buckets alone, and over everything only if it holds over 1% more there than the others do.
One that can't be counted (its read fails, is past a limit or takes more than its part of the time) is left out.
Choosing takes at most a quarter of `Query:Timeout`: after that the one that counted the most over the whole range so far
answers (the server's log names the one that took too long). If none could be counted, the one covering the most answers,
and if even reading which rollups there are took that long, the events do.
The shortcuts (a range within the last day, buckets alone, not counting the last day where the rollups all reach into it) don't look for
late events waiting to be built in: until they are, the rollup chosen may miss them even if another that matches
wouldn't.

This costs a read or two of each matching rollup's rows, so delete rollups you no longer need. A rollup kept for less
that still holds events retention has deleted answers longer ranges too, the events answering for the rest: as slow as
without rollups there, until those buckets expire.

A result read partly from a rollup says so: `rollup` in the [API result](/reference/api#events-and-queries)
(`{ id, name, from, to }`, the buckets' range), and **From rollup _name_** above the results (on a dashboard panel, an
icon in its header), saying when pointed at which buckets it read. Set `rollups: false` in the request to read the
events alone (to compare).

For a caller under [access policies](/operations/access-policies), the policies' filters count as part of the query's
`where`: a rollup answers only if it matches with them (a policy of `@Service = 'api'` needs one grouped by `@Service`,
or with that condition in its own `where`), and then only of the rows they may read.

Everything else reads the events: other piped queries, metric queries, the event list, alert rules (they look at recent minutes,
where a rollup saves nothing), and a query over all time (no `from`) unless a rollup keeps its buckets for good (no
**Keep for**) and has never expired any. A drilldown from a row opens the events, which may hold fewer than the row
counted if retention has deleted some (see below).

## How rollups are built

The cluster leader builds them, every `Rollups:Interval` (a minute):

1. A new rollup (or one whose query or interval changed, or that was rebuilt) starts at the oldest stored event, or,
   kept for some days, where its retention would leave it (queries read the events before that, even once it's kept
   longer).
2. Each pass, it builds the buckets that closed at least `Rollups:Lag` ago (5 minutes), a day of buckets per write,
   skipping stretches without events. A rollup catching up with a long history builds a few weeks per pass, so a new
   one over a year of events is ready within the hour; until then queries read its buckets as far as they go. One
   that fell behind its own retention (the leader was away) skips the buckets that expired meanwhile.
3. Buckets past its retention are deleted, hourly.

Writes are idempotent: each reads a range of events and replaces that range's buckets, and the rollup's progress
(`builtTo`, its watermark) only moves past a range once it is written, so a leader that fails over part-way and the
next one that writes the same range again leave it right. In ClickHouse, each write is versioned by the server's
clock as it starts, so one from a later read of the events wins, also over a leader that lost the lead finishing
its own; such a leader doesn't move the watermark back either, nor change a rollup started again or deleted
meanwhile. In the embedded store, a range whose [archived](/operations/tiered-storage) segments are more than the
archive cache holds reads them a cacheful at a time (each downloaded once) and adds up their partial aggregates,
so a build isn't held to `Storage:Archive:MaxQueryBytes`.

**Failures.** A rollup that can't be built (its writes fail) is shown as **Failing** (`status: failing`, with `error`
saying why) until a pass builds it again; each pass tries, and the other rollups build meanwhile. Queries read its
buckets as far as they're built, and the events for the rest.

**Clocks.** The leader builds the buckets that closed `Rollups:Lag` ago by its own clock, and each node notes late
events by its own clock and its own `Rollups:Lag`: set the same `Rollups:Lag` on every node, and keep their clocks
well within half of it of each other (NTP does), or a node may not note an event the leader has already built past.

**Late events.** An event that arrives after its bucket was built (an agent catching up, a backfill, a clock behind)
would be missing from the rollup. Every node (with rollups on or off) notes the hours of events committed more
than half of `Rollups:Lag` after their timestamp, each from its earliest late event, and saves them every 2 seconds
(one note an hour, however often it is noted); the leader then builds each hour again from that event's bucket in
each rollup that has built past it, the first 48 hours noted each pass (a day of buckets per write; an hour noted
again keeps its turn, and one noted again while it is built waits behind the rest). The hours a rollup fails to
build are noted again for it alone, and tried each pass until it builds them, while the others move on. Until an
hour is built again, queries over it from the rollup miss its late events (a pass or two). Limits: a node that
stops before its notes are saved (within those 2 seconds, or while the metadata database can't be reached) loses them, and
its rollups miss those events until a later late event has their bucket built again, or a **Rebuild**; events copied by the `migrate events` command bypass ingest
and aren't noted (the cut-over copies the rollups built from them as they are: see [Storage](#storage)); and a rollup doesn't build again buckets that start before the event retention that may apply
to its events (less an hour; with a day's interval, a late event up to a day inside that isn't built in either),
since retention may have deleted some of their events, which a rewrite would drop from buckets that still count
them: the **Events** setting and each [retention rule](/operations/retention#rules-by-level-or-filter), unless
its filter and the rollup's can't match the same event (both compare the same property with `=` or `in` and share
no value, such as a rule for `@Service = 'debug'` and a rollup of `@Service = 'payments'`). Retention made longer
still counts as the shorter one until a retention pass has applied the longer one to the events, whatever its steps
for spans, metrics or profiles do (ClickHouse deletes by the shorter one's TTL until then; the server keeps, for
the event setting and each rule's filter, how far it may have deleted events, and a metadata restore keeps it),
so a late event in an hour the shorter one emptied isn't built in either, in rollups that may have built that
hour before then. A rollup made, rebuilt or given a new query or interval an hour or more after that pass never
counted what the shorter one deleted, and builds such late events in. Retention is read again before each write,
so a policy shortened while a pass runs applies to its next write. **Rebuild** a rollup (its **Rebuild** button,
or `POST /api/rollups/{id}/rebuild`) to build it again from the events stored now.

**Changing a rollup.** A new query (other than how it is written) or interval builds its buckets again from the
events, and queries read the events until they are; renaming it, or changing its description or retention, keeps them.
The old buckets, and those of a deleted rollup, are deleted a few minutes later (2 minutes, or longer than a query may
run: `Query:Timeout`), once no node still reads them.

## Retention

A rollup's buckets are kept for its own **Keep for**, independently of [event retention](/operations/retention), and
usually longer: a year of hourly counts is small next to a year of events. Over times whose events retention has
deleted, the rollup still answers, with what was stored when it was built: a query that a rollup answers over the
last year counts the events of the whole year, while the same query with `rollups: false` (or one no rollup matches)
counts only the events still stored. Per-filter retention rules make the difference finer: a bucket counts the events
it had when it was built.

A query over a range older than a rollup's retention reads the events there (if any are left), and so does one over
buckets that expired: keeping a rollup longer later doesn't bring them back. With several matching rollups, a query over
such times reads the one that counted the most events ([Which queries read a rollup](#which-queries-read-a-rollup)).

## Storage

The buckets are kept with the events, in the event store: in the embedded store ([below](#in-the-embedded-store)), or
in ClickHouse (tables `rollup_rows` and `rollup_state`, `ReplacingMergeTree`, and `rollup_floors` for where expired
buckets end). The definitions are metadata, in [metadata backups](/operations/backup); the buckets are kept under each definition's data
key, which changes whenever the rollup is built again (a new query or interval, or **Rebuild**).

- [Event data snapshots](/operations/snapshots#rollups) (embedded store) hold the buckets and each rollup's progress
  (how far it is built, where its expired buckets end, and its layout), exported with the events at one point in time
  (sealed buckets' files are copied as segment files are: manifest format 4, which a server that predates it refuses as
  newer). Restored, they wait for the definitions with their data keys: the server's own, or those a metadata backup restored
  afterwards brings (the restore keeps their data keys). Such a rollup is built on from where the snapshot left it, so
  buckets of events retention had deleted before the snapshot still answer (the snapshot carries how far retention may
  have deleted events, so late events aren't built in there either); one changed since (another data key, or a
  layout this version stores differently) is built again from the events. Buckets no definition claims within 30 days
  of the restore are deleted. A snapshot taken before snapshots held rollups restores without them: they're built again
  from the events (buckets of events retention had deleted are gone).
- An [event migration](/operations/migration#rollups) to ClickHouse copies them at the cut-over (hot and sealed alike), with each
  rollup's progress (how far it is built, where its expired buckets end, its layout, and whether it waits for a metadata
  restore after a snapshot restore), so on ClickHouse each is built on from where it was: buckets of events retention had deleted
  still answer, and late events noted and not yet built in are built in there. ClickHouse's own backups hold the tables.

### In the embedded store

A rollup's recent buckets are rows of the hot database (`hot.duckdb`, table `rollup_rows`, with each rollup's progress in
`rollup_state`); its older ones are sealed out of it into Parquet files, so a rollup kept for years at a short interval
doesn't grow the hot database (or slow its checkpoints and backups):

- Every `Storage:Seal:Interval` (15 minutes by default), each whole UTC day of a rollup's buckets that ended at least 7
  days ago, and before how far it is built, goes to a file of its own: `segments/rollups/<data key>/seg-<id>.parquet`
  (zstd, cataloged in `rollup_segments`), at most 64 files a pass. A rollup's files of one UTC month are then merged while
  they hold at most 1,000,000 rows together. The hot database is checkpointed after, so the room the rows took is free
  for new rows (the file doesn't shrink: see [Storage usage](/operations/storage-usage)). A day that fails to seal is
  logged and tried again an hour later, after the rollup's other days (so its good days still go); a rollup whose days
  keep failing waits an hour as a whole, as do a rollup's files that fail to merge. The other rollups go on.
- A query reads the hot rows and the files its range overlaps, in one snapshot: a result is the same wherever the
  buckets are.
- Late events replace a range as before: the files the range overlaps are loaded back into the hot database first (and
  sealed again once the day is old enough, a day after at the earliest). **Rebuild** builds the rollup under a new data
  key, all hot until its old days are sealed; the old key's files are deleted with the old key.
- Retention deletes the files wholly before a rollup's **Keep for**; one that straddles it stays until it is wholly before
  it (queries never read its expired buckets). Deleting a rollup, or building it again, deletes its files.
- The files stay on local disk: [tiered storage](/operations/tiered-storage) archives event segments only.
- Rollups built before this version have every bucket hot; the seal passes move the old ones out, a pass at a time.
  Going back to an older version once some were sealed isn't supported: it opens the data folder but doesn't read the
  files, so queries over those buckets would miss them. Restore an [event data snapshot](/operations/snapshots) taken
  before the upgrade instead, or **Rebuild** each rollup there, and again once upgraded (late events the older version
  built into sealed days would otherwise be counted twice; the files of rollups it deleted or rebuilt are deleted by the
  next seal pass).

The Rollups page shows each rollup's size: its rows, and about how many bytes they take (on the embedded store, its files
plus its hot rows at the same bytes a row; on ClickHouse, its share of the table by rows). Past 1 GiB or 100,000,000 rows
it warns: fewer group-by keys, a longer interval or a shorter **Keep for** would make it smaller.

## Settings

| Key | Default | Meaning |
| --- | --- | --- |
| `Rollups:Enabled` | `true` | Build rollups (on the leader). `false`: queries still read what was built; late events are still noted, and built in once it's back on |
| `Rollups:Interval` | `00:01:00` | How often the leader builds |
| `Rollups:Lag` | `00:05:00` | How long after a bucket ends it is built (the same on every node) |

See [Configuration](/reference/configuration#rollups).

## Rollups as code

Rollups are a kind of [template](/features/templates): `telltail templates export --kind rollups --dir templates`
writes one file each (`templates/rollups/<name>.json`), and an import creates or updates them by name:

```json
{
  "kind": "Rollup",
  "version": 1,
  "spec": { "name": "Requests by level", "query": "select count(*), avg(Elapsed) group by @Service, @Level", "interval": "5m", "retainDays": 400 }
}
```

An import keeps a rollup's buckets unless its query or interval changes what they hold (then it is built again, and
the plan says so). It matches rollups by name, so renaming one in the templates makes a new rollup, built only from the
events still stored: rename it on the server first to keep its older buckets. Applied when the server starts (`Templates:ApplyOnStartup`, or `templates.files` in the Helm chart),
the template directory **manages** the rollups it declares: they are badged **Managed by startup templates**, the next
start that applies it sets back edits made to them in the UI or the API, and it deletes the ones it no longer declares. See
[Rollups managed by the startup apply](/features/templates#rollups-managed-by-the-startup-apply).
