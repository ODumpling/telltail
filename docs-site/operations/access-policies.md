# Access policies

An access policy limits what some users and read API keys can read: which events and spans (a **row filter**), and which attributes of them (**hidden attributes**). Admins manage them under **Settings › Access policies** (or the [API](/reference/api#access-policies)); every change is in the [audit log](/operations/security#audit-log).

```text
Name:               Tenant A
Filter:             Tenant = 'a'
Hidden attributes:  Email, `user.email`, @Resource.host.name
Applies to:         Viewer, Editor; the users alice and bob; the read key "billing reports"
```

## What a policy holds

- **Filter**: a TQL [filter](/query/reference), ANDed into every read of the callers it applies to, events and spans alike, so it may only use what both have: attributes, `@Service`, `@Environment`, `@Resource.<key>`, `@Timestamp`, `@TraceId`, `@SpanId` (not `@Message`, `@Level`, span built-ins such as `@Duration`, computed fields or dashboard variables; not a `select`, piped or metric query). Saving checks it. Leave it empty to read every row.
- **Hidden attributes**: names as TQL writes them. `Email` hides the whole top-level attribute, with everything in it (`Email.domain` too); a name with dots in it is one attribute, quoted: `` `user.email` `` (the attribute named `user.email`, as OTLP sends them); `@Resource.host.name` hides a resource attribute. Nested keys (`User.Email`) can't be hidden on their own: hide `User`. Built-ins (`@Message`, `@Service`, ...) can't be hidden.
- **Applies to**: roles (Viewer, Editor), users (also when their role isn't listed) and read API keys. An **Admin is never restricted**, whatever is listed, and with sign-in off (`Auth:Enabled=false`) nobody is.

## Several policies

A caller several policies apply to gets **all of them**: their filters ANDed, every attribute any of them hides hidden. Policies only take away; there is no policy that grants more. A user listed by name and also by role gets each policy once.

A change applies at once, on every node: each request works out the caller's policies again. A [live tail](/features/live-tail-signals) stream checks them every `LiveTail:RecheckInterval` (10 seconds) and ends when they changed, as it does when the user is disabled; start it again to tail with the new ones.

## What a restricted caller reads

Every read goes through the caller's policies on the server, on both stores:

| Read | With a row filter | With hidden attributes |
| --- | --- | --- |
| Events: search (by time and by relevance), one event and its context, exports, patterns, rate changes | Only the rows it allows; counts and orders are of those rows | Removed from each event; a filter reading one is refused |
| Queries (`/api/query`, dashboard panels, `telltail query`): aggregate and piped queries, ad-hoc filters, signals | Counted, grouped and sorted over the allowed rows only | Refused when the query, a filter, a signal or a computed field it uses reads one (in any stage: `where`, `eval`, `parse`, `stats`, `sort`, `fields`, ...) |
| Autocomplete (`/api/properties`) | Sampled from the allowed rows | Not listed |
| Traces: search, one trace (waterfall) | Only the allowed spans: a trace's summary counts only them, a trace without any isn't found | Removed from spans, their events and links |
| Live tail | Only the allowed events | Removed; a filter or signal reading one is refused |
| Pinned events | Only pins of allowed events (pinning one outside the scope is `404`, as if it didn't exist) | Removed from the pinned copy |
| Alert rules | See [Alert rules](#alert-rules) | |
| [Assistant](/features/assistant) | Asks and explains with the caller's reads | Attribute names it suggests come from the caller's autocomplete |

Some reads can't be narrowed by a row filter, so they are refused (`403`, `code: access_policy`) to a caller whose policies filter rows, and the UI hides them: [error groups](/features/error-groups), [service performance](/features/service-performance), the [service map](/features/service-map), [profiles](/features/profiles) and the storage overview. A policy that only hides attributes keeps them (the service map not when it hides an attribute it reads: `peer.service`, `db.system.name`, `db.system`, `messaging.system`, `server.address` or `net.peer.name`). [Metrics](/features/metrics) aren't events or spans, so no filter applies to them: they are refused to any caller a policy restricts.

**Reading a hidden attribute is refused, not treated as missing.** Treating `Email = 'x'` as false would still tell values apart (`not Email = 'x'`, `has(Email)`, a group or an order), so a query, filter or signal that reads one, directly or through a computed field, is a `400` pointing at it: `Email is hidden from you by an access policy.`

**A policy that can't be applied** (its filter or a hidden name no longer parses, say after an upgrade changed TQL) lets its callers read nothing (`403`) until an Admin fixes it: **Settings › Access policies** shows the problem. Callers are told only the policy's name.

What a restricted user can still see: definitions, which hold no stored data (signals, dashboards and their queries, computed fields, workspaces, alert rules they may see, HTTP checks), and their own query history.

## Alert rules

A rule saved by a restricted user (created, edited or imported in a [template](/features/templates)) **runs as that user**: it reads through their policies as they are when it runs, so it counts what they could. Saved by an Admin, an unrestricted user, a config file or at startup, it runs unrestricted. So:

- A restricted user sees a rule (its state, history and groups) only if it runs as someone restricted by at least their own policies. They don't see rules that run unrestricted, or under other policies, nor can they change them: they are `404`, and a template import that would update one is refused.
- Restricted users can't save metric rules, error-group rules (with a row filter), or rules whose query or signals read a hidden attribute.
- A rule whose user is deleted or disabled stops evaluating, with the error *This rule runs as a user who no longer exists or is disabled*: save it again to run it as you.
- History recorded before a policy changed stays as it was recorded. An anomaly rule's baseline is relearned when its user's policies change, at the next hourly refresh.

## Read API keys

A read key listed in a policy reads through it, on every read endpoint and the command-line client, exactly as a user would. Public (browser) keys only ingest, so they can't be listed. Keys created with ingest permission only can be listed, though they read nothing.

## Limitations

- **Message text isn't rewritten.** `@Message` is rendered from the template when the event is ingested, so a hidden attribute rendered into it (`"Signed in {Email}"`) stays readable in the message, and a search of the message finds it. The same holds for `@Exception` and a span's name and status message. Hide attributes that aren't rendered into messages, or remove such values at ingest with [redaction](/ingest/redaction).
- Policies apply to roles, users and keys, not to single sign-on groups; map groups to roles, then list users by name where they need more.
- Event forwarding, backups, snapshots and storage migration are Admin features and copy every event.
