import { createFileRoute } from '@tanstack/react-router'
import { PlaceholderPage } from '@/components/placeholder-page'

export const Route = createFileRoute('/traces')({
  component: () => <PlaceholderPage title="Traces" description="Browse distributed traces." />,
})
