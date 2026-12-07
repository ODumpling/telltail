import { createFileRoute } from '@tanstack/react-router'
import { AssistantSettingsPage } from '@/components/assistant-settings-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/assistant')({
  component: () => (
    <RoleGate minimum="Admin">
      <AssistantSettingsPage />
    </RoleGate>
  ),
})
