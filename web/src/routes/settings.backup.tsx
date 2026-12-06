import { createFileRoute } from '@tanstack/react-router'
import { BackupPage } from '@/components/backup-page'
import { RoleGate } from '@/components/role-gate'

export const Route = createFileRoute('/settings/backup')({
  component: () => (
    <RoleGate minimum="Admin">
      <BackupPage />
    </RoleGate>
  ),
})
