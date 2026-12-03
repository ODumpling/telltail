import { createFileRoute } from '@tanstack/react-router'
import { PlaceholderPage } from '@/components/placeholder-page'

export const Route = createFileRoute('/dashboards')({
  component: () => <PlaceholderPage title="Dashboards" description="Charts built from queries." />,
})
