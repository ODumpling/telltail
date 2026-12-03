import { createFileRoute } from '@tanstack/react-router'
import { RoleGate } from '@/components/role-gate'
import { UsersPage } from '@/components/users-page'

export const Route = createFileRoute('/settings/users')({
  component: () => (
    <RoleGate minimum="Admin">
      <UsersPage />
    </RoleGate>
  ),
})
