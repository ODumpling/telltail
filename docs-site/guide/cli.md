# Command-line client

`telltail` is the command-line client: search, live tail and aggregate queries from a terminal or script, sending log
files and command output, managing signals, dashboards, alerts, scheduled reports, rollups and API keys, and exporting and importing them as
[templates](#templates). It talks to the [HTTP API](/reference/api)
with a personal [access token](/operations/security#access-tokens) (or an API key) and prints text, JSON, CSV or CLEF.

## Install

- **Single file** (no .NET needed): each [release](https://github.com/ODumpling/telltail/releases) has
  `telltail-cli-<version>-<rid>` for `linux-x64`, `linux-arm64`, `osx-arm64` (`.tar.gz`) and `win-x64` (`.zip`). Extract it
  and put `telltail` (`telltail.exe`) on your `PATH`.
- **.NET tool** (needs the .NET Runtime 10.0.16 or later): download `TellTail.Cli.<version>.nupkg` from the release into a folder, then
  `dotnet tool install --global TellTail.Cli --add-source <folder>`.

`telltail --help` lists the commands; `telltail <command> --help` shows a command's options.

## Sign in

```sh
telltail login --server https://logs.example.com
```

`login` asks for your user name and password (the password isn't shown), creates an access token named
`cli on <machine>` (90 days; `--expires-in-days` 1-365) and saves the server and token as a profile. The password is
used once and not stored. Users who sign in with single sign-on create a token under **Settings › Access tokens** and pass
it instead:

```sh
telltail login --server https://logs.example.com --token -                    # asks for it (not shown)
echo "$TOKEN" | telltail login --server https://logs.example.com --token -    # from standard input
```

`--token -` keeps the token off the command line and so out of your shell history: on a terminal it asks for it without
showing it, otherwise it reads the first line of standard input. `--user` (`-u`) always signs in with a password, even when
`TELLTAIL_TOKEN` is set (a note says it is ignored). If the profile can't be saved after `login` created a token, the token
is revoked again.

`--token` also takes an API key (`tt_...`): one with the read permission searches, tails and queries; one with only the
ingest permission is good for `telltail ingest` alone. Keys can't manage anything.

- `telltail whoami` shows the server, its version and who you are signed in as.
- `telltail logout` revokes the profile's access token on the server and removes the profile.
- With sign-in off on the server (`Auth:Enabled=false`), `login` saves just the server; no token is needed.

### Profiles and settings

Profiles live in `cli.json`: `%APPDATA%\TellTail\cli.json` on Windows, `~/.config/telltail/cli.json` elsewhere
(`$XDG_CONFIG_HOME` when set), written readable by you only (`0600`). Set `TELLTAIL_CONFIG` to use another file.

```sh
telltail login --server https://staging.example.com --profile staging   # saves and switches to "staging"
telltail profiles list                                                    # never shows tokens
telltail profiles use default
telltail search --profile staging "@Level = 'Error'"
```

Every command takes `--server`, `--token` and `--profile`. Each comes from the option, else an environment variable, else
the profile:

| Setting | Option | Environment variable |
|---------|--------|----------------------|
| Server address | `--server` | `TELLTAIL_SERVER` |
| Access token or API key | `--token` | `TELLTAIL_TOKEN` |
| Profile | `--profile` | `TELLTAIL_PROFILE` (default: the current profile, else `default`) |
| Ingest API key | `--api-key` (ingest) | `TELLTAIL_API_KEY` |
| Backup passphrase | `--passphrase-file` (admin backup) | `TELLTAIL_BACKUP_PASSPHRASE` |
| A new tenant's Admin password | `--password-file` (tenants create) | `TELLTAIL_ADMIN_PASSWORD` |
| Profiles file | | `TELLTAIL_CONFIG` |

A profile's token is only sent to that profile's server: with `--server` or `TELLTAIL_SERVER` pointing elsewhere, give a
token too. Redirects aren't followed (they would carry the token elsewhere), by every command, `tail`'s connection
included; use the final address. For HTTPS with a private certificate authority, trust it in the operating system's store.

The `text` output, tables and error messages show control characters from events or the server as escapes such as
`\u001b` (C0 controls except line feed and tab, DEL, C1 controls, Unicode bidirectional controls, zero-width characters
and the line and paragraph separators), so a log line can't move the cursor, rewrite the screen, hide text or change the
terminal's title. Lines after an event's first (in a message or exception) are indented by two spaces, so a message can't
pass a line off as another event. `json`, `csv` and `clef` output keep the data as it is.

## Search

```sh
telltail search "@Level = 'Error' and Service = 'checkout'" --range 1h
telltail search --from 2026-12-01T00:00:00Z --to 2026-12-02T00:00:00Z --limit 0 --output json > day.jsonl
telltail search "@Exception is not null" --signals 3,7 --output csv --columns @Service,user.id,@TraceId > errors.csv
telltail search "@Message search 'card declined'" --relevance --range 1d
```

- The filter is [TQL](/query/reference); none shows every event. Quote it for your shell.
- Newest first; `--limit` (`-n`) events, default 100, `0` for all (fetched 1000 at a time).
- `--relevance`: the best matches of the filter's [word searches](/query/reference#word-search) first, ranked among the
  newest 10,000 matching events; at most 1000 (`--limit 0` is 1000).
- Time: `--range 15m` (the last 15 minutes; `s`, `m`, `h`, `d`, `w`), or `--from` / `--to` as ISO 8601 (UTC unless an
  offset is given), `now`, or a duration ago (`--from 2d --to 1d`).
- `--signals` narrows by [signals](/features/live-tail-signals) (ids, as `telltail signals list` shows them).
- `--output` (`-o`):
  - `text` (default): `2026-12-06T10:00:00.000Z [ERR] message`, the exception below (lines after the first indented).
  - `json`: one event per line, as the API returns it.
  - `csv`: `timestamp,level,message`, then `--columns`: properties by name, or `@Service`, `@Environment`, `@Exception`,
    `@MessageTemplate`, `@TraceId`, `@SpanId`, `@Id` or `@Resource.<name>`. Cells a spreadsheet would run as a formula
    get a leading `'`, as in the UI's export.
  - `clef`: one CLEF line per event, which `telltail ingest --format clef` takes back.

## Live tail

```sh
telltail tail "Service = 'checkout'"
telltail tail --output json | jq .message
```

Shows matching events as they arrive (the same filter, `--signals` and output formats as search), until Ctrl+C. When the
connection drops it reconnects with back-off; events that arrived meanwhile aren't shown (search for them). It stops when
the token stops working (revoked or expired).

## Aggregate queries

```sh
telltail query "select count(*) group by @Level" --range 1d
telltail query "select percentile(Elapsed, 95) group by time(1h), @Service" --range 1d --output csv
telltail query "@Level = 'Error' | stats count(*) by @Service | sort count(*) desc | limit 5" --range 1d
```

Runs a TQL [aggregate query](/query/reference#aggregate-queries) or [piped query](/query/reference#piped-queries) and prints a table, `--output csv` or `json` (the API's
response: columns, rows and whether it was truncated). `--range` / `--from` / `--to`, `--signals` and `--limit` work as
in search, except that a range without `--to` (`--range 1d`, or only `--from`) ends at the instant the query ran, so
events stamped later (from a clock running ahead) aren't counted; search lists them. Give `--to` (a time in the future)
to count them too. An invalid query prints the error and where it is.

## Ingest

```sh
telltail ingest app.log old/app-*.log --api-key tt_...
./build.sh 2>&1 | telltail ingest --property job=build --property run="$RUN_ID"
docker logs shop-api 2>&1 | telltail ingest --multiline --property app=shop-api
```

Sends files, or standard input (no files, or `-`), a line at a time to [CLEF ingest](/ingest/http#clef), in batches
(`--batch-size`, default 1000), and prints how many were sent. A batch that isn't full is sent once its first event has
waited `--flush-interval` (default `1s`), so `tail -f app.log | telltail ingest` sends lines as they come. Ctrl+C sends the
events already read (for up to 5 seconds), prints how many were sent and how many weren't, and exits with `130`.

- `--format auto` (default): a JSON object is read as CLEF when it has `@t`, otherwise as [JSON](/ingest/http#generic-json); any
  other line becomes a text event, as the [agent](/ingest/agent) reads files: the level from a level word in the line
  (`ERROR`, `[warn]`, `INF`, ...), the time from a leading timestamp, otherwise now. `json` and `clef` require every line
  to be one (the first that isn't stops the command, naming the line); `plain` reads every line as text.
- `--multiline` joins indented lines and stack trace lines (`at ...`, `Caused by:`, an exception name) to the text event
  before them.
- `--level` sets the level of text events; `--property name=value` (repeatable) adds a property to every event.
- Ingest takes an **API key** with the ingest permission: `--api-key`, `TELLTAIL_API_KEY`, or `--token` /
  `TELLTAIL_TOKEN` when it is a key. Access tokens aren't accepted for ingest; without a key, events are sent without one
  (accepted while `Ingest:RequireApiKey` is `false`). The key's minimum level and properties apply as usual.
- Network failures, `429` and `5xx` answers are retried (5 tries, with back-off, waiting as long as a `Retry-After` asks, up to a minute); a batch the server finds too large is
  split.

## Signals, dashboards, alerts, reports, rollups and API keys

```sh
telltail signals list
telltail signals get 3 > signal.json
telltail signals update 3 -f signal.json
telltail signals create -f - <<'EOF'
{ "title": "Checkout errors", "filter": "Service = 'checkout' and @Level = 'Error'", "group": "Checkout" }
EOF
telltail signals delete 3
```

`signals`, `dashboards`, `alerts`, `reports` ([scheduled reports](/features/reports)) and `rollups` each have `list` (a table, or `--output json`), `get <id>`, `create -f <file>`,
`update <id> -f <file>` and `delete <id>`; `-f -` reads standard input. Bodies are the API's own JSON, passed through:
`get` prints what `update` takes back (see the [API reference](/reference/api) for the fields). Alerts also have
`mute <id>` and `unmute <id>`; reports have `send <id>`, which makes and sends the report now and prints how it went
(`{ status, error, at }`; it exits 1 unless every destination got it);
[rollups](/features/rollups) have `rebuild <id>`, which builds the rollup's buckets again from the events stored now. Creating, changing and sending needs the Editor role.

API keys (Admin):

```sh
telltail apikeys create --title "build agents" --permission ingest --property team=ci
telltail apikeys create --title "web shop" --origin https://shop.example.com --origin https://*.shop.example.com
telltail apikeys list
telltail apikeys revoke 12
```

`apikeys create` takes options (`--title`, `--permission ingest|read` repeatable, `--minimum-level`, `--property`, and
`--origin` repeatable, which makes a [public (browser) key](/ingest/browser) allowed from those origins, with its own
`--requests-per-minute` and `--client-requests-per-minute` limits if you like) or `-f` with the JSON, and prints the new key with its token: the only time the token is shown. `get <id>` and `list` never
show tokens.

## Templates

[Config as code](/features/templates): export signals, dashboards, notification channels, alert rules, rollups and scheduled reports as JSON
templates (no secrets, references by name), keep them in git, and import them into any server. Both need the Editor
role.

```sh
telltail templates export --dir templates            # one file per object: templates/signals/checkout-errors.json, ...
telltail templates export --kind signals -f signals.json
telltail templates import templates --dry-run        # what would change, field by field; saves nothing
telltail templates import templates                  # create or update each object by name, all or nothing
```

- `export` writes a bundle to standard output, to a file (`--file`, `-f`) or, with `--dir` (`-d`), one file per object
  under `signals/`, `dashboards/`, `channels/`, `alerts/`, `rollups/` and `reports/`. `--dir` also removes `*.json` files left in those folders
  by an earlier export (objects since deleted or renamed), so the directory mirrors the server. `--kind` (repeatable)
  exports only `signals`, `dashboards`, `channels`, `alerts`, `rollups` or `reports`.
- `import` takes files, directories (every `*.json` under them) and `-` for standard input, checks them before sending
  anything (errors name the file and path), and imports them all at once. It prints a table of what it did or would do
  (`create`, `update`, `unchanged`, `skip` or `invalid`, with the changed fields), then the warnings (a channel that
  needs its secret entered, a report's `owner` that was ignored) and errors, and a line with the counts; `--output json` prints the server's result.
  `--dry-run` saves nothing; `--create-only` leaves objects that exist alone. If any object is invalid, nothing is
  saved and the exit code is 5.

## Backups

Encrypted backups of the server's metadata (Admin; see [Backup and restore](/operations/backup)):

```sh
telltail admin backup create --out telltail.ttbackup              # asks for a passphrase twice
telltail admin backup restore telltail.ttbackup --passphrase-file ./passphrase
telltail admin backup status                                      # scheduled backups: settings, last run, files
```

The passphrase is never a command-line argument (it would land in the shell history): `--passphrase-file <file>` (its
first line, or `-` for standard input), else `TELLTAIL_BACKUP_PASSPHRASE`, else it is asked for without echo. `create`
writes the file the server names (`telltail-metadata-<time>.ttbackup`) in the current folder unless `--out` is given,
refuses to overwrite a file without `--force`, and writes it readable by you only. `restore` replaces everything on the
server, so it asks you to type `restore` first; in scripts, pass `--yes`. Afterwards your profile's access token works
only if it is in the backup: if not, `telltail login` again.

## Snapshots

Snapshots of the server's event data (Admin; embedded store; see [Event data snapshots](/operations/snapshots)), taken
by the server into its configured destination:

```sh
telltail admin snapshot create          # starts one in the background
telltail admin snapshot create --wait   # ... and waits for that snapshot (found by its id), failing if it fails
telltail admin snapshot status          # settings, the last run, the snapshots in the destination (scheduled or on request)
```

The server needs `Snapshots:Destination` set first (`status` says so otherwise). Restoring isn't done through the API: run the server binary's `snapshot restore` with the server stopped (see
[Restore](/operations/snapshots#restore)).

## Tenants

On a server that hosts [tenants](/operations/tenants), `tenants` manages them, as a super-admin. The server is its console,
and the token one created there under **Access tokens**:

```sh
telltail login --server https://admin.logs.example.com --token - --profile console
telltail tenants list
telltail tenants create acme --title "Acme Inc." --admin ann     # asks for ann's password
telltail tenants rename acme "Acme GmbH"
telltail tenants disable acme
telltail tenants enable acme
telltail tenants delete acme                                     # disabled ones only; asks for the name, or --yes
```

The first Admin's password comes from `--password-file` (`-` for standard input), else `TELLTAIL_ADMIN_PASSWORD`, else a
prompt. `list` takes `--output json`, and `get <name>` prints one tenant. `enable` exits 1 when the tenant couldn't start.
Adding a super-admin takes a person in the console, or the server's own [command](/operations/tenants#turn-it-on); adding
an Admin to an existing tenant, a person in the console.

In a tenant, everything else here works as on any server: sign in to its own address.

## Exit codes

| Code | Meaning |
|------|---------|
| 0 | Done (also when `tail` is stopped with Ctrl+C) |
| 1 | Anything else: the server can't be reached or failed, a network error, a file that can't be read |
| 2 | Wrong command, option or value |
| 3 | Not signed in, an invalid, expired or revoked token or key, or the role or key isn't allowed (401, 403) |
| 4 | Not found (404): no such signal, dashboard, alert or key |
| 5 | Refused as invalid or conflicting (400, 409, 412, 422): a bad query, a validation error, a line that isn't JSON |
| 130 | Stopped with Ctrl+C (`ingest` first sends what it has read) |

Errors go to standard error as `telltail: <message>`, with the server's details below; standard output carries only
results, so it can be piped.
