import { createFileRoute } from '@tanstack/react-router'
import { RetentionPage } from '@/components/retention-page'

export const Route = createFileRoute('/settings/retention')({
  component: RetentionPage,
})
