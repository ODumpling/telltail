import { createFileRoute } from '@tanstack/react-router'
import { PlaceholderPage } from '@/components/placeholder-page'

export const Route = createFileRoute('/events')({
  component: () => <PlaceholderPage title="Events" description="Search and filter structured log events." />,
})
