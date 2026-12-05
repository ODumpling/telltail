# Workspaces

With many signals and dashboards, a workspace keeps the ones a team or task needs in view: "Payments", "On call", "My investigation".

A workspace holds a selection of [signals](/features/live-tail-signals#signals), [dashboards](/features/dashboards-alerts) and saved queries. Choose one in the switcher at the top of the sidebar:

- The Events page's sidebar lists only the workspace's signals, and its saved queries: click one to run it (event filters and `select` queries on the Events page, span filters on the Traces page).
- The Dashboards page lists only the workspace's dashboards.
- **All** shows everything, as without workspaces. Signals already selected in the URL stay selected, even if the workspace doesn't hold them.

A workspace narrows what is listed; it never hides data or changes what a search returns.

## Shared and personal

- A **shared** workspace is seen by everyone. Editors and Admins create, change and delete shared workspaces, and each change is recorded in the [audit log](/operations/security#audit-log).
- A **personal** workspace is seen only by the user who made it, Viewers included; not even an Admin sees another user's. Deleting a user deletes their personal workspaces. Changes are audited too: the [audit log](/operations/security#audit-log), which Admins read, records the workspace's title and how many signals, dashboards and queries it holds, never the saved queries themselves.
- A workspace stays shared or personal; to change, create a new one.
- While sign-in is off (`Auth:Enabled=false`) every workspace is shared.

## Default workspace

Each user can make one workspace (shared, or one of their own) their **default**: they start in it in each new browser. Switching workspaces in the sidebar applies to that browser until switched again. A deleted workspace stops being anyone's default. While sign-in is off there is no per-user default; each browser remembers its own choice.

## Managing workspaces

**Workspaces** in the main menu lists them. A workspace has a title, the signals and dashboards it holds (deleting a signal or dashboard takes it out of every workspace), and up to 100 saved queries, each with a title, a kind (events, aggregates or traces) and a query that must be valid when saved. On the Events and Traces pages, **Save query** asks for a title and adds the applied query to the workspace you are in, if you may change it; on the Events page the selected signals are saved with it, and selected again when it runs. A signal or dashboard created while in a workspace joins it. Two people editing the same workspace can't overwrite each other: a save over a newer change is refused, while Save query and new signals and dashboards add to the workspace without replacing anything.

Limits: 500 signals and 500 dashboards per workspace; titles up to 200 characters; queries up to 4096 characters; 50 personal workspaces per user and 500 shared ones. Signals and dashboards that no longer exist are left out when saving.

API: `/api/workspaces` (see the [API reference](/reference/api#workspaces)).
