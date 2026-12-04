import { createFileRoute } from '@tanstack/react-router'
import { EventPage } from '@/components/event-page'
import { canonicalEventId } from '@/lib/api'

export const Route = createFileRoute('/events/$eventId')({
  component: function EventRoute() {
    // As the server writes ids, so cached copies are shared with the events list.
    const id = canonicalEventId(Route.useParams().eventId)
    return <EventPage key={id} id={id} />
  },
})
