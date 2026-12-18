import { createFileRoute } from '@tanstack/react-router'
import { RollupsPage } from '@/components/rollups-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/rollups')({
  component: () => (
    <RoleGate minimum="Viewer">
      <RollupsPage />
    </RoleGate>
  ),
})
