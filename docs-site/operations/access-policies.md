# Access policies

An access policy limits what some users and read API keys can read: which events and spans (a **row filter**), and which attributes of them (**hidden attributes**). Admins manage them under **Settings › Access policies** (or the [API](/reference/api#access-policies)); every change is in the [audit log](/operations/security#audit-log).

```text
Name:               Tenant A
Filter:             Tenant = 'a'
Hidden attributes:  Email, `user.email`, @Resource.host.name
Applies to:         Viewer, Editor; the group contractors; the users alice and bob; the read key "billing reports"
```

## What a policy holds

- **Filter**: a TQL [filter](/query/reference), ANDed into every read of the callers it applies to, events and spans alike, so it may only use what both have: attributes, `@Service`, `@Environment`, `@Resource.<key>`, `@Timestamp`, `@TraceId`, `@SpanId` (not `@Message`, `@Level`, span built-ins such as `@Duration`, computed fields or dashboard variables; not a `select`, piped or metric query). What it lets through may not change with time or with what reads it, so it can't use `now()` (compare `@Timestamp` with a fixed time), nor a regular expression with `\p{...}`, or with characters other than ASCII under `(?i)`. Saving checks it. Leave it empty to read every row.
- **Hidden attributes**: names as TQL writes them. `Email` hides the whole top-level attribute, with everything in it (`Email.domain` too); a name with dots in it is one attribute, quoted: `` `user.email` `` (the attribute named `user.email`, as OTLP sends them); `@Resource.host.name` hides a resource attribute. Nested keys (`User.Email`) can't be hidden on their own: hide `User`. Built-ins (`@Message`, `@Service`, ...) can't be hidden, nor the resource attributes ingest copies to them (`@Resource.service.name` to `@Service`, `@Resource.deployment.environment.name` and `@Resource.deployment.environment` to `@Environment`): filter rows on the built-in instead. Hiding `exception.type`, `exception.message` or `exception.stacktrace` hides `@ErrorGroup` too: the fingerprint is made from them, so it would tell which values are the same.
- **Applies to**: roles (Viewer, Editor), [single sign-on and directory groups](#groups), users (also when their role isn't listed) and read API keys. An **Admin is never restricted**, whatever is listed, and with sign-in off (`Auth:Enabled=false`) nobody is.

## Groups

A policy can list groups of the [OIDC](/operations/security#single-sign-on-oidc), [SAML](/operations/security#single-sign-on-saml), [LDAP](/operations/security#directory-sign-in-ldap) and [Windows](/operations/security#windows-integrated-sign-in) sign-ins: it applies to every Viewer and Editor in one of them. A user's groups are those **their last sign-in** with that provider said they are in, recorded at every such sign-in whatever the role mapping (`Roles`) says, and shown on **Settings › Users** with when they were recorded. So a change in the directory or identity provider applies at the user's next sign-in, and then to all of their sessions at once; until then, their sessions, [access tokens](/operations/security#access-tokens), [live tails](/features/live-tail-signals), [alert rules](#alert-rules) and [scheduled reports](#scheduled-reports) read through the groups of the sign-in before. A user who signs in with a TellTail password only has no groups (a password sign-in leaves those of an earlier single sign-on as they are).

What each sign-in records, and how a listed group is matched:

| Sign-in | Groups recorded | A listed group matches |
| --- | --- | --- |
| OIDC | Every value of the `RoleClaim` claim (`groups`) | The same value, exactly |
| SAML | Every value of the `RoleAttribute` attribute | The same value, exactly |
| LDAP | The DNs of the user's groups (`memberOf`, or a group search) | The same DN (case, escaping and spaces around `,` and `=` ignored), or a bare name: the group's own name (its first RDN's value, such as its `cn`) in any OU |
| Windows | The SIDs in the user's Windows token (not those of how they logged on, such as NTLM Authentication); with `LdapGroups`, also the DNs of their directory groups | A SID (case ignored), or a DN or bare name as for LDAP |

A `DOMAIN\Group` name can't be listed (its SID isn't looked up for policies): list the group's SID or DN. Nor can any other value with a `\` in it that isn't a DN, so if an OIDC or SAML identity provider sends domain-qualified group names, have it send unqualified names or the groups' SIDs instead. A user is recorded with at most 1,000 groups of at most 512 characters each; when a sign-in sends more, those the role mapping or a policy lists are kept first, and the server logs a warning. A change of a user's groups is in the [audit log](/operations/security#audit-log) (`user.groups_change`). When the identity provider leaves the groups claim (`RoleClaim` or `RoleAttribute`) out of a token or assertion because there are too many (Microsoft Entra ID's group overage: `hasgroups`, `groups.link`, `_claim_names`), the groups recorded before are kept, with a warning in the log; a user with none recorded yet stays refused (*Sign in again…*) while any policy lists groups, until the identity provider sends the claim, so have it send only the groups TellTail needs (such as Microsoft Entra ID's "Groups assigned to the application"). A directory (LDAP) sign-in keeps the SIDs a Windows sign-in recorded for the same user, so policies listing SIDs go on applying.

**After an upgrade**, users who last signed in with single sign-on, LDAP or Windows before TellTail recorded groups have none recorded yet. While any policy lists groups, such a Viewer or Editor reads nothing (`403`: *Sign in again so your groups are known.*) until they sign in again with that provider (a TellTail password sign-in records no groups, so it doesn't end this); their alert rules and reports stop with that error until then too. If they can't, because that provider is gone, delete the user and create them again, or make them an Admin. With several TellTail nodes, upgrade them all before a policy lists groups: an older node doesn't know them, so there the policy applies to nobody.

Groups only take away, like everything else a policy lists: a user in none of a policy's groups isn't restricted by it. To restrict a role except some of its people, list the role in a policy and keep the exceptions out of it (as Admins, or in a role the policy doesn't list), or list the groups to restrict instead of the role.

## Several policies

A caller several policies apply to gets **all of them**: their filters ANDed, every attribute any of them hides hidden. Policies only take away; there is no policy that grants more. A user listed by name and also by role gets each policy once.

A change applies at once, on every node: each request works out the caller's policies again. A [live tail](/features/live-tail-signals) stream checks them, with the user's role as it is then, every `LiveTail:RecheckInterval` (10 seconds; each stream of a connection on its own) and ends when they changed (a role change that brings a policy in or out too), as it does when the user is disabled; start it again to tail with the new ones.

## What a restricted caller reads

Every read goes through the caller's policies on the server, on both stores:

| Read | With a row filter | With hidden attributes |
| --- | --- | --- |
| Events: search (by time and by relevance), one event and its context, exports, patterns, rate changes | Only the rows it allows; counts and orders are of those rows | Removed from each event; a filter reading one is refused |
| Queries (`/api/query`, dashboard panels, `telltail query`): aggregate and piped queries, ad-hoc filters, signals | Counted, grouped and sorted over the allowed rows only, also when a [rollup](/features/rollups#which-queries-read-a-rollup) answers | Refused when the query, a filter, a signal or a computed field it uses reads one (in any stage: `where`, `eval`, `parse`, `stats`, `sort`, `fields`, ..., and a `join`'s query, which reads only allowed rows too) |
| Autocomplete (`/api/properties`) | Sampled from the allowed rows | Not listed |
| Traces: search, one trace (waterfall) | Only the allowed spans: a trace's summary counts only them, a trace without any isn't found | Removed from spans, their events and links |
| [Service performance](/features/service-performance) | Counts only the allowed requests (of a request stored more than once, its first allowed copy) | Shows no attributes, so nothing to remove |
| [Service map](/features/service-map) | Made of the allowed spans only, as if the rest weren't stored: a span whose parent isn't allowed is an entry into its service from no one, and calls are found among the allowed spans by the [usual rules](/features/service-map#how-calls-are-found), so a call whose answer isn't allowed may be drawn to the target its client span names | Refused (`403`) when a policy hides an attribute calls are named by: `peer.service`, `db.system.name`, `db.system`, `messaging.system`, `server.address` or `net.peer.name` |
| [Error groups](/features/error-groups) | Only the groups with an allowed occurrence, counted (trends, services, first and last seen) from the allowed occurrences in the range only, so a group seen long before may read as first seen within it; each is titled from the newest allowed occurrence (its type and culprit too; a list reads at most 10 traces for groups of spans, the rest read `Error group <fingerprint>`), never from what is stored of the group, which came from whichever occurrence was first, and a search (`q`) matches only that title and the fingerprint. A group without an allowed occurrence in the range is `404`, and an Editor can change the status only of a group with an allowed occurrence within `Query:MaxRange`. A group's status (resolved, ignored, regressed, and who changed it) is everyone's: it is shown as it is | Refused (`403`) when a policy hides `exception.type`, `exception.message` or `exception.stacktrace` |
| [Profiles](/features/profiles) | Narrowed by a filter that reads only where data was sent from: `@Service`, `@Environment`, `@Resource.<key>` and `@Timestamp` (the profile types, flame graphs and series count only the samples it allows, compared as for events; `@Timestamp` is when a profile started). A filter that reads anything else (an attribute, `@Level`, `@Message`, ...) can't be applied to samples, which have none of it, so profiles are refused (`403`) | Nothing: samples carry no attributes |
| Live tail | Only the allowed events; the count of events a stream missed by falling behind counts only those; a regular expression of the filter that can't be decided in time, or for certain, on a value (live tail gives each value a time limit) keeps the event out. A filter that can't keep up with the events arriving (100,000 waiting for it) ends the stream with an error, and never slows ingest | Removed; a filter or signal reading one is refused |
| Pinned events | Only pins of allowed events (pinning one outside the scope is `404`, as if it didn't exist) | Removed from the pinned copy |
| Alert rules | See [Alert rules](#alert-rules) | |
| Scheduled reports | See [Scheduled reports](#scheduled-reports) | |
| [Assistant](/features/assistant) | Asks and explains with the caller's reads | Attribute names it suggests come from the caller's autocomplete |

Some reads can't be narrowed by a row filter, so they are refused (`403`, `code: access_policy`) to a caller whose policies filter rows, and the UI hides them: [HTTP checks](/features/http-checks) (their results are events too), the storage overview, and [profiles](/features/profiles) when a filter reads more than where data was sent from (see the table). A policy that only hides attributes keeps them, except one made from an attribute it hides: HTTP checks when it hides an attribute of their results (`CheckName`, `Url`, `StatusCode`, `Error`, ...). A property an HTTP check adds to its results is hidden in the check's settings too: an Editor who can't see it can't set it, and their save keeps it. [Metrics](/features/metrics) aren't events or spans, so no filter applies to them: they are refused to any caller a policy restricts.

**Reading a hidden attribute is refused, not treated as missing.** Treating `Email = 'x'` as false would still tell values apart (`not Email = 'x'`, `has(Email)`, a group or an order), so a query, filter or signal that reads one, directly or through a computed field, is a `400` pointing at it: `Email is hidden from you by an access policy.`

**A policy that can't be applied** (its filter or a hidden name no longer parses, say after an upgrade changed TQL) lets its callers read nothing (`403`) until an Admin fixes it: **Settings › Access policies** shows the problem. Callers are told only the policy's name.

What a restricted user can still see: definitions, which hold no stored data (signals, dashboards and their queries, computed fields, rollups, workspaces, alert rules they may see, notification channels, scheduled reports), and their own query history. How far a rollup is built, while it is first catching up, also gives away roughly how old the oldest stored events are.

## Alert rules

A rule **runs as the user who last saved it** (created, edited or imported in a [template](/features/templates)): it reads through their policies as they are when it runs, so it counts what they could, and an Admin's (or an unrestricted user's) reads everything. Rules saved before access policies existed read everything until they are saved again, and so does every rule while sign-in is off. So:

- A restricted user sees a rule (its state, history and groups) only if it runs as someone restricted by at least their own policies. They don't see rules that run unrestricted, or under other policies, nor can they change them: they are `404`, and a template import that would update one is refused.
- When what a rule reads changes (a policy of its user is edited, added or taken away, or someone else saves the rule), its next evaluation decides by what it reads now: a firing still met goes on, and any other resolves, the notification and history saying that it isn't necessarily a recovery (and no value, which is of what the rule reads now). Mutes stay. An anomaly rule learns its baseline again.
- Of a rule they may see, restricted users are shown the state, groups, history and delivery errors that come from what its user may read now. After a change that is nothing until the next evaluation, and then what it finds (a firing that went on shows as firing since that evaluation, and notifications say so too); unrestricted users see all of it. Policies that say the same again (the same filters and hidden names, after being changed and changed back, say) count as the same: what was read through them is shown again.
- Restricted users can't save metric rules, error-group rules (when their policies filter rows or hide `exception.type`, `exception.message` or `exception.stacktrace`), or rules whose query or signals read a hidden attribute.
- A restricted Editor changes or deletes a notification channel only when they see every rule that notifies it (else what the rules they can't see read could be sent elsewhere), and a signal or computed field only when they see every rule that reads through it (in its query or its signals; else they could change what those rules read): `403`, and a template import that would update one is refused. The channels list only the rules they see.
- A channel a restricted Editor pointed somewhere else gets nothing from a rule that has since come to read more than they could then and may now (its user is no longer under their policy, say, or the policy was changed or deleted): the rule shows the delivery as failed, saying why, until someone saves the rule or an unrestricted user saves the channel. It gets no resolve either, so an incident such a rule opened there has to be closed by hand.
- A notification waiting to be retried is checked again before each attempt. It is dropped once what the rule's user may read changes (the next evaluation sends what it reads then), or once its channel may no longer get it (see above). A resolve goes on after what the rule's user may read changes, as long as its channel may still get it: without its value, expected range and reason, only so that the receiver can close what it was told of.
- Saving a rule makes it read as you: the rule editor says so when it reads as someone else now (`runAs` in the API), since your save may let it read, and its channels receive, more than before.
- A rule whose user is **disabled** goes on, through the policies that apply to them. When its user is **deleted**, a rule of one no policy applied to goes on reading everything; a rule of one a policy applied to stops, with the error *This rule runs as a user who no longer exists*, as nothing says any more what it may read: save it again to run it as you. The audit entry of the deletion names the rules it stopped.

## Scheduled reports

A [report](/features/reports) **reads as its owner**, the user who last saved it, through their policies as they are at each run, whoever sends it by hand. If they change while it is being made, it is made again. Its recipients get what its owner may read, so a report of someone no policy restricts can show a restricted recipient more than TellTail would. Every user sees every report's settings, and any Editor can save one over: it then reads as them. Why its latest run failed, or what it left out, can quote what it read, so an Editor some policy restricts is told only if the run read through the same policies as theirs.

What a report reads through, and where it goes, can also be changed without saving it. So a restricted Editor can't (`403`, and a template import that would is refused):

- change a dashboard, signal or computed field that a report uses, unless each such report's owner is under at least their own policies;
- change a notification channel that a report goes to, unless each such report is their own.

A report [imported from a template](/features/templates#scheduled-reports) reads as whoever imports it, as a save does. A restricted Editor's import can't update a report whose owner may read more than they may (an error on its title: give yours another title). A template's `owner` is used only by a [startup apply](/features/templates#startup-apply), which has no user of its own: never the server while sign-in is on.

## Read API keys

A read key listed in a policy reads through it, on every read endpoint and the command-line client, exactly as a user would. A request with both a user's sign-in (or access token) and an API key reads as the user. Public (browser) keys only ingest, so they can't be listed. Keys created with ingest permission only can be listed, though they read nothing.

## Limitations

- **Message text isn't rewritten.** `@Message` is rendered from the template when the event is ingested, so a hidden attribute rendered into it (`"Signed in {Email}"`) stays readable in the message, and a search of the message finds it. The same holds for `@Exception` and a span's name and status message. Hide attributes that aren't rendered into messages, or remove such values at ingest with [redaction](/ingest/redaction).
- Event forwarding, backups, snapshots and storage migration are Admin features and copy every event.
