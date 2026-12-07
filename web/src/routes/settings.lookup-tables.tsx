import { createFileRoute } from '@tanstack/react-router'
import { LookupTablesPage } from '@/components/lookup-tables-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/lookup-tables')({
  component: () => (
    <RoleGate minimum="Admin">
      <LookupTablesPage />
    </RoleGate>
  ),
})
