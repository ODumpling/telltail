import { createFileRoute } from '@tanstack/react-router'
import { AccessPoliciesPage } from '@/components/access-policies-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/access-policies')({
  component: () => (
    <RoleGate minimum="Admin">
      <AccessPoliciesPage />
    </RoleGate>
  ),
})
