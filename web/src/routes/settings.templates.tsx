import { createFileRoute } from '@tanstack/react-router'
import { RoleGate } from '@/components/role-gate'
import { TemplatesPage } from '@/components/templates-page'

export const Route = createFileRoute('/settings/templates')({
  component: () => (
    <RoleGate minimum="Editor">
      <TemplatesPage />
    </RoleGate>
  ),
})
