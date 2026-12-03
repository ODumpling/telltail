import { createFileRoute } from '@tanstack/react-router'
import { TracesPage } from '@/components/traces-page'

export const Route = createFileRoute('/traces/')({
  component: TracesPage,
})
