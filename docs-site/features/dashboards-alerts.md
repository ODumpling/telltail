# Dashboards and alerts

## Dashboards

A dashboard is a grid of panels, each running one [aggregate query](/query/reference#aggregate-queries) or [metric query](/query/reference#metric-queries) over the dashboard's time range.

- **Panels** show their result as one of the [panel types](#panel-types): a chart, table, single value, pie, bar, heatmap, gauge or map. Each has a title, a width of 1 to 12 grid columns and a height of 1 to 4 rows; in edit mode, move panels earlier or later and change their size. Every panel runs its own query and shows its own error.
- **Default time range**: `5m`, `15m`, `1h`, `4h`, `24h`, `7d`, `30d` or all time. The range picker overrides it for the current view (in the URL).
- **Auto-refresh**: off, `10s`, `30s`, `1m`, `5m`, `15m`, `30m` or `1h`.
- Up to 50 panels per dashboard; panel queries up to 4000 characters.
- **Download** on a panel saves its result as CSV or JSON ([formats](/query/#export)).
- **Variables** and **filters** above the panels make one dashboard serve every service or environment: see [variables](#variables) and [ad-hoc filters](#ad-hoc-filters).
- **Signals** narrows every panel by the [signals](/features/live-tail-signals#signals) you pick (any signal of a group, and every group), for the current view only: they are in the URL (`?signals=1,4`), not saved with the dashboard. A link that selects more than 50 uses the first 50 and says so. Signals filter events, so metric panels ignore them.
- Click a panel's title or result to open its query in Events over the same time range and with the same signals (with the variables' values and the ad-hoc filters written into the query; a panel that uses them links once its query has run, and not when that query, with the values written in, is longer than a query can be). A metric panel opens in the [metrics explorer](/features/metrics) instead. From the keyboard, Tab reaches each panel's title and then its result, and Enter on either opens it. The result is described to screen readers by a short summary (its largest values, or its value) and a reminder that Enter opens it; how much of that is read out depends on the screen reader.
- If someone else saves a dashboard while you edit it, your save is refused rather than overwriting theirs: cancel to see their version, then edit again.

Everyone can view dashboards; Editors and Admins create, edit and delete them.

```tql
select count(*) group by time(5m), @Level
select percentile(Elapsed, 95) where @Service = 'checkout' group by time(1m)
select count(*) where @Level >= 'Error' group by @Service
metric rate(http.server.request.duration) group by time(1m), @Service
```

### Variables

A dashboard's **variables** are values chosen above its panels that the panel queries name as `{{name}}`, so one dashboard shows any service or environment instead of one dashboard per service:

```tql
select count(*) where @Service in {{service}} and @Environment = {{env}} group by time(5m)
select percentile(Elapsed, 95) where @Service in {{service}} and @Message ci_contains {{search}} group by time(1m)
```

In edit mode, **Variables** adds, orders and removes them. Each has a **name** (letters, digits and `_`, not starting with a digit; different from the others, ignoring case), an optional **label** for its control, and a kind:

- **Text**: typed in, up to 1000 characters. An empty box is All.
- **List**: picked from a fixed list of values (up to 100).
- **Query**: picked from the values a query returns: its first column, up to the first 100 rows, over the dashboard's time range, such as `select count(*) group by @Service order by count(*) desc` (the values come in the query's row order). Its query can name the variables before it, so a `service` list can follow the chosen `env`: `select count(*) where @Environment = {{env}} group by @Service`. It runs like any panel, under the server's [query limits](/reference/configuration#query). When it fails or returns nothing there is nothing to pick: the default is used, else All, and the control says when it failed. **Refresh**, and the dashboard's auto-refresh, rerun it with the panels (a rerun that fails keeps the values it had).

Lists and query variables can allow **several values** (matching any of them) and offer **All**. A **default** is chosen when a link has no value: text, or one of the values (several when several are allowed); without one, All where it is offered (and for text), else the first value.

How a value is used is in the [query language reference](/query/reference#dashboard-variables). In short:

- **Values are bound, never spliced into the query.** Each one is a literal of the parsed query, sent to the store as a parameter: a value like `x' or 1=1` is only ever compared as that text. A value that reads as a number also compares as one (`StatusCode = {{status}}` with `500` matches `500` and `'500'`).
- **All** is no filter: every comparison on the variable is left out of the query, as if it weren't written, under `not` too: `@Service in {{service}} and @Level = 'Error'` with All is `@Level = 'Error'`, and `@Service != {{service}}` and `not (@Service = {{service}})` are no filter. An `if` whose condition is left with nothing is its `then` value; a panel query where that leaves a value on its own, such as `sum(if @Service = {{service}} then 1 else 0)` (`sum(1)`), is refused when saved.
- `{{name}}` goes after `=`, `!=`, `<`, `<=`, `>`, `>=`, `in`, `not in`, `like`, `ci_contains` or `matches`. Panel queries can only name the dashboard's own variables (saving one that names another is refused); searches, live tail, signals and alert rules can't use variables at all.

The chosen values are in the URL (`vars`), not saved with the dashboard, so a link shows the same view; values a link doesn't give take the defaults, and a value that is no longer a list's option is dropped. Up to 20 variables per dashboard. Dashboards saved before variables existed have none and work as before.

### Ad-hoc filters

**Add filter** above the panels narrows every event panel by `property operator value`, without editing a query: the property as TQL writes it (`@Service`, `Http.Route`, `` `http.method` ``, `$route`), an operator (`=`, `!=`, `<`, `<=`, `>`, `>=`, `like`, `ci_contains`, `matches`) and a value, bound like a variable's (never parsed as TQL; a value that reads as a number also compares as one). Each filter is ANDed with every panel's `where`. Filters are in the URL (`filters`), not saved; up to 20. They filter events, so metric panels ignore them, as they do signals.

### Panel types

Each type needs its query's result in a certain shape. When the result doesn't have it (or is cut off at the row limit), the panel shows a table and says why.

| Type | Query shape | Shows |
| --- | --- | --- |
| **Chart** | `group by time(...)`, plus any other keys | One line per other key and number aggregate (the 8 largest) |
| **Table** | Anything | Every row |
| **Single value** | One number: `select avg(Elapsed)` | The first aggregate of the first row, large |
| **Pie** | A category, not `time()`: `select count(*) group by @Service` | Each group's share; optionally a donut, with the total in the middle |
| **Bar** | A category, not `time()` | One bar per group, with its value; horizontal (the default) or vertical |
| **Heatmap** | `time(...)` and exactly one other key | Time across, the other key's values up (numbers ascending, then text), each cell shaded by its value |
| **Gauge** | One number | A half-circle from its minimum to its maximum, with threshold bands |
| **Map** | A country code, or latitude and longitude | A world map shaded by country, or circles sized by value |

Pie and bar panels show the largest groups first (in the query's order with `order by`), 6 for a pie and 10 for bars unless you choose another number (1 to 50). For `count` and `sum` the rest are added up as **Other**; for other aggregates, adding them up would mean nothing, so the panel says how many it left out. A pie shows only positive values.

A **heatmap** of a number over time needs buckets: group by the value with its remainder taken off, as in a latency histogram over time:

```tql
select count(*) where has(Elapsed) group by time(5m), Elapsed - Elapsed % 100
select count(*) group by time(1h), @Level
```

The first puts each event in a 100 ms wide bucket (`0`, `100`, `200`, ...); see [arithmetic](/query/reference#arithmetic) for `%`. `%` keeps the sign of the value, so this rounds toward zero: `150.5` and `-50` both go in bucket `0`, and `-150` in `-100`. For values that can be negative, `Elapsed - (Elapsed % 100 + 100) % 100` rounds down instead (`-150` in `-200`). A heatmap draws at most 20,000 cells (time buckets × values) and shows a table beyond that. Empty cells of a `count` are zero.

A **map** reads the location the [`geoip` enrichment](/ingest/enrichment#ip-geolocation-geoip) stores. By country, it matches ISO 3166-1 alpha-2 codes (`GB`, `us`) or Natural Earth's short English names (`United Kingdom`, `Czechia`; also `United States`), whatever their case; values it can't place are counted as "not on the map". That includes small states the 1:110m outline leaves out, such as Singapore, Hong Kong, Malta, Bahrain, Andorra, Monaco and most small island states. By latitude and longitude, points south of 58° S (Antarctica) or north of 86° N are off the drawn map and counted as not on the map too. By latitude and longitude, the two keys' names must end in `latitude` (or `lat`) and `longitude` (or `lon`, `lng`):

```tql
select count(*) group by client_geo.country_code
select count(*) group by client_geo.latitude, client_geo.longitude
```

The world outline is bundled with TellTail (Natural Earth's 1:110m countries, in the public domain, without Antarctica) and loaded only when a dashboard shows a map, so maps work offline, with no tile server or other outside request.

### Colours and thresholds

In edit mode, each panel's **Options** show the settings its type reads. They are kept when you switch a panel's type, so switching back restores them.

- **Colours** are a palette name (`blue`, `orange`, `teal`, `yellow`, `pink`, `green`, `purple`, `red`, `gray`), which has a light and a dark theme variant, or a custom `#rrggbb`. Charts and pies take up to 8 series colours, in order, in place of the palette's first ones (the rest of the series keep the palette's). Bars, gauges, heatmaps and maps take one colour: heatmaps and maps shade it from light (low) to dark (high).
- **Thresholds** (single value, gauge and bar; up to 10) are steps from lowest to highest, each a value and a colour: a value takes the colour of the highest step at or below it, and below the first step the panel's own colour. A single value shows a bar in its step's colour and names the step (`≥ 1,000 ms`), so the colour is never the only sign; a gauge colours its arc and draws the steps around it; bars take their step's colour.
- **Minimum** and **maximum** (gauge): the scale's ends; the maximum must be above the minimum, or above 0 when no minimum is set. Without a maximum, the gauge uses a round number above the value and the highest threshold.
- **Unit** (single value and gauge): up to 16 visible characters shown after the number (`ms`, `%`).
- **Categories** (pie and bar), **Donut** (pie) and **Bars** horizontal or vertical (bar).

Every shape has a tooltip with its value, and each panel's result has a text summary for screen readers; pies, maps and gauges also show their largest values or the value as text.

Dashboards saved before panel types and options existed keep working unchanged: their panels have no options and use the defaults. Panel options and variables are part of a dashboard's [templates](/features/templates) and of `GET`/`PUT /api/dashboards/{id}` ([API](/reference/api#dashboards)).

## Alerts

An alert rule turns a query into one number, compares it with a threshold on a schedule, and notifies channels when the condition starts and stops holding. A rule of the other kind, [new or regressed error groups](#new-or-regressed-error-groups), notifies them of errors not seen before and of resolved ones that come back.

### Rules

| Field | Meaning |
| --- | --- |
| Query | A filter (its matching events are **counted**; empty counts every event) or a `select` with exactly one number aggregate (not `first` or `last`) and no `having`, `order by` or `limit`; it may `group by` properties to evaluate [each group on its own](#grouped-rules), or a [metric query](/query/reference#metric-queries) (grouped by attributes or built-ins, not `time()`; no signals) |
| Condition | `>`, `>=`, `<` or `<=` a threshold |
| Window | How far back each evaluation looks: 10s to 30d |
| Interval | How often the rule is evaluated: 10s to 1d |
| Suppress for | Least time between firing notifications: reminders while still firing, and a new fire soon after the last notification waits until it passes. 0 (no reminders) to 30d |
| Signals | [Signals](/features/live-tail-signals#signals) that narrow the query, combined as on the Events page: any signal of a group, and every group (up to 50) |
| Channels | Where notifications go (none: the rule only tracks state) |
| Muted | Still evaluated and recorded, nothing sent |

Durations are a whole number and a unit: `30s`, `5m`, `2h`, `1d`.

```tql
@Level >= 'Error' and @Service = 'checkout'
select avg(Elapsed) where @Service = 'checkout'
select count(distinct UserId) where 'login failed'
metric percentile(http.server.request.duration, 95) where @Service = 'checkout'
```

The first counts matching events in the window; the others compare one aggregate with the threshold. A metric rule with no data points in the window has no value (a `count` is 0), and its notifications link to the metrics explorer.

A rule's signals are read each time it is evaluated, so **editing a signal changes every rule that uses it** (for example, widening "Production only" widens the alerts narrowed by it). A signal a rule uses can't be deleted, so a rule never silently starts counting more events; take it off the rule first. Notifications list the rule's signals, and their Events link selects them.

### States and notifications

A rule is **OK** or **Firing**. Each channel of a rule is tracked on its own: **Suppress for** is measured from the last firing notification or reminder that channel got.

- When the condition becomes true the rule fires and notifies each channel, unless that channel's last notification was less than **Suppress for** ago; then it notifies it once that has passed, if still firing.
- While it keeps firing it reminds each channel after each **Suppress for** period (never when it is 0).
- A channel that hasn't got the current firing (it failed, was muted or suppressed, was just added to the rule, or was pointed at a new URL, recipients, repository or project, or a new PagerDuty routing key or Opsgenie API key) gets it on a later evaluation while the rule still fires, is unmuted and the channel is outside **Suppress for**. The other channels aren't sent it again.
- When the condition becomes false the rule resolves; a resolve notification goes to the channels that got the firing, and never while muted.
- A delivery waiting to retry stops if the rule is muted or deleted, or the channel is changed or removed from the rule, before the next attempt.
- A query that fails or times out (`Query:AlertTimeout`, default 10 s) records an error instead.

Each rule keeps a history of its newest 200 entries: fired, reminder, resolved, error, test, capped (a [grouped rule](#grouped-rules) with too many groups) and removed (a group removed), with the value and delivery result. State survives restarts. With several nodes, only one node evaluates rules at a time. A node that stops (or hands over leadership) first lets running evaluations finish the delivery attempts in progress and save what they sent, so the next leader doesn't send it again. Delivery is at least once: a node that is killed may leave a notification to be sent again.

### Grouped rules

A `select` that groups by one or more properties is evaluated per group: "error count per service > 10" is one rule instead of one per service.

```tql
select count(*) where @Level >= 'Error' group by @Service
select percentile(Elapsed, 95) where @Service = 'checkout' group by `http.route`, Region
```

- Each group has its own **OK** or **Firing** state, suppression, reminders and resolve, exactly as an ungrouped rule's above; one group firing never holds back or repeats another's notifications. The rule shows as firing while any group is.
- Notifications name the group: the title becomes `Errors — @Service = checkout`, they list it as **Group**, and the Events link is narrowed to it (leaving out a key whose value was too long to keep whole). Events without a grouped property form a group of their own, shown as `(none)`. Control characters in a value are written out in the group's name (`\n`, `\u0000`).
- Group by properties only: not `time()` or expressions. The order of the `group by` keys, and the case of built-in names (`@service`), don't change which group is which; attribute names are case-sensitive, as everywhere in TQL. If a store returns one group as two rows (it may keep values apart that read the same here, such as JSON `500` and `500.0`), they are combined: counts and sums added, the least of mins and the most of maxes, `count(distinct …)` added for `>` and `>=` (at most the sum, so leaning past the threshold) and the larger for `<` and `<=`, and of other aggregates the value furthest past the threshold.
- A group missing from an evaluation's results had no matching events in the window: it takes the value of no events (0 for `count`, no value for the other aggregates) and is judged as usual, so `count(*) > 10` resolves while `count(*) < 1` fires (a service that stopped logging) and keeps firing until its events come back. A group that is **OK** and not muted is dropped once it is missing (unless no events would fire it), but not while a channel got a notification for it within **Suppress for**: a group that resolves and comes back within that time fires suppressed, as an ungrouped rule does, rather than notifying again each time it flaps. A muted one keeps its mute for a day, or three intervals if longer (counted from when it was last in the results), before it is dropped. One with a resolve still due to a channel (see below) is kept until that resolve is given up (a day, or three intervals if longer, after it became due), then dropped, its history recording the give-up (unless it is dropped earlier to make room, below). A firing group is never dropped for being missing (it resolves only when its condition clears), except a muted one missing that long and known to be still firing: it is removed without a resolve and its history records `removed`. One the cap leaves out (below) isn't known to be firing, so it keeps its mute however long it is missing. One difference from an ungrouped rule: a group dropped while OK forgets when it last notified, so if **Suppress for** is raised later, a group that comes back after being dropped fires afresh where an ungrouped rule might still be within the longer suppression. So for a group that is gone for good but would never resolve (a host scaled away under `count(*) < 1 group by @Host`), mute it and it goes after a day, or **Remove** it at once; leaving it out of the query with `where` doesn't remove it, since it would still be missing with no events. Changing the rule's `group by` keys resolves and drops the old groups; turning a grouped rule into an ungrouped one (or back) resolves what the old form fired.
- At most `Alerts:MaxGroupsPerRule` (100) groups are evaluated, those furthest past the threshold first (the highest values for `>` and `>=`, the lowest for `<` and `<=`; the order among equal values depends on the storage backend, so which of them make the cut may differ between stores). When there are more, the rule shows that it is capped and records it in its history once (and the server logs a warning). Groups left out are judged as having no events only if the last group evaluated isn't past the threshold (nor is a group with no events); otherwise their value is unknown and they keep their state: a firing one stays firing (no resolve is sent) until it is evaluated again or the rule is no longer capped. While a rule is capped, a firing group it no longer returns may so stay firing for long (a trade-off: resolving it could be wrong, as it may be past the cap); raise `Alerts:MaxGroupsPerRule`, narrow the query, or **Remove** the group.
- A rule keeps at most twice `Alerts:MaxGroupsPerRule` groups. To make room for new ones, groups that are OK and missing go, first those that are neither muted, within **Suppress for** of a notification nor waiting to send a resolve, then the longest missing; firing groups are never dropped to make room. A group dropped to make room while a resolve is still due to a channel gives that resolve up, recorded as `resolved` (failed) with `Dropped to make room: the resolve still due is not sent to` and the channels' names (as muted if the group or rule is muted). A new group that still doesn't fit isn't tracked or notified (the rule shows as capped) until others resolve or go.
- When a channel fails for one group, the rest of that evaluation sends it no firings or reminders for the other groups: they count as failed (`Not sent: this channel failed for another group in this evaluation.`) and are tried again on the next evaluation, so a channel that is down, hangs or refuses everything (an expired SMTP password: one sign-in per evaluation, not one per group) can't hold up the evaluation with every group's retries. The next resolve to it is still tried once (no retries); once that fails too, the evaluation's other resolves skip it as well. A resolve a channel didn't get this way stays due and is sent on the next evaluation (with the `firingSince` of the firing it resolves), until it gets through, the group fires again or the group is dropped. If the group fires again while the channel is within **Suppress for**, the channel, still showing the earlier firing, isn't sent this one but gets the resolve when it clears (and reminders as usual); its reminders and that resolve carry the `firingSince` of the earlier firing it shows, while the other channels' carry the new one's. A resolve sent again is recorded in the history only when it is tried on at least one channel (with the channels skipped for it named), not when every channel is skipped. Muting the group or rule gives up the resolves still due (also when the muted group fires again before they get through), recorded as `resolved` (muted) with the channels' names. A channel that stays down doesn't cost retries forever either: a day (or three intervals if longer) after the resolve became due to it (when the group resolved, however long it had been firing), it is given up, recorded once as `resolved` (failed) with `Given up after at least 1d: the resolve still due is not sent to` and the channels' names. Switching between grouped and ungrouped, or changing the `group by` keys, resolves the old groups once and drops them.
- Only a refusal of that one notification counts against the group rather than the channel: HTTP `400`, `413` or `422` (only `413` for paging and issue channels, see [Delivery and network policy](#delivery-and-network-policy)), or a plugin error saying it is too large (`tooLarge`; whether it is retried is up to its `retry`). The channel is still tried for the other groups (the refused resolve isn't sent again), and the rule keeps showing the channel's error even if a later group's notification gets through. Every other failure counts against the channel: any other status (`401`, `403`, `404`, `410`, `5xx`, …), a network error or timeout, every SMTP failure (sign-in, TLS or any reply), and any other plugin error, `retry: false` included (it may be the plugin's configuration, which every notification would hit).
- **Mute** on a group (Editors) silences just that group; muting the rule silences all of them. **Remove** (Editors) forgets a group: its state, mute and deliveries, with no resolve sent (its history records `removed`); it is tracked afresh if the results have it again, and a delivery for it that is waiting to retry stops. The rule's page lists its groups with their state, value and since when; its history (200 entries shared by its groups) labels each entry with its group and can be narrowed to one.
- The [webhook payload](#webhook-payload) carries `group`, whose `id` is stable for the group's values (`rule.id` and `group.id` together identify what fired).

### New or regressed error groups

A rule of the kind **New or regressed error groups** has no query, condition, window, suppression or signals: on its interval it reads the [error groups](/features/error-groups) that became new (on their first occurrence) or regressed (a resolved group occurring again) since its last check, and fires if there are any. Each group fires once, and once more for each regression; ignored groups never fire, also when new, and resolved groups only when they regress. **Service** and **Environment** (optional) narrow it to groups with occurrences from them.

- One notification per check lists the groups (title, `new` or `regressed`, and a link to the group's page), at most 50, with how many were found; its value is that count. Its link opens the one group, or the Errors page (of the rule's service) when there are several.
- There are no reminders and no resolve notification: the rule shows **Firing** after a check that found groups and **OK** after one that found none.
- A check reads up to 2 minutes before it runs, so a group recorded at that moment is read by the next check. Groups are timed by the clock of the node that records them, so with several nodes keep their clocks in agreement (NTP). A check that couldn't deliver to any channel reads the same groups again next time, with any new ones; when some channels got it, the others aren't sent it again. Muted, or without channels, the groups are recorded in the history and passed over.
- A rule made (or turned into this kind) reads from then on: groups that appeared before don't fire.

A query rule on `@ErrorGroup` (`select count(*) where has(@ErrorGroup) group by @ErrorGroup`) counts occurrences per group but doesn't know a group's status: it fires for resolved and ignored groups too, and can't tell a new group from an old one.

**Test** sends a test notification to a rule's channels, or to one channel.

Everyone can see rules, their state and history; Editors and Admins create, edit, mute, delete and test them. Delivery error details (which can echo a channel URL) are shown to Editors and Admins only.

Set `Alerts:PublicUrl` to the address users reach TellTail at, and notifications link to the Events page filtered by the rule's query, signals and window (an error-group rule's, to the Errors page and each group's page).

## Channels

Channels are set up once and shared by rules. A channel in use can't be deleted.

| Kind | Settings | Delivery |
| --- | --- | --- |
| Email | Recipients (comma-separated) | SMTP; the server needs `Alerts:Email:Host` and `Alerts:Email:From` |
| Slack | Incoming webhook URL | A message with blocks |
| Microsoft Teams | Incoming webhook URL | An Adaptive Card |
| Webhook | URL, optional secret | A JSON `POST` |
| PagerDuty | Routing key, severity, optional Events API URL, templates | Events API v2: `trigger` on firing, `resolve` on resolve (see [Paging and issue channels](#paging-and-issue-channels)) |
| Opsgenie | API key, priority, region (US, EU or another API address), templates | Alert API: create on firing, close on resolve |
| GitHub issues | Repository (`owner/repo`), token, optional labels and API URL (GitHub Enterprise Server), templates | One issue per firing |
| Jira issues | Site URL, project key, issue type, email and API token (or a personal access token), optional labels, templates | One issue per firing (REST API v2: Jira Cloud and Data Center) |
| Plugin | A [plugin](/features/plugins) instance with the `notifier` capability (Admins set instances up) | A `notify` request to the plugin, carrying the [webhook payload](#webhook-payload); retried like a webhook |

Viewers see channel names and kinds only; URLs, secrets, recipients and the other settings are visible to Editors and Admins. The token of the paging and issue kinds is write-only: no one sees it once saved (the API says only whether one is set), and leaving it empty when editing keeps it, as long as the channel's kind and the address it sends to (its URL, Opsgenie region or Jira site; an empty URL and the service's own address are the same) stay the same: changing where the token goes asks for it again, so a saved token can't be sent to another server. An API URL of these kinds must be `https://`, or `http://` only to `localhost` or a loopback (`127.0.0.0/8`, `::1`), private (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`) or unique local (`fc00::/7`) IP address, since the token goes with every request, and can't hold a user name or password (the channel signs in with its token). Instead of delivery errors they see "Delivery failed." when every channel failed and "Delivery failed for some channels." when only some did.

A channel [imported from a template](/features/templates#secrets) arrives without its secrets. One that can't deliver without them (a Slack or Teams URL, a webhook URL that held credentials, a token) is marked **Needs URL** or **Needs token** in the list, and its notifications fail with `Not sent: the channel has no … yet.` until an Editor edits it and enters the secret.

Teams cards are markdown: formatting characters in rule titles and queries (`*`, `_`, `[`, and so on) are escaped so they show as typed.

### Webhook payload

```json
{
  "status": "firing",
  "reminder": false,
  "text": "[FIRING] Checkout errors: count(*) = 12 (count(*) > 10 in 5m)",
  "rule": {
    "id": 7,
    "title": "Checkout errors",
    "kind": "query",
    "query": "@Level >= 'Error'",
    "condition": "count(*) > 10 in 5m",
    "signals": [{ "id": 3, "title": "Checkout", "group": "Service", "filter": "@Service = 'checkout'" }],
    "service": null,
    "environment": null
  },
  "group": { "id": "9f0c2b6e4d1a7c35e8b2f4a6d0c9e1b3", "name": "@Service = checkout", "values": { "@Service": "checkout" }, "shortened": [] },
  "value": 12,
  "operator": ">",
  "threshold": 10,
  "window": "5m",
  "firingSince": "2026-12-03T12:00:00+00:00",
  "at": "2026-12-03T12:00:00+00:00",
  "url": "https://logs.example.com/events?filter=...",
  "errorGroups": null,
  "errorGroupsFound": null
}
```

`status` is `firing`, `resolved` or `test`; `rule.signals` lists the signals narrowing the query (empty for none); `group` is the group of a [grouped rule](#grouped-rules) (`id`: stable for its values; `name`; `values`: each group key and its value, null when missing; `shortened`: the keys whose value in `values` was cut short, as very long values are, so it stands for a longer one), null otherwise; `url` is null without `Alerts:PublicUrl`. `rule.kind` is `query` or `errorGroups`; for an [error-group rule](#new-or-regressed-error-groups), `rule.service` and `rule.environment` are its filters (null for none), `errorGroups` lists the groups found (`fingerprint`, `title`, `status`: `new` or `regressed`, `url`: the group's page, null without `Alerts:PublicUrl`), at most 50, and `errorGroupsFound` counts them all; both are null for a query rule (an empty list for a test). Headers: `X-TellTail-Event` (the status) and `X-TellTail-Delivery` (a unique id per delivery). With a secret, `X-TellTail-Timestamp` (Unix seconds) and `X-TellTail-Signature: sha256=<hex>`, the lowercase hex HMAC-SHA256 of `{timestamp}.{body}` keyed with the secret. Verify it and reject old timestamps:

```python
import hmac, hashlib, time

def verify(secret: str, headers, body: bytes) -> bool:
    ts = headers["X-TellTail-Timestamp"]
    expected = "sha256=" + hmac.new(secret.encode(), f"{ts}.".encode() + body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(expected, headers["X-TellTail-Signature"]) and abs(time.time() - int(ts)) < 300
```

### Paging and issue channels

**Paging** channels (PagerDuty, Opsgenie) keep one alert open per rule, or per group of a [grouped rule](#grouped-rules), under a dedup key: `telltail-rule-{rule id}`, or `telltail-rule-{rule id}-group-{group id}` for a group (the group `id` of the [webhook payload](#webhook-payload)). Both ids are stored, so the key is the same after a restart and on every node of a cluster. Two TellTail servers sending to the same integration should use different integrations, as their rule ids can be the same.

| | PagerDuty | Opsgenie |
| --- | --- | --- |
| Firing | `POST https://events.pagerduty.com/v2/enqueue` with `event_action: trigger`, `dedup_key`, and `payload` (`summary`: the title, `source: TellTail`, `severity`, `timestamp`, `class`: the rule, `group`, `custom_details`: the body and the rule, group, value, condition, query, firing start and signals), `links` to the events | `POST {api}/v2/alerts` with `Authorization: GenieKey <key>`: `alias` (the key), `message` (the title, up to 130 characters), `description` (the body), `priority`, `source: TellTail`, `entity` (the rule and group), `details` |
| Reminder | The same `trigger` again: PagerDuty adds it to the open alert (and opens it again if someone resolved it while the rule still fires) | The same create: Opsgenie counts it on the open alert |
| Resolve | `event_action: resolve` with the same `dedup_key` | `POST {api}/v2/alerts/{alias}/close?identifierType=alias` |
| Severity | `error` (default), `critical`, `warning` or `info` | `P3` (default), `P1`, `P2`, `P4` or `P5` |
| Address | The Events API URL can be changed for another region or a compatible receiver | US (`https://api.opsgenie.com`, default), EU (`https://api.eu.opsgenie.com`) or another API address |

**Issue** channels (GitHub, Jira) open an issue when a rule, or a group, starts firing: reminders don't open another, and resolves aren't sent (close the issue yourself). The rule's state moves on as for any channel, but an issue channel's reminder or resolve counts neither as sent nor as failed: the history records what the rule's other channels did (a reminder the webhook failed is failed), or, when its channels are all issue channels, no delivery and `Nothing to send: issue channels open an issue only when the rule starts firing.`, and the rule's last notified time doesn't move. A rule or group that resolves and fires again opens a new issue (held back while within the rule's **Suppress for** of the last notification, as for any channel). GitHub: `POST {api}/repos/{owner}/{repo}/issues` with `Authorization: Bearer <token>` (a fine-grained token with Issues read and write on the repository, or a classic token with `repo`), the title, body and labels; the API is `https://api.github.com`, or `https://HOST/api/v3` for GitHub Enterprise Server. Jira: `POST {site}/rest/api/2/issue` (Jira Cloud and Data Center) with the project key, issue type (default `Task`), summary (the title, one line), description (the body, wiki markup) and labels (no spaces), signing in with the account email and an API token (Jira Cloud) or, without an email, with a personal access token as a bearer token (Data Center).

**Test** sends what a firing would, marked as a test: paging channels open an alert with a key of its own (`telltail-test-…`) and resolve or close it straight away, so whoever is on call is notified; issue channels open a real issue titled "[Test] Test from TellTail".

#### Templates

::: v-pre

Paging and issue channels take a title and a body template; leave them empty for the defaults. Placeholders are `{{name}}` (spaces inside the braces are allowed); nothing else is interpreted, and values are inserted as text, never read as placeholders themselves. Saving a template with an unknown placeholder is refused. A line whose placeholders all come out empty is left out, so `Group: {{group.name}}` disappears for an ungrouped rule.

| Placeholder | Value |
| --- | --- |
| `{{title}}` | The rule's title, with the group for a grouped rule (`Errors — @Service = checkout`) |
| `{{summary}}` | One line: `[FIRING] Errors: count(*) = 4 (count(*) > 3 in 1m)` |
| `{{status}}` | `Firing`, `Still firing`, `Resolved` or `Test` |
| `{{rule.id}}`, `{{rule.name}}`, `{{rule.query}}` | The rule's id, title and query |
| `{{group.id}}`, `{{group.name}}` | The group's id and name; empty for an ungrouped rule |
| `{{value}}` | The evaluated value (`no value` if none); empty for a test |
| `{{threshold}}`, `{{condition}}`, `{{window}}` | `3`, `count(*) > 3 in 1m`, `1m` |
| `{{firingSince}}`, `{{at}}` | When the firing started (empty for a test) and when the rule was evaluated, as `2026-12-03 12:00:00 UTC` |
| `{{link}}` | The Events page for the rule's events; empty without `Alerts:PublicUrl` |
| `{{signals}}` | The signals narrowing the query, in words; empty for none |
| `{{errorGroups}}` | An [error-group rule](#new-or-regressed-error-groups)'s groups, on the lines after it: `- title (new): link` each (the fingerprint instead of the link without `Alerts:PublicUrl`), then how many more were found; empty for other rules. Titles are escaped as other values are; links are inserted as they are |

The default title is `{{summary}}` for paging channels and `[{{status}}] {{title}}` for issue channels; the default body is:

```text
{{status}}: {{title}}
Value: {{value}}
Condition: {{condition}}
Group: {{group.name}}
Firing since: {{firingSince}}
Signals: {{signals}}
Query: {{rule.query}}
Error groups: {{errorGroups}}
Events: {{link}}
```

Titles and bodies are cut to what each service takes (an Opsgenie message to 130 characters, a GitHub title to 256, a Jira summary to 255). Values in issue bodies show as typed, whatever the logs put in them. In GitHub issue bodies (Markdown) `{{rule.query}}` is a code span (on one line), so it mentions no one and copies out as written; other values have a backslash before Markdown's markup characters (``  ` * _ [ ] ( ) ! < > # | ~ & $ + - = . ``), so they make no links, images, HTML or formatting, and a zero-width space after each `@`, so `@Service` mentions no one. In Jira descriptions (wiki markup) values have a backslash before `[ ] { } ! | * _ - + ^ ~ ? #`, so they make no links, mentions, macros, images, tables or formatting. `{{link}}` is inserted as it is. Opsgenie `details` are cut to 8000 characters in all.

:::

### Delivery and network policy

HTTP channels (webhook, Slack, Teams, PagerDuty, Opsgenie, GitHub, Jira) retry network errors, timeouts, `5xx`, `408` and `429` (`Alerts:Webhook:MaxAttempts`, default 3, with doubling delays), don't follow redirects and don't use a proxy. For webhook, Slack and Teams channels a `400`, `413` or `422` refuses just that notification and isn't retried. For paging and issue channels only a `413` does: their `400` and `422` nearly always mean the channel is set up wrong (a bad routing key or API key, a Jira project, issue type or label field that doesn't take the issue, an invalid label), which every group would hit, so they count against the channel (see [grouped rules](#grouped-rules)). Issue channels don't retry what may have opened the issue already (a timeout, a `5xx`, or a connection lost after the request went out), only what certainly didn't (failing to connect, connecting or the TLS handshake taking too long, `408`, `429`); the next evaluation tries a firing that failed again, so if GitHub or Jira opened the issue but answered with an error or too late, a second issue can be opened. Because the server makes these requests, the destination address is checked when connecting: loopback is blocked unless `Alerts:Webhook:AllowLoopback=true`; private networks are allowed unless `Alerts:Webhook:AllowPrivateNetworks=false`; link-local (cloud metadata), and other reserved ranges are always blocked unless listed in `Alerts:Webhook:AllowedNetworks`. `Alerts:Webhook:DeniedNetworks` blocks more. Email retries connection errors, timeouts and `4xx` replies the same way. Plugin channels retry the same way unless the plugin says retrying won't help; the plugin makes its own requests, so this network policy doesn't apply to them. Signing in to SMTP with `Alerts:Email:Security=None` sends the password unencrypted; the server logs a warning at startup. See [Configuration](/reference/configuration#alerts).
