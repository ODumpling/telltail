import { createFileRoute } from '@tanstack/react-router'
import { EventPage } from '@/components/event-page'

export const Route = createFileRoute('/events/$eventId')({
  component: function EventRoute() {
    // Lower case, as the server returns ids, so cached copies are shared with the events list.
    const id = Route.useParams().eventId.toLowerCase()
    return <EventPage key={id} id={id} />
  },
})
