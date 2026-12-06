import { createFileRoute } from '@tanstack/react-router'
import { ForwardingPage } from '@/components/forwarding-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/forwarding')({
  component: () => (
    <RoleGate minimum="Admin">
      <ForwardingPage />
    </RoleGate>
  ),
})
