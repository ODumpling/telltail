import { createFileRoute } from '@tanstack/react-router'
import { RedactionPage } from '@/components/redaction-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/redaction')({
  component: () => (
    <RoleGate minimum="Admin">
      <RedactionPage />
    </RoleGate>
  ),
})
