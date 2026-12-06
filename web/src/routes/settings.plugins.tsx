import { createFileRoute } from '@tanstack/react-router'
import { PluginsPage } from '@/components/plugins-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/plugins')({
  component: () => (
    <RoleGate minimum="Admin">
      <PluginsPage />
    </RoleGate>
  ),
})
