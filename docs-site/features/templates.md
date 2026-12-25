# Config as code

Signals, dashboards, notification channels, alert rules, [rollups](/features/rollups) and [scheduled reports](/features/reports)
can be exported as JSON **templates** and imported into another server (or the same one): keep them in git, review
changes as diffs, set up a new environment from them, or
apply them when a server starts.

Templates are made to be read and edited by people:

- **No secrets.** Tokens, signing secrets and URLs that hold a key are never exported, and a template can't hold them
  ([below](#secrets)).
- **Names, not ids.** Objects are matched by name, and refer to each other by name: an alert rule lists its channels
  and signals by name, a report its dashboard, signals and channels, so templates work on any server.
- **Stable.** Objects are sorted by name and properties come in a fixed order, so exporting the same objects again
  gives the same text.

Templates are for Editors and Admins: **Settings › Templates**, the [API](/reference/api#templates) and the
[command-line client](/guide/cli#templates) export and import them. They don't replace backups: users, API keys,
settings and secrets aren't in them.

## Format

A template file is a JSON document with a `kind` and a `version` (now `1`). A **bundle** holds any number of objects of
each kind:

```json
{
  "kind": "Bundle",
  "version": 1,
  "signals": [
    { "title": "Checkout errors", "filter": "Service = 'checkout' and @Level = 'Error'", "group": "Checkout" }
  ],
  "dashboards": [
    {
      "title": "Checkout",
      "timeRange": "24h",
      "refreshInterval": "1m",
      "variables": [
        { "name": "env", "kind": "list", "options": ["prod", "staging"], "default": ["prod"] }
      ],
      "panels": [
        { "title": "Errors by route", "query": "select count(*) where @Level = 'Error' and Environment = {{env}} group by `http.route`", "visualization": "table", "width": 6, "height": 2 }
      ]
    }
  ],
  "channels": [
    { "name": "On-call", "kind": "pagerduty", "severity": "critical", "secrets": ["token"] },
    { "name": "Ops mail", "kind": "email", "recipients": "ops@example.com" }
  ],
  "alerts": [
    {
      "title": "Checkout error spike",
      "query": "select count(*)",
      "operator": ">",
      "threshold": 10,
      "window": "5m",
      "interval": "1m",
      "suppressFor": "15m",
      "muted": false,
      "signals": ["Checkout errors"],
      "channels": ["On-call", "Ops mail"]
    }
  ],
  "rollups": [
    { "name": "Checkout by level", "query": "select count(*) where Service = 'checkout' group by @Level", "interval": "5m", "retainDays": 400 }
  ],
  "reports": [
    {
      "title": "Checkout weekly",
      "kind": "dashboard",
      "dashboard": "Checkout",
      "variables": { "env": ["prod"] },
      "format": "pdf",
      "cron": "0 8 * * 1",
      "timeZone": "Europe/Berlin",
      "timeRange": "previous-week",
      "channels": ["Ops mail"],
      "owner": "alice"
    }
  ]
}
```

A **single-object** document holds one object in `spec`, with `kind` `Signal`, `Dashboard`, `Channel`, `AlertRule`, `Rollup` or `Report`:

```json
{
  "kind": "Signal",
  "version": 1,
  "spec": { "title": "Checkout errors", "filter": "Service = 'checkout' and @Level = 'Error'", "group": "Checkout" }
}
```

The fields are those of the API (see the [API reference](/reference/api)), without ids, timestamps or state:

| Kind | Fields |
| --- | --- |
| Signal | `title`, `filter`, `group` |
| Dashboard | `title`, `timeRange`, `refreshInterval`, `variables` when it has any (`name`, `kind`, and what is set of `label`, `options`, `query`, `multi`, `includeAll` and `default`, in order; see [variables](/features/dashboards-alerts#variables)), `panels` (`title`, `query`, `visualization`, `width`, `height`, and `options` when any is set, in order; see [panel types](/features/dashboards-alerts#panel-types) and [colours and thresholds](/features/dashboards-alerts#colours-and-thresholds)). An import sets the dashboard's variables to the template's: one without `variables` removes them |
| Channel | `name`, `kind`, `url`, `recipients`, `plugin` (the plugin instance's name), `severity`, `project`, `issueType`, `labels`, `username`, `titleTemplate`, `bodyTemplate`, `secrets` |
| AlertRule | `title`, `query`, `operator`, `threshold`, `window`, `interval`, `suppressFor`, `muted`, `signals` and `channels` (by name), and `anomaly` (`sensitivity`, `direction`, `minHistory`, `minDeviation`) for an [anomaly rule](/features/dashboards-alerts#anomaly-rules); for a [new-or-regressed error group rule](/features/dashboards-alerts#new-or-regressed-error-groups), `kind: "errorGroups"` and its `service` and `environment` (its `query` is empty) |
| Rollup | `name`, `query`, `interval` (`5m`, `1h`, `1d`), `retainDays` (empty: for good), `description`; see [Rollups](/features/rollups#defining-a-rollup) |
| Report | `title`, `kind` (`dashboard` or `query`), `dashboard` (by title) and `variables` (values by name; an empty list: All) for a dashboard report, `query` and `signals` (by title) for a query report, `format`, `cron` or `intervalMinutes`, `timeZone`, `timeRange`, `recipients`, `channels` (email channels, by name), `enabled` and `owner` ([below](#scheduled-reports)) |

Fields that are empty are left out of exports; left out of a template, they are empty (`muted`: `false`; a report's
`enabled`: `true`, `timeZone`: `UTC`, `query`: every event).

`muted` is operational state (on-call mutes a noisy rule, then unmutes it): an import uses it only when it creates the
rule. Updating a rule keeps whether it is muted on the server, so templates applied at every startup don't undo a mute,
and the dry run doesn't list it as a change.

The JSON schema is published at [`/schemas/templates-v1.json`](/schemas/templates-v1.json): add
`"$schema": "https://odumpling.github.io/telltail/schemas/templates-v1.json"` to a document (it is otherwise ignored)
for completion and checking in your editor. The server checks every document against the same rules: an unknown
property, a missing one, a value of the wrong type or a `kind` or `version` it doesn't know refuses the whole import,
naming the document and the path (`[0] $.signals[2].filter`). JSON comments and trailing commas are allowed.

### Directory layout

`telltail templates export --dir` writes one single-object file per object, for git:

```text
templates/
  signals/checkout-errors.json
  dashboards/checkout.json
  channels/on-call.json
  channels/ops-mail.json
  alerts/checkout-error-spike.json
  rollups/checkout-by-level.json
  reports/checkout-weekly.json
```

File names come from the names (lower case, letters and digits, `-` between words; `-2` and so on when two names give
the same file name). They don't matter to imports: every `*.json` under a directory is read (in order of the path,
skipping files and folders whose name starts with `.`), and each file may be a bundle, a single object, or a JSON array
of documents.

## Importing

An import takes any number of documents and, for each object:

- **creates** it when no object of that kind has its name,
- **updates** it when one does and it differs (renamed only in case: it takes the template's case),
- leaves it **unchanged** when it is the same.

Names are matched ignoring case and the spaces around them (which are never saved). Two objects of a kind with the same
name in the templates are an error; so is a name that matches more than one object on the server (rename one, then
import again).

A signal's group is matched ignoring case too. A template that changes only the case of a signal's group renames the
group, as **Signals** does: every signal in it takes the new spelling, which the plan and the audit entry say
(`Renamed group Level → level (3 signals)`). The template's spelling wins for a signal it creates too, so a group that
exists spelled another way is renamed the same way, and applying the templates again changes nothing. Signals in the templates that spell one group in different ways are an
error, since the group can have only one spelling. An alert rule's `signals` and
`channels`, and a report's `dashboard`, `signals` and `channels`, are looked up the same way, among the server's objects and those created by the same import (signals first, then channels, dashboards, alert rules, rollups and reports). An import
never deletes anything: an object removed from the templates stays on the server until you delete it. The one exception
is the [startup apply](#rollups-managed-by-the-startup-apply), which deletes the rollups it manages once its directory no
longer declares them.

Imports are **all or nothing**: everything is checked and saved in one transaction, and if any object is invalid (a
query that doesn't parse, a channel that doesn't exist, a value out of range), nothing is saved and each object's errors
are listed by field. Imports are one at a time, also across the nodes of a scaled deployment.

A rollup keeps its buckets when an import changes only its description, its retention or the case of its name (an
import matches by name, so it can't rename one). One whose query or interval
changes what its buckets hold is built again from the events (queries read the events until it is), which the plan
warns about. Over the [most rollups there can be](/features/rollups#defining-a-rollup) is an error on that rollup's
`name`, like any invalid field.

Each object is saved as the API would save it, with the same checks, and recorded in the audit log as the usual
create or update (`Imported from a template; changed filter, group`); the import itself is one `template.import` entry
with the counts.

### Computed fields

Templates don't hold [computed fields](/features/computed-fields). A signal, dashboard panel or alert rule whose query
uses one (`$user = 'alice'`) imports only into a server that has a field of that name: elsewhere its query doesn't
parse (`Unknown computed field $user`), so the import is refused, like any invalid query. Create the fields on the
target server first (**Settings › Computed fields** or the [API](/reference/api#computed-fields)), with definitions that
fit the queries.

### Dry run

A dry run works out and checks the whole import, then saves nothing. Its plan lists every object with what the import
would do (create, update, unchanged, skip or the errors) and, for an update, each changed field with its value before
and after (`panels[1].query`, `channels`). **Settings › Templates** always shows the dry run first: choose the files,
**Preview changes**, then **Apply**. On the command line, `--dry-run`; in the API, `dryRun=true`.

### Create only

With **Only create what is missing** (`--create-only`, `createOnly=true`, `Templates:CreateOnly`), objects that exist
are skipped, so changes made on the server stay: the templates seed a server once. A signal it creates in a group that
exists spelled another way takes the server's spelling, since renaming the group would change the signals in it.

### Who sees what

Signals and dashboards belong to the server, not to a user: everyone sees them, and Editors change them, whoever
created them. An import doesn't change that; it doesn't add them to any [workspace](/features/workspaces), which aren't
part of templates (nor are HTTP checks, [computed fields](/features/computed-fields), saved queries, pinned events or
settings). Notification channels, alert
rules and reports are seen by everyone too, but only Editors see a channel's URL and settings and a report's
recipients, which is why exporting needs the Editor role.

## Scheduled reports

A [report](/features/reports) template holds its settings, never its run state (when it last ran, how that went, which
run is next). Its dashboard, signals and channels are named, and must exist on the server or in the same import; a
channel that isn't an email channel is an error on `channels`. It is checked as a save in the UI is, so email must be
set up on the server (`Alerts:Email:*`) for an enabled report, and `Reports:MaxReports` holds.

**Who it reads as.** A report's queries read as its owner, through their [access policies](/operations/access-policies#scheduled-reports):

- An import through **Settings › Templates**, the API or the CLI makes the importer its owner, as a save does. A
  template's `owner` naming someone else is ignored, with a warning: otherwise an Editor could make a report read as
  an Admin. An Editor an access policy restricts can't update a report whose owner may read more than they may (an
  error on `title`), and their export of reports leaves such reports out, so they can import it again.
- A [startup apply](#startup-apply) has no user of its own, so a report it **creates** reads as the template's
  `owner`: a user name (ignoring case) of an enabled Editor or Admin. When there is none (no `owner`, or no such
  user yet), the report is saved without an owner: while sign-in is on it doesn't run until an Editor saves it, and
  the import warns *Needs an owner: it doesn't run until an Editor saves it.* (a warning, so `Templates:Strict`
  doesn't stop a fresh environment whose users don't exist yet), and the **Reports** page marks it **Needs owner**. A
  report it **updates** keeps its owner, with a warning if the template's `owner` names someone else or that owner can
  no longer run it (deleted, disabled or no longer an Editor): to hand a report over, its new owner saves it. One that
  has none takes the template's `owner` once that user exists.
- An export writes the owner's user name as `owner`.

**`enabled`**, like an alert rule's `muted`, is operational state: an import uses it only when it creates the
report. An update keeps whether it is enabled on the server, and the dry run doesn't list it.

**Recipients** are exported and imported as they are, as an email channel's are. Email addresses are personal data: to
keep them out of git, leave `recipients` out of report templates and name email `channels` only, whose recipients are
set on each server (in their own templates, or under **Alerts › Channels**).

## Secrets

Templates never carry secrets, and an import never asks for them:

| Kind | Secret |
| --- | --- |
| Webhook | The URL; the signing secret |
| Slack, Teams | The URL (it is the key) |
| PagerDuty, Opsgenie, GitHub, Jira | The token (routing key, API key, token); the URL when it holds a key ([below](#urls-that-are-secrets)) |

A channel's `secrets` field lists the ones it had where it was exported (`["token"]`), never their values. A template
that tries to set one is refused: a `"token"` property, or a `url` that is a secret, which is an error on `url` (leave
it out, list `"url"` in `secrets`, and enter it under **Alerts › Channels**).

### URLs that are secrets

Webhook, Slack and Teams URLs are always secrets. The URL is the key or often holds one, in its path, its query string
or even its host name, in more ways than any rule could tell apart. Where alerts are sent is also specific to each
environment. So a template never sets one: an exported webhook lists `"url"` in its `secrets`, and an import keeps the
URL of an existing channel of the same kind, or creates the channel needing its URL
([below](#a-channel-created-without-its-secrets)).

The paging and issue kinds (PagerDuty, Opsgenie, GitHub, Jira) sign in with their token, so their URL is a base URL
(empty for the service's default) and can't hold a user name or password. It is a secret only when it holds:

- a query string or a fragment (`?token=...`, `#...`), where many services put a key,
- a key in its path. The path is read as written (before `..` is resolved), percent-decoded, and cut at every character
  other than letters, digits, `-` and `_` (so at `/`, `.`, `:`, `~`, `+`, `;` and `=`). A piece of 20 or more letters,
  digits, `-` or `_` that mixes letters and digits is a key, such as a token, a hash, part of a JWT or a UUID
  (`/v2/3f2504e0-4f89-11d3-9a0c-0305e82c3301`). Each piece between `/`s (or `\`s) as written is also percent-decoded
  and cut only at characters other than letters, digits and `+ / _ = % -`, so its pieces may also hold `%`, `+`, `=`
  and `/` (from `%2F`): a standard base64 key (`Ab12Cd34+Ef56Gh78Ij90==`, or escaped,
  `Ab1%2FCd2%2BEf3%2FGh4%2BIj5%2FKl%3D%3D`, also after a `:` or `;key=`) isn't hidden by the cutting, while words
  joined by escaped spaces stay apart (`/secure%20area%20for%20ops` isn't a key). Words joined by hyphens, without
  digits (`/rest-api`), and long numbers (ids) aren't keys. An escaped `/` between words with digits can look like a
  key; list `url` in `secrets`.

Keep a URL that holds a key some other way (a short key, a key in the host name) out of the templates you write, and
list `"url"` in its `secrets` instead. An import keeps the URL of an existing channel of the same kind when the
template leaves `url` out (an empty or blank `url` counts as left out) and either lists `"url"` in `secrets` or the
server's URL is a secret. A template that both sets `url` and lists it in `secrets` is an error on `secrets`.

When an import **updates** a channel, it keeps the channel's secrets. The token is kept only while the channel keeps
its kind and sends it to the same address: a template that changes the URL, the Opsgenie region or the Jira site drops
it, as an edit in the UI would.

### A channel created without its secrets

A channel **created** by an import (or one whose token was dropped) has no secret yet. It is saved anyway, so the
alert rules that use it can be imported too, but it doesn't deliver: its notifications are recorded as failed with
`Not sent: the channel has no token yet.` until an Editor enters the secret under **Alerts › Channels**, where it is
marked **Needs token** (or **Needs URL**), and `needsSecret` says so in the API. The import's result lists these as
warnings. A webhook exported with a signing secret is created without one too: once its URL is entered it delivers,
unsigned, and the import warns about it.

A Jira channel needs its site, so a Jira template either sets `url` or lists `"url"` in `secrets`; leaving out both is
an error on `url` (it never clears the site of an existing channel). A Jira channel whose site address was a secret is
created without it, needing its URL (and its token); exported again while it still needs it, its template lists
`"url"` in `secrets`, so it imports the same way elsewhere. A PagerDuty, Opsgenie or GitHub channel has no such state,
since an empty URL means the service's default address: created from a template that lists `"url"` in `secrets` (or
changed by one to have no URL), it has no URL, and the import warns that the template's address was a secret.
Enter the URL with the token under **Alerts › Channels**; otherwise, once the token is entered, alerts go to the
service's default address (`api.github.com`, not your GitHub Enterprise host).

Some of this isn't carried by a second export, from the server the template was imported into to a third one:

- A PagerDuty, Opsgenie or GitHub channel created from a template without its URL exports as using the service's
  default address, and the third server isn't warned. Enter its URL (and token) before exporting it again.
- A webhook created without its signing secret is unsigned, so its template no longer lists `"secret"` and the third
  server doesn't warn that it was signed. Enter the signing secret before exporting it again.
- A Jira channel created without its site lists only `"url"` in `secrets`, not `"token"`, though it needs both; the
  import still warns that it needs its URL and token.

## Startup apply

A server can import a directory of templates when it starts, so a new environment comes up with its signals,
dashboards, alerts and reports, and changes reviewed in git are applied by a restart or a deploy:

```json
{
  "Templates": {
    "Directory": "/etc/telltail/templates",
    "ApplyOnStartup": true
  }
}
```

The directory (relative to the content root unless absolute) is read as the CLI reads one (every `*.json` under it)
and imported before the server takes requests,
as the system (audit actor `templates`). It is an ordinary import: objects are created or updated by name, nothing is
deleted but [managed rollups](#rollups-managed-by-the-startup-apply), and secrets entered on the server stay. Applied again with nothing changed, it changes nothing, so every node
of a scaled deployment can apply it (imports run one at a time) and a restart is harmless. With
`Templates:CreateOnly`, objects that exist are left alone, so edits made in the UI survive restarts.

The outcome is logged (`Templates applied from /etc/telltail/templates: Created 2, updated 1, unchanged 9, skipped 0`, with a warning
for each channel that still needs its secret and each report that still needs an owner, and `deleted 1` when it deletes a [managed rollup](#rollups-managed-by-the-startup-apply)), and recorded in the audit log when it changed something or failed.
If the templates are invalid, nothing is applied; the errors are logged and audited and the server starts anyway, or,
with `Templates:Strict=true`, doesn't start. See [Configuration](/reference/configuration#templates) for the settings.

With the Helm chart, list the template files in `templates.files` (file name → document), or put them in a ConfigMap of
your own and set `templates.configMap` (see [Scaling](/operations/scaling)): either is mounted at
`/etc/telltail/templates` and applied by every pod as it starts. A
ConfigMap's keys are file names without folders: build it from the folders (`--from-file=templates/signals/
--from-file=templates/alerts/` and so on; names are unique across folders unless two kinds share one) or from one
bundle. Hidden files and folders (names starting with `.`, such as `.git` and the copies a mounted ConfigMap keeps) are
skipped.

### Rollups managed by the startup apply

The startup apply (without `Templates:CreateOnly`) **manages** the rollups its directory declares, so they can be
defined as code like the rest, removal included:

- Each rollup it creates, updates or finds as declared is marked as managed: **Managed by startup templates** under
  **Settings › Rollups**, `managed: true` in the [API](/reference/api#rollups) and `templates` in `telltail rollups list`.
  Marking one that existed is an update (`managed` in the plan and the audit entry); its buckets are kept unless the
  template's query or interval differs from it (then it is built again, as the plan warns).
- Editors can still edit, rebuild or delete a managed rollup, but the next start sets it back to what the directory
  declares (a deleted one is created again and built from the events). Change it in the directory instead. A managed
  rollup renamed on the server no longer matches its template: the next start deletes it and creates the declared one
  again.
- **Renaming a managed rollup in the directory** deletes it and creates a new one at the next start: the new one is built
  from the events that are still stored, so buckets older than event retention are lost. To keep them, rename it on the
  server first (**Settings › Rollups**, the API or `telltail rollups update`), then in the directory, before the next
  start.
- A managed rollup the directory **no longer declares is deleted** at the next start, in the same transaction as the rest
  of the import, and audited as `rollup.delete` by `templates`; its buckets are deleted by the leader's next pass.
  Rollups created in the UI, the API, the CLI or an import by hand aren't managed, so the startup apply never deletes
  them, unless its directory declares one by its name: then it takes the rollup over (marks it as managed, keeping its
  buckets unless the template's query or interval differs, which the dry run shows), and deletes it once the directory
  no longer declares it. Before applying a directory at startup to a server that has rollups of its own,
  `telltail templates import --dry-run`
  shows which declared names already exist there (`update` or `unchanged` rather than `create`). An import by hand
  never marks or deletes, so the dry run doesn't show those: the startup log lists each rollup it deletes
  (`Template rollup "X" deleted`).
- The mark stays until the rollup is deleted. Turn off `Templates:ApplyOnStartup` (or switch to `Templates:CreateOnly`)
  and nothing sets managed rollups back any more, though they are still badged; turn a managing apply on again and it
  deletes the marked ones its directory doesn't declare.

Nothing is deleted when the import is invalid (nothing is applied at all), with `Templates:CreateOnly` (which neither
marks nor deletes), or when the directory holds no templates at all: that is more likely a mount gone missing than every
rollup removed on purpose, so it is skipped with a warning in the log. Imports through **Settings › Templates**, the API
and the CLI never delete, and never mark rollups as managed.

## Command line

```sh
telltail templates export > templates.json                 # a bundle
telltail templates export --kind signals --kind rollups -f templates.json
telltail templates export --dir templates                  # one file per object
telltail templates import templates --dry-run              # the plan, saving nothing
telltail templates import templates                        # apply
telltail templates import templates.json other.json --create-only
```

See the [command-line client](/guide/cli#templates).
