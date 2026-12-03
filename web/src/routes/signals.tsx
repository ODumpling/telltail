import { createFileRoute } from '@tanstack/react-router'
import { PlaceholderPage } from '@/components/placeholder-page'

export const Route = createFileRoute('/signals')({
  component: () => <PlaceholderPage title="Signals" description="Saved filters for common views." />,
})
