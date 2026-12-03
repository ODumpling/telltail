import { createFileRoute } from '@tanstack/react-router'
import { AuditLogPage } from '@/components/audit-log-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/audit-log')({
  component: () => (
    <RoleGate minimum="Admin">
      <AuditLogPage />
    </RoleGate>
  ),
})
