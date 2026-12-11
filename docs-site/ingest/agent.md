# Log shipping agent

The TellTail agent is a small program that runs next to your applications and ships what they write to TellTail: log **files** (following rotation), the systemd **journal** on Linux and the **Windows event log**. It keeps a buffer on disk while the server can't be reached and sends over [OTLP](/ingest/otlp) or [CLEF ingest](/ingest/http#clef) with an API key, so applications that only log to files or the system logs need no changes.

It is one self-contained file per platform (no .NET runtime needed), installed as a systemd or Windows service, or run as a container.

## Install

Packages are attached to each [release](https://github.com/ODumpling/telltail/releases): `telltail-agent-<version>-<rid>` for `linux-x64`, `linux-arm64` and `win-x64`. First create an API key with ingest permission on the server (**Settings › API keys**).

### Linux (systemd)

```sh
tar -xzf telltail-agent-<version>-linux-x64.tar.gz
cd telltail-agent-<version>-linux-x64
sudo ./install.sh --url http://telltail.example.com:5341 --api-key tt_...
```

- App in `/opt/telltail-agent`, settings in `/etc/telltail-agent/agent.json`, buffer and checkpoints in `/var/lib/telltail-agent` (the settings' `DataPath`).
- Permissions: `agent.json` holds the key, so it is `0640 root:telltail-agent` in a `0750 root:telltail-agent` folder (`install.sh` sets this on every run, also for an `agent.env` there). The data folder is `0750`, owned by the service user.
- Runs as system user `telltail-agent`, which `install.sh` adds to the `systemd-journal` group (the whole journal) and, where it exists, `adm` (most of `/var/log` on Debian and Ubuntu). For other log files, grant read access: `sudo setfacl -R -m u:telltail-agent:rX -m d:u:telltail-agent:rX /srv/app/logs`. The service sees the file system read-only, apart from its own folder, and its own `/tmp`.
- The example settings read the journal and `/var/log/*.log`. Edit `agent.json`, then `sudo systemctl restart telltail-agent`. Without `--url`, the service is installed but not started until you set the URL.
- Status and the agent's own logs: `systemctl status telltail-agent` · `journalctl -u telltail-agent`.
- Upgrade: run `install.sh` from the newer package; settings, buffer and checkpoints are kept.
- Uninstall: `sudo ./uninstall.sh` (keeps settings and buffer) or `sudo ./uninstall.sh --purge`.

### Windows (service)

In an elevated PowerShell, from the extracted `telltail-agent-<version>-win-x64` folder:

```powershell
Unblock-File .\install.ps1, .\uninstall.ps1   # if downloaded from the internet
.\install.ps1 -ServerUrl http://telltail.example.com:5341 -ApiKey tt_... -GrantRead D:\Apps\Shop\logs
```

- App in `C:\Program Files\TellTail Agent`; settings (`agent.json`), buffer and checkpoints (`data`, the settings' `DataPath`) in `C:\ProgramData\TellTail Agent`. Change them with `-InstallDir` and `-DataDir`.
- Permissions: the data folder is owned by Administrators, and only SYSTEM, Administrators (full control) and the service (modify) have access; nothing is inherited from `ProgramData`, where any user can create folders. `agent.json` holds the key: SYSTEM and Administrators full control, the service read. `install.ps1` creates a new data folder with that access from the start, and locks an existing one before it changes anything else. Because a folder made before the install could have been made by anyone, or (if empty) turned into a link by any user, it refuses: a data folder that is a link; one not locked down by an earlier install that is owned by an account other than an administrator, SYSTEM or TrustedInstaller, or that other accounts may delete or change the permissions of; and a data folder holding links (junctions, symbolic links), files others may change, or (unless an earlier install locked it down) files not owned by an administrator, SYSTEM or the service. Check them, then delete them or take ownership, and run it again.
- Custom `-DataDir` and `-InstallDir`: every folder above them, up to the drive root, must be changeable only by administrators: owned by an administrator, SYSTEM or TrustedInstaller, links refused, and no other account allowed to delete or rename it, change its permissions or owner, or delete what it holds (whoever can could swap in their own `agent.json`). The defaults under `ProgramData` and `Program Files` are. `install.ps1` refuses one that isn't, and creates missing ones with access for SYSTEM and Administrators only (and read for the service). A folder made in `C:\` the usual way inherits Modify for Authenticated Users, so `-DataDir C:\TellTail\data` is refused when `C:\TellTail` already exists that way; let the installer create it, or remove those rights.
- Runs as virtual account `NT SERVICE\TellTailAgent`, in the **Event Log Readers** group, and restarts on failure. `-GrantRead` gives it read access to log folders (the Security channel needs more; see [troubleshooting](#troubleshooting)).
- The example settings read the Application and System logs, warnings and up. Edit `agent.json`, then `Restart-Service TellTailAgent`.
- The agent's own warnings and errors: Windows Event Log, Application, source `TellTail.Agent`.
- Upgrade: run `install.ps1` from the newer package. Uninstall: `.\uninstall.ps1` (keeps settings and buffer) or `.\uninstall.ps1 -RemoveData`.

### Container

```sh
docker build --pull -f Dockerfile.agent -t telltail-agent .
docker run -d --name telltail-agent -v telltail-agent:/data -v /srv/app/logs:/logs:ro \
  -e Agent__Server__Url=http://telltail:5341 -e Agent__Server__ApiKey=tt_... \
  -e Agent__Inputs__0__Type=file -e 'Agent__Inputs__0__Paths__0=/logs/*.log' -e Agent__Inputs__0__Service=shop \
  telltail-agent
```

Build with `--pull` so the image gets the current .NET runtime patches; to upgrade, rebuild with `--pull` and run it under a new tag.

The buffer and checkpoints live in the `/data` volume: keep it, or a new container starts over. The image runs as a non-root user (uid 1654), which needs read access to the mounted logs. To read the host's journal, mount it, give the container the host's `systemd-journal` group (the journal files are `root:systemd-journal`, mode `0640`) and point a journal input at it: `-v /var/log/journal:/host/journal:ro -v /etc/machine-id:/etc/machine-id:ro --group-add "$(getent group systemd-journal | cut -d: -f3)"` with `Agent__Inputs__1__Type=journal` and `Agent__Inputs__1__Directory=/host/journal`.

### Check the settings

```sh
TellTail.Agent --config agent.json --check
```

Checks the settings, that the data folder is writable, each input (files found and readable, journalctl working, channels readable) and that the server answers, then exits with `0` (fine) or `1`. Run it as the service's user to see what the service can read, with the service's settings file (the installers put `DataPath` in it, so the check tests the service's data folder): `sudo -u telltail-agent /opt/telltail-agent/TellTail.Agent --config /etc/telltail-agent/agent.json --check`. It doesn't send anything.

## Settings

The agent reads the `Agent` section of, in order (each overriding the one before): `appsettings.json` next to the program, the `--config <file>` JSON file (or the file named by `TELLTAIL_AGENT_CONFIG`), environment variables (`Agent__Server__ApiKey=...`) and the command line (`--Agent:Server:Url=...`). Settings are read at startup.

```json
{
  "Agent": {
    "Server": { "Url": "https://telltail.example.com", "ApiKey": "tt_..." },
    "Inputs": [
      {
        "Name": "shop",
        "Type": "file",
        "Paths": [ "/srv/shop/logs/*.log" ],
        "Service": "shop",
        "Environment": "production"
      },
      { "Name": "nginx", "Type": "journal", "Units": [ "nginx.service" ] }
    ]
  }
}
```

### Agent

| Setting | Default | Meaning |
| --- | --- | --- |
| `DataPath` | `data` | Folder for the buffer (`buffer/`) and the inputs' checkpoints (`inputs/<name>/`). Relative to the program's folder. One agent per folder: it takes `agent.lock`, so a second agent on the same folder exits. The installers set it in `agent.json`: `/var/lib/telltail-agent`, or `data` in the Windows data folder |
| `MaxBufferBytes` | `268435456` (256 MiB) | Most disk space the buffer takes (at least 1 MiB). See [buffering](#buffering-and-delivery) |
| `HostName` | the machine name | `host.name` resource attribute added to every event that has none. Empty for none |
| `Inputs` | | What to read: a list of [inputs](#inputs). At least one |

### Server

| Setting | Default | Meaning |
| --- | --- | --- |
| `Server:Url` | | Required. Where requests are POSTed (`http://` or `https://`). A URL with no path gets the kind's usual one: `/v1/logs` for OTLP, `/ingest/clef` for CLEF. Otherwise it is used as given |
| `Server:Kind` | `otlp` | `otlp`: OTLP/HTTP logs (protobuf). `clef`: newline-delimited CLEF. See [OTLP or CLEF](#otlp-or-clef) |
| `Server:ApiKey` | | Sent with every request, as `Authorization: Bearer <key>` |
| `Server:ApiKeyHeader` | `Authorization` | Another header for the key (sent as is, without `Bearer`), such as `X-Api-Key` |
| `Server:MaxBatchEvents` | `1000` | Most events in one request |
| `Server:MaxBatchBytes` | `4194304` (4 MiB) | Most event bytes (as buffered) in one request; a single larger event is still sent alone |
| `Server:RequestTimeout` | `00:00:30` | How long one request may take before it is abandoned and retried |
| `Server:RetryDelay` | `00:00:01` | Wait before the first retry; doubles with each failure, with jitter |
| `Server:MaxRetryDelay` | `00:05:00` | Longest wait between retries, also for a longer `Retry-After` |

### Inputs

Every input has these settings, then its type's own.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Type` | | `file`, `journal` (Linux) or `eventlog` (Windows). An input for another platform is skipped with an error in the agent's log, so one settings file can serve several machines |
| `Name` | `<type>-<position>` | Names the input's checkpoints: letters, digits, `.`, `_` and `-`, unique. Renaming an input starts it over (with `StartAt`) |
| `Service` | | `@Service` of events that have none |
| `Environment` | | `@Environment` of events that have none |
| `Properties` | | Properties added to every event that lacks them, such as `{ "team": "payments" }` |
| `MinimumLevel` | | Events below this level are dropped by the agent |
| `StartAt` | `end` | `end`: on the input's very first run, skip what is already there (existing files' contents, the journal, each channel) and read what comes after. Where it starts is saved at once, so a restart before anything new arrives neither skips what came meanwhile nor reads the old entries. `beginning`: read it all. Files that appear later are always read from their start |
| `PollInterval` | `00:00:01` | How often files are checked and channels read |

#### File

| Setting | Default | Meaning |
| --- | --- | --- |
| `Paths` | | Absolute file paths or globs: `*` and `?` within a name, `**` for any number of folders, such as `/var/log/app/**/*.log` or `D:\Apps\*\logs\*.txt`. Case-insensitive on Windows and macOS |
| `Exclude` | | Globs of files to skip: a pattern with a folder separator matches the whole path (`/var/log/app/archive/*`), others the file name (`*.gz`) |
| `Encoding` | `utf-8` | `utf-8`, `utf-16` (`utf-16be`), `latin1`, or any code page name (`windows-1252`, `shift_jis`, ...). A byte order mark of that encoding at the start of a file is skipped |
| `Format` | `auto` | `auto`: a line that is a JSON object is one event, other lines are text, joined into multi-line events. `json`: every line is one event. `plain`: text only |
| `MaxLineBytes` | `262144` (256 KiB) | Longest line kept; the rest of a longer line is dropped and the event gets `log.truncated: true`. If the agent restarts before such a line's newline is written, the line is read and cut again (sent twice) |
| `Multiline:Enabled` | `true` | Join text lines into one event (`auto` and `plain`) |
| `Multiline:StartPattern` | | Regex matching an event's first line; other lines continue the event before. See [multi-line events](#multi-line-events) |
| `Multiline:MaxLines` | `500` | Most lines in one event; further lines start a new one |
| `Multiline:MaxBytes` | `1048576` (1 MiB) | Most bytes in one event; further lines start a new one |
| `Multiline:Timeout` | `00:00:01.5` | How long an event waits for more lines once its file stops growing |

#### Journal

Runs `journalctl --output=json --all --follow`, which must be installed (it comes with systemd). `--all` makes it print fields over 4 KiB, such as a long stack trace, in full.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Units` | all | systemd units to read (`nginx.service`, or `nginx`) |
| `Identifiers` | all | Syslog identifiers to read (`sshd`, `kernel`) |
| `Matches` | | Raw journalctl matches, such as `_TRANSPORT=kernel` or `PRIORITY=3`; `+` between them means "or". Combined with `Units` and `Identifiers` as journalctl combines them |
| `Directory` | the system's | A journal folder to read instead, such as a host's journal mounted in a container |
| `Journalctl` | `journalctl` | The journalctl program |

#### Event log

| Setting | Default | Meaning |
| --- | --- | --- |
| `Channels` | | Channels to read: `Application`, `System`, `Security`, `Setup` or any other, such as `Microsoft-Windows-PowerShell/Operational` |
| `Query` | all | XPath query selecting events, such as `*[System[(Level=1 or Level=2 or Level=3)]]` |

## Files

### What an event looks like

In the `auto` format, each line that is a **JSON object** is one event:

- with `@t`, it is read as [CLEF](/ingest/http#clef) (`@mt`, `@m`, `@l`, `@x`, properties, ...), as the server would;
- otherwise as [generic JSON](/ingest/http#generic-json): `timestamp`, `level`, `message`, `messageTemplate`, `exception`, `service`, `environment`, `traceId`, `spanId`, `resource`, the rest as properties. A JSON line the generic reader can't take (one with no `message`, say) is kept with all its fields as properties and its `msg` field, or else the line, as the message.

Any other line is **text**: the message is the text as written. The level is the first level word in it: an upper-case one (`ERROR`, `WARN`, `INF`, `level=DEBUG`, `<ERR>`) or a lower-case one in brackets (`[warn]`); none is `Information`. The timestamp is a leading `2026-12-06 10:15:00` (also with `T`, `/`, a fraction and an offset or `Z`; without an offset, the agent's local time); none is when the agent read the line.

Every event from a file has the `log.file.path` property: the file's path.

### Multi-line events

Text lines are joined into one event when a line continues the one before. By default a line continues the event when it:

- starts with whitespace (a stack frame, an indented detail), `at `, `Caused by:`, `--- End of`, `...` or `Traceback (most recent call last):`, or
- is an exception type with or without a message: `System.InvalidOperationException: boom`, `java.lang.NullPointerException`, `ValueError: bad`.

So an `ERROR` line followed by its exception and stack trace is one event. When your format is different, set `Multiline:StartPattern` to a regex that matches the **first** line of each event, such as `^\d{4}-\d{2}-\d{2}` (each event starts with a date) or `^\[`: every other line is joined to the event before. JSON lines are never joined.

An event is sent when the next one starts, or once its file hasn't grown for `Multiline:Timeout`, so the last event in a file waits that long.

### Rotation and checkpoints

The agent identifies each file by its file system identity (inode on Linux, file id on Windows), not its name, and keeps a checkpoint per file: how far it has read, and a fingerprint of the file's first 1 KiB.

- **Rename and create** (`app.log` moved to `app.log.1`, a new `app.log` created): the agent keeps reading the old file to its end (for 5 seconds after it stops growing), then reads the new one from its start. A rotated name that still matches `Paths` isn't read again; exclude compressed rotations (`*.gz`), which are new files.
- **Copy and truncate**: a file that gets shorter than what was read is read again from its start. So is one whose first 1 KiB changed (it was truncated and written past where it had been read before the agent looked).
- **Deleted and reused identity**: if a file's first 1 KiB no longer matches the checkpoint, it is a new file and is read from its start.
- `Paths` are matched every `PollInterval`. A file whose size and write time are as when the agent last opened it isn't opened again; a changed one is opened to check its identity. In between, when the operating system reports a change, the agent reads on in the files it has open, and opens the matching files it reported that aren't (new ones, or ones closed for being idle). A file that hasn't grown for 5 minutes is closed until its size or write time changes. The checkpoint of a file not seen for a day is forgotten. Checkpoints are written only when one moved.

Checkpoints move only after the events read are in the buffer on disk, so a stopped or crashed agent reads on where it left off: nothing is skipped, but lines read just before a crash can be sent twice. A file that disappears and comes back with a new identity is read from its start.

Where a file's identity can't be read (some network file systems), the agent identifies files by path: a rotated file whose new name still matches `Paths` is then read again from its start, so exclude rotated names.

## Journal

Each journal entry becomes an event:

| Journal field | Event |
| --- | --- |
| `MESSAGE` | Message (binary messages decoded as UTF-8). A message journalctl leaves out (`null`) is empty, with `log.truncated: true`, and the agent logs a warning |
| `PRIORITY` | Level, as for [syslog](/ingest/syslog#mapping): `0`-`2` `Fatal`, `3` `Error`, `4` `Warning`, `5`-`6` `Information`, `7` `Debug`; none is `Information` |
| `_SOURCE_REALTIME_TIMESTAMP`, else `__REALTIME_TIMESTAMP` | Timestamp |
| `_SYSTEMD_UNIT` without `.service`, else `SYSLOG_IDENTIFIER`, else `_COMM` | `@Service` |
| `_HOSTNAME`, `_PID` | `@Resource.host.name`, `@Resource.process.pid` |
| other fields (`_SYSTEMD_UNIT`, `SYSLOG_IDENTIFIER`, `PRIORITY`, `_EXE`, `_TRANSPORT`, ...) | Properties: text, or an array when a field repeats. At most 64 fields, values up to 8 KiB |

The agent saves the journal cursor once entries are buffered and resumes after it on restart. With `StartAt=end`, the first start saves the cursor of the journal's newest entry (or, for an empty journal, the start time) before reading, so if journalctl or the agent restarts before the first new entry, reading goes on from there: the journal isn't read from its start and nothing logged meanwhile is skipped. If journalctl exits, it is restarted after a back-off.

## Event log

Each event log record becomes an event:

| Record | Event |
| --- | --- |
| Rendered description (the text Event Viewer shows), else the event data values | Message |
| Level: 1 Critical, 2 Error, 3 Warning, 4 Information, 5 Verbose | `Fatal`, `Error`, `Warning`, `Information`, `Debug` |
| Time created | Timestamp |
| Provider (source) | `@Service` |
| Computer, process id | `@Resource.host.name`, `@Resource.process.pid` |
| Event id, channel, record id, task, thread id, keywords (hex), user SID | Properties `EventId`, `Channel`, `RecordId`, `Task`, `ThreadId`, `Keywords`, `UserId` |
| Event data (named `Data` values, or `UserData`) | Property `EventData`: an object (`EventData.TargetUserName`); unnamed values as `Data0`, `Data1`, ... |

The agent saves a bookmark per channel once records are buffered and resumes after it. Records written while the agent was stopped are read when it starts, as long as the channel still holds them (event logs overwrite their oldest records when full).

`StartAt=end` applies once per channel: its first poll starts after the newest record the `Query` selects and saves the channel as started, even when it selects none yet. After that the channel is read from its bookmark, or from its start while it has none, so records are never skipped, also with a `Query` that matches rarely. When the log is cleared, its record numbers start again from 1: the agent saves each bookmark's record number, and when a channel has nothing new and its bookmark is past the channel's newest record, it was cleared, so it is read from its start. (A clear is missed if, by the next poll, the cleared log has caught up with the bookmark's record number; then records up to it are skipped.)

## Buffering and delivery

Inputs write events to a buffer on disk (`<DataPath>/buffer`) and a sender posts them from it in order, removing them only once the server accepted them (any `2xx`). Delivery follows the same rules as the server's [event forwarding](/operations/forwarding#delivery):

- **Retries:** a failed request (network error, timeout, `5xx`, `429`, other `4xx` such as a wrong key, or a redirect, which isn't followed) is retried after `RetryDelay`, doubling with each failure, with jitter, up to `MaxRetryDelay`. A longer `Retry-After` is honored. Nothing is dropped while the server is down: the buffer grows.
- **Too large:** on `413`, the agent halves the events per request until the server accepts them; a single event it still refuses is dropped.
- **At-least-once:** buffered events survive restarts and crashes; events sent just before a crash may be sent again, and the server stores them twice.
- **Buffer limit:** when the server is down long enough to fill `MaxBufferBytes`, the oldest buffered events are dropped to make room, and the agent logs how many. The buffer can exceed the limit by about an eighth of it (at most 16 MiB) plus one write.

If the buffer can't be written (disk full), inputs wait and retry: files and the journal pause where they are and nothing is lost unless the source itself is rotated away or overwritten meanwhile.

The agent logs a status line every 10 minutes: events sent, buffered and dropped.

## OTLP or CLEF

Both reach TellTail with the same message, level, timestamp, properties, exception and trace ids. Prefer `otlp` (the default): it carries the service, environment and resource (`host.name`, `process.pid`) as the fields they are, so `@Service`, `@Environment` and `@Resource.host.name` work in queries. With `clef`, CLEF has no place for them: they arrive as the properties `Service`, `Environment` and `Resource`. Use `clef` for a receiver that takes only CLEF.

## Examples

An application's log folder, one service per folder, rotated files excluded:

```json
{
  "Name": "apps",
  "Type": "file",
  "Paths": [ "/srv/shop/logs/*.log", "/srv/shop/logs/**/*.json" ],
  "Exclude": [ "*.gz", "*.zip" ],
  "Service": "shop",
  "Environment": "production",
  "Properties": { "team": "payments" }
}
```

The nginx error log (each entry starts with a date) and access log (one line per request):

```json
{ "Name": "nginx-error", "Type": "file", "Paths": [ "/var/log/nginx/error.log" ], "Service": "nginx", "Multiline": { "StartPattern": "^\\d{4}/\\d{2}/\\d{2} " } },
{ "Name": "nginx-access", "Type": "file", "Paths": [ "/var/log/nginx/access.log" ], "Service": "nginx", "Format": "plain", "Multiline": { "Enabled": false } }
```

Some systemd units, and kernel errors and up:

```json
{ "Name": "units", "Type": "journal", "Units": [ "nginx.service", "postgresql.service" ] },
{ "Name": "kernel", "Type": "journal", "Matches": [ "_TRANSPORT=kernel" ], "MinimumLevel": "Error" }
```

Windows Application and System logs, warnings and up, and an IIS-hosted app's log files:

```json
{ "Name": "windows", "Type": "eventlog", "Channels": [ "Application", "System" ], "MinimumLevel": "Warning" },
{ "Name": "web", "Type": "file", "Paths": [ "D:\\Apps\\Web\\logs\\*.log" ], "Service": "web", "Encoding": "utf-16" }
```

## Troubleshooting

- **Nothing arrives:** run `--check` as the service's user. Look for `warning: can't read` (grant read access), a wrong URL, or a `401` in the agent's log (`Sending failed (HTTP 401 ...)`: the key is wrong, revoked, or lacks ingest permission). Remember `StartAt=end`: on the first run only new lines are read.
- **Old lines are read again after reinstalling:** checkpoints are kept in the data folder; a new data folder (or a renamed input) starts over.
- **Lines joined wrongly:** set `Multiline:StartPattern` for your format, or `Multiline:Enabled=false`.
- **Garbled text:** set `Encoding` (Windows applications often write `utf-16` or `windows-1252`).
- **Security channel:** reading it needs the `Manage auditing and security log` right or running the service as `LocalSystem`; Event Log Readers isn't enough.
- **Journal not readable:** the service user needs the `systemd-journal` group (`install.sh` adds it); journalctl prints `No journal files were opened due to insufficient permissions` otherwise.
