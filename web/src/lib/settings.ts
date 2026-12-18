import type { Role } from '@/lib/api'
import type { AccessNeed } from '@/lib/auth'

/** Settings sections in nav order, each shown only to users whose role can use it (and whose access policies allow what it `need`s). */
export const settingsSections: readonly {
  to:
    | '/settings/api-keys'
    | '/settings/users'
    | '/settings/access-policies'
    | '/settings/redaction'
    | '/settings/ingest-filters'
    | '/settings/pipelines'
    | '/settings/lookup-tables'
    | '/settings/forwarding'
    | '/settings/plugins'
    | '/settings/assistant'
    | '/settings/retention'
    | '/settings/backup'
    | '/settings/audit-log'
    | '/settings/storage'
    | '/settings/templates'
    | '/settings/computed-fields'
    | '/settings/rollups'
    | '/settings/pinned-events'
    | '/settings/access-tokens'
  label: string
  minimum: Role
  need?: AccessNeed
}[] = [
  { to: '/settings/api-keys', label: 'API keys', minimum: 'Admin' },
  { to: '/settings/users', label: 'Users', minimum: 'Admin' },
  { to: '/settings/access-policies', label: 'Access policies', minimum: 'Admin' },
  { to: '/settings/redaction', label: 'Redaction', minimum: 'Admin' },
  { to: '/settings/ingest-filters', label: 'Ingest filters', minimum: 'Admin' },
  { to: '/settings/pipelines', label: 'Pipelines', minimum: 'Admin' },
  { to: '/settings/lookup-tables', label: 'Lookup tables', minimum: 'Admin' },
  { to: '/settings/forwarding', label: 'Forwarding', minimum: 'Admin' },
  { to: '/settings/plugins', label: 'Plugins', minimum: 'Admin' },
  { to: '/settings/assistant', label: 'Assistant', minimum: 'Admin' },
  { to: '/settings/retention', label: 'Retention', minimum: 'Admin' },
  { to: '/settings/backup', label: 'Backup', minimum: 'Admin' },
  { to: '/settings/audit-log', label: 'Audit log', minimum: 'Admin' },
  { to: '/settings/storage', label: 'Storage', minimum: 'Viewer', need: 'unfiltered' },
  { to: '/settings/templates', label: 'Templates', minimum: 'Editor' },
  { to: '/settings/computed-fields', label: 'Computed fields', minimum: 'Viewer' },
  { to: '/settings/rollups', label: 'Rollups', minimum: 'Viewer' },
  { to: '/settings/pinned-events', label: 'Pinned events', minimum: 'Viewer' },
  { to: '/settings/access-tokens', label: 'Access tokens', minimum: 'Viewer' },
]
