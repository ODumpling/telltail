import { createFileRoute } from '@tanstack/react-router'
import { PlaceholderPage } from '@/components/placeholder-page'

export const Route = createFileRoute('/alerts')({
  component: () => <PlaceholderPage title="Alerts" description="Rules that notify when conditions are met." />,
})
