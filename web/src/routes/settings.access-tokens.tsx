import { createFileRoute } from '@tanstack/react-router'
import { AccessTokensPage } from '@/components/access-tokens-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/access-tokens')({
  component: () => (
    <RoleGate minimum="Viewer">
      <AccessTokensPage />
    </RoleGate>
  ),
})
