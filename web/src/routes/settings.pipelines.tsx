import { createFileRoute } from '@tanstack/react-router'
import { PipelinesPage } from '@/components/pipelines-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/pipelines')({
  component: () => (
    <RoleGate minimum="Admin">
      <PipelinesPage />
    </RoleGate>
  ),
})
