import { useQuery } from '@tanstack/react-query'
import { Link, useNavigate } from '@tanstack/react-router'
import { ArrowLeft } from 'lucide-react'
import { useEventCopy } from '@/components/event-copy'
import { EventBody } from '@/components/event-details'
import { PinControl } from '@/components/pin-control'
import { eventQuery, NotFoundError, queryErrorMessage } from '@/lib/api'

/** Minutes either side of the event that "Show nearby events" searches. */
const nearbyMinutes = 5

const nearby = (timestamp: string) => {
  const at = new Date(timestamp).getTime()
  return {
    from: new Date(at - nearbyMinutes * 60_000).toISOString(),
    to: new Date(at + nearbyMinutes * 60_000).toISOString(),
  }
}

/**
 * One event on a page of its own: the permalink `/events/<id>`. Served from storage while the event is kept, then
 * from its pinned copy (if pinned), so a pinned event's link outlives retention.
 */
export function EventPage({ id }: { id: string }) {
  // Rechecked on every visit: the event may have been unpinned, or removed by retention, since it was cached.
  const { data, error } = useQuery({ ...eventQuery(id), staleTime: 0 })
  const gone = error instanceof NotFoundError
  const event = gone ? undefined : data?.event
  const copy = useEventCopy(id, gone ? undefined : data?.json)
  const navigate = useNavigate()
  const linkClass = 'text-sm underline underline-offset-2'

  return (
    <div className="flex flex-col gap-4 p-6">
      <Link to="/events" className="flex w-fit items-center gap-1 text-sm text-muted-foreground hover:text-foreground">
        <ArrowLeft aria-hidden className="size-4" />
        Events
      </Link>
      <div className="max-w-3xl text-sm">
        <div className="flex items-start justify-between gap-2">
          <h1 className="text-xl font-semibold tracking-tight">Event</h1>
          <div className="flex shrink-0 gap-1">{copy.buttons}</div>
        </div>
        {copy.fallback}
        {gone ? (
          <p className="mt-2 text-muted-foreground">
            This event isn’t stored or pinned. Retention may have removed it, or the link may be wrong.
          </p>
        ) : event ? (
          <>
            <PinControl eventId={id} />
            <EventBody
              event={event}
              onFilter={(clause) => void navigate({ to: '/events', search: { filter: clause, ...nearby(event.timestamp) } })}
            />
            <Link to="/events" search={{ ...nearby(event.timestamp), event: id }} className={`mt-4 inline-block ${linkClass}`}>
              Show events from {nearbyMinutes} minutes either side
            </Link>
          </>
        ) : error ? (
          <p role="alert" className="mt-2 text-destructive">
            {queryErrorMessage(error, 'Couldn’t load this event. Check that the server is running, then try again.')}
          </p>
        ) : (
          <p className="mt-2 text-muted-foreground">Loading event…</p>
        )}
      </div>
    </div>
  )
}
