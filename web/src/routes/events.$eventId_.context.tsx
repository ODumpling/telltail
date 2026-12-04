import { createFileRoute } from '@tanstack/react-router'
import { EventContextPage } from '@/components/event-context-page'
import { canonicalEventId, contextNarrowings, type ContextNarrowing } from '@/lib/api'

/** `same` narrows the context (`service,trace`); `event` is the id open in the details panel. */
export type EventContextSearch = { same?: string; event?: string }

export const Route = createFileRoute('/events/$eventId_/context')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): EventContextSearch => {
    const { same, event } = search
    const known = typeof same === 'string' ? contextNarrowings.filter((n) => same.split(',').includes(n)) : []
    return {
      same: known.length ? known.join(',') : undefined,
      event: typeof event === 'string' && event ? canonicalEventId(event) : undefined,
    }
  },
  component: function EventContextRoute() {
    // As the server writes ids, so cached copies are shared with the events list.
    const id = canonicalEventId(Route.useParams().eventId)
    const { same, event } = Route.useSearch()
    const narrowings = (same?.split(',') ?? []) as ContextNarrowing[]
    return <EventContextPage key={id} id={id} same={narrowings} openId={event} />
  },
})
