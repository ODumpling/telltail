import { createFileRoute } from '@tanstack/react-router'
import { ApiKeysPage } from '@/components/api-keys-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/api-keys')({
  component: () => (
    <RoleGate minimum="Admin">
      <ApiKeysPage />
    </RoleGate>
  ),
})
