# Pinned events

Retention deletes events, and with them every link to them. To keep an event as evidence, for an incident review say, **pin** it: TellTail copies the whole event into its metadata database, which retention never touches.

- Open an event (click it on the Events page) and choose **Pin**. Add an optional note (up to 2000 characters), such as the incident it belongs to.
- Each pin records who pinned it, when, and the note. The pin and unpin actions are in the [audit log](/operations/security#audit-log).
- Editors and Admins pin and unpin; Viewers see pinned events.

## Permalinks

Every event has a page of its own at `/events/<id>`; **Copy link** in the event panel copies it. For a pinned event the link keeps working after retention deletes the original: the page, and `GET /api/events/{id}`, serve the pinned copy. The page shows who pinned it, when and why.

Unpinning deletes the copy. If the original is gone by then, the event is gone for good, so the UI asks first.

## Managing pins

**Settings › Pinned events** lists every pinned event, most recently pinned first, with its note, who pinned it and when. Open one from there, or unpin it.

Someone whose [access policy](/operations/access-policies) filters rows sees only the pins whose copies it lets through. To tell which, a server tests each copy against the policy once and remembers the answer while it runs (for up to 32 different sets of policies), so listing stays quick with thousands of pins; a changed policy, or a restarted server, tests the copies again.

The copy is the event as it was when pinned. It isn't changed by later [redaction](/ingest/redaction) settings, and it moves with the rest of the metadata in a [migration](/operations/migration) to PostgreSQL.

API: `/api/pins` (see the [API reference](/reference/api#pinned-events)).
