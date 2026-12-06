import { createFileRoute } from '@tanstack/react-router'
import { IngestFiltersPage } from '@/components/ingest-filters-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/ingest-filters')({
  component: () => (
    <RoleGate minimum="Admin">
      <IngestFiltersPage />
    </RoleGate>
  ),
})
