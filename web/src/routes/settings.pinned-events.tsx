import { createFileRoute } from '@tanstack/react-router'
import { PinnedEventsPage } from '@/components/pinned-events-page'

export const Route = createFileRoute('/settings/pinned-events')({
  component: PinnedEventsPage,
})
