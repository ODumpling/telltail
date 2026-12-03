import { createFileRoute } from '@tanstack/react-router'
import { PlaceholderPage } from '@/components/placeholder-page'

export const Route = createFileRoute('/settings')({
  component: () => <PlaceholderPage title="Settings" description="API keys, retention, users and storage." />,
})
