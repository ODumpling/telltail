import { createFileRoute } from '@tanstack/react-router'
import { RetentionPage } from '@/components/retention-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/retention')({
  component: () => (
    <RoleGate minimum="Admin">
      <RetentionPage />
    </RoleGate>
  ),
})
