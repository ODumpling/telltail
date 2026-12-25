# Scheduled reports

A scheduled report emails a summary on a schedule, so stakeholders get it without signing in: a [dashboard](/features/dashboards-alerts) drawn as a PDF or PNG, or a query's result as a CSV.

Open **Reports** in the sidebar. Everyone sees the reports, their schedule and how their latest run went; Editors and Admins create, edit, delete and send them. To start from what is on screen, use **Schedule report** on a dashboard (with its variables as chosen) or **Schedule** on the Events page (with its query and signals).

Reports are sent by email through the server's [alert email settings](/reference/configuration#alerts) (`Alerts:Email:*`): until those are set, reports can't be saved (except disabled ones, so a report can still be turned off).

## Settings

| Field | Meaning |
| --- | --- |
| Title | The email's subject (with the run's time) and the attachment's file name |
| What | A dashboard, sent as **PDF** (A4 landscape pages) or **PNG** (one image); or a query, sent as **CSV** |
| Dashboard | The dashboard, and a value for each of its [variables](/features/dashboards-alerts#variables) (left out: the value the dashboard starts with). A query variable without a value takes its first value at run time, as the dashboard does |
| Query | TQL: an aggregate (`select ...`, a piped query), a metric query, or a search filter (its events, newest first, as the [CSV export](/query/#export) writes them), with optional [signals](/features/live-tail-signals). Empty: every event |
| Schedule | A five-field cron expression (`minute hour day-of-month month day-of-week`, such as `0 8 * * 1-5`), or every so many minutes (5 minutes to 31 days). Runs must be at least 5 minutes apart (as written: on the day the clocks go forward two can be closer, and both go) |
| Time zone | An IANA name such as `Europe/Berlin` (default `UTC`): where the cron expression and calendar time ranges are read, and how times are shown |
| Time range | What each run reads, ending at the run: a duration (`15m`, `24h`, `7d`, `2w`, at most 400 days), or a calendar period in the report's time zone: `today`, `this-week` or `this-month` (up to the run; for a run just as one starts, at midnight, the whole one that ended), `previous-day`, `previous-week` (Monday to Monday) or `previous-month`. At most `Query:MaxRange` (a day that is 25 hours long when the clocks go back is cut to it) |
| Recipients | Email addresses, comma-separated (up to 50) |
| Channels | [Email channels](/features/dashboards-alerts#channels) it also goes to. Other kinds of channel can't carry an attachment |
| Enabled | Off: the report isn't scheduled, but can still be sent by hand |

A server has at most 200 reports (`Reports:MaxReports`). A dashboard, channel, signal or computed field a report uses can't be deleted until no report uses it.

**Preview** (in the form) makes the report as it stands, over its range ending now, without saving or sending it. **Send now** makes and sends a saved report at once, over its range ending now; its schedule doesn't change, and it can be used while a scheduled run goes on. Once asked for it goes on even if you leave the page or the connection drops, and its outcome is the report's latest run. While a report is being sent this way it can't be sent this way again, on any node: if the answer never came, look at its latest run before trying again.

## When reports run

The cluster's leader looks for reports that are due every 15 seconds (`Reports:TickInterval`) and runs at most 2 at once (`Reports:MaxConcurrency`; when more are due, the one due longest goes first); a run that takes longer than 5 minutes (`Reports:RunTimeout`), queries, drawing and sending together, fails.

- **Cron and daylight saving time.** A cron expression is read in the report's time zone. On the day the clocks go forward, a time that doesn't exist (02:30 in Europe/Berlin on the last Sunday of March) runs at the first time that does (03:00); on the day they go back, a time that comes twice runs once if the expression names its minutes and hours (`30 2 * * *`, `0,30 1,2 * * *`), and both times if it steps through them (a `*`, `/` or range in either: `0 * * * *` goes every hour of the 25).
- **Intervals** count from 1970-01-01 00:00 UTC, whatever the time zone: every 6 hours runs at 00:00, 06:00, 12:00 and 18:00 UTC.
- **A new or changed schedule** (or a report enabled again) starts at the next run: runs before it was saved never go.
- **Each run goes at most once**, across the cluster and across a change of leader: the leader marks the run as taken in the database before it starts. A run the leader loses leadership in before it starts sending is given back, and the next leader runs it; once sending, it finishes. Restoring a metadata backup also restores which runs went, so the latest one can go again if it went after the backup was made. If the node stops mid-run, the report's latest run reads *failed* (it may or may not have been sent) once it is 5 minutes and a minute old; so it does for one sent with **Send now**.
- **A report edited while a run of it is being made** is made again and sent as edited; one disabled, deleted or given another schedule isn't sent. Once sending starts, an edit doesn't stop it.
- **Missed runs.** When no node ran reports at a run's time (the server was down), only the latest missed run goes, late, and only if it is at most 12 hours late (`Reports:MissedRunWindow`; a run that waited for others to finish doesn't count as missed); otherwise it is recorded as *skipped*. Earlier missed runs never go: a stakeholder gets one report, not a backlog. A late run covers what one on time would: its time range ends at, and `now()` in its queries is, the time it was due.

## Who a report reads as

A report's queries read as its **owner**: the Editor or Admin who last saved it (the server itself while sign-in is off; once it is turned on, such a report fails until an Editor saves it). A report a [startup apply](/features/templates#scheduled-reports) creates without an owner it can find has none either: it fails until an Editor saves it, and the **Reports** page marks it **Needs owner**. If the owner is deleted, disabled or no longer an Editor (also while a run is being made), the report fails (*It reads as …, who is disabled*) until an Editor saves it, which makes them its owner. A preview reads as whoever asks for it.

It reads through its owner's [access policies](/operations/access-policies#scheduled-reports) as they are at each run: the attachment holds only the events, and the attributes of them, that its owner may read then. A panel that reads what they may not is left out, saying why; a query that does fails the report. Everyone the report goes to gets what its owner may read, whatever they may read themselves.

## What is sent

One email goes to the report's own recipients and one to each email channel (in name order); an address that already got the report (or may have) from an earlier one isn't sent it again (whatever name is written with it). The email has the report's title, its time range, the dashboard or query and the schedule, a link to the dashboard (with its variables) or query in TellTail over the same range (with `Alerts:PublicUrl` set), and the attachment. Delivery is retried as for alert email (`Alerts:Email:MaxAttempts`), except that a message that may have reached the mail server in full isn't sent again when the server doesn't answer, as it may have arrived: the latest run says so. An attempt gets a second more than `Alerts:Email:Timeout` for each 128 KiB of the message. The latest run is *sent*, *partial* (some destinations failed: its error says which and why), *failed* or *skipped*; its error also notes what the report left out.

### Dashboards (PDF and PNG)

Dashboards are drawn on the server, without a browser, as they look in the light theme on a wide screen: the 12-column grid with each panel's width and height, the dashboard's title, the time range and the variables' values on top, each panel's title and its visualization: line charts (up to 8 series, the rest summed up in the legend), tables (the rows that fit, then *…and N more rows*), values and gauges with their thresholds and units, pies and donuts, horizontal and vertical bars, and heatmaps. A PDF is A4 landscape, breaking pages only between rows of panels (a row taller than a page gets a taller page), with page numbers.

Limitations:

- Nothing is interactive: no tooltips, drilldowns or hidden series. A table, a pie's legend and horizontal bars show what fits the panel (nothing scrolls), then how many more there are. Where a table's columns don't all fit, long text and column names are cut with …, never numbers and times (they are drawn smaller where a panel is too narrow for them); the last columns are left out, with how many, if the panel is too narrow for that.
- **Maps** are drawn as a table of their places.
- A panel whose query fails shows why in its place, and one that can't be drawn (values too far apart for any scale, such as ±1.7e308) says so; the email and the report's latest run note it, and the rest of the report goes as usual.
- A chart's axis writes values too long for it as `400B` (K, M, B and T are thousands, millions, billions and trillions) or `4E+17`, and so do bars without room for theirs (with still less, they go without).
- The dashboard's signals and ad-hoc filters (chosen in the browser, not saved) aren't part of a report; its variables are.
- Text uses the bundled Inter font (Latin, Greek and Cyrillic). Other scripts use a font the server's system has for them; a slim container image may have none, and shows boxes instead.
- A PNG is drawn at twice the grid's size, or once when that would pass 40 million pixels; a dashboard too tall even then can only be sent as a PDF. A PDF or PNG larger than 10 MiB (`Reports:MaxAttachmentBytes`) isn't sent: the run fails.

### Queries (CSV)

An aggregate or metric query's CSV has a header of column names and a line per row, as the Events page exports it; a search's has the [event export's columns](/query/#export). As in those exports, a text value (not a negative number) starting with `=`, `+`, `-` or `@` gets a leading `'`, so spreadsheets don't run it as a formula. A CSV holds at most 10,000 rows (`Reports:MaxRows`, and at most `Query:MaxRows`) and is cut to the rows that fit in 10 MiB; when it is cut, the email and the latest run say so. Each query runs under `Query:Timeout` and `Query:MaxRange`.

Aggregate queries, of dashboards too, read [rollups](/features/rollups) where one matches, as on the dashboard. The report doesn't say so, and its numbers can then differ from the events stored now: a rollup still counts events retention has deleted, and late events only once they are built in.

## API and CLI

Reports are under [`/api/reports`](/reference/api#scheduled-reports). The [CLI](/guide/cli) has `telltail reports` (`list`, `get`, `create`, `update`, `delete`, `send`). Reports are part of [config as code](/features/templates#scheduled-reports): exported and imported as templates, with their dashboard, signals and channels by name.

## Configuration

See [Scheduled reports](/reference/configuration#scheduled-reports) in the configuration reference.
