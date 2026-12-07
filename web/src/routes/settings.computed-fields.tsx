import { createFileRoute } from '@tanstack/react-router'
import { ComputedFieldsPage } from '@/components/computed-fields-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/computed-fields')({
  component: () => (
    <RoleGate minimum="Viewer">
      <ComputedFieldsPage />
    </RoleGate>
  ),
})
