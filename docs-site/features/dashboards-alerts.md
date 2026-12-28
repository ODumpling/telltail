# Dashboards and alerts

## Dashboards

A dashboard is a grid of panels, each running one [aggregate query](/query/reference#aggregate-queries), [piped query](/query/reference#piped-queries) or [metric query](/query/reference#metric-queries) over the dashboard's time range.

- **Panels** show their result as one of the [panel types](#panel-types): a chart, table, single value, pie, bar, heatmap, gauge or map. Each has a title, a width of 1 to 12 grid columns and a height of 1 to 4 rows; in edit mode, move panels earlier or later and change their size. Every panel runs its own query and shows its own error.
- **Default time range**: `5m`, `15m`, `1h`, `4h`, `24h`, `7d`, `30d` or all time. The range picker overrides it for the current view (in the URL).
- **Auto-refresh**: off, `10s`, `30s`, `1m`, `5m`, `15m`, `30m` or `1h`.
- Up to 50 panels per dashboard; panel queries up to 4000 characters.
- **Download** on a panel saves its result as CSV or JSON ([formats](/query/#export)).
- **Variables** and **filters** above the panels make one dashboard serve every service or environment: see [variables](#variables) and [ad-hoc filters](#ad-hoc-filters).
- **Schedule report** emails the dashboard as a PDF or PNG on a schedule: see [Scheduled reports](/features/reports).
- **Signals** narrows every panel by the [signals](/features/live-tail-signals#signals) you pick (any signal of a group, and every group), for the current view only: they are in the URL (`?signals=1,4`), not saved with the dashboard. A link that selects more than 50 uses the first 50 and says so. Signals filter events, so metric panels ignore them.
- Click a panel's title, or its result outside a group, to open its query in Events over the same time range and with the same signals (with the variables' values and the ad-hoc filters written into the query; a panel that uses them links once its query has run, and not when that query, with the values written in, can't be opened: longer than a query can be, or with an `if` that an All variable left with a condition that is always true). A metric panel opens in the [metrics explorer](/features/metrics) instead. Click a group (a point, bar, slice, cell, place or row) to see its events instead: see [drilldowns](#drilldowns). From the keyboard, Tab reaches each panel's title and then its result, and Enter on either opens it. The result is described to screen readers by a short summary (its largest values, or its value) and a reminder that Enter opens it; how much of that is read out depends on the screen reader.
- If someone else saves a dashboard while you edit it, your save is refused rather than overwriting theirs: cancel to see their version, then edit again.

Everyone can view dashboards; Editors and Admins create, edit and delete them.

```tql
select count(*) group by time(5m), @Level
select percentile(Elapsed, 95) where @Service = 'checkout' group by time(1m)
select count(*) where @Level >= 'Error' group by @Service
metric rate(http.server.request.duration) group by time(1m), @Service
```

### Drilldowns

Click a group in a panel to see the events it counts: Events opens filtered by the panel's `where` (with the variables' values and the ad-hoc filters written in, and the same signals) and the group's keys, over the group's time bucket or, without one, the time range the panel's result covered. A relative range (the last hour) is fixed to the times it covered when the panel ran, a range without an end (all time, or only a start) ends at that instant (the panel counts up to it too, so events stamped later, from a clock running ahead, are neither counted nor opened; give the range an end to take them in), and `now()` in the `where` and in group keys is written as that instant, so a click shows the events the panel counted, not the last hour's as of the click; the panel's title still opens its query over the live range. Signals open with the link as they are, unless one uses `now()`: then the signals are written into its filter as they ran, and the link opens without them. A computed field defined with `now()` can't be fixed that way (`$name` would read it again): as a group key it is left out (the tooltip says the filter isn't narrowed by it, as it uses `now()`), and a panel whose `where` uses one has no drilldowns. Events says when signals were written into its filter, since the signal list shows none selected. A range that starts after that instant, without an end, is empty (it ends at its start). A link holds the same events as its group only while the definitions it opens with and the data are unchanged: a signal opened by its id, and a computed field written as `$name`, are read as they are defined when the link opens, and events deleted by retention, or arriving late with timestamps in the range, change what it lists.

| Panel | Click | Opens |
| --- | --- | --- |
| Chart | A point | Its time bucket (cut to the time range at either end), and its line's group when the click is within 24px (across and up) of a shown line's point in that bucket, even with one line, and the line has a row there (else, or when that line's filter would be too long, every line's events in that bucket: a count drawn as 0 where its line has no row has no events to open) |
| Table | A row, or the link at its start | The row's group (and bucket) |
| Bar, pie | A bar, slice or legend entry | Its group; "Other" is many groups, so a click on it does nothing |
| Heatmap | A cell | Its time bucket and row |
| Map | A country or point, or its name among the largest listed under the map | Its group (a place matched by several rows, such as `us` and `US`, is many groups: a click on it, on the map or in the list, does nothing) |
| Single value, gauge | The value | The row it shows (the first): its groups and time bucket, else the panel's `where` over the time range |

For `select count(*) where @Level = 'Error' group by time(5m), @Service`, a click on the `checkout` line at 10:05 opens `@Level = 'Error' and @Service = 'checkout'` from 10:05 to 10:10. Each key is compared with its value as TQL writes it: text quoted (`'O''Brien'`), numbers, `true`/`false`, and `= null` for the group without a value (missing or null), so the filter matches exactly the group's events. 200 and `'200'` are different groups, and different filters. A link opens the group's events, its members, whatever the panel computed over them: `select count(Elapsed) group by @Service` counts the events with a value for `Elapsed`, but a group's link lists all of its events, those without one too (the link's tooltip says so for a `count(P)`). `count(distinct P)`, `sum`, `avg`, `min`, `max`, `percentile`, `first` and `last` skip the events without a value the same way. For an ordinary attribute such as `Elapsed`, adding `has(Elapsed)` to the panel's `where` opens only the events counted. That holds for an attribute, not for every property: for a computed field whose number can overflow, `has($field)` can be true for an event whose value `count($field)` skips (an overflow counts as no value). A number expression's group without a value also holds the events where it overflows to infinity (a result can't hold infinity), so its filter takes those in too: `((N * 10) = null or (N * 10) > 1.7976931348623157E+308 or (N * 10) < -1.7976931348623157E+308)`.

Integers of 2^53 or more in size are compared by their digits where the browser keeps them (`JSON.rawJSON`). Where it can't, the value is rounded and compared as a number, so the filter may take in neighbouring integers' groups (9007199254740992 and 9007199254740993 open the same events); so may an integer at either end of the range the stores compare exactly (-2^63 to 2^64 - 1, about -9.2e18 and 1.8e19), which equals the numbers past that end that round to it. The tooltip of the link, point, slice or cell says when a key may include adjacent values.

Group keys that are expressions open the same way, the expression on the left (`Elapsed - Elapsed % 100 = 300`, `if @Level = 'Error' then 'bad' else 'ok' = 'bad'`, `lower(@Service) = 'api'`). A key that can't be written as a comparison, or a value no TQL literal holds (an object or array), is left out, so the filter is wider than the group; the link's tooltip says which keys it doesn't narrow by. A panel whose `where` can't be written out (an `if` that an All variable left with a condition that is always true) has no drilldowns: a click opens its query, as on any other part of the panel. Nor has a [piped query](/query/reference#piped-queries)'s panel.

A metric panel's line opens the [metrics explorer](/features/metrics) with the query narrowed to that line's keys, over the time range the panel covered (a single bucket would be one point). On the Events page, an aggregate query's points and rows open their events the same way, and a click on a bar of the [histogram](/query/#time-range) narrows the range to its bucket (and, on one level's part of the bar, the filter to that level). The bar opens with the list's filter and signals as they are, unless one of them uses `now()`: then, as a panel's links do, with the filter as the bars ran (`now()` written as the instant they ran, and such signals written into it), so it lists the events the bar counted. When the server can't write the filter out as it ran (it uses a computed field defined with `now()`, or is too long once printed), the bars open with the list's filter as it is if it has no signals, computed fields or `now()`, and otherwise have no clicks (dragging still zooms). A bar whose level would make the filter longer than the server takes opens its bucket without the level.

Table rows, bars, legend entries and a map's largest places are links: Tab reaches them and Enter opens them (Ctrl, ⌘ or Shift opens a new tab, as with any link), and the panel's description says its groups (or, on a map, its largest places) link to their events, where at least one does. Chart points and heatmap cells are for the mouse (on the Events page, a chart's Table view lists its rows as links); from the keyboard, Enter on a single value or gauge opens its events, and on any other panel opens its query.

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
- **All** is no filter: every comparison on the variable is left out of the query, as if it weren't written, under `not` too: `@Service in {{service}} and @Level = 'Error'` with All is `@Level = 'Error'`, and `@Service != {{service}}` and `not (@Service = {{service}})` are no filter. An `if` whose condition is left with nothing is always its `then` value: `sum(if @Service = {{service}} then 1 else 0)` counts every event. A comparison that no value could make valid (`@Timestamp like {{v}}`) is refused when the dashboard is saved, as it would be with any value, and so is a panel that fails with the values the dashboard starts with: the defaults, and a list's first option where it has neither a default nor All (`@Timestamp = {{env}}` with `prod` listed first). Other values (another option, typed text, a query variable's values) aren't known until they are chosen: a panel they don't suit shows the error in place of its chart ([what saving checks](/query/reference#dashboard-variables)).
- `{{name}}` goes after `=`, `!=`, `<`, `<=`, `>`, `>=`, `in`, `not in`, `like`, `ci_contains`, `matches` or `search`. Panel queries can only name the dashboard's own variables (saving one that names another is refused); searches, live tail, signals and alert rules can't use variables at all.

The chosen values are in the URL (`vars`), not saved with the dashboard, so a link shows the same view; values a link doesn't give take the defaults, and a value that is no longer a list's option is dropped. Up to 20 variables per dashboard. Dashboards saved before variables existed have none and work as before.

### Ad-hoc filters

**Add filter** above the panels narrows every event panel by `property operator value`, without editing a query: the property as TQL writes it (`@Service`, `Http.Route`, `` `http.method` ``, `$route`), an operator (`=`, `!=`, `<`, `<=`, `>`, `>=`, `like`, `ci_contains`, `matches`, `search`) and a value, bound like a variable's (never parsed as TQL; a value that reads as a number also compares as one). Each filter is ANDed with every panel's `where`. Filters are in the URL (`filters`), not saved; up to 20. They filter events, so metric panels ignore them, as they do signals; a dashboard with only metric panels has no filter bar.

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

An alert rule turns a query into one number, compares it with a threshold (or [what is usual](#anomaly-rules)) on a schedule, and notifies channels when the condition starts and stops holding. A rule of the other kind, [new or regressed error groups](#new-or-regressed-error-groups), notifies them of errors not seen before and of resolved ones that come back.

A rule reads events as the user who last saved it. One saved by a user an [access policy](/operations/access-policies#alert-rules) restricts counts only what they can read, as their policies are when it runs, and other restricted users see it only if they are under no policy that its user isn't. Saving someone else's rule makes it read as you, which the editor tells you first. It goes on when its user is disabled, or deleted when no policy applied to them; the rules of a deleted user under a policy stop until someone saves them again.

### Rules

| Field | Meaning |
| --- | --- |
| Query | A filter (its matching events are **counted**; empty counts every event) or a `select` with exactly one number aggregate (not `first` or `last`) and no `having`, `order by` or `limit`; it may `group by` properties to evaluate [each group on its own](#grouped-rules), or a [metric query](/query/reference#metric-queries) (grouped by attributes or built-ins, not `time()`; no signals) |
| Condition | `>`, `>=`, `<` or `<=` a threshold, or [deviates from baseline](#anomaly-rules) (learned from the query's history) |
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


### Anomaly rules

A threshold says what is too much; an anomaly rule learns what is usual and fires when the value leaves it. "Checkout errors are 4× their usual level for a Tuesday 14:00" fires where `count(*) > 50` never would on a quiet day, and doesn't fire on the busy Monday morning a threshold low enough for Sunday night would.

Choose **Deviates from baseline** as the condition. Any rule query works: a filter (counted), a `select` with one aggregate, grouped or not, or a metric query.

| Setting | Meaning |
| --- | --- |
| Sensitivity (N) | Fire when the value is more than N spreads from what is expected: 0.5 to 50, default 3. Higher fires less |
| Direction | `above`, `below` or `both` (default): only spikes, only drops, or either |
| Least history | How much history a series needs before it can fire: 1d to a day less than the lookback (27d by default), default 14d, so every hour of the week is learned from two weeks first. With less, an hour learns from the same hour of other days, which can't tell a weekly pattern from an anomaly (see below) |
| Least deviation | Optional: the value must also be at least this far from the expected one (`0`: no minimum). Keeps small series quiet: 3 errors where 0 are usual may be many spreads away but not worth a page |
| Window | 1m to 1h: each evaluation's value is the window ending then, compared with what the baseline expects of that hour |

Operator and threshold are kept if given but unused.

**How the baseline is learned.** The rule's query is read in window-wide buckets over the last `Alerts:Anomaly:Lookback` (28 days; at most `Query:MaxRange`, and anomaly rules are refused when that allows less than 2 days). Each bucket belongs to the hour of the week (UTC) it falls in, so Monday 09:00 is learned from Mondays at 09:00:

- **Expected** is the median of that hour's weeks (each week's median of its values), and the **spread** the median of the weeks' spreads around it, each their median absolute deviation (× 1.4826, so it matches a standard deviation for normal noise). Medians barely move for a few outliers, and an incident that filled an hour of one week is one week of several (not, for a 1m window over two weeks, half the hour's values), so a past incident doesn't teach the baseline to expect the next one. An hour learned from 2 or 3 weeks also counts its daily profile (the same hour on other weekdays, or weekend days) as one more week.
- An hour of the week needs values from at least 2 weeks. With less, it uses the same hour of other days instead: of other weekdays for a weekday hour, of the weekend (Saturday and Sunday, UTC) for a weekend one, from at least 2 days (daily seasonality only); with less than that nothing is expected and the rule can't fire then. As such a daily profile can't tell a weekly pattern (Mondays busier than Fridays, or hours that are another day where the series' users are) from noise, its spread is widened by how far that hour's days of the week differ from each other beyond what noise explains. With less than a week of history some days of the week haven't been seen at all: a least history under 7d may fire on a first weekend, or on the weekday hours that are a weekend in your users' time zone.
- An hour with few values (under 120: a 1h window has one a week, or a day) can't tell its spread well on its own, and would fire on ordinary noise. Its spread is pooled with the deviations (each from its own hour of the week's median) of the same hour on other days first, then of the nearest hours of the day, until there are 120 values, from hours whose level (expected value) is within 2× of its own: busy hours' wider noise doesn't widen quiet hours, nor the other way round. An hour of the day whose noise is more than twice as wide (or narrow) as its own hour of the day's is left out too, so a series whose noise changes with the time of day at a steady level (noisy in the daytime, calm at night) keeps each time's own (each hour's noise taken as the median of it and its two neighbouring hours', so one hour that is calm by chance doesn't count). Only if hours at a similar level have under 60 values are others pooled too, rescaled to its level (a value's deviation in proportion to its level, a count's to its square root). Deviations more than 5× the pooled spread (a past incident's) are left out of it. The hour's own spread is used instead only when it is more than twice the pooled one and comes from at least 5 values (fewer can't tell a noisier hour from one outlier).
- The spread has a floor, so a perfectly steady series doesn't fire on the smallest change: 5% of the expected value, 5% of the series' typical size, and for counts the square root of the expected count (at least 1; or of the level of the hours it pools with, if higher, as a median of few counts is often low). The typical size is the median over all hours, so for a strongly daily series (busy days, near-empty nights) it widens the quiet hours' band: 5% of the daytime level may be many times their own spread. A busy count (over 400 a window) is held by the 5% floor rather than its own noise: 1000 requests an hour vary by about √1000 ≈ 32, under the floor of 50, so (an hour learned from 4 weeks, × √(1 + π/8) ≈ 1.18) it fires only past about 1000 ± 177 at N = 3, not ± 95 as its noise alone would allow. Lower N to catch smaller changes.
- As the expected value is a median of few values itself, the spread (at least its floor) is widened by how far that typically is off: × √(1 + π / 2n) for n values, × √1.5 for 2. Always 4 errors an hour, learned from two weeks: a spread of 2 × √1.5 ≈ 2.45, so at N = 3 more than 11 fire. On normal noise about 0.3–0.5% of windows fall outside N = 3, whatever the window and history; at N = 4, under 0.05%. For a 1m window that is still about 5 windows a day per series: use N = 4 for 1m windows, or a 10m window. Rare counts are lumpier than normal noise: about 1 event an hour, in 1h windows, puts 0.7–1% of hours outside N = 3 (2 or more where 0 or 1 is usual is many spreads away); set a least deviation for those.
- A past incident (an hour or a few far off in one week) barely moves those hours: their expected value and spread are medians over weeks, their deviations are left out of the pooled spread, and a few values never set the spread on their own. An incident of a day or more is left out of what is learned altogether: whole days (24 hours back from the end of the history, then the 24 before, …) whose level (the median of their values' differences from their hour of the day's usual) is more than 5× as far from the typical day's as one day's level usually is from the next's (and at least a value's typical deviation), when they are a week or more in a row, or as far from the same day of the other weeks too (a day off from the usual only on its own weekday is a weekly pattern, and kept). Nothing is left out when that would be over 45% of the days (a series whose days differ that much). After a 10-day incident at 1.5×, +5σ is caught on 71–100% of windows a day (it was 0–17% for over two weeks). Incidents are forgotten once they leave the lookback.
- For counts, an outage isn't learned as normal: a stretch of at least an hour (and 3 windows) at no more than 1% of the hour's usual count (where that is 5 or more; usual from its values that aren't an outage's) is left out, so a series that stops keeps firing (direction `below` or `both`) and coming back doesn't fire (5-, 8-, 16-, 20- and 25-day outages over a 28-day lookback: every window fired throughout, none after). That holds until the outage is nine tenths of an hour's days in the lookback: past that its hours learn it as normal, the series resolves, and traffic coming back fires (a change too). A count that stops for good (10 a minute, over a 28-day lookback) fires on every 10m and 1h window for 25 days (at 1h, most of day 25), on about half of day 26 and on none from day 27; at 1m, where a window's usual range takes in 0 now and then, on 54–96% of windows a day until then, resolving and firing again in between. Each hour of the day (on weekdays, or on the weekend) is judged by its own usual count, so a count that is busy by day and quiet otherwise is found stopped too (20 a minute in business hours at UTC+10, 1 otherwise: at 1h it fires on nearly every window for 25 days and on none from day 27). Its quiet hours fire only where their range doesn't take in 0 (from about 10 a window), so at 10m it resolves most nights and fires again in the busy hours; at 1m, where its quiet hours (1 a window) are never an outage, it fires only in its busy hours, and stops after about two weeks, once the quiet hours' zeros make the days before the stop look like a past incident (below). No resolve after a stop is a recovery, and each says so (see Notifications): while the count is still stopped, and once the outage is learned as normal, as long as the value it resolves on is still at or near 0 (a count that starts again and resolves on its own traffic before the next refresh is a recovery). A stop starts at the count's first window at or near 0 in an hour that usually has traffic (5 or more a window), and needs an hour (and 3 windows) of those: a count with traffic on weekdays from 9:00 to 17:00 only that stops on a Tuesday at 9:00 has been at or near 0 since then, not since Monday at 17:00, and one window at 0 by chance next to an idle night or evening isn't a stop. Add a threshold rule (count below 1) if it must keep firing. Hours an outage left with too few days of history take the same hour on the other days (weekdays or weekend), or all of the hours, as after a level shift, so every window keeps a band. A drop to a few percent (5% of the usual) isn't an outage: it is a level shift, fires for 2–3 days and is then learned as normal (below), so for "traffic dropped" a `below` rule stops firing after that; add a threshold rule if a lasting drop must keep firing.
- A lasting change of level is learned as the new normal after 2–3 days: when over a third of the windows of the last 21, 14 or 7 days (the longest such span first) are outside, on the same side, the bands learned from the history before that span, and still are in the last day (at least half as often), the baseline learns only from where the change started (where the windows outside start to outweigh those inside), once that is at least a third of the span ago (2⅓ days for the last 7). A count's windows that expect 0 and have 0 aren't counted: an hour without traffic is 0 at any level, so a count with traffic only on weekdays from 9:00 to 17:00 learns a step (2× to 10×, and 1.5× at 10m and 1h) like any other, where it was once never learned: one from a Monday fires in its busy hours to Wednesday afternoon and is learned from then. As the change must be that old in calendar time too, an incident over two of such a count's days (×3, ×0.3 or ×0.05 from a Monday at 9:00 to Tuesday at 17:00) isn't learned, and Wednesday, back to normal, doesn't fire; one over three of its days is learned on the third, as a three-day incident on a count with traffic in all hours is, and the next day back fires. A count that starts again after its outage was learned as normal is a change too, learned like any other step (at 10m, 0.5 a minute after 10 a minute that stopped 27 days before fires on most windows for 2 days). Each refresh looks again over those spans, so it stays learned until the new level fills the lookback, and an hour the new level hasn't reached yet (a weekend after a change on a Tuesday) uses the same hour on the other days, else all of the new level's hours, so every hour has a band. Until it is learned the series keeps firing; afterwards it fires on departures from the new level, with daily seasonality only (see above) until there are 2 weeks of it. A step 1.5× or 10× up, or a value dropping to 0, fires on most windows for 2 days and some of the third (up to a fifth of a 1h window's), then on under 5% of windows on any later day, and +5σ from the new level is caught on 83–99% of 1m and 10m windows a day and 46–100% (most days 60–90%) of 1h ones. Going back to the old level once the new one is learned fires (it is a change too) until that is learned in turn, and a resolve because the level it fired on was learned says so (see Notifications).
- A second step after a learned one (1.5× up, then 1.5× again 5 days later) fires as the first did and is learned from its own start once it has held 2 days, rather than both levels as one (whose spread took both: +5σ was caught on 0–25% of windows for about a week): the values since the first step, each measured from what the bands before it expected, are split where two levels fit them best (each hour of the day, on weekdays or on the weekend, at its own level), and the later one is taken when most of those hours moved the same way and their typical move is more than twice the earlier part's spread, and that again for any later step. A series that is always positive is measured as a ratio (a step × k moves busy and quiet hours alike), and also in spreads, by at least one. So a single step in a weekly pattern isn't taken for two: business hours in UTC+10 doubling on a Wednesday (random arrivals) once fired on up to 92% of windows on day 4, when the new level's quiet weekend looked like a second level, and on a third to four fifths of windows again on days 11–12; now on 4% on day 4 and none from day 5 (a 3× step with noise that doesn't grow with it, likewise). From 3 days after the second step +5σ is caught on 96–98% of 1m windows a day, 88–98% of 10m and 42–100% of 1h ones. What follows a change isn't learned as a level at all when it trends (its rank correlation with time is 0.7 or more) or is still at the old level on over a third of the windows of the hours it moved (an incident that comes and goes; within 1.5 spreads of the old expected value). So a steady trend (+10% a day) fires while it is new and is then learned in steps of a few days as each stretch settles, the band following it with a lag (+5σ caught on 44–99% of 10m windows a day, mostly 40–90% of 1h ones; it was 0–28% once the trend had been learned as one wide level), and an incident on 40% of windows at random keeps firing on them (+5σ is still caught on the others: 81–99% of 10m windows a day for its first two weeks, 42–70% in the third; of 1h windows, where each hour of the week has one value a week, mostly 60–100% for two weeks, though as few as 29% on a day, and 29–79% in the third). After about three weeks of such an incident, though, the weeks' medians and spreads take it in and its band widens (1–30% of 10m windows caught, 4–54% of 1h ones), and one on over about 60% of the windows is learned as a level.
- The rule fires when the value is above expected + N × spread (direction `above` or `both`) or below expected − N × spread (`below` or `both`), and differs from expected by at least the least deviation. Otherwise it is **OK**. Firing, reminders, suppression, resolves and channels then work as for any rule.
- A count with no events in a bucket is 0, from the series' first events on (for an ungrouped count: the first event in the store within the lookback). For other aggregates an empty bucket has no value, is left out of the baseline and never fires.

**Learning.** Until a series has the least history (counted from its first events, or bucket for a group), its baseline is **Learning** and it doesn't fire; the rule page says when it will be ready. A series whose older history was left out (see `Alerts:Anomaly:MaxRows` below) is learned only from what was read, and the rule page and chart say how many days that was: if at least two weeks were read (every hour of the week learned from two) it counts as reaching back the whole lookback, else only as far as was read, so with a least history longer than that it stays learning (raise `Alerts:Anomaly:MaxRows`, widen the window or lower the least history). A new group learns at the next refresh and then needs the least history too. A rule saved by a user an [access policy](/operations/access-policies#archived-data) restricts reads no data [archived](/operations/tiered-storage#callers-under-access-policies) in object storage (unless `Storage:Archive:RestrictedReads` is on), so its baseline learns only from what stays local: while archiving is on, over `Storage:Archive:After` (when that is shorter than the lookback), with a least history of at most that less a day, whatever the rule sets. Its setting is kept, and counts in full again once its user is no longer restricted or `RestrictedReads` is turned on. The rule page says how much history it needs then ("Needs 6d … (of the 14d set: no more can be read)"), as it does when `Query:MaxRange` shortens the lookback. With `Storage:Archive:After` under 2 days such a rule can't learn at all: its refresh drops the baselines it learned before (unlike a refresh that fails) and shows an error saying so, and it learns again at the leader's next check once the server runs with `After` raised, `RestrictedReads` on or archiving off.

**Refreshing.** The leader learns each anomaly rule's baselines every `Alerts:Anomaly:RefreshInterval` (1h), and again within a minute when its query, window or signals change, or a [computed field](/features/computed-fields) they use is redefined (those first). Until then (**Pending**) the rule doesn't fire, nor resolve: a baseline learned for a different query is never used, and a series keeps its state while it has none. A firing series resolves (the history says why) once it has had no baseline for a day (or 3 intervals, if longer), or at once when the last refresh failed and it has no baseline for the rule as it is now. Each refresh reads the history in ranges, each query within `Query:Timeout` and `Query:MaxRows` (a range whose rows are cut short is read again in halves), and stops at `Alerts:Anomaly:MaxRows` (50,000: 28 days of a 1m window) rows per series (group) read so far, up to `Alerts:MaxGroupsPerRule` series, or at `Alerts:Anomaly:MaxReadRows` (5,000,000: 100 groups of a 1m window over 28 days) rows in all, whichever comes first: past that the oldest history is left out, and the rule page and chart say so. So one refresh holds up to `MaxRows` × groups rows (8 bytes each), never more than `MaxReadRows`. A read keeps at most twice `Alerts:MaxGroupsPerRule` groups (those with the largest values, by the sum over the latest range read, then any first met while there is room): a query grouped by something with many values (a trace id) reads no further groups past that, and says more groups were left out. Rules are learned one at a time; one refresh may take at most `Alerts:Anomaly:RefreshTimeout` (10m), and one that takes 30 seconds or more is logged with how many series it learned. A refresh that fails or runs out of time is shown on the rule and tried again at the next refresh; baselines learned before for the same query are kept and used meanwhile.

**Grouped rules** learn one baseline per group, for at most `Alerts:MaxGroupsPerRule` groups (those with the most history; the chart says when others were left out). A group without a baseline yet has nothing expected and doesn't fire; one that was firing and loses its baseline (it drops out of those learned) keeps firing until it has one again, or for at most a day (see Refreshing). When an evaluation has more groups than the cap, the ones with the highest values are evaluated (the lowest for direction `below`), and those left out keep their state.

**Charts.** An anomaly rule's page charts its value over the last 3 days (up to 7) with the expected value, the band around it (expected ± N × spread) and a marker on each window that deviates; a grouped rule picks the group (the chart reads that group's rows only, where its key values can be written as a filter; all groups' only if that finds other groups' rows but none of its own). The rule form's **Preview** (Editors) learns the baseline from the history as it stands, before the rule is saved, reading at most a fifth of `Alerts:Anomaly:MaxReadRows`: what it shows is part of what it learned from, so it is a little more forgiving than live evaluation, and a preview of many groups at a short window may be cut shorter than the rule's own refresh.

**Notifications** say what was expected: `[FIRING] Checkout errors: count(*) = 54, expected 4 (count(*) deviates from baseline by > 3× spread (above or below) in 1h)`, with an **Expected** line (`4 (usual range 0 to 10)`). The [webhook payload](#webhook-payload) carries `rule.anomaly` and `expected`, and channel [templates](#templates) have the `expected` and `band` placeholders. A series that resolves without a baseline to judge it by (see Refreshing), or because its baseline learned what it fired on as the new normal (a level shift within a day of when it started firing, or a count that stopped before it started firing, or within a day after, and has stayed at or near 0 for most of the lookback), or while its count is still stopped (in an hour whose usual range takes in 0), with the value at most 1% of what the hour expects in either case, isn't a recovery, and its resolve says so: `[RESOLVED] Checkout errors: no baseline to judge it by (count(*) = 5 (…))`, `[RESOLVED] Checkout errors: the baseline learned the new level as normal (count(*) = 54 (…))`, `[RESOLVED] Checkout errors: the baseline learned the outage as normal (count(*) = 0 (…))` or `[RESOLVED] Checkout errors: not a recovery (count(*) = 0 (…))`, with a **Resolved because** line saying why (the payload's `reason`, the `reason` placeholder). A resolve that is sent again after a channel failed carries the same reason.

Good to know: hours are UTC, so a daily peak tied to local time moves by an hour for the weeks after a daylight-saving change until the baseline catches up; holidays and releases look like anomalies (mute the rule, or raise N or the least deviation); a series that is mostly empty (rare errors) is often better served by a threshold. Trends aren't modelled yet (planned): each hour is expected at its median over the lookback, which lags a steadily growing or shrinking series, so a slow trend can fire on its own (at +1% a day, up to 5–8% of 1m windows on some days), and a fast one is learned in steps of a few days (see level changes above), firing for a while after each; raise N or set a least deviation for such a series. A level shift is found by how many windows fall outside the bands, so in heavy-tailed noise (a log-normal series, spread 0.5 in its logarithm) a doubling puts only about 30% of windows outside, under the third a shift needs: it isn't learned as a level, and fires on 27–38% of 1m windows a day (8–37% of 10m ones) for two weeks until the weeks' medians catch up (a tripling is learned as usual); a rule on such a series is better at a higher N, or on a threshold. A small step (1.5×) in a series whose day is in another time zone may fire again for a day or two a week after it (on 25–50% of 10m windows, up to 83% of 1h ones), as the weekend in UTC and in its users' time zone differ.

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
  "reason": null,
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

`status` is `firing`, `resolved` or `test`; `rule.signals` lists the signals narrowing the query (empty for none); `group` is the group of a [grouped rule](#grouped-rules) (`id`: stable for its values; `name`; `values`: each group key and its value, null when missing; `shortened`: the keys whose value in `values` was cut short, as very long values are, so it stands for a longer one), null otherwise; `url` is null without `Alerts:PublicUrl`. `rule.anomaly` is an [anomaly rule](#anomaly-rules)'s settings (`{ sensitivity, direction, minHistory, minDeviation }`; null otherwise) and `expected` what its baseline expected (`{ value, lower, upper }`, the band it had to leave; null for other rules or a test, and while the series is learning); `reason` says why a resolve isn't a recovery (an anomaly series that resolved [without a baseline](#anomaly-rules) to judge it by: `No baseline to judge it by: learning it failed (see the rule's baseline).`, or whose baseline learned the level it fired on as normal: `The baseline learned the new level as normal: …`), null otherwise. `operator` and `threshold` apply only to threshold rules. `rule.kind` is `query` or `errorGroups`; for an [error-group rule](#new-or-regressed-error-groups), `rule.service` and `rule.environment` are its filters (null for none), `errorGroups` lists the groups found (`fingerprint`, `title`, `status`: `new` or `regressed`, `url`: the group's page, null without `Alerts:PublicUrl`), at most 50, and `errorGroupsFound` counts them all; both are null for a query rule (an empty list for a test). Headers: `X-TellTail-Event` (the status) and `X-TellTail-Delivery` (a unique id per delivery). With a secret, `X-TellTail-Timestamp` (Unix seconds) and `X-TellTail-Signature: sha256=<hex>`, the lowercase hex HMAC-SHA256 of `{timestamp}.{body}` keyed with the secret. Verify it and reject old timestamps:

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
| `{{expected}}`, `{{band}}` | An [anomaly rule](#anomaly-rules)'s expected value (`4`) and usual range (`0 to 10`); empty for a threshold rule or a test |
| `{{reason}}` | A resolve that isn't a recovery: why it resolved (an anomaly series left [without a baseline](#anomaly-rules) to judge it by, or whose baseline learned the level it fired on as normal); empty otherwise |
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
Expected: {{expected}} (usual range {{band}})
Resolved because: {{reason}}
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

HTTP channels (webhook, Slack, Teams, PagerDuty, Opsgenie, GitHub, Jira) retry network errors, timeouts, `5xx`, `408` and `429` (`Alerts:Webhook:MaxAttempts`, default 3, with doubling delays), don't follow redirects and don't use a proxy. For webhook, Slack and Teams channels a `400`, `413` or `422` refuses just that notification and isn't retried. For paging and issue channels only a `413` does: their `400` and `422` nearly always mean the channel is set up wrong (a bad routing key or API key, a Jira project, issue type or label field that doesn't take the issue, an invalid label), which every group would hit, so they count against the channel (see [grouped rules](#grouped-rules)). Issue channels don't retry what may have opened the issue already (a `5xx`, or a timeout or a connection lost after the request went out), only what certainly didn't (failing to connect, connecting or the TLS handshake taking too long, any other failure before the request went out, `408`, `429`); the next evaluation tries a firing that failed again, so if GitHub or Jira opened the issue but answered with an error or too late, a second issue can be opened. Because the server makes these requests, the destination address is checked when connecting: loopback is blocked unless `Alerts:Webhook:AllowLoopback=true`; private networks are allowed unless `Alerts:Webhook:AllowPrivateNetworks=false`; link-local (cloud metadata), and other reserved ranges are always blocked unless listed in `Alerts:Webhook:AllowedNetworks`. `Alerts:Webhook:DeniedNetworks` blocks more. Email retries connection errors, timeouts and `4xx` replies the same way. Plugin channels retry the same way unless the plugin says retrying won't help; the plugin makes its own requests, so this network policy doesn't apply to them. Signing in to SMTP with `Alerts:Email:Security=None` sends the password unencrypted; the server logs a warning at startup. See [Configuration](/reference/configuration#alerts).
