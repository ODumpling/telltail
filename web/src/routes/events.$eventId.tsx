import { createFileRoute } from '@tanstack/react-router'
import { EventPage } from '@/components/event-page'

export const Route = createFileRoute('/events/$eventId')({
  component: function EventRoute() {
    const { eventId } = Route.useParams()
    return <EventPage key={eventId} id={eventId} />
  },
})
