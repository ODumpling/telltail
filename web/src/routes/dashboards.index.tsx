import { createFileRoute } from '@tanstack/react-router'
import { DashboardsPage } from '@/components/dashboards-page'

export const Route = createFileRoute('/dashboards/')({
  component: DashboardsPage,
})
